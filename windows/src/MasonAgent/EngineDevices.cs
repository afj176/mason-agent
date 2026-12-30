using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Mason;

/// <summary>One line of the engine's device list: "Vulkan0: AMD Radeon 8065S (163840 MiB, 158200 MiB free)".</summary>
public sealed record EngineDevice(string Id, string Name, double TotalMiB, double FreeMiB)
{
    /// <summary>Whether the engine says the chip shares system memory ("uma: 1"); null when it doesn't say.</summary>
    public bool? Shared { get; init; }
    /// <summary>The engine backend the device belongs to: "Vulkan" for Vulkan0.</summary>
    public string Backend => Id.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
}

/// <summary>A graphics chip Windows lists, whether or not the engine can use it.</summary>
public sealed record DisplayAdapter(string Name, double DedicatedMiB, double SharedMiB)
{
    public bool Nvidia => Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The one reading of where models can run (docs/design/model-fit.md, sections 1 and 2): the engine is asked which devices
/// it can use and what they have; Windows and nvidia-smi fill in when it can't be asked. Every page and the mason CLI use it.
/// </summary>
public static partial class EngineDevices
{
    static readonly TimeSpan Fresh = TimeSpan.FromSeconds(15), Limit = TimeSpan.FromSeconds(15);
    sealed record Answer(DateTimeOffset At, EngineDevice[]? Devices, string? Libraries);
    static readonly Dictionary<string, Answer> answers = new(StringComparer.OrdinalIgnoreCase);
    static readonly SemaphoreSlim asking = new(1, 1);

    // ---- the reading -----------------------------------------------------------------------------------------------

    public static async Task<GpuSample> Read(string server, string python, CancellationToken ct)
    {
        var driver = await GpuTelemetry.Read(ct).ConfigureAwait(false);
        var (devices, _) = await Ask(server, python, found => Matches(found, driver.Adapters).All(m => m != null), ct).ConfigureAwait(false);
        var memory = SystemMemory.Read();
        return Combine(devices, File.Exists(server) ? LlamaRuntime.BackendKey(server) : "", driver, DisplayAdapters.List(), memory) with { PromptsGiB = SavedPrompts.RoomGiB(server, memory.TotalGiB), Options = EngineOptions.Of(server) };
    }
    /// <summary>The folder the engine's CUDA libraries came from, for the tools beside it; null when it needs none.</summary>
    public static string? Libraries(string server) { lock (answers) return answers.GetValueOrDefault(Key(server))?.Libraries; }

    /// <summary>One reading from what the engine, the NVIDIA driver and Windows say. <paramref name="devices"/> is null when
    /// the engine could not be asked, which is not the same as an engine that can use no graphics chip.</summary>
    public static GpuSample Combine(EngineDevice[]? devices, string backend, GpuSample driver, DisplayAdapter[] listed, (double TotalGiB, double FreeGiB) system)
    {
        var sample = driver with { At = DateTimeOffset.Now, Error = null, Listed = listed.Select(l => l.Name).ToArray(), SystemTotalGiB = system.TotalGiB, SystemFreeGiB = system.FreeGiB, Chip = Best(listed, driver, system), Driver = driver.Adapters };
        if (devices == null)
        {
            // Not asked or no answer: the system's own reading, which doesn't prove that the engine can use the chip.
            var known = driver.Adapters.Where(a => a.TotalMiB is > 0).OrderByDescending(a => a.FreeMiB ?? 0).FirstOrDefault() ?? sample.Chip;
            return sample with { Adapters = known == null ? [] : [known], Engine = known == null ? EngineGraphics.None : EngineGraphics.Unasked };
        }
        var matched = Matches(devices, driver.Adapters);
        var usable = devices.Select((d, i) =>
        {
            if (matched[i] is { TotalMiB: > 0 } measured) return measured with { Device = d.Id };
            var adapter = Listed(d.Name, listed);
            // Windows knows how much memory is the chip's own; llama.cpp counts the shared part of an integrated chip too.
            bool shared = d.Shared ?? adapter != null && d.TotalMiB > adapter.DedicatedMiB + 1024;
            double own = shared ? adapter?.DedicatedMiB ?? 0 : 0;
            double total = shared ? Math.Min(d.TotalMiB, system.TotalGiB * 1024 + own) : d.TotalMiB;
            double free = Math.Clamp(shared ? Math.Min(d.FreeMiB, system.FreeGiB * 1024 + own) : d.FreeMiB, 0, total);
            return new GpuReading(d.Id + " " + d.Name, d.Name, null, total, total - free, free) { Device = d.Id, Shared = shared, SetAsideMiB = own };
        }).ToArray();
        if (usable.Length > 0) return sample with { Devices = usable, Adapters = [Order(usable).First()], Engine = EngineGraphics.Ready };
        return sample with
        {
            Adapters = [],
            Engine = listed.Length == 0 && driver.Adapters.Length == 0 ? EngineGraphics.None
                : backend is "" or "cpu" || backend.StartsWith("cuda", StringComparison.Ordinal) && driver.Adapters.Length == 0 && !listed.Any(l => l.Nvidia) ? EngineGraphics.NoBackend : EngineGraphics.NoDevice
        };
    }
    /// <summary>The reading for a Transformers model, which runs on an NVIDIA card or on the processor.</summary>
    public static GpuSample? ForTransformers(GpuSample? sample) => sample is not { Error: null } || sample.Devices.Length == 0 && sample.Driver.Length == 0 && sample.Engine == EngineGraphics.Ready ? sample
        : sample with { Devices = [], PromptsGiB = 0, Options = EngineOptions.None, Adapters = Order(sample.Driver).Take(1).ToArray(), Engine = sample.Driver.Length > 0 ? EngineGraphics.Ready : sample.Listed.Length > 0 ? EngineGraphics.NoDevice : EngineGraphics.None };
    /// <summary>Cards with their own memory first, then the one with the most free.</summary>
    public static IEnumerable<GpuReading> Order(IEnumerable<GpuReading> devices) => devices.OrderBy(d => d.Shared).ThenByDescending(d => d.FreeMiB ?? 0);

    /// <summary>The cards of one backend with their own memory used together: 1 GiB is kept for each card after the first.
    /// Null when there are not two.</summary>
    public static GpuReading? Together(IEnumerable<GpuReading> devices)
    {
        var cards = devices.Where(d => !d.Shared && d.Device.Length > 0).GroupBy(d => new EngineDevice(d.Device, "", 0, 0).Backend).OrderByDescending(g => g.Sum(d => d.FreeMiB ?? 0)).FirstOrDefault()?.ToArray();
        if (cards is not { Length: > 1 }) return null;
        double total = cards.Sum(d => d.TotalMiB ?? 0), free = Math.Max(0, cards.Sum(d => d.FreeMiB ?? 0) - 1024 * (cards.Length - 1));
        return new GpuReading(string.Join("+", cards.Select(d => d.Id)), cards.Length.ToString(CultureInfo.InvariantCulture) + " graphics cards", null, total, total - free, free)
            { Device = string.Join(",", cards.Select(d => d.Device)), AppsMiB = cards.Sum(d => d.AppsMiB ?? d.UsedMiB ?? 0) };
    }

    /// <summary>The driver's reading of each device, matched by name. Two cards with one name can't be told apart, so the
    /// engine's own numbers are used for them.</summary>
    static GpuReading?[] Matches(EngineDevice[] devices, GpuReading[] driver) => devices.Select(d =>
        devices.Count(x => ShortName(x.Name) == ShortName(d.Name)) == 1 && driver.Where(a => ShortName(a.Name) == ShortName(d.Name)).ToArray() is [{ TotalMiB: > 0, FreeMiB: not null } one] ? one : null).ToArray();
    static DisplayAdapter? Listed(string name, DisplayAdapter[] listed) =>
        listed.FirstOrDefault(l => ShortName(l.Name).Equals(ShortName(name), StringComparison.OrdinalIgnoreCase)) ?? (listed.Length == 1 ? listed[0] : null);
    /// <summary>The chip Windows lists that a model would use if the engine could: NVIDIA first, then the most memory of its own.</summary>
    static GpuReading? Best(DisplayAdapter[] listed, GpuSample driver, (double TotalGiB, double FreeGiB) system)
    {
        if (listed.OrderByDescending(l => l.Nvidia).ThenByDescending(l => l.DedicatedMiB).FirstOrDefault() is not { } chip) return driver.Adapters.FirstOrDefault();
        if (driver.Adapters.FirstOrDefault(a => ShortName(a.Name) == ShortName(chip.Name)) is { TotalMiB: > 0 } measured) return measured;
        // An integrated chip has little memory of its own: under 2 GB, or under a tenth of the computer's.
        bool shared = chip.DedicatedMiB < 2048 || chip.DedicatedMiB < system.TotalGiB * 1024 / 10;
        double total = chip.DedicatedMiB + (shared ? chip.SharedMiB : 0), free = shared ? Math.Min(total, system.FreeGiB * 1024 + chip.DedicatedMiB) : total;
        return total <= 0 ? null : new GpuReading(chip.Name, chip.Name, null, total, total - free, free) { Shared = shared, SetAsideMiB = shared ? chip.DedicatedMiB : 0 };
    }

    // ---- names -----------------------------------------------------------------------------------------------------

    /// <summary>"AMD Radeon(TM) 8065S Graphics" → "Radeon 8065S", "NVIDIA GeForce RTX 5090 Laptop GPU" → "RTX 5090 Laptop",
    /// "AMD Radeon Graphics" → "Radeon Graphics".</summary>
    public static string ShortName(string name)
    {
        name = Regex.Replace(name, @"\((R|TM)\)|®|™", " ", RegexOptions.IgnoreCase);
        name = Regex.Replace(name, @"\s*\([^()]*(\([^()]*\)[^()]*)*\)\s*$", "");
        name = Regex.Replace(name.Trim(), @"^(NVIDIA|AMD|Intel)\s+", "", RegexOptions.IgnoreCase);
        name = Regex.Replace(name, @"^(GeForce|Quadro)\s+", "", RegexOptions.IgnoreCase);
        name = Regex.Replace(name, @"\s+GPU$", "", RegexOptions.IgnoreCase);
        if (Regex.Match(name, @"^(?<rest>.*\d.*)\s+Graphics$", RegexOptions.IgnoreCase) is { Success: true } numbered) name = numbered.Groups["rest"].Value;
        return Regex.Replace(name, @"\s+", " ").Trim();
    }

    // ---- asking the engine -----------------------------------------------------------------------------------------

    /// <summary>The device lines of "llama-server --list-devices"; null when the text has no device list at all.</summary>
    public static EngineDevice[]? Parse(string text)
    {
        if (!text.Contains("Available devices", StringComparison.Ordinal)) return null;
        var shared = SharedLine().Matches(text).GroupBy(m => (m.Groups["backend"].Value + m.Groups["index"].Value).ToLowerInvariant()).ToDictionary(g => g.Key, g => g.Last().Groups["uma"].Value == "1");
        return DeviceLine().Matches(text[text.IndexOf("Available devices", StringComparison.Ordinal)..])
            .Select(m => new EngineDevice(m.Groups["id"].Value, m.Groups["name"].Value.Trim(), double.Parse(m.Groups["total"].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups["free"].Value, CultureInfo.InvariantCulture))
                { Shared = shared.TryGetValue(m.Groups["id"].Value.ToLowerInvariant(), out var uma) ? uma : null })
            // BLAS and remote entries report no memory; they are not a place for a model.
            .Where(d => d.TotalMiB > 0 && !d.Id.StartsWith("RPC", StringComparison.OrdinalIgnoreCase)).ToArray();
    }
    [GeneratedRegex(@"^\s*(?<id>[A-Za-z]+\d+)\s*:\s*(?<name>.+?)\s*\((?<total>\d+) MiB, (?<free>\d+) MiB free\)\s*$", RegexOptions.Multiline)] private static partial Regex DeviceLine();
    [GeneratedRegex(@"ggml_(?<backend>[a-z]+): (?<index>\d+) = .*\| uma: (?<uma>[01])\b")] private static partial Regex SharedLine();

    internal static string Key(string server)
    {
        try { var file = new FileInfo(server); return file.Exists ? $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}" : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return ""; }
    }
    /// <summary>Asks the engine once per build, and again when its free memory is needed and older than 15 seconds.
    /// <paramref name="measured"/> says whether another tool measures every device it named.</summary>
    static async Task<(EngineDevice[]? Devices, string? Libraries)> Ask(string server, string python, Func<EngineDevice[], bool> measured, CancellationToken ct)
    {
        var key = Key(server); if (key.Length == 0) return (null, null);
        await asking.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Answer? known; lock (answers) known = answers.GetValueOrDefault(key);
            if (known != null && (DateTimeOffset.Now - known.At < Fresh || known.Devices is { Length: > 0 } same && measured(same))) return (known.Devices, known.Libraries);
            Answer next = new(DateTimeOffset.Now, null, null);
            foreach (var libraries in known?.Devices is { Length: > 0 } ? [known.Libraries] : RuntimeDiscovery.CudaLibraryCandidates(server, python).ToArray())
            {
                var (exit, text) = await EngineTool.Run(server, ["-lv", "5", "--list-devices"], libraries, Limit, ct).ConfigureAwait(false);
                if (exit != 0 || Parse(text) is not { } devices) continue;
                next = new(DateTimeOffset.Now, devices, libraries);
                if (devices.Length > 0) break;
            }
            lock (answers) answers[key] = next;
            return (next.Devices, next.Libraries);
        }
        finally { asking.Release(); }
    }
    /// <summary>Forgets every answer, so the next reading asks again ("Check again").</summary>
    public static void Forget() { lock (answers) answers.Clear(); }
}

/// <summary>Runs one of the engine's own command-line tools to its end: hidden, bounded in time and output, never left behind.</summary>
public static class EngineTool
{
    public static async Task<(int Exit, string Output)> Run(string tool, IEnumerable<string> arguments, string? libraries, TimeSpan limit, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(limit);
        using var process = new Process { StartInfo = new(tool) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(tool)! } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        if (libraries != null) process.StartInfo.Environment["PATH"] = libraries + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        try
        {
            if (!process.Start()) return (-1, "");
            var output = Bounded(process.StandardOutput, timeout.Token); var error = Bounded(process.StandardError, timeout.Token);
            await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            return (process.ExitCode, await error.ConfigureAwait(false) + "\n" + await output.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (-1, ""); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return (-1, ""); }
        finally { try { if (!process.HasExited) process.Kill(true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } }
    }
    /// <summary>Reads to the end so the tool never blocks, and keeps the first 256 KB.</summary>
    static async Task<string> Bounded(StreamReader reader, CancellationToken ct)
    {
        var text = new StringBuilder(); var buffer = new char[4096]; int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0) if (text.Length < 262144) text.Append(buffer, 0, count);
        return text.ToString();
    }
}

/// <summary>The computer's own memory, in GiB.</summary>
public static class SystemMemory
{
    public static (double TotalGiB, double FreeGiB) Read()
    {
        const double GiB = 1073741824;
        var info = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (OperatingSystem.IsWindows() && GlobalMemoryStatusEx(ref info)) return (info.TotalPhysical / GiB, info.AvailablePhysical / GiB);
        var memory = GC.GetGCMemoryInfo(); return (memory.TotalAvailableMemoryBytes / GiB, Math.Max(0, memory.TotalAvailableMemoryBytes - memory.MemoryLoadBytes) / GiB);
    }
    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus { public uint Length, Load; public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, AvailableExtended; }
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}

/// <summary>The graphics chips Windows lists (DXGI), without its software renderer. Names and memory sizes only.</summary>
public static class DisplayAdapters
{
    public static DisplayAdapter[] List()
    {
        if (!OperatingSystem.IsWindows()) return [];
        IntPtr factory = IntPtr.Zero;
        try
        {
            var id = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            if (CreateDXGIFactory1(ref id, out factory) < 0) return [];
            var found = new List<(long Luid, DisplayAdapter Adapter)>();
            // IDXGIFactory1::EnumAdapters1 is slot 12 of its table, IDXGIAdapter1::GetDesc1 slot 10 of its own.
            var next = Slot<EnumAdapters1>(factory, 12);
            for (uint i = 0; i < 16 && next(factory, i, out var adapter) >= 0; i++)
                try
                {
                    // Flag 2 is a software adapter; 0x1414 is Microsoft's basic display driver. One chip can be listed twice.
                    if (Slot<GetDesc1>(adapter, 10)(adapter, out var about) < 0 || (about.Flags & 2) != 0 || about.Vendor == 0x1414 || found.Any(f => f.Luid == about.Luid)) continue;
                    found.Add((about.Luid, new(about.Name.Trim(), about.Dedicated / 1048576d, about.Shared / 1048576d)));
                }
                finally { Marshal.Release(adapter); }
            return found.Select(f => f.Adapter).ToArray();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return []; }
        finally { if (factory != IntPtr.Zero) Marshal.Release(factory); }
    }
    static T Slot<T>(IntPtr instance, int slot) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EnumAdapters1(IntPtr factory, uint index, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetDesc1(IntPtr adapter, out Description about);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Description
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
        public uint Vendor, Device, SubSystem, Revision; public nuint Dedicated, DedicatedSystem, Shared; public long Luid; public uint Flags;
    }
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid id, out IntPtr factory);
}
