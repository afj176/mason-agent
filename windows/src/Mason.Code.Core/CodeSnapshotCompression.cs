using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Mason.Code;

/// <summary>
/// Runtime snapshots are compressed the way Windows compresses its own files (Windows Overlay Filter, XPRESS 8K, as
/// `compact /exe` does): programs load and read as before, from the same path and file, and the bytes on disk about halve
/// (Git's 296 MB took 156 MB, measured). A compressed file is not a link and keeps one name. Best effort: a volume
/// without the filter (FAT, some network drives) keeps the files as they are, and a file a scanner holds is skipped.
/// </summary>
[SupportedOSPlatform("windows")]
static class CodeSnapshotCompression
{
    const uint SetExternalBacking = 0x9030C; // FSCTL_SET_EXTERNAL_BACKING
    const int InvalidFunction = 1, NotSupported = 50, CompressionDisabled = 0x2C9;
    /// <summary>The Windows error that showed this PC's cache volume cannot compress files at all; 0 when it can.</summary>
    public static int Unavailable { get; private set; }
    /// <summary>The last Windows error a file's compression gave, for diagnosing.</summary>
    public static int LastError { get; private set; }

    /// <summary>Compresses every file of at least 8 KiB under a staged snapshot that is not compressed yet.</summary>
    public static void Compress(string folder, CancellationToken cancellation)
    {
        if (Environment.GetEnvironmentVariable("MASON_SNAPSHOT_COMPRESSION") == "0") return;
        var files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(file => new FileInfo(file).Length >= 8192).ToArray();
        int unsupported = 0;
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = cancellation }, file =>
        {
            if (Volatile.Read(ref unsupported) == 0 && !CompressFile(file)) Interlocked.Exchange(ref unsupported, 1);
        });
    }

    /// <summary>False only when the volume cannot compress at all (the rest is then skipped).</summary>
    static bool CompressFile(string path)
    {
        uint high; uint low = GetCompressedFileSize(path, out high);
        if (low != uint.MaxValue && ((long)high << 32 | low) < new FileInfo(path).Length) return true; // Already compressed.
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            // WOF_EXTERNAL_INFO { Version 1, Provider 2 (file) } then FILE_PROVIDER_EXTERNAL_INFO_V1 { Version 1, Algorithm 2 (XPRESS 8K), Flags 0 }.
            var input = new uint[] { 1, 2, 1, 2, 0 };
            if (DeviceIoControl(file, SetExternalBacking, input, (uint)(input.Length * 4), IntPtr.Zero, 0, out _, IntPtr.Zero)) return true;
            // Any other failure (an incompressible file reports ERROR_COMPRESSION_NOT_BENEFICIAL) leaves this file as it is.
            int error = Marshal.GetLastWin32Error(); LastError = error;
            if (error is InvalidFunction or NotSupported or CompressionDisabled) { Unavailable = error; return false; }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool DeviceIoControl(SafeFileHandle device, uint code, uint[] input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetCompressedFileSizeW")] static extern uint GetCompressedFileSize(string path, out uint high);
}
