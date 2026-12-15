using System.Security.Cryptography;
using System.Text;
using VRCVideoCacher.Services;
using VRCVideoCacher.Utils;

namespace VRCVideoCacher.YTDL;

/// <summary>
/// Serialises every yt-dlp invocation that passes <c>--cookies</c> and shares the real jar.
///
/// yt-dlp does not merely READ the cookie jar — on exit it writes the whole file back, because YouTube
/// rotates session tokens (<c>__Secure-1PSIDTS</c>, <c>SIDCC</c>, …) on every request and yt-dlp
/// persists the refreshed ones. Two yt-dlp processes sharing the file therefore each load the jar, each
/// receive a DIFFERENT rotated token, and each rewrite the whole file: last writer wins and the other
/// rotation is silently lost. The persisted session is then inconsistent, and YouTube answers the next
/// request with <i>"Sign in to confirm you're not a bot"</i>.
///
/// The in-memory <see cref="CookieStore" /> is the source of truth while yt-dlp still exists: the gate
/// exports it to the legacy plaintext jar before yt-dlp starts and re-imports the jar after the process
/// exits if yt-dlp rotated it. Extraction therefore keeps the gate for its (short) lifetime. A long
/// download does NOT: it gets a snapshot via <see cref="AcquireDownloadJarAsync" /> and merges it back
/// only if nobody else wrote the jar meanwhile, which keeps the "newest rotation wins" rule without
/// blocking playback for minutes.
/// </summary>
public static class YtdlCookieJar
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Hold this for the whole lifetime of a yt-dlp process, from Start until it has exited.</summary>
    public static async Task<YtdlCookieLease> AcquireAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var exportedHash = await ExportCanonicalAsync(ct).ConfigureAwait(false);
            return new(exportedHash);
        }
        catch
        {
            Gate.Release();
            throw;
        }
    }

    /// <summary>
    ///     Same as <see cref="AcquireAsync" />, but a no-op when no cookies are passed to yt-dlp.
    ///     There is no shared jar to corrupt in that case, so serialising every invocation would only
    ///     slow down users who intentionally run without cookies.
    /// </summary>
    public static Task<YtdlCookieLease> AcquireIfNeededAsync(CancellationToken ct = default) =>
        Program.IsCookiesEnabledAndValid()
            ? AcquireAsync(ct)
            : Task.FromResult(YtdlCookieLease.NoOp);

    /// <summary>
    /// Gives a long-running download its OWN copy of the jar, so it does not hold <see cref="AcquireAsync" />
    /// for the whole transfer (which used to block playback resolution for minutes).
    ///
    /// Two yt-dlp processes must never share the file, so the download works on a snapshot. When it exits,
    /// the snapshot is written back only if the real jar is byte-for-byte what it was when the download
    /// started; if playback rotated the session in the meantime, that fresher jar wins and this copy is
    /// dropped. Same "newest rotation wins" rule as before — without serialising the transfer.
    /// </summary>
    public static async Task<DownloadJar> AcquireDownloadJarAsync(CancellationToken ct = default)
    {
        if (!Program.IsCookiesEnabledAndValid())
            return DownloadJar.None;

        var canonical = YtdlManager.Instance.CookiesPath;
        byte[] snapshot;
        string exportedHash;
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            exportedHash = await ExportCanonicalAsync(ct).ConfigureAwait(false);
            snapshot = await File.ReadAllBytesAsync(canonical, ct).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }

        var path = Path.Join(Path.GetTempPath(), $"vvc-cookies-{Guid.NewGuid():N}.txt");
        await File.WriteAllBytesAsync(path, snapshot, ct).ConfigureAwait(false);
        return new DownloadJar(path, canonical, Hash(snapshot), exportedHash);
    }

    private static string CanonicalPath => YtdlManager.Instance.CookiesPath;

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private static async Task<string> ExportCanonicalAsync(CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(Program.Cookies.ExportNetscape());
        await File.WriteAllBytesAsync(CanonicalPath, bytes, ct).ConfigureAwait(false);
        return Hash(bytes);
    }

    private static async Task ReimportCanonicalIfChangedAsync(string exportedHash)
    {
        try
        {
            var path = CanonicalPath;
            if (!File.Exists(path))
                return;
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            if (Hash(bytes) == exportedHash)
                return;

            await Program.Cookies.ReplaceFromNetscapeAsync(Encoding.UTF8.GetString(bytes)).ConfigureAwait(false);
            await Program.Cookies.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Program.Logger.Warning(ex, "Failed to re-import the cookie jar written by yt-dlp");
        }
    }

    private static void ReimportCanonicalIfChangedSync(string exportedHash)
    {
        try
        {
            var path = CanonicalPath;
            if (!File.Exists(path))
                return;
            var bytes = File.ReadAllBytes(path);
            if (Hash(bytes) == exportedHash)
                return;

            Program.Cookies.ReplaceFromNetscapeSync(Encoding.UTF8.GetString(bytes));
            Program.Cookies.FlushOnExit();
        }
        catch (Exception ex)
        {
            Program.Logger.Warning(ex, "Failed to re-import the cookie jar written by yt-dlp");
        }
    }

    /// <summary>Gate lease; re-imports yt-dlp's rotated cookie jar before releasing the gate.</summary>
    public sealed class YtdlCookieLease : IDisposable, IAsyncDisposable
    {
        internal static readonly YtdlCookieLease NoOp = new(null);

        private readonly string? _exportedHash;
        private int _released;

        internal YtdlCookieLease(string? exportedHash) => _exportedHash = exportedHash;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            if (_exportedHash is null)
                return;
            try
            {
                ReimportCanonicalIfChangedSync(_exportedHash);
            }
            finally
            {
                Gate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            if (_exportedHash is null)
                return;
            try
            {
                await ReimportCanonicalIfChangedAsync(_exportedHash).ConfigureAwait(false);
            }
            finally
            {
                Gate.Release();
            }
        }
    }

    /// <summary>A private cookie jar for one download process; see <see cref="AcquireDownloadJarAsync" />.</summary>
    public sealed class DownloadJar(string? path, string? canonicalPath, string? snapshotHash, string? exportedHash)
        : IDisposable, IAsyncDisposable
    {
        public static DownloadJar None { get; } = new(null, null, null, null);

        private int _disposed;

        /// <summary>Jar to pass to this process, or null when cookies are disabled.</summary>
        public string? CookiesPath => path;

        public void Dispose()
        {
            if (path is null || canonicalPath is null || snapshotHash is null || exportedHash is null)
                return;
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                // Merge under the gate so it cannot race an extraction that is mid-write.
                Gate.Wait();
                try
                {
                    var current = Hash(File.ReadAllBytes(canonicalPath));
                    if (current == snapshotHash)
                        File.Copy(path, canonicalPath, overwrite: true);
                    else
                        Program.Logger.Debug(
                            "Cookie jar changed while the download ran; keeping the fresher jar");
                    ReimportCanonicalIfChangedSync(exportedHash);
                }
                finally
                {
                    Gate.Release();
                }
            }
            catch (Exception ex)
            {
                Program.Logger.Warning(ex, "Failed to merge the cookie jar written by a download");
            }
            finally
            {
                DeleteSnapshot(path);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (path is null || canonicalPath is null || snapshotHash is null || exportedHash is null)
                return;
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                await Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var current = Hash(await File.ReadAllBytesAsync(canonicalPath).ConfigureAwait(false));
                    if (current == snapshotHash)
                        File.Copy(path, canonicalPath, overwrite: true);
                    else
                        Program.Logger.Debug(
                            "Cookie jar changed while the download ran; keeping the fresher jar");
                    await ReimportCanonicalIfChangedAsync(exportedHash).ConfigureAwait(false);
                }
                finally
                {
                    Gate.Release();
                }
            }
            catch (Exception ex)
            {
                Program.Logger.Warning(ex, "Failed to merge the cookie jar written by a download");
            }
            finally
            {
                await DeleteSnapshotAsync(path);
            }
        }

        /// <summary>
        /// The file holds a live session, so do not leave it behind. Windows can hold it briefly after the
        /// child exits (antivirus, pending close), hence the retries.
        /// </summary>
        private static void DeleteSnapshot(string path)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    File.Delete(path);
                    return;
                }
                catch (FileNotFoundException)
                {
                    return;
                }
                catch (Exception) when (attempt < 4)
                {
                    Thread.Yield();
                }
                catch (Exception ex)
                {
                    Program.Logger.Warning(ex, "Failed to delete the temporary cookie jar {Path}", path);
                }
            }
        }

        private static async Task DeleteSnapshotAsync(string path)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    File.Delete(path);
                    return;
                }
                catch (FileNotFoundException)
                {
                    return;
                }
                catch (Exception) when (attempt < 4)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Program.Logger.Warning(ex, "Failed to delete the temporary cookie jar {Path}", path);
                }
            }
        }
    }
}
