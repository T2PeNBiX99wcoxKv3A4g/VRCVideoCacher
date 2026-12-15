using System.Text;
using VRCVideoCacher.Services;

namespace VRCVideoCacher.Tests;

public sealed class CookieStoreTests : IDisposable
{
    private static readonly string SampleNetscape = string.Join('\n',
    [
        "# Netscape HTTP Cookie File",
        "# a comment that must be ignored",
        ".youtube.com\tTRUE\t/\tTRUE\t0\tLOGIN_INFO\tvalue1",
        "#HttpOnly_.youtube.com\tTRUE\t/\tTRUE\t1893456000\t__Secure-1PSID\tabc=def",
        "www.youtube.com\tFALSE\t/watch\tFALSE\t4102444800\tSAPISID\txyz123"
    ]);

    private readonly string _root = Path.Join(Path.GetTempPath(), $"vvc-cookie-tests-{Guid.NewGuid():N}");
    private readonly string _storePath;
    private readonly string _legacyPath;

    public CookieStoreTests()
    {
        Directory.CreateDirectory(_root);
        _storePath = Path.Join(_root, "cookies.dat");
        _legacyPath = Path.Join(_root, "youtube_cookies.txt");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
            // The temp folder is disposable.
        }
    }

    [Fact]
    public async Task NetscapeParsesHttpOnlyCommentsAndTabsAndRoundTrips()
    {
        await using var store = CreateStore();
        await store.ReplaceFromNetscapeAsync(SampleNetscape + "\n\n#HttpOnly_");

        Assert.Equal(3, store.Cookies.Length);
        var httpOnly = Assert.Single(store.Cookies, cookie => cookie.Name == "__Secure-1PSID");
        Assert.True(httpOnly.HttpOnly);
        Assert.Equal(".youtube.com", httpOnly.Domain);
        Assert.True(httpOnly.IncludeSubdomains);
        Assert.True(httpOnly.Secure);
        Assert.Equal(1893456000, httpOnly.Expires);
        Assert.Equal("abc=def", httpOnly.Value);

        var hostOnly = Assert.Single(store.Cookies, cookie => cookie.Name == "SAPISID");
        Assert.False(hostOnly.HttpOnly);
        Assert.False(hostOnly.IncludeSubdomains);
        Assert.Equal("/watch", hostOnly.Path);
        Assert.Equal(4102444800, hostOnly.Expires);

        var exported = store.ExportNetscape();
        Assert.Contains("#HttpOnly_.youtube.com\tTRUE\t/\tTRUE\t1893456000\t__Secure-1PSID\tabc=def", exported);
        Assert.Contains("www.youtube.com\tFALSE\t/watch\tFALSE\t4102444800\tSAPISID\txyz123", exported);

        await using var reparsed = CreateStore(Path.Join(_root, "reparsed.dat"));
        await reparsed.ReplaceFromNetscapeAsync(exported);
        Assert.Equal(store.Cookies.ToArray(), reparsed.Cookies.ToArray());
    }

    [Fact]
    public async Task HeaderStringParsesAndCookieHeaderMatchesRequests()
    {
        await using var store = CreateStore();
        await store.ReplaceFromHeaderStringAsync("Cookie: LOGIN_INFO=abc123; __Secure-1PSID=xyz=1; SAPISID=foo");

        Assert.Equal(3, store.Cookies.Length);
        Assert.Equal("xyz=1", Assert.Single(store.Cookies, cookie => cookie.Name == "__Secure-1PSID").Value);
        Assert.True(store.IsValid);

        var header = store.GetCookieHeader(new Uri("https://www.youtube.com/watch?v=1"));
        Assert.Contains("LOGIN_INFO=abc123", header);
        Assert.Contains("__Secure-1PSID=xyz=1", header);
        Assert.Contains("SAPISID=foo", header);
        Assert.Equal(string.Empty, store.GetCookieHeader(new Uri("http://www.youtube.com/watch?v=1")));

        var container = store.ToCookieContainer();
        var sent = container.GetCookies(new Uri("https://www.youtube.com/watch?v=1"));
        Assert.Equal(3, sent.Count);
    }

    [Fact]
    public async Task ApplySetCookiesAddsUpdatesDeletesAndMatchesPaths()
    {
        await using var store = CreateStore();
        var changed = 0;
        store.Changed += () => changed++;

        var uri = new Uri("https://www.youtube.com/watch/abc");
        await store.ApplySetCookiesAsync(uri,
        [
            "LOGIN_INFO=abc; Path=/; Domain=.youtube.com; Secure; HttpOnly; Max-Age=3600",
            "SID=xyz; Path=/watch; HttpOnly"
        ]);

        Assert.Equal(2, store.Cookies.Length);
        Assert.Equal(1, changed);
        Assert.True(store.IsDirty);
        Assert.True(store.IsValid);

        var login = Assert.Single(store.Cookies, cookie => cookie.Name == "LOGIN_INFO");
        Assert.Equal(".youtube.com", login.Domain);
        Assert.True(login.IncludeSubdomains);
        Assert.True(login.Secure);
        Assert.True(login.HttpOnly);
        Assert.InRange(login.Expires, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3000,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3700);

        var sid = Assert.Single(store.Cookies, cookie => cookie.Name == "SID");
        Assert.Equal("www.youtube.com", sid.Domain);
        Assert.False(sid.IncludeSubdomains);
        Assert.Equal("/watch", sid.Path);
        Assert.Equal(0, sid.Expires);

        var watchHeader = store.GetCookieHeader(new Uri("https://www.youtube.com/watch/abc"));
        Assert.StartsWith("SID=xyz", watchHeader);
        Assert.Contains("LOGIN_INFO=abc", watchHeader);
        Assert.DoesNotContain("SID=xyz", store.GetCookieHeader(new Uri("https://www.youtube.com/other")));
        Assert.Contains("LOGIN_INFO=abc", store.GetCookieHeader(new Uri("https://www.youtube.com/other")));

        await store.ApplySetCookiesAsync(uri, ["LOGIN_INFO=; Max-Age=0; Domain=.youtube.com; Path=/"]);
        Assert.Single(store.Cookies);

        await store.ApplySetCookiesAsync(uri, ["SID=gone; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Path=/watch"]);
        Assert.Empty(store.Cookies);
        await store.FlushAsync();
        Assert.False(store.IsDirty);
    }

    [Fact]
    public async Task ConcurrentReadsSeeWholeSnapshotsWhileWritersMutate()
    {
        await using var store = CreateStore(saveDebounce: TimeSpan.FromHours(1));
        var uri = new Uri("https://www.youtube.com/");

        var writers = Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; i < 25; i++)
                await store.ApplySetCookiesAsync(uri,
                    [$"c{worker}_{i}=v{i}; Domain=.youtube.com; Path=/; Secure"]);
        }));

        var readers = Enumerable.Range(0, 4).Select(index => Task.Run(async () =>
        {
            for (var i = 0; i < 150; i++)
            {
                var exported = store.ExportNetscape();
                Assert.StartsWith("# Netscape HTTP Cookie File", exported);
                store.GetCookieHeader(new Uri("https://www.youtube.com/watch"));
                _ = store.IsValid;
                await Task.Yield();
            }
        }));

        await Task.WhenAll(writers.Concat(readers));

        Assert.Equal(100, store.Cookies.Length);
        Assert.False(string.IsNullOrEmpty(store.GetCookieHeader(uri)));
    }

    [Fact]
    public async Task EncryptedStoreRoundTripsAndIsNotPlaintextOnWindows()
    {
        string expected;
        await using (var writer = CreateStore(legacyPath: _legacyPath))
        {
            await writer.ReplaceFromNetscapeAsync(SampleNetscape);
            Assert.True(await writer.FlushAsync());
            Assert.False(File.Exists(_legacyPath));
            expected = writer.ExportNetscape();
        }

        var bytes = await File.ReadAllBytesAsync(_storePath);
        Assert.Equal("VVCC", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(1, bytes[4]);
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 2, bytes[5]);

        if (OperatingSystem.IsWindows())
        {
            var text = Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain("LOGIN_INFO", text);
            Assert.DoesNotContain(".youtube.com", text);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_storePath));
        }

        await using var reader = CreateStore();
        Assert.True(await reader.LoadAsync());
        Assert.Equal(3, reader.Cookies.Length);
        Assert.True(reader.IsValid);
        Assert.Equal(expected, reader.ExportNetscape());
    }

    [Fact]
    public async Task AtomicWriteKeepsBackupAndLeavesNoTemporaryFiles()
    {
        await using var store = CreateStore();
        await store.ReplaceFromNetscapeAsync("youtube.com\tFALSE\t/\tTRUE\t0\tOLD\t1");
        Assert.True(await store.FlushAsync());

        await store.ReplaceFromNetscapeAsync("youtube.com\tFALSE\t/\tTRUE\t0\tNEW\t2");
        Assert.True(await store.FlushAsync());

        Assert.True(File.Exists(store.BackupPath));
        Assert.DoesNotContain(store.Cookies, cookie => cookie.Name == "OLD");
        Assert.Contains(store.Cookies, cookie => cookie.Name == "NEW");
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp"));

        await using var backup = new CookieStore(store.BackupPath);
        Assert.True(await backup.LoadAsync());
        Assert.Single(backup.Cookies, cookie => cookie.Name == "OLD");
    }

    [Fact]
    public async Task CorruptStoreFallsBackToBackupThenLegacyPlaintext()
    {
        await using (var store = CreateStore())
        {
            await store.ReplaceFromNetscapeAsync("youtube.com\tFALSE\t/\tTRUE\t0\tOLD\t1");
            await store.FlushAsync();
            await store.ReplaceFromNetscapeAsync("youtube.com\tFALSE\t/\tTRUE\t0\tNEW\t2");
            await store.FlushAsync();
        }

        await File.WriteAllTextAsync(_storePath, "this is not a cookie store");
        await using (var fromBackup = CreateStore())
        {
            Assert.True(await fromBackup.LoadAsync());
            Assert.Single(fromBackup.Cookies, cookie => cookie.Name == "OLD");
        }

        await File.WriteAllTextAsync(_storePath, "still not a cookie store");
        File.Delete(Path.Join(_root, "cookies.dat.bak"));
        await File.WriteAllTextAsync(_legacyPath, SampleNetscape);

        await using (var fromLegacy = CreateStore(legacyPath: _legacyPath))
        {
            Assert.True(await fromLegacy.LoadAsync());
            Assert.Equal(3, fromLegacy.Cookies.Length);
            Assert.True(File.Exists(_storePath));
            Assert.False(File.Exists(_legacyPath));
        }

        await using (var reloaded = CreateStore(legacyPath: _legacyPath))
        {
            Assert.True(await reloaded.LoadAsync());
            Assert.Equal(3, reloaded.Cookies.Length);
            Assert.False(File.Exists(_legacyPath));
        }

        await using var empty = CreateStore(Path.Join(_root, "missing.dat"), legacyPath: _legacyPath);
        Assert.False(await empty.LoadAsync());
        Assert.Empty(empty.Cookies);
    }

    [Fact]
    public async Task UndecryptableAndInvalidStoresDoNotThrow()
    {
        await File.WriteAllBytesAsync(_storePath, [.. "VVCC"u8, 1, 1, 9, 8, 7, 6, 5]);
        await using var store = CreateStore();
        Assert.False(await store.LoadAsync());
        Assert.Empty(store.Cookies);

        await File.WriteAllBytesAsync(_storePath, [.. "NOPE"u8, 0, 0, 0]);
        Assert.False(await store.LoadAsync());
        Assert.Empty(store.Cookies);
    }

    [Fact]
    public async Task LegacyPlaintextFileIsMigratedAndNeverRewritten()
    {
        await File.WriteAllTextAsync(_legacyPath, SampleNetscape);

        await using var store = CreateStore(legacyPath: _legacyPath);
        Assert.True(await store.LoadAsync());
        Assert.Equal(3, store.Cookies.Length);
        Assert.True(File.Exists(_storePath));
        Assert.False(File.Exists(_legacyPath));

        await using (var encryptedReader = CreateStore(legacyPath: _legacyPath))
        {
            Assert.True(await encryptedReader.LoadAsync());
            Assert.Equal(store.Cookies.ToArray(), encryptedReader.Cookies.ToArray());
        }

        await store.ReplaceFromNetscapeAsync("youtube.com\tFALSE\t/\tTRUE\t0\tNEW\t2");
        Assert.True(await store.FlushAsync());
        Assert.False(File.Exists(_legacyPath));
    }

    [Fact]
    public async Task ValidEncryptedStoreRemovesStalePlaintextFile()
    {
        await using (var writer = CreateStore())
        {
            await writer.ReplaceFromNetscapeAsync(SampleNetscape);
            Assert.True(await writer.FlushAsync());
        }

        await File.WriteAllTextAsync(_legacyPath, SampleNetscape);
        await using var store = CreateStore(legacyPath: _legacyPath);
        Assert.True(await store.LoadAsync());
        Assert.Equal(3, store.Cookies.Length);
        Assert.False(File.Exists(_legacyPath));
    }

    [Fact]
    public async Task DebouncedSaveWritesAfterChange()
    {
        await using var store = CreateStore(saveDebounce: TimeSpan.FromMilliseconds(40));
        await store.ReplaceFromNetscapeAsync(SampleNetscape);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!File.Exists(_storePath) && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert.True(File.Exists(_storePath));
        await using var reloaded = CreateStore();
        Assert.True(await reloaded.LoadAsync());
        Assert.Equal(store.Cookies.ToArray(), reloaded.Cookies.ToArray());
    }

    private CookieStore CreateStore(string? storePath = null, string? legacyPath = null,
        TimeSpan? saveDebounce = null) =>
        new(storePath ?? _storePath, legacyPath, saveDebounce);
}
