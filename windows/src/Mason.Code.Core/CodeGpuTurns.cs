namespace Mason.Code;

/// <summary>B7: one GPU, so every model request in the profile takes turns through inference/gpu0.lock, held only around
/// the request. A foreground request that is waiting leaves a marker file; a background request does not take the lock
/// while any marker exists, so the run the user is watching goes first.</summary>
public static class CodeGpuTurns
{
    public const string Waiting = "Waiting for the GPU";
    static string Folder(string profileRoot) => Path.Combine(profileRoot, "inference");
    public static string LockPath(string profileRoot) => Path.Combine(Folder(profileRoot), "gpu0.lock");

    /// <summary>Whether a foreground request is queued for the GPU right now.</summary>
    public static bool ForegroundQueued(string profileRoot)
    {
        try { return Directory.Exists(Folder(profileRoot)) && Directory.EnumerateFiles(Folder(profileRoot), "foreground-*.wait").Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Waits for this request's turn and returns the held lock. <paramref name="waiting"/> is told true when the
    /// request has to wait and false once it has the GPU.</summary>
    public static async Task<IDisposable> Take(string profileRoot, bool background, Action<bool>? waiting, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder(profileRoot));
        FileStream? marker = null;
        bool told = false;
        void Wait() { if (!told) { told = true; waiting?.Invoke(true); } }
        try
        {
            if (!background)
            {
                // DeleteOnClose removes the marker even if this process ends while it waits.
                var path = Path.Combine(Folder(profileRoot), "foreground-" + Guid.NewGuid().ToString("N") + ".wait");
                marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, 1, FileOptions.DeleteOnClose);
            }
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (background && ForegroundQueued(profileRoot)) { Wait(); await Task.Delay(100, ct); continue; }
                try
                {
                    var held = new FileStream(LockPath(profileRoot), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    if (told) waiting?.Invoke(false);
                    return held;
                }
                catch (IOException e) when ((e.HResult & 65535) is 32 or 33) { Wait(); await Task.Delay(100, ct); }
            }
        }
        finally { marker?.Dispose(); }
    }
}
