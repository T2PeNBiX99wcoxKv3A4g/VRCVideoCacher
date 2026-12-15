using System.Security.Cryptography;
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
/// That is the exact error this app exists to prevent, and we were causing it ourselves — resolving a
/// URL for playback while the download queue was running hits the jar from two processes at once.
/// Confirmed empirically: a single <c>yt-dlp -J</c> run changes the file's contents.
///
/// Extraction therefore keeps the gate for its (short) lifetime. A long download does NOT: it gets a
/// snapshot via <see cref="AcquireDownloadJarAsync" /> and merges it back only if nobody else wrote the
/// jar meanwhile, which keeps the "newest rotation wins" rule without blocking playback for minutes.
/// Do not hand two processes the same file, and do not discard a download's rotations when the real jar
/// did not move — both end in a stale session.
/// </summary>
public static class YtdlCookieJar
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Hold this for the whole lifetime of a yt-dlp process, from Start until it has exited.</summary>
    public static async Task<IDisposable> AcquireAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        return new Releaser();
    }

    /// <summary>
    ///     Same as <see cref="AcquireAsync" />, but a no-op when no cookies are passed to yt-dlp.
    ///     There is no shared jar to corrupt in that case, so serialising every invocation would only
    ///     slow down users who intentionally run without cookies.
    /// </summary>
    public static Task<IDisposable> AcquireIfNeededAsync(CancellationToken ct = default) =>
        Program.IsCookiesEnabledAndValid()
            ? AcquireAsync(ct)
            : Task.FromResult<IDisposable>(NoOpReleaser.Instance);

    private sealed class Releaser : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                Gate.Release();
        }
    }

    private sealed class NoOpReleaser : IDisposable
    {
        public static readonly NoOpReleaser Instance = new();

        public void Dispose()
        {
        }
    }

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
        await Gate.WaitAsync(ct);
        try
        {
            snapshot = await File.ReadAllBytesAsync(canonical, ct);
        }
        finally
        {
            Gate.Release();
        }

        var path = Path.Join(Path.GetTempPath(), $"vvc-cookies-{Guid.NewGuid():N}.txt");
        await File.WriteAllBytesAsync(path, snapshot, ct);
        return new DownloadJar(path, canonical, Convert.ToHexString(SHA256.HashData(snapshot)));
    }

    /// <summary>A private cookie jar for one download process; see <see cref="AcquireDownloadJarAsync" />.</summary>
    public sealed class DownloadJar(string? path, string? canonicalPath, string? snapshotHash) : IDisposable
    {
        public static DownloadJar None { get; } = new(null, null, null);

        private int _disposed;

        /// <summary>Jar to pass to this process, or null when cookies are disabled.</summary>
        public string? CookiesPath => path;

        public void Dispose()
        {
            if (path is null || canonicalPath is null || snapshotHash is null)
                return;

            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                // Merge under the gate so it cannot race an extraction that is mid-write.
                Gate.Wait();
                try
                {
                    var current = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(canonicalPath)));
                    if (current == snapshotHash)
                        File.Copy(path, canonicalPath, overwrite: true);
                    else
                        Program.Logger.Debug(
                            "Cookie jar changed while the download ran; keeping the fresher jar");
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
                catch (Exception ex) when (attempt < 4)
                {
                    Thread.Sleep(100);
                    if (attempt == 3) Program.Logger.Warning(ex, "Failed to delete the temporary cookie jar");
                }
                catch (Exception ex)
                {
                    Program.Logger.Warning(ex, "Failed to delete the temporary cookie jar {Path}", path);
                }
            }
        }
    }
}