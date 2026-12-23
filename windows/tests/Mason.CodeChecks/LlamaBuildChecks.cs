using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Mason;

/// <summary>After a llama.cpp build has served a reply, the ones it replaces are removed, and nothing else is
/// (docs/design/review-fixes.md §21). Everything here happens in a data folder of its own.</summary>
internal static class LlamaBuildChecks
{
    static string Root => LlamaRuntime.ManagedRoot;

    public static async Task Run(string area, Action<bool, string> check)
    {
        area = Directory.CreateDirectory(Path.Combine(area, "llama-builds")).FullName;
        var home = Environment.GetEnvironmentVariable("MASON_DATA_HOME");
        try
        {
            foreach (var (name, scene) in new (string, Func<string, Action<bool, string>, Task>)[] { ("older", Older), ("chosen", Chosen), ("used", Used), ("links", Links), ("served", Served) })
            {
                var data = Directory.CreateDirectory(Path.Combine(area, name)).FullName; Environment.SetEnvironmentVariable("MASON_DATA_HOME", data);
                await scene(data, check);
            }
        }
        finally { Environment.SetEnvironmentVariable("MASON_DATA_HOME", home); }
    }

    /// <summary>A build as Mason installs one; returns its llama-server.exe.</summary>
    static string Build(string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Root, name, "bin")).FullName;
        foreach (var file in new[] { "llama-server.exe", "llama.dll", "LICENSE" }) File.WriteAllText(Path.Combine(folder, file), name);
        return Path.Combine(folder, "llama-server.exe");
    }
    static bool Has(string name) => Directory.Exists(Path.Combine(Root, name));
    static string Left() => string.Join(", ", Directory.GetFileSystemEntries(Root).Select(Path.GetFileName).Order());
    static void Choose(string server) => File.WriteAllText(Path.Combine(Store.Root, "model-library.json"), JsonSerializer.Serialize(new ModelLibrarySettings([], server, "")));

    static Task Older(string data, Action<bool, string> check)
    {
        string now = Build("b9100-cuda-13.5"); Choose(now);
        foreach (var name in new[] { "b8000-cpu", "b9000-cuda-13.5", "b9000-cuda-13.5-2", "b9100-vulkan", "b12000-cpu", "b9200-cpu.partial-0a1b2c3d", "b9000-cpu.partial-0a1b2c3d", "b7000-cpu.removing-0a1b2c3d", "mine", "b9000" }) Build(name);
        File.WriteAllText(Path.Combine(Root, "b1-notes.txt"), "kept");
        string elsewhere = Path.Combine(data, "own", "b8000-cpu", "llama-server.exe"); Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!); File.WriteAllText(elsewhere, "own");

        // Two installations that were cut off two days ago; the last file of one is still being written.
        foreach (var name in new[] { "b9200-cpu.partial-cutoff", "b9200-cpu.partial-slow" }) Build(name);
        using var written = new FileStream(Path.Combine(Root, "b9200-cpu.partial-slow", "cudart.zip"), FileMode.Create, FileAccess.Write, FileShare.None);
        foreach (var name in new[] { "b9200-cpu.partial-cutoff", "b9200-cpu.partial-slow" }) Directory.SetLastWriteTimeUtc(Path.Combine(Root, name), DateTime.UtcNow.AddDays(-2));

        LlamaBuilds.PruneOlder(elsewhere);
        check(Has("b8000-cpu") && Has("b9000-cuda-13.5"), "a build of the user's own that answered replaces none of Mason's");
        LlamaBuilds.PruneOlder(now);
        check(!Has("b8000-cpu") && !Has("b9000-cuda-13.5") && !Has("b9000-cuda-13.5-2") && !Has("b9100-vulkan"), "the builds it replaces are gone: " + Left());
        check(File.Exists(now) && Has("b12000-cpu"), "it stays itself, and so does a newer one");
        check(Has("b9200-cpu.partial-0a1b2c3d") && Has("b9000-cpu.partial-0a1b2c3d"), "and one that is being installed");
        check(!Has("b9200-cpu.partial-cutoff") && File.Exists(written.Name), "one whose installation was cut off goes, whatever its number, and one that takes long stays: " + Left());
        check(!Has("b7000-cpu.removing-0a1b2c3d"), "what was left of an earlier removal goes too");
        check(Has("mine") && Has("b9000") && File.Exists(Path.Combine(Root, "b1-notes.txt")) && File.Exists(elsewhere), "nothing that Mason didn't install is touched");
        return Task.CompletedTask;
    }

    static Task Chosen(string data, Action<bool, string> check)
    {
        string now = Build("b9100-cpu"), other = Build("b9000-cpu"); Build("b8000-cpu"); Choose(other);
        LlamaBuilds.PruneOlder(now);
        check(Has("b9000-cpu") && !Has("b8000-cpu"), "the build chosen in settings stays: " + Left());
        Build("b8000-cpu"); File.WriteAllText(Path.Combine(data, "model-library.json"), "{ not settings");
        LlamaBuilds.PruneOlder(now);
        check(Has("b9000-cpu") && Has("b8000-cpu"), "nothing goes while the settings can't be read");
        Choose(now); Environment.SetEnvironmentVariable("MASON_LLAMA_SERVER", other);
        try { LlamaBuilds.PruneOlder(now); } finally { Environment.SetEnvironmentVariable("MASON_LLAMA_SERVER", null); }
        check(Has("b9000-cpu") && !Has("b8000-cpu"), "and so does one chosen for the whole computer: " + Left());
        return Task.CompletedTask;
    }

    static async Task Used(string data, Action<bool, string> check)
    {
        string now = Build("b9100-cpu"), running = Build("b9000-cpu"), loaded = Build("b8000-cpu"); Choose(now);
        // A program of Windows stands in for the server, and one of its libraries for llama.cpp's inside Mason.
        string system = Environment.SystemDirectory, library = Path.Combine(Path.GetDirectoryName(loaded)!, "llama.dll");
        File.Copy(Path.Combine(system, "ping.exe"), running, true); File.Copy(Path.Combine(system, "version.dll"), library, true);
        // Where it works doesn't matter: the program itself says that the build is in use.
        using var server = Process.Start(new ProcessStartInfo(running, "-n 600 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = system })!;
        var module = NativeLibrary.Load(library);
        try
        {
            LlamaBuilds.PruneOlder(now);
            check(!server.HasExited && File.Exists(running) && Has("b9000-cpu"), "a build that is running stays, whoever started it: " + Left());
            check(File.Exists(library) && Has("b8000-cpu"), "and one that is loaded into Mason");
        }
        finally { server.Kill(); await server.WaitForExitAsync(); NativeLibrary.Free(module); }
        for (int i = 0; i < 50 && (Has("b9000-cpu") || Has("b8000-cpu")); i++) { LlamaBuilds.PruneOlder(now); await Task.Delay(100); }
        check(!Has("b9000-cpu") && !Has("b8000-cpu"), "they go the next time, when nothing uses them: " + Left());
    }

    static async Task Links(string data, Action<bool, string> check)
    {
        string now = Build("b9100-cpu"); Build("b9000-cpu"); Choose(now);
        var elsewhere = Directory.CreateDirectory(Path.Combine(data, "elsewhere")).FullName; File.WriteAllText(Path.Combine(elsewhere, "llama-server.exe"), "own");
        async Task Link(string link, string target)
        {
            using var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!; await made.WaitForExitAsync();
            if (!Directory.Exists(link)) throw new IOException("The link wasn't made.");
        }
        await Link(Path.Combine(Root, "b8000-cpu"), elsewhere); await Link(Path.Combine(Root, "b9000-cpu", "models"), elsewhere);
        LlamaBuilds.PruneOlder(now);
        check(!Has("b9000-cpu") && Has("b8000-cpu") && File.Exists(Path.Combine(elsewhere, "llama-server.exe")), "a link among the builds stays, one inside a build goes with it, and what they lead to is left alone");
        LlamaBuilds.PruneOlder(now);
        check(Left() == "b8000-cpu, b9100-cpu", "nothing is left of the build after the next time: " + Left());

        // The folder for builds is itself a link.
        var linked = Directory.CreateDirectory(Path.Combine(data, "linked", "runtimes")).Parent!.FullName; await Link(Path.Combine(linked, "runtimes", "llama.cpp"), Root); Build("b7000-cpu");
        Environment.SetEnvironmentVariable("MASON_DATA_HOME", linked); LlamaBuilds.PruneOlder(Path.Combine(Root, "b9100-cpu", "bin", "llama-server.exe"));
        check(Has("b7000-cpu"), "nothing goes where the folder for builds is a link");
    }

    /// <summary>A real start, with this program as the server.</summary>
    static async Task Served(string data, Action<bool, string> check)
    {
        string before = Build("b9000-cpu"), now = Build("b9100-cpu"); Choose(now);
        foreach (var part in Directory.EnumerateFiles(AppContext.BaseDirectory)) if (Path.GetExtension(part) is ".dll" or ".json") File.Copy(part, Path.Combine(Path.GetDirectoryName(now)!, Path.GetFileName(part)));
        File.Copy(Environment.ProcessPath!, now, true);
        var file = Path.Combine(data, "Nova-1B-Q4_K_M.gguf"); File.WriteAllBytes(file, [.. "GGUF"u8, 3, 0, 0, 0]);
        using var serving = new ModelServing();
        var live = await serving.Start(new LocalModel("Nova-1B-Q4_K_M", file, "", "GGUF", "Chat", new FileInfo(file).Length, ""), new([], now, "") { EmbedGguf = false }, false, data, default, options: new(4096));
        for (int i = 0; i < 100 && Has("b9000-cpu"); i++) await Task.Delay(100);
        check(!Has("b9000-cpu") && live.Owner.IsRunning && File.Exists(now), "a model that has answered on the new build ends the old one: " + Left());
        serving.Stop(live);
    }
}
