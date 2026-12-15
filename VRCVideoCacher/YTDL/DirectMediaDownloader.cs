using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Serilog;
using VRCVideoCacher.Models;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.YTDL;

/// <summary>A direct media URL with optional request headers and a lazy Cookie header provider.</summary>
public sealed record MediaSource(
    string Url,
    IReadOnlyDictionary<string, string>? Headers = null,
    Func<CancellationToken, Task<string?>>? CookieProvider = null);

public sealed record DownloadOptions
{
    /// <summary>Hard ceiling for the downloaded media bytes; 0 disables the limit.</summary>
    public long MaxBytes { get; init; }

    /// <summary>Per-read stall timeout passed to <see cref="ProgressStream"/>.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Remux the downloaded media into the output container (or use ffmpeg for HLS).</summary>
    public bool Remux { get; init; } = true;

    public int? MaxHeight { get; init; }
    public bool AllowAv1 { get; init; } = true;
    public bool AllowVp9 { get; init; } = true;
    public string? DubLanguage { get; init; }

    /// <summary>
    /// Upper bound for live HLS recording. Null uses <see cref="DirectMediaDownloader.DefaultMaxLiveDuration"/>;
    /// zero or negative downloads only the initially available playlist segments and stops.
    /// </summary>
    public TimeSpan? MaxLiveDuration { get; init; }

    /// <summary>
    /// Delay between live HLS playlist reloads. Null derives it from <c>#EXT-X-TARGETDURATION</c>;
    /// zero or negative skips the wait (used by tests).
    /// </summary>
    public TimeSpan? LiveRefreshInterval { get; init; }

    /// <summary>Maps the app configuration onto downloader options.</summary>
    public static DownloadOptions FromConfig(DownloadFormat format, bool useYouTubeLimits = false)
    {
        var config = ConfigManager.Instance.Config;
        return new()
        {
            MaxBytes = SafeCopy.ToBytes(config.MaxDownloadSizeInGb),
            MaxHeight = useYouTubeLimits ? config.YouTubeMaxResolution : null,
            AllowAv1 = config.YtdlpAllowAV1,
            AllowVp9 = config.AllowVP9,
            DubLanguage = string.IsNullOrWhiteSpace(config.YtdlpDubLanguage) ? null : config.YtdlpDubLanguage
        };
    }
}

public sealed record DownloadResult(bool Success, long BytesWritten, string? Error = null)
{
    public static DownloadResult Ok(long bytes) => new(true, bytes);

    public static DownloadResult Fail(string error, long bytes = 0) => new(false, bytes, error);
}

/// <summary>
/// Pure-C# media downloader: direct HTTP files, HLS playlists (clear and AES-128, VOD and live,
/// separate audio renditions), and ffmpeg remux/merge.
/// </summary>
public sealed class DirectMediaDownloader
{
    public static readonly TimeSpan DefaultMaxLiveDuration = TimeSpan.FromMinutes(10);

    private static readonly HashSet<string> KnownMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".ts", ".m4a", ".aac", ".mp3", ".ogg", ".opus"
    };

    private const int MaxPlaylistTextLength = 16 * 1024 * 1024;
    private const int HttpRetries = 3;
    private const int HlsSegmentConcurrency = 4;
    private const string CancelledByPeerError = "Download cancelled.";

    private readonly HttpClient _http;
    private readonly string? _ffmpegPath;

    public DirectMediaDownloader(HttpClient? httpClient = null, string? ffmpegPath = null)
    {
        _http = httpClient ?? HttpUtil.DownloadClient;
        _ffmpegPath = ffmpegPath;
    }

    public static IReadOnlyList<string> BuildRemuxArgs(string inputPath, string outputPath) =>
    [
        "-y", "-hide_banner", "-loglevel", "error",
        "-i", inputPath,
        "-c", "copy",
        outputPath
    ];

    public static IReadOnlyList<string> BuildMergeArgs(string videoPath, string audioPath, string outputPath) =>
        BuildMergeArgs([videoPath, audioPath], outputPath);

    public static IReadOnlyList<string> BuildMergeArgs(IReadOnlyList<string> inputPaths, string outputPath)
    {
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        foreach (var input in inputPaths)
        {
            args.Add("-i");
            args.Add(input);
        }
        args.Add("-c");
        args.Add("copy");
        args.Add(outputPath);
        return args;
    }

    public async Task<DownloadResult> DownloadAsync(
        IReadOnlyList<MediaSource> sources,
        string outputPath,
        DownloadOptions options,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (sources.Count is < 1 or > 2)
            return DownloadResult.Fail("Exactly one or two media sources are required.");
        if (string.IsNullOrWhiteSpace(outputPath))
            return DownloadResult.Fail("An output path is required.");

        long totalBytes = 0;
        string? tempOutput = null;
        var moved = false;

        try
        {
            using var tempDir = new TempDir();
            var budget = new DownloadBudget(options.MaxBytes);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tasks = new Task<SourceDownload>[sources.Count];

            for (var i = 0; i < sources.Count; i++)
            {
                var index = i;
                Action<double>? report = progress is null
                    ? null
                    : p => progress.Report((index + Math.Clamp(p, 0, 1)) / sources.Count);
                tasks[index] = RunSourceAsync(sources[index], tempDir.FullName, index, budget, options, report,
                    linked, ct);
            }

            var results = await Task.WhenAll(tasks);
            totalBytes = budget.Used;
            var failure = results.FirstOrDefault(r => r.Path is null && r.Error != CancelledByPeerError)
                          ?? results.FirstOrDefault(r => r.Path is null);
            if (failure is not null)
                return DownloadResult.Fail(failure.Error ?? "Download failed.", totalBytes);
            if (budget.Exceeded)
                return DownloadResult.Fail("Download size limit exceeded.", totalBytes);

            var inputs = new List<string>(sources.Count * 2);
            foreach (var result in results)
            {
                inputs.Add(result.Path!);
                if (result.AudioPath is not null) inputs.Add(result.AudioPath);
            }

            var fullOutput = Path.GetFullPath(outputPath);
            var outDir = Path.GetDirectoryName(fullOutput) ?? "";
            if (outDir.Length > 0)
                Directory.CreateDirectory(outDir);

            var extension = Path.GetExtension(fullOutput);
            tempOutput = Path.Join(outDir,
                $"{Path.GetFileNameWithoutExtension(fullOutput)}.{Guid.NewGuid():N}.tmp{extension}");

            if (inputs.Count > 1)
            {
                var (ok, error) = await RunFfmpegAsync(BuildMergeArgs(inputs, tempOutput), ct);
                if (!ok) return DownloadResult.Fail(error, totalBytes);
            }
            else if (options.Remux)
            {
                var (ok, error) = await RunFfmpegAsync(BuildRemuxArgs(inputs[0], tempOutput), ct);
                if (!ok) return DownloadResult.Fail(error, totalBytes);
            }
            else
            {
                await using var sourceStream = new FileStream(inputs[0], new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    BufferSize = 81920,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });
                await using var destinationStream = new FileStream(tempOutput, new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = 81920,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });
                await SafeCopy.TryCopyAsync(sourceStream, destinationStream, 0, ct);
            }

            if (!File.Exists(tempOutput) || new FileInfo(tempOutput).Length == 0)
                return DownloadResult.Fail("Download produced no output file.", totalBytes);

            File.Move(tempOutput, fullOutput, overwrite: true);
            moved = true;
            return DownloadResult.Ok(totalBytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Direct media download failed for {Url}", sources[0].Url);
            return DownloadResult.Fail(ex.Message, totalBytes);
        }
        finally
        {
            if (!moved && tempOutput is not null && File.Exists(tempOutput))
                Try.Run(() => File.Delete(tempOutput));
        }
    }

    private async Task<SourceDownload> RunSourceAsync(
        MediaSource source,
        string tempDir,
        int index,
        DownloadBudget budget,
        DownloadOptions options,
        Action<double>? report,
        CancellationTokenSource linked,
        CancellationToken outerCt)
    {
        try
        {
            var result = await DownloadOneAsync(source, tempDir, index, budget, options, report, linked.Token);
            if (result.Path is null) await linked.CancelAsync();
            return result;
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            return SourceDownload.Fail(CancelledByPeerError);
        }
    }

    private async Task<SourceDownload> DownloadOneAsync(
        MediaSource source,
        string tempDir,
        int index,
        DownloadBudget budget,
        DownloadOptions options,
        Action<double>? report,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(source.Url, UriKind.Absolute, out var uri))
            return SourceDownload.Fail($"Invalid media URL: {source.Url}");

        var cookie = source.CookieProvider is null ? null : await source.CookieProvider(ct);

        using var response = await SendAsync(source, uri, cookie, null, ct);
        if (!response.IsSuccessStatusCode)
            return SourceDownload.Fail($"HTTP {(int)response.StatusCode} for {uri}");

        var finalUri = response.RequestMessage?.RequestUri ?? uri;
        var remaining = budget.Remaining;
        if (budget.Enabled && remaining <= 0)
            return SourceDownload.Fail("Download size limit exceeded.");
        if (budget.Enabled && response.Content.Headers.ContentLength is { } totalLength && totalLength > remaining)
            return SourceDownload.Fail("Download size limit exceeded.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var head = new byte[64];
        var headLength = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);

        if (DirectHlsPlaylist.LooksLikePlaylist(head.AsSpan(0, headLength)))
        {
            var prefixText = Encoding.UTF8.GetString(head, 0, headLength);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
            var rest = await ReadLimitedTextAsync(reader, MaxPlaylistTextLength - prefixText.Length, ct);
            if (rest is null)
                return SourceDownload.Fail("HLS playlist is too large.");

            return await DownloadHlsAsync(source, finalUri, prefixText + rest, tempDir, index, budget, options,
                cookie, report, ct);
        }

        var pathExtension = Path.GetExtension(finalUri.AbsolutePath);
        var extension = KnownMediaExtensions.Contains(pathExtension) ? pathExtension.ToLowerInvariant() : ".bin";
        var destinationPath = Path.Join(tempDir, $"source_{index}{extension}");

        await using var prefixed = new PrefixedStream(head, headLength, stream);
        await using var progressStream = new ProgressStream(prefixed, response.Content.Headers.ContentLength,
            p => report?.Invoke(p), options.StallTimeout);
        await using var fileStream = new FileStream(destinationPath, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 81920,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });

        var (copied, bytesWritten) = await CopyWithBudgetAsync(progressStream, fileStream, budget, ct);
        if (!copied)
            return SourceDownload.Fail("Download size limit exceeded.");
        report?.Invoke(1);
        return SourceDownload.Ok(destinationPath, bytesWritten);
    }

    private async Task<SourceDownload> DownloadHlsAsync(
        MediaSource source,
        Uri playlistUri,
        string playlistText,
        string tempDir,
        int index,
        DownloadBudget budget,
        DownloadOptions options,
        string? cookie,
        Action<double>? report,
        CancellationToken ct)
    {
        var currentUri = playlistUri;
        var currentText = playlistText;
        Uri? audioUri = null;

        for (var depth = 0; depth < 3 && DirectHlsPlaylist.IsMasterPlaylist(currentText); depth++)
        {
            var variants = DirectHlsPlaylist.ParseMasterPlaylist(currentText, currentUri);
            var best = DirectHlsPlaylist.SelectBestVariant(variants, options.MaxHeight, options.AllowAv1,
                options.AllowVp9);
            if (best is null)
                return SourceDownload.Fail("HLS master playlist contains no variants.");

            if (best.AudioGroup is { Length: > 0 } audioGroup)
            {
                var renditions = DirectHlsPlaylist.ParseAudioRenditions(currentText, currentUri);
                var audio = DirectHlsPlaylist.SelectAudioRendition(renditions, audioGroup, options.DubLanguage);
                if (audio is not null) audioUri = audio.Uri;
            }

            currentUri = best.Uri;
            var fetched = await FetchPlaylistTextAsync(source, currentUri, cookie, ct);
            if (fetched.Text is null)
                return SourceDownload.Fail(fetched.Error ?? $"Failed to fetch HLS playlist {currentUri}");
            currentText = fetched.Text;
        }

        var videoExtension = DirectHlsPlaylist.UsesFragmentedMp4(currentText) ? ".mp4" : ".ts";
        var videoPath = Path.Join(tempDir, $"source_{index}{videoExtension}");

        if (audioUri is null)
            return await DownloadMediaPlaylistAsync(source, currentUri, currentText, videoPath, budget, cookie,
                options, report, ct);

        var audioPlaylist = await FetchPlaylistTextAsync(source, audioUri, cookie, ct);
        if (audioPlaylist.Text is null)
            return SourceDownload.Fail(audioPlaylist.Error ?? $"Failed to fetch HLS audio playlist {audioUri}");

        var audioExtension = DirectHlsPlaylist.UsesFragmentedMp4(audioPlaylist.Text) ? ".m4a" : ".aac";
        var audioPath = Path.Join(tempDir, $"source_{index}.audio{audioExtension}");
        Action<double>? videoReport = report is null ? null : p => report(p * 0.5);
        Action<double>? audioReport = report is null ? null : p => report(0.5 + p * 0.5);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var results = await Task.WhenAll(
            RunHlsMediaAsync(source, currentUri, currentText, videoPath, videoReport),
            RunHlsMediaAsync(source, audioUri, audioPlaylist.Text, audioPath, audioReport));

        var failure = results.FirstOrDefault(r => r.Path is null && r.Error != CancelledByPeerError)
                      ?? results.FirstOrDefault(r => r.Path is null);
        if (failure is not null)
            return SourceDownload.Fail(failure.Error ?? "HLS download failed.");

        return SourceDownload.Ok(videoPath, results[0].Bytes + results[1].Bytes, audioPath);

        async Task<SourceDownload> RunHlsMediaAsync(
            MediaSource mediaSource,
            Uri mediaUri,
            string mediaText,
            string destination,
            Action<double>? mediaReport)
        {
            try
            {
                var result = await DownloadMediaPlaylistAsync(mediaSource, mediaUri, mediaText, destination, budget,
                    cookie, options, mediaReport, linked.Token);
                if (result.Path is null) await linked.CancelAsync();
                return result;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return SourceDownload.Fail(CancelledByPeerError);
            }
        }
    }

    private async Task<SourceDownload> DownloadMediaPlaylistAsync(
        MediaSource source,
        Uri playlistUri,
        string playlistText,
        string destinationPath,
        DownloadBudget budget,
        string? cookie,
        DownloadOptions options,
        Action<double>? report,
        CancellationToken ct)
    {
        var info = DirectHlsPlaylist.ParseMediaPlaylistInfo(playlistText, playlistUri);
        if (info.Segments.Count == 0)
            return SourceDownload.Fail("HLS media playlist contains no segments.");

        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var writtenMaps = new HashSet<string>(StringComparer.Ordinal);
        var seenSegments = new HashSet<string>(StringComparer.Ordinal);
        var totalBytes = 0L;
        var segmentCount = 0L;
        var isLive = !info.IsVod;
        var maxLiveDuration = options.MaxLiveDuration ?? DefaultMaxLiveDuration;
        var started = Stopwatch.StartNew();

        await using var output = new FileStream(destinationPath, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 81920,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });

        var firstError = await ProcessAsync(info, live: isLive);
        if (firstError is not null)
            return SourceDownload.Fail(firstError);

        while (isLive && !info.IsVod)
        {
            if (maxLiveDuration <= TimeSpan.Zero || started.Elapsed >= maxLiveDuration)
                break;

            var delay = options.LiveRefreshInterval ?? DirectHlsPlaylist.GetLiveRefreshInterval(info.TargetDuration);
            if (delay > TimeSpan.Zero)
            {
                var remainingLive = maxLiveDuration - started.Elapsed;
                if (remainingLive <= TimeSpan.Zero) break;
                await Task.Delay(delay < remainingLive ? delay : remainingLive, ct);
                if (started.Elapsed >= maxLiveDuration) break;
            }
            else
            {
                ct.ThrowIfCancellationRequested();
            }

            var fetched = await FetchPlaylistTextAsync(source, playlistUri, cookie, ct);
            if (fetched.Text is null)
            {
                if (fetched.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    Log.Information("HLS live playlist {Uri} is no longer available (HTTP {Status}); finishing",
                        playlistUri, (int)fetched.Status);
                    break;
                }
                return SourceDownload.Fail(fetched.Error ?? $"Failed to reload HLS playlist {playlistUri}");
            }

            info = DirectHlsPlaylist.ParseMediaPlaylistInfo(fetched.Text, playlistUri);
            if (info.Segments.Count == 0)
            {
                if (info.IsVod) break;
                continue;
            }

            var reloadError = await ProcessAsync(info, live: true);
            if (reloadError is not null)
                return SourceDownload.Fail(reloadError);
        }

        report?.Invoke(1);
        return SourceDownload.Ok(destinationPath, totalBytes);

        async Task<string?> ProcessAsync(HlsMediaPlaylist playlist, bool live) =>
            live ? await ProcessLiveAsync(playlist) : await ProcessVodAsync(playlist);

        async Task<string?> ProcessLiveAsync(HlsMediaPlaylist playlist)
        {
            var total = playlist.Segments.Count;
            for (var i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                var segment = playlist.Segments[i];
                var key = $"{segment.MediaSequence}|{segment.Uri.AbsoluteUri}|{segment.ByteRange?.Offset}:{segment.ByteRange?.Length}";
                if (!seenSegments.Add(key)) continue;

                Action<double>? segmentProgress = report is null
                    ? null
                    : _ => report(Math.Min(0.99, 1 - 1.0 / (segmentCount + 2)));

                var segmentResult = await DownloadSegmentAsync(source, segment, output, keys, writtenMaps, budget,
                    cookie, options, segmentProgress, allowSkipMissing: true, ct);
                if (segmentResult.Error is not null)
                    return segmentResult.Error;

                totalBytes += segmentResult.Bytes;
                segmentCount++;
                report?.Invoke(Math.Min(0.99, 1 - 1.0 / (segmentCount + 1)));
            }
            return null;
        }

        async Task<string?> ProcessVodAsync(HlsMediaPlaylist playlist)
        {
            var total = playlist.Segments.Count;
            var lastProgress = -1.0;
            var progressGate = new object();
            void ReportProgress(double value)
            {
                if (report is null) return;
                var clamped = Math.Clamp(value, 0, 1);
                lock (progressGate)
                {
                    if (clamped < lastProgress) return;
                    lastProgress = clamped;
                    report(clamped);
                }
            }

            using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = downloadCts.Token;
            var pending = new Queue<PendingSegment>();
            var tasks = new List<Task<SegmentDownload>>();
            var tempFiles = new List<string>();
            var outputDir = Path.GetDirectoryName(destinationPath) ?? "";
            var tempPrefix = $"{Path.GetFileName(destinationPath)}.seg";
            try
            {
                for (var i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var segment = playlist.Segments[i];
                    var key = $"{segment.MediaSequence}|{segment.Uri.AbsoluteUri}|{segment.ByteRange?.Offset}:{segment.ByteRange?.Length}";
                    if (!seenSegments.Add(key)) continue;

                    var (keyBytes, keyError) = await ResolveKeyAsync(source, segment, keys, cookie, token);
                    if (keyError is not null)
                        return await FailVodAsync(keyError);

                    var index = i;
                    Action<double>? segmentProgress = report is null
                        ? null
                        : p => ReportProgress((index + p) / total);
                    var tempPath = Path.Join(outputDir, $"{tempPrefix}{i}.tmp");
                    tempFiles.Add(tempPath);
                    var task = FetchVodSegmentToFileAsync(source, segment, tempPath, keyBytes, budget, cookie,
                        options, segmentProgress, token);
                    tasks.Add(task);
                    pending.Enqueue(new(index, segment, tempPath, task));

                    if (pending.Count >= HlsSegmentConcurrency)
                    {
                        var error = await AppendNextAsync();
                        if (error is not null)
                            return await FailVodAsync(error);
                    }
                }

                while (pending.Count > 0)
                {
                    var error = await AppendNextAsync();
                    if (error is not null)
                        return await FailVodAsync(error);
                }
                return null;
            }
            finally
            {
                if (pending.Count > 0 || tasks.Any(task => !task.IsCompleted))
                    await downloadCts.CancelAsync();
                foreach (var task in tasks)
                {
                    try
                    {
                        await task;
                    }
                    catch
                    {
                        // The first failure is already reported; this only observes sibling tasks.
                    }
                }
                foreach (var tempFile in tempFiles)
                    Try.Run(() => File.Delete(tempFile));
            }

            async Task<string?> FailVodAsync(string error)
            {
                await downloadCts.CancelAsync();
                pending.Clear();
                return error;
            }

            async Task<string?> AppendNextAsync()
            {
                var item = pending.Dequeue();
                if (item.Segment.MapUri is { } mapUri)
                {
                    var mapKey = $"{mapUri.AbsoluteUri}|{item.Segment.MapByteRange?.Offset}|{item.Segment.MapByteRange?.Length}";
                    if (writtenMaps.Add(mapKey))
                    {
                        var mapResult = await DownloadMapAsync(source, mapUri, item.Segment.MapByteRange, output,
                            budget, cookie, options, token);
                        if (mapResult.Error is not null)
                            return mapResult.Error;
                    }
                }

                var result = await item.Task;
                if (result.Error is not null)
                    return result.Error;

                await using (var file = new FileStream(item.TempPath, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    BufferSize = 81920,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                }))
                    await SafeCopy.TryCopyAsync(file, output, 0, token);

                Try.Run(() => File.Delete(item.TempPath));
                totalBytes += result.Bytes;
                segmentCount++;
                ReportProgress((item.Index + 1) / (double)total);
                return null;
            }
        }
    }

    private async Task<SegmentDownload> DownloadSegmentAsync(
        MediaSource source,
        HlsSegment segment,
        Stream output,
        Dictionary<string, byte[]> keys,
        HashSet<string> writtenMaps,
        DownloadBudget budget,
        string? cookie,
        DownloadOptions options,
        Action<double>? progress,
        bool allowSkipMissing,
        CancellationToken ct)
    {
        if (segment.MapUri is { } mapUri)
        {
            var mapKey = $"{mapUri.AbsoluteUri}|{segment.MapByteRange?.Offset}|{segment.MapByteRange?.Length}";
            if (writtenMaps.Add(mapKey))
            {
                var mapResult = await DownloadMapAsync(source, mapUri, segment.MapByteRange, output, budget,
                    cookie, options, ct);
                if (mapResult.Error is not null) return mapResult;
            }
        }

        var remaining = budget.Remaining;
        if (budget.Enabled && remaining <= 0)
            return SegmentDownload.Fail("Download size limit exceeded.");

        var (keyBytes, keyError) = await ResolveKeyAsync(source, segment, keys, cookie, ct);
        if (keyError is not null)
            return SegmentDownload.Fail(keyError);

        return await TransferSegmentAsync(source, segment, output, keyBytes, budget, cookie, options, progress,
            allowSkipMissing, ct);
    }

    private async Task<SegmentDownload> FetchVodSegmentToFileAsync(
        MediaSource source,
        HlsSegment segment,
        string tempPath,
        byte[]? keyBytes,
        DownloadBudget budget,
        string? cookie,
        DownloadOptions options,
        Action<double>? progress,
        CancellationToken ct)
    {
        await using var file = new FileStream(tempPath, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 81920,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });
        return await TransferSegmentAsync(source, segment, file, keyBytes, budget, cookie, options, progress,
            allowSkipMissing: false, ct);
    }

    private async Task<(byte[]? KeyBytes, string? Error)> ResolveKeyAsync(
        MediaSource source,
        HlsSegment segment,
        Dictionary<string, byte[]> keys,
        string? cookie,
        CancellationToken ct)
    {
        if (segment.Key is not { } key)
            return (null, null);
        if (!key.Method.Equals("AES-128", StringComparison.OrdinalIgnoreCase))
            return (null, $"Unsupported HLS encryption: {key.Method}");
        if (key.Uri is null)
            return (null, "HLS AES-128 key has no URI.");

        if (!keys.TryGetValue(key.Uri.AbsoluteUri, out var keyBytes))
        {
            using var keyResponse = await SendAsync(source, key.Uri, cookie, null, ct);
            if (!keyResponse.IsSuccessStatusCode)
                return (null, $"HTTP {(int)keyResponse.StatusCode} for HLS key {key.Uri}");
            keyBytes = await keyResponse.Content.ReadAsByteArrayAsync(ct);
            if (keyBytes.Length != 16)
                return (null, "HLS AES-128 key must be 16 bytes.");
            keys[key.Uri.AbsoluteUri] = keyBytes;
        }

        return (keyBytes, null);
    }

    private async Task<SegmentDownload> TransferSegmentAsync(
        MediaSource source,
        HlsSegment segment,
        Stream output,
        byte[]? keyBytes,
        DownloadBudget budget,
        string? cookie,
        DownloadOptions options,
        Action<double>? progress,
        bool allowSkipMissing,
        CancellationToken ct)
    {
        var remaining = budget.Remaining;
        if (budget.Enabled && remaining <= 0)
            return SegmentDownload.Fail("Download size limit exceeded.");

        using var segmentResponse = await SendSegmentAsync(source, segment.Uri, cookie, segment.ByteRange, ct);
        if (!segmentResponse.IsSuccessStatusCode)
        {
            if (allowSkipMissing && segmentResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                Log.Warning("Skipping missing HLS live segment {Uri} (HTTP {Status})", segment.Uri,
                    (int)segmentResponse.StatusCode);
                return new(0, null);
            }
            return SegmentDownload.Fail($"HTTP {(int)segmentResponse.StatusCode} for {segment.Uri}");
        }
        if (budget.Enabled && segmentResponse.Content.Headers.ContentLength is { } segmentLength &&
            segmentLength > remaining)
            return SegmentDownload.Fail("Download size limit exceeded.");

        await using var progressStream = new ProgressStream(
            await segmentResponse.Content.ReadAsStreamAsync(ct),
            segmentResponse.Content.Headers.ContentLength,
            p => progress?.Invoke(p),
            options.StallTimeout);

        long bytesWritten;
        if (keyBytes is not null)
        {
            try
            {
                using var aes = Aes.Create();
                aes.Key = keyBytes;
                aes.IV = DirectHlsPlaylist.ResolveIv(segment.Key!, segment.MediaSequence);
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using var decryptor = aes.CreateDecryptor();
                await using var crypto = new CryptoStream(progressStream, decryptor, CryptoStreamMode.Read);
                var (copied, copiedBytes) = await CopyWithBudgetAsync(crypto, output, budget, ct);
                if (!copied)
                    return SegmentDownload.Fail("Download size limit exceeded.");
                bytesWritten = copiedBytes;
            }
            catch (CryptographicException ex)
            {
                return SegmentDownload.Fail($"Failed to decrypt HLS segment: {ex.Message}");
            }
        }
        else
        {
            var (copied, copiedBytes) = await CopyWithBudgetAsync(progressStream, output, budget, ct);
            if (!copied)
                return SegmentDownload.Fail("Download size limit exceeded.");
            bytesWritten = copiedBytes;
        }

        return new(bytesWritten, null);
    }

    private async Task<SegmentDownload> DownloadMapAsync(
        MediaSource source,
        Uri mapUri,
        HlsByteRange? range,
        Stream output,
        DownloadBudget budget,
        string? cookie,
        DownloadOptions options,
        CancellationToken ct)
    {
        var remaining = budget.Remaining;
        if (budget.Enabled && remaining <= 0)
            return SegmentDownload.Fail("Download size limit exceeded.");

        using var response = await SendSegmentAsync(source, mapUri, cookie, range, ct);
        if (!response.IsSuccessStatusCode)
            return SegmentDownload.Fail($"HTTP {(int)response.StatusCode} for HLS map {mapUri}");
        if (budget.Enabled && response.Content.Headers.ContentLength is { } length && length > remaining)
            return SegmentDownload.Fail("Download size limit exceeded.");

        await using var stream = new ProgressStream(
            await response.Content.ReadAsStreamAsync(ct),
            response.Content.Headers.ContentLength,
            _ => { },
            options.StallTimeout);
        var (copied, bytes) = await CopyWithBudgetAsync(stream, output, budget, ct);
        return copied
            ? SegmentDownload.Ok(bytes)
            : SegmentDownload.Fail("Download size limit exceeded.");
    }

    /// <summary>
    /// Copies while charging <paramref name="budget"/> atomically per chunk, so concurrent segment
    /// downloads can never write more than the configured limit in total.
    /// </summary>
    private static async Task<(bool Success, long Bytes)> CopyWithBudgetAsync(Stream source, Stream destination,
        DownloadBudget budget, CancellationToken ct)
    {
        const int bufferSize = 81920;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        long total = 0;
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, bufferSize), ct)) > 0)
            {
                if (!budget.TryConsume(read))
                    return (false, total);
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                total += read;
            }

            return (true, total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<(string? Text, HttpStatusCode Status, string? Error)> FetchPlaylistTextAsync(
        MediaSource source,
        Uri uri,
        string? cookie,
        CancellationToken ct)
    {
        using var response = await SendAsync(source, uri, cookie, null, ct);
        if (!response.IsSuccessStatusCode)
            return (null, response.StatusCode, $"HTTP {(int)response.StatusCode} for {uri}");

        using var reader = new StreamReader(
            await response.Content.ReadAsStreamAsync(ct), Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false);
        var text = await ReadLimitedTextAsync(reader, MaxPlaylistTextLength, ct);
        return text is null
            ? (null, response.StatusCode, "HLS playlist is too large.")
            : (text, response.StatusCode, null);
    }

    private async Task<HttpResponseMessage> SendSegmentAsync(
        MediaSource source,
        Uri uri,
        string? cookie,
        HlsByteRange? range,
        CancellationToken ct) =>
        await SendAsync(source, uri, cookie, range, ct);

    private async Task<HttpResponseMessage> SendAsync(
        MediaSource source,
        Uri uri,
        string? cookie,
        HlsByteRange? range,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (source.Headers is not null)
                foreach (var (name, value) in source.Headers)
                    request.Headers.TryAddWithoutValidation(name, value);
            if (!string.IsNullOrEmpty(cookie))
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (range is { } mediaRange)
                request.Headers.Range = new(range.Offset, range.Offset + range.Length - 1);

            try
            {
                var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                var transient = (int)response.StatusCode >= 500 ||
                                response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;
                if (!transient || attempt >= HttpRetries) return response;

                response.Dispose();
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct);
            }
            catch (HttpRequestException) when (attempt < HttpRetries && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct);
            }
        }
    }

    private async Task<(bool Success, string Error)> RunFfmpegAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var ffmpegPath = _ffmpegPath ?? ToolManager.Instance.FfmpegPath;
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            return (false, $"ffmpeg not found at {ffmpegPath}");

        using var process = new Process();
        process.StartInfo = new()
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            process.StartInfo.ArgumentList.Add(arg);

        try
        {
            if (!process.Start())
                return (false, "Failed to start ffmpeg.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to start ffmpeg: {ex.Message}");
        }

        using var tracker = ChildProcessTracker.Instance.Tracking(process);
        if (tracker.TrackResult == ChildProcessTracker.TrackResult.Terminating)
            return (false, "Application is terminating.");

        var errorTask = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            Try.Run(() =>
            {
                if (!process.HasExited) process.Kill(true);
            });
            throw;
        }

        var error = (await errorTask).Trim();
        return process.ExitCode == 0
            ? (true, "")
            : (false, error.Length > 0 ? error : $"ffmpeg exited with code {process.ExitCode}.");
    }

    private static async Task<string?> ReadLimitedTextAsync(TextReader reader, int maxLength, CancellationToken ct)
    {
        if (maxLength <= 0) return null;
        var builder = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            if (builder.Length + read > maxLength) return null;
            builder.Append(buffer, 0, read);
        }
        return builder.ToString();
    }

    private sealed record SourceDownload(string? Path, long Bytes, string? Error, string? AudioPath = null)
    {
        public static SourceDownload Ok(string path, long bytes, string? audioPath = null) =>
            new(path, bytes, null, audioPath);

        public static SourceDownload Fail(string error) => new(null, 0, error);
    }

    private sealed record SegmentDownload(long Bytes, string? Error)
    {
        public static SegmentDownload Ok(long bytes) => new(bytes, null);

        public static SegmentDownload Fail(string error) => new(0, error);
    }

    private sealed record PendingSegment(int Index, HlsSegment Segment, string TempPath, Task<SegmentDownload> Task);

    private sealed class DownloadBudget(long limit)
    {
        private long _used;

        public bool Enabled => limit > 0;
        public long Used => Interlocked.Read(ref _used);
        public long Remaining => limit <= 0 ? 0 : Math.Max(0, limit - Used);
        public bool Exceeded => limit > 0 && Used > limit;

        public bool TryConsume(long bytes)
        {
            if (limit <= 0)
            {
                Interlocked.Add(ref _used, bytes);
                return true;
            }

            while (true)
            {
                var current = Interlocked.Read(ref _used);
                if (bytes > limit - current) return false;
                if (Interlocked.CompareExchange(ref _used, current + bytes, current) == current)
                    return true;
            }
        }
    }

    /// <summary>Replays already-consumed peek bytes before forwarding to the response stream.</summary>
    private sealed class PrefixedStream(byte[] prefix, int prefixLength, Stream inner) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset < prefixLength)
            {
                var n = Math.Min(count, prefixLength - _offset);
                Array.Copy(prefix, _offset, buffer, offset, n);
                _offset += n;
                return n;
            }
            return inner.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < prefixLength)
            {
                var n = Math.Min(buffer.Length, prefixLength - _offset);
                prefix.AsMemory(_offset, n).CopyTo(buffer);
                _offset += n;
                return n;
            }
            return await inner.ReadAsync(buffer, cancellationToken);
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken) =>
            await ReadAsync(buffer.AsMemory(offset, count), cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
