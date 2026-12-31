using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mason;

/// <summary>
/// Stand-ins for the files of a model that isn't here (docs/design/model-pages.md §4): the header Mason read, in a file as
/// long as the real one that takes no room on the disk. The engine works out what a model needs from those two alone.
/// They are deleted as soon as it has answered.
/// </summary>
public sealed class FitCheck : IDisposable
{
    public const string FolderName = "fit-check";
    readonly string folder; readonly List<string> parts = [];
    FitCheck(string folder) => this.folder = folder;
    /// <summary>The file to ask the engine about: the first part of a split build.</summary>
    public string Model { get { lock (parts) return parts.Order(StringComparer.Ordinal).FirstOrDefault() ?? ""; } }

    static readonly object gate = new(); static readonly HashSet<string> cleaned = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A new, empty place for one build; null when it can't be made. What a Mason that was stopped left behind goes first.</summary>
    public static FitCheck? Open(string home)
    {
        try
        {
            var all = Path.Combine(home, FolderName);
            lock (gate)
                if (cleaned.Add(home) && Directory.Exists(all))
                    // Another Mason may be asking right now, so only what is older than any question goes.
                    foreach (var old in Directory.GetDirectories(all)) if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(old) > TimeSpan.FromHours(1)) try { Directory.Delete(old, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            var mine = Path.Combine(all, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(mine); return new(mine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
    /// <summary>The stand-in for one file, to write its header to. Null when this disk can't leave the rest of a file out.</summary>
    public Part? Add(string file, long length)
    {
        FileStream? stream = null; var path = Path.Combine(folder, Path.GetFileName(file));
        try
        {
            stream = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1);
            if (!Sparse(stream.SafeFileHandle)) { stream.Dispose(); return null; }
            lock (parts) parts.Add(path); return new(stream, length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { stream?.Dispose(); return null; }
    }
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    /// <summary>One stand-in while its header is written.</summary>
    public sealed class Part(FileStream stream, long length) : IDisposable
    {
        /// <summary>Everything was written: the file has the header and the length of the real one.</summary>
        public bool Whole { get; private set; }
        bool broken;
        public void Write(ReadOnlySpan<byte> bytes) { if (!broken) try { stream.Write(bytes); } catch (IOException) { broken = true; } }
        public void Finish() { if (!broken && stream.Length <= length) try { stream.SetLength(length); Whole = true; } catch (IOException) { } }
        public void Dispose() => stream.Dispose();
    }

    const uint SetSparse = 0x000900C4;
    static bool Sparse(SafeFileHandle file) => OperatingSystem.IsWindows() && DeviceIoControl(file, SetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
}

/// <summary>What one build of a model weighs, from its own list of tensors. The rest of what a model needs is the same in every build.</summary>
/// <param name="Ahead">The layers that guess tokens ahead, which <paramref name="Card"/> leaves out.</param>
public sealed record BuildWeights(double Card, double Host, double Tied, double Ahead, double LayerBits)
{
    /// <summary>Null when the list can't be told apart the way the model's profile is.</summary>
    public static BuildWeights? Of(GgufTensors? tensors, ModelMemoryProfile model)
    {
        if (tensors is not { Card: > 0 }) return null;
        int ahead = model.Prediction?.Layers ?? 0; if (tensors.Predicts != ahead > 0 || ahead > 0 && tensors.Layers.Length != model.Blocks) return null;
        double guessing = ahead == 0 ? 0 : tensors.Layers.TakeLast(ahead).Sum(); return new(tensors.Card - guessing, tensors.Host, tensors.Tied, guessing, tensors.LayerBits);
    }
    /// <summary>The profile of a build with its own weights instead of those that follow its size.</summary>
    public ModelMemoryProfile On(ModelMemoryProfile p)
    {
        double part = p.WeightBytes > 0 ? Card / p.WeightBytes : 1;
        return p with { WeightBytes = Card, HostWeightBytes = Host, TiedBytes = Tied, LayerBits = LayerBits > 0 ? LayerBits : p.LayerBits, LayerBytes = [.. p.LayerBytes.Select(b => b * part)], ExpertBytes = [.. p.ExpertBytes.Select(b => b * part)],
            Prediction = p.Prediction is { } guessing ? guessing with { WeightBytes = Ahead } : null };
    }
}
