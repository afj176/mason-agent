using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §25: an update installs whatever the user's folder is called, a copy that came as a ZIP
/// is offered the ZIP, and Mason looks for updates once a day while it stays open.</summary>
static class UpdateInstallChecks
{
    static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    sealed class GitHub(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) { Asked++; return Task.FromResult(answer()); }
    }
    static GitHub Release(string version) => new(() => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
    {
        tag_name = "v" + version, html_url = CodeUpdates.ReleasePages + "tag/v" + version, body = "* Better answers", draft = false,
        assets = new[] { new { name = CodeUpdates.SetupName(version), size = 100, digest = "sha256:" + new string('a', 64), browser_download_url = CodeUpdates.DownloadPrefix + "v" + version + "/" + CodeUpdates.SetupName(version) } }
    })) });

    internal static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "update-install");
        if (Directory.Exists(area)) Directory.Delete(area, true);
        Directory.CreateDirectory(area);
        await AnyFolder(Path.Combine(area, "names"), check);
        await Reopens(Path.Combine(area, "reopens"), check);
        await FromAZip(Path.Combine(area, "zip"), check);
        await OnceADay(Path.Combine(area, "daily"), check);
        await Damaged(Path.Combine(area, "damaged"), check);
    }

    /// <summary>Puts this program into a folder as a stand-in for another one, Setup or Explorer. Returns its path.</summary>
    internal static string StandIn(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        var own = Path.GetDirectoryName(Environment.ProcessPath)!;
        foreach (var file in new[] { "Mason.CodeChecks.dll", "Mason.CodeChecks.runtimeconfig.json", "Mason.Code.Core.dll" }) File.Copy(Path.Combine(own, file), Path.Combine(folder, file), true);
        File.Copy(Environment.ProcessPath!, Path.Combine(folder, name), true);
        return Path.Combine(folder, name);
    }

    static Process Ended()
    {
        var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit") { UseShellExecute = false, CreateNoWindow = true })!;
        process.WaitForExit(); return process;
    }

    static async Task<string> Written(string file)
    {
        for (int i = 0; i < 300; i++) { try { if (File.Exists(file) && File.ReadAllText(file) is { Length: > 0 } text) return text.TrimEnd(); } catch (IOException) { } await Task.Delay(100); }
        return "nothing";
    }

    // A user's folder may be called anything Windows allows, and the installer is under it.
    static async Task AnyFolder(string area, Action<bool, string> check)
    {
        string[] names = ["Zoë Müller", "R&D", "O'Brien (home)", "100% sure", "%OS%", "wow!", "a^b", "用户", "a=b,c", "@home #1 {x} [y] + $~`", "émoji 😀"];
        using var gone = Ended();
        var runs = names.Select(name => (name, log: CodeUpdates.StartInstaller(area, StandIn(Path.Combine(area, name, "updates", "9.9.9"), CodeUpdates.SetupName("9.9.9")), gone.Id, null))).ToArray();
        foreach (var (name, log) in runs)
        {
            var exit = await Written(log + ".exit"); var given = File.Exists(log + ".args") ? File.ReadAllText(log + ".args") : "not started";
            check(exit == "7" && given == "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /LOG=" + log, $"an update installs from the folder “{name}”: {given.Replace(area, "…")}, exit code {exit}");
        }
    }

    // The script's last line has Explorer open Mason again. This program stands in for Explorer, in a Windows folder of its own.
    static async Task Reopens(string area, Action<bool, string> check)
    {
        var windows = Path.Combine(area, "Windows"); StandIn(windows, "explorer.exe");
        var line = Path.Combine(area, "last line.cmd"); var setup = Path.Combine(area, CodeUpdates.SetupName("9.9.9"));
        File.WriteAllText(line, "@echo off\r\n" + CodeUpdates.RelaunchScript.ReplaceLineEndings("\n").Split('\n').Single(text => text.Contains("explorer.exe")) + "\r\n");
        foreach (var mason in new[] { Path.Combine(area, "R&D 100% (Zoë) !^", "MasonAgent.exe"), null })
        {
            var opened = Path.Combine(area, mason == null ? "quit.txt" : "restart.txt");
            var start = CodeUpdates.Relauncher(setup, setup + ".log", 4242, mason);
            start.Environment["MASON_RELAUNCHER"] = line; start.Environment["SystemRoot"] = windows; start.Environment["MASON_FAKE_EXPLORER"] = opened;
            using var run = Process.Start(start)!; await run.WaitForExitAsync();
            if (mason != null) check(await Written(opened) == mason, "after the installer Explorer opens this Mason again, whatever its folder is called");
            else check(run.ExitCode == 0 && !File.Exists(opened), "an update when Mason quits opens nothing");
        }
    }

    static async Task FromAZip(string area, Action<bool, string> check)
    {
        var folder = Directory.CreateDirectory(Path.Combine(area, "MasonAgent-9.9.0-win-x64")).FullName; File.WriteAllText(Path.Combine(folder, "MasonAgent.exe"), "");
        check(CodeUpdates.ZipCopy(folder) && CodeUpdates.ZipCopy(Path.Combine(area, "missing")), "a copy without Setup's uninstaller beside it came as a ZIP");
        File.WriteAllText(Path.Combine(folder, "unins000.exe"), ""); File.WriteAllText(Path.Combine(folder, "unins000.dat"), "");
        bool installed = !CodeUpdates.ZipCopy(folder);
        File.WriteAllText(Path.Combine(folder, "portable.flag"), "");
        check(installed && CodeUpdates.ZipCopy(folder), "an installed copy updates with the installer, unless it was made portable");

        var data = Path.Combine(area, "data");
        var words = await CodeUpdates.Command("", data, "9.9.0", Release("9.9.9"), canInstall: true, zipFolder: folder + "\\");
        check(words == $"Mason 9.9.9 is available: {CodeUpdates.ReleasePages}tag/v9.9.9\nThis copy came as a ZIP: get MasonAgent-9.9.9-win-x64.zip from that page, close Mason, and copy its files into {folder}",
            "/update tells a ZIP copy where the new ZIP is and where its files go: " + words.Split('\n')[^1].Replace(area, "…"));
        check((await CodeUpdates.Command("", data, "9.9.0", Release("9.9.9"), canInstall: true)).EndsWith("\n/update install downloads, verifies and installs it."), "/update offers the installer to an installed copy");
    }

    static async Task OnceADay(string data, Action<bool, string> check)
    {
        CodeUpdates.Save(data, new CodeUpdateState(Checked: Now, Latest: "9.9.0", AutoInstall: true, Dismissed: "9.9.0"));
        var github = Release("9.9.9");
        Task<bool> Hour(double hours, bool busy = false) => CodeUpdates.CheckAgain(data, busy, github, Now.AddHours(hours));
        bool early = false; for (int hour = 1; hour < 24; hour++) early |= await Hour(hour);
        check(!early && github.Asked == 0, "Mason stays open: nothing is asked for a day after the last check");
        check(!await Hour(24, busy: true) && !await Hour(30, busy: true) && github.Asked == 0 && CodeUpdates.Load(data).Checked == Now, "it never looks for updates during a run");
        check(await Hour(31) && github.Asked == 1 && CodeUpdates.Load(data) is { Latest: "9.9.9", AutoInstall: true } now && CodeUpdates.Notice(now, "9.9.0") == "9.9.9", "the first hour without a run looks, and the new version is told");
        check(!await Hour(32) && !await Hour(54.9) && github.Asked == 1 && await Hour(55) && github.Asked == 2, "then it is quiet for a day again");
        var offline = new GitHub(() => throw new HttpRequestException("No such host is known."));
        check(await CodeUpdates.CheckAgain(data, false, offline, Now.AddHours(80)) && !await CodeUpdates.CheckAgain(data, false, offline, Now.AddHours(81)) && offline.Asked == 1 && CodeUpdates.Load(data).Latest == "9.9.9",
            "without a connection it asks once a day too, and keeps what it knows");
        CodeUpdates.SetEnabled(data, false);
        check(!await Hour(200) && github.Asked == 2, "with checks off it never asks");
    }

    static async Task Damaged(string area, Action<bool, string> check)
    {
        const string cut = "{\"Enabled\":true,\"Dismissed\":\"9.9.0\",\"AutoIn";
        var changes = new (string Name, Func<string, Task> Change, Func<CodeUpdateState, bool> Kept)[]
        {
            ("a switch", data => { CodeUpdates.SetAutoInstall(data, true); return Task.CompletedTask; }, state => state.AutoInstall),
            ("Later", data => { CodeUpdates.Dismiss(data, "9.9.9"); return Task.CompletedTask; }, state => state.Dismissed == "9.9.9"),
            ("the daily check", async data => await CodeUpdates.Check(data, handler: Release("9.9.9")), state => state.Latest == "9.9.9"),
        };
        foreach (var (name, change, kept) in changes)
        {
            var data = Directory.CreateDirectory(Path.Combine(area, name)).FullName; File.WriteAllText(Path.Combine(data, "update-check.json"), cut);
            await change(data);
            var aside = Path.Combine(data, "update-check.damaged.json");
            check(File.Exists(aside) && File.ReadAllText(aside) == cut && kept(CodeUpdates.Load(data)), $"update-check.json that can't be read is put aside, and {name} is saved in a new one");
        }
    }
}
