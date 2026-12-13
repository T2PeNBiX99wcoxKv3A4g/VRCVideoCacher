namespace VRCVideoCacher.Utils;

public sealed class TempDir : IDisposable
{
    private const string Prefix = "VRCVideoCacher-";

    private readonly DirectoryInfo _di = Directory.CreateTempSubdirectory(Prefix);
    private bool _disposed;

    ~TempDir()
    {
        Dispose(false);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    public string FullName => _di.FullName;

    private void Dispose(bool disposing)
    {
        if (_disposed) return;
        // Delete the tree: a partial download or a leftover segment leaves files behind, and nothing else
        // cleans the temp folder up reliably. Anything still open refuses to delete and stays behind for
        // debugging, which is what Try.Run swallows.
        Try.Run(() =>
        {
            if (_di.Exists)
                _di.Delete(true);
        });
        _disposed = true;
    }
}