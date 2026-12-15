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

    /// <summary>Maps the app configuration onto downloader options without touching yt-dlp.</summary>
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
/// Pure-C# media downloader: direct HTTP files, simple HLS playlists (clear and AES-128), and
/// ffmpeg remux/merge. It never invokes yt-dlp.
/// </summary>
public sealed class DirectMediaDownloader
{
    private static readonly HashSet<string> KnownMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".ts", ".m4a", ".aac", ".mp3", ".ogg", ".opus"
    };

    private const int MaxPlaylistTextLength = 16 * 1024 * 1024;
    private const int HttpRetries = 3;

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
    [
        "-y", "-hide_banner", "-loglevel", "error",
        "-i", videoPath,
        "-i", audioPath,
        "-c", "copy",
        outputPath
    ];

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
            var downloaded = new List<string>(sources.Count);
            var remaining = options.MaxBytes;

            for (var i = 0; i < sources.Count; i++)
            {
                if (options.MaxBytes > 0 && remaining <= 0)
                    return DownloadResult.Fail("Download size limit exceeded.", totalBytes);

                var index = i;
                var report = progress is null
                    ? null
                    : new Action<double>(p => progress.Report((index + Math.Clamp(p, 0, 1)) / sources.Count));

                var sourceResult = await DownloadOneAsync(sources[i], tempDir.FullName, index, remaining, options, report, ct);
                if (sourceResult.Path is null)
                    return DownloadResult.Fail(sourceResult.Error ?? "Download failed.", totalBytes);

                totalBytes += sourceResult.Bytes;
                if (options.MaxBytes > 0)
                {
                    remaining -= sourceResult.Bytes;
                    if (remaining < 0)
                        return DownloadResult.Fail("Download size limit exceeded.", totalBytes);
                }
                downloaded.Add(sourceResult.Path);
            }

            var fullOutput = Path.GetFullPath(outputPath);
            var outDir = Path.GetDirectoryName(fullOutput) ?? "";
            if (outDir.Length > 0)
                Directory.CreateDirectory(outDir);

            var extension = Path.GetExtension(fullOutput);
            tempOutput = Path.Join(outDir,
                $"{Path.GetFileNameWithoutExtension(fullOutput)}.{Guid.NewGuid():N}.tmp{extension}");

            if (sources.Count == 2)
            {
                var (ok, error) = await RunFfmpegAsync(BuildMergeArgs(downloaded[0], downloaded[1], tempOutput), ct);
                if (!ok) return DownloadResult.Fail(error, totalBytes);
            }
            else if (options.Remux)
            {
                var (ok, error) = await RunFfmpegAsync(BuildRemuxArgs(downloaded[0], tempOutput), ct);
                if (!ok) return DownloadResult.Fail(error, totalBytes);
            }
            else
            {
                await using var sourceStream = new FileStream(downloaded[0], FileMode.Open, FileAccess.Read,
                    FileShare.Read, 81920, useAsync: true);
                await using var destinationStream = new FileStream(tempOutput, FileMode.Create, FileAccess.Write,
                    FileShare.None, 81920, useAsync: true);
                await sourceStream.CopyToAsync(destinationStream, ct);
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

    private async Task<SourceDownload> DownloadOneAsync(
        MediaSource source,
        string tempDir,
        int index,
        long maxBytes,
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
        if (maxBytes > 0 && response.Content.Headers.ContentLength is { } totalLength && totalLength > maxBytes)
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

            var hlsPath = Path.Join(tempDir, $"source_{index}.ts");
            return await DownloadHlsAsync(source, finalUri, prefixText + rest, hlsPath, maxBytes, options, cookie,
                report, ct);
        }

        var extension = KnownMediaExtensions.Contains(Path.GetExtension(finalUri.AbsolutePath))
            ? Path.GetExtension(finalUri.AbsolutePath).ToLowerInvariant()
            : ".bin";
        var destinationPath = Path.Join(tempDir, $"source_{index}{extension}");

        await using var prefixed = new PrefixedStream(head, headLength, stream);
        await using var progressStream = new ProgressStream(prefixed, response.Content.Headers.ContentLength,
            p => report?.Invoke(p), options.StallTimeout);
        await using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write,
            FileShare.None, 81920, useAsync: true);

        if (!await SafeCopy.TryCopyAsync(progressStream, fileStream, maxBytes, ct))
            return SourceDownload.Fail("Download size limit exceeded.");

        var bytesWritten = fileStream.Position;
        report?.Invoke(1);
        return SourceDownload.Ok(destinationPath, bytesWritten);
    }

    private async Task<SourceDownload> DownloadHlsAsync(
        MediaSource source,
        Uri playlistUri,
        string playlistText,
        string destinationPath,
        long maxBytes,
        DownloadOptions options,
        string? cookie,
        Action<double>? report,
        CancellationToken ct)
    {
        var currentUri = playlistUri;
        var currentText = playlistText;

        for (var depth = 0; depth < 3 && DirectHlsPlaylist.IsMasterPlaylist(currentText); depth++)
        {
            var variants = DirectHlsPlaylist.ParseMasterPlaylist(currentText, currentUri);
            var best = DirectHlsPlaylist.SelectBestVariant(variants, options.MaxHeight, options.AllowAv1, options.AllowVp9);
            if (best is null)
                return SourceDownload.Fail("HLS master playlist contains no variants.");

            currentUri = best.Uri;
            using var variantResponse = await SendAsync(source, currentUri, cookie, null, ct);
            if (!variantResponse.IsSuccessStatusCode)
                return SourceDownload.Fail($"HTTP {(int)variantResponse.StatusCode} for {currentUri}");

            using var variantReader = new StreamReader(
                await variantResponse.Content.ReadAsStreamAsync(ct), Encoding.UTF8,
                detectEncodingFromByteOrderMarks: false);
            var text = await ReadLimitedTextAsync(variantReader, MaxPlaylistTextLength, ct);
            if (text is null)
                return SourceDownload.Fail("HLS playlist is too large.");
            currentText = text;
        }

        var segments = DirectHlsPlaylist.ParseMediaPlaylist(currentText, currentUri);
        if (segments.Count == 0)
            return SourceDownload.Fail("HLS media playlist contains no segments.");

        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var writtenMaps = new HashSet<string>(StringComparer.Ordinal);
        long totalBytes = 0;

        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write,
            FileShare.None, 81920, useAsync: true);

        for (var i = 0; i < segments.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var segment = segments[i];

            if (segment.MapUri is { } mapUri)
            {
                var mapKey = $"{mapUri.AbsoluteUri}|{segment.MapByteRange?.Offset}|{segment.MapByteRange?.Length}";
                if (writtenMaps.Add(mapKey))
                {
                    var mapResult = await DownloadMapAsync(source, mapUri, segment.MapByteRange, output, maxBytes,
                        totalBytes, cookie, options, ct);
                    if (mapResult.Error is not null) return SourceDownload.Fail(mapResult.Error);
                    totalBytes += mapResult.Bytes;
                }
            }

            var remaining = maxBytes > 0 ? maxBytes - totalBytes : 0;
            if (maxBytes > 0 && remaining <= 0)
                return SourceDownload.Fail("Download size limit exceeded.");

            if (segment.Key is { } key)
            {
                if (!key.Method.Equals("AES-128", StringComparison.OrdinalIgnoreCase))
                    return SourceDownload.Fail($"Unsupported HLS encryption: {key.Method}");
                if (key.Uri is null)
                    return SourceDownload.Fail("HLS AES-128 key has no URI.");

                if (!keys.TryGetValue(key.Uri.AbsoluteUri, out var keyBytes))
                {
                    using var keyResponse = await SendAsync(source, key.Uri, cookie, null, ct);
                    if (!keyResponse.IsSuccessStatusCode)
                        return SourceDownload.Fail($"HTTP {(int)keyResponse.StatusCode} for HLS key {key.Uri}");
                    keyBytes = await keyResponse.Content.ReadAsByteArrayAsync(ct);
                    if (keyBytes.Length != 16)
                        return SourceDownload.Fail("HLS AES-128 key must be 16 bytes.");
                    keys[key.Uri.AbsoluteUri] = keyBytes;
                }

                using var segmentResponse = await SendSegmentAsync(source, segment.Uri, cookie, segment.ByteRange, ct);
                if (!segmentResponse.IsSuccessStatusCode)
                    return SourceDownload.Fail($"HTTP {(int)segmentResponse.StatusCode} for {segment.Uri}");
                if (maxBytes > 0 && segmentResponse.Content.Headers.ContentLength is { } segmentLength &&
                    segmentLength > remaining)
                    return SourceDownload.Fail("Download size limit exceeded.");

                await using var audioStream = new ProgressStream(
                    await segmentResponse.Content.ReadAsStreamAsync(ct),
                    segmentResponse.Content.Headers.ContentLength,
                    p => report?.Invoke((i + p) / segments.Count),
                    options.StallTimeout);
                using var encrypted = new MemoryStream();
                if (!await SafeCopy.TryCopyAsync(audioStream, encrypted, remaining, ct))
                    return SourceDownload.Fail("Download size limit exceeded.");

                byte[] decrypted;
                try
                {
                    using var aes = Aes.Create();
                    aes.Key = keyBytes;
                    aes.IV = DirectHlsPlaylist.ResolveIv(key, segment.MediaSequence);
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    using var decryptor = aes.CreateDecryptor();
                    var encryptedBytes = encrypted.ToArray();
                    decrypted = decryptor.TransformFinalBlock(encryptedBytes, 0, encryptedBytes.Length);
                }
                catch (CryptographicException ex)
                {
                    return SourceDownload.Fail($"Failed to decrypt HLS segment: {ex.Message}");
                }

                if (maxBytes > 0 && totalBytes + decrypted.Length > maxBytes)
                    return SourceDownload.Fail("Download size limit exceeded.");

                await output.WriteAsync(decrypted, ct);
                totalBytes += decrypted.Length;
            }
            else
            {
                using var segmentResponse = await SendSegmentAsync(source, segment.Uri, cookie, segment.ByteRange, ct);
                if (!segmentResponse.IsSuccessStatusCode)
                    return SourceDownload.Fail($"HTTP {(int)segmentResponse.StatusCode} for {segment.Uri}");
                if (maxBytes > 0 && segmentResponse.Content.Headers.ContentLength is { } segmentLength &&
                    segmentLength > remaining)
                    return SourceDownload.Fail("Download size limit exceeded.");

                await using var progressStream = new ProgressStream(
                    await segmentResponse.Content.ReadAsStreamAsync(ct),
                    segmentResponse.Content.Headers.ContentLength,
                    p => report?.Invoke((i + p) / segments.Count),
                    options.StallTimeout);
                var before = output.Position;
                if (!await SafeCopy.TryCopyAsync(progressStream, output, remaining, ct))
                    return SourceDownload.Fail("Download size limit exceeded.");
                totalBytes += output.Position - before;
            }

            report?.Invoke((i + 1) / (double)segments.Count);
        }

        return SourceDownload.Ok(destinationPath, totalBytes);
    }

    private async Task<SourceDownload> DownloadMapAsync(
        MediaSource source,
        Uri mapUri,
        HlsByteRange? range,
        Stream output,
        long maxBytes,
        long totalBytes,
        string? cookie,
        DownloadOptions options,
        CancellationToken ct)
    {
        var remaining = maxBytes > 0 ? maxBytes - totalBytes : 0;
        if (maxBytes > 0 && remaining <= 0)
            return SourceDownload.Fail("Download size limit exceeded.");

        using var response = await SendSegmentAsync(source, mapUri, cookie, range, ct);
        if (!response.IsSuccessStatusCode)
            return SourceDownload.Fail($"HTTP {(int)response.StatusCode} for HLS map {mapUri}");
        if (maxBytes > 0 && response.Content.Headers.ContentLength is { } length && length > remaining)
            return SourceDownload.Fail("Download size limit exceeded.");

        await using var stream = new ProgressStream(
            await response.Content.ReadAsStreamAsync(ct),
            response.Content.Headers.ContentLength,
            _ => { },
            options.StallTimeout);
        var before = output.Position;
        if (!await SafeCopy.TryCopyAsync(stream, output, remaining, ct))
            return SourceDownload.Fail("Download size limit exceeded.");
        return SourceDownload.Ok(mapUri.AbsoluteUri, output.Position - before);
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
        var ffmpegPath = _ffmpegPath ?? YtdlManager.Instance.FfmpegPath;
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

    private sealed record SourceDownload(string? Path, long Bytes, string? Error)
    {
        public static SourceDownload Ok(string path, long bytes) => new(path, bytes, null);

        public static SourceDownload Fail(string error) => new(null, 0, error);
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
