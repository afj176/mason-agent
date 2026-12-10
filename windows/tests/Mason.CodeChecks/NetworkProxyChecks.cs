using System.Text.Json;
using Mason.Code;

/// <summary>
/// sandbox.md §2 and §7 as the agent meets them: npm and other command scripts run from run_command, a failed command is
/// only called blocked when the failure can be tied to the sandbox, network failures (a proxy that times out included)
/// offer the internet, and with the network setup current, Python, Node and npm reach Mason's proxy and install a package.
/// </summary>
static class NetworkProxyChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        root = Path.Combine(root, "network-proxy"); Directory.CreateDirectory(root);
        await Scripts(root, check);
        Findings(root, check);
        await Proxy(root, check);
    }

    static async Task Scripts(string root, Action<bool, string> check)
    {
        var tools = Path.Combine(root, "tools"); Directory.CreateDirectory(tools);
        var project = Path.Combine(root, "scripts-project"); Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(tools, "mason-echo-args.cmd"), "@echo off\r\necho args=[%*]\r\n");
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", tools + Path.PathSeparator + path);
        try
        {
            var (executable, arguments) = CodeCommand.ResolveCommand("mason-echo-args", ["a b", "x&y", "plain"], project);
            check(Path.GetFileName(executable).Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) && arguments.Length == 4 && arguments[3].Contains("mason-echo-args.cmd", StringComparison.OrdinalIgnoreCase),
                "run_command finds a .cmd script on PATH by PATHEXT and runs it through cmd: " + string.Join(" ", arguments));
            var ran = await CodeCommand.Run(executable, arguments, project, default);
            check(ran.ExitCode == 0 && ran.Output.Contains("args=[\"a b\" \"x&y\" plain]"), "a command script gets each argument whole, with cmd's & kept literal: " + ran.Output.Trim());
            var slashed = CodeCommand.ResolveCommand("mason-echo-args", [@"C:\my folder\", "next"], project);
            check(slashed.Arguments[3].EndsWith(@" ""C:\my folder\\"" next", StringComparison.Ordinal), "a quoted argument ending in a backslash keeps its closing quote for the program the script starts");
            bool refused = false; try { CodeCommand.ResolveCommand("mason-echo-args", ["100%"], project); } catch (ArgumentException) { refused = true; }
            check(refused, "an argument cmd would expand (%, !, quotes) is refused for a command script, not passed on");
            var direct = CodeCommand.ResolveCommand("python", ["-V"], project);
            check(direct.Executable.EndsWith("python.exe", StringComparison.OrdinalIgnoreCase) && direct.Arguments.SequenceEqual(["-V"]), "an .exe still runs directly with its arguments unchanged");
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }
        string? npm = null;
        try { npm = CodeCommand.ResolveCommand("npm", ["--version"], project).Executable; } catch (ArgumentException) { }
        if (npm == null) { Console.WriteLine("NOTE npm is not installed; the sandboxed npm check was skipped."); return; }
        var (npmExe, npmArgs) = CodeCommand.ResolveCommand("npm", ["--version"], project);
        var version = await CodeCommand.Run(npmExe, npmArgs, project, default, project, timeout: TimeSpan.FromSeconds(120));
        check(version.ExitCode == 0 && version.Output.Trim().Split('\n').Last().Trim() is { Length: > 0 } v && char.IsAsciiDigit(v[0]), "npm runs from run_command in the sandbox: " + Last(version.Output));
    }

    static void Findings(string root, Action<bool, string> check)
    {
        var project = Path.Combine(root, "findings-project");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var catalog = Path.Combine(windows, "system32", "catroot2", "edb.log");
        check(CodeSandboxFailure.Detect("dotnet run", "Unhandled exception. Something went wrong.\nexit code 1", project, refused: [catalog]) == null,
            "a command that fails for its own reason is not called blocked because it probed a Windows file (system32\\catroot)");
        var cache = Path.Combine(root, "elsewhere", "cache", "a.bin"); Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        check(CodeSandboxFailure.Detect("tool", "error: expected 2 but got 3", project, refused: [cache]) == null,
            "a refused write the failure cannot be tied to (not named, no access-denied sign) is not a sandbox finding");
        check(CodeSandboxFailure.Detect("tool", "error: could not open " + cache, project, refused: [cache])?.Folder != null &&
            CodeSandboxFailure.Detect("tool", "Error: EACCES: permission denied", project, refused: [cache])?.Folder != null,
            "a refused write the output names, or with an access-denied sign, is still asked about");
        var temp = Path.Combine(root, "sandbox-home", "tmp");
        check(CodeSandboxFailure.Detect("pytest", "PermissionError: [WinError 5] Access is denied: '" + Path.Combine(temp, "pytest-of-user") + "'", project, ownAreas: [project, temp]) == null,
            "a denial in Mason's own sandbox temp is not reported as a write outside the project");
        var timedOut = CodeSandboxFailure.Detect("npm install left-pad", "npm error code ETIMEDOUT\nnpm error network request to https://registry.npmjs.org/left-pad failed, reason: connect ETIMEDOUT 127.0.0.1:47800", project);
        check(timedOut is { Network: true, Host: "registry.npmjs.org" }, "npm's ETIMEDOUT (the proxy not answering) offers the internet for the registry host");
        check(CodeSandboxFailure.Detect("pip install x", "ProxyError('Cannot connect to proxy.', TimeoutError('timed out'))", project) is { Network: true },
            "pip's proxy error is a network finding");
    }

    static async Task Proxy(string root, Action<bool, string> check)
    {
        if (!CodeSandboxNetwork.Ready)
        {
            Console.WriteLine("NOTE The sandbox network setup is not current (revision " + CodeSandboxNetwork.Revision + "); run mason sandbox-setup. The proxy checks were skipped.");
            return;
        }
        var project = Path.Combine(root, "proxy-project"); Directory.CreateDirectory(project);
        var network = new CodeNetworkAccess((_, _) => Task.FromResult(true));
        async Task<CodeCommandResult> Sandboxed(string executable, params string[] arguments)
        {
            var (exe, args) = CodeCommand.ResolveCommand(executable, arguments, project);
            return await CodeCommand.Run(exe, args, project, default, project, network, timeout: TimeSpan.FromSeconds(240));
        }
        var python = await Sandboxed("python",
            "-c", "import os,socket,urllib.request\nh=os.environ['HTTPS_PROXY'].rsplit('@',1)[1].strip('/').rsplit(':',1)\ns=socket.create_connection((h[0],int(h[1])),10);print('tcp-ok')\nprint('status',urllib.request.urlopen('https://pypi.org/simple/six/',timeout=60).status)");
        check(python.Output.Contains("tcp-ok") && python.Output.Contains("status 200"), "Python in the sandbox reaches Mason's proxy and fetches over HTTPS through it: " + Last(python.Output));
        var node = await Sandboxed("node", "-e",
            "const u=new URL(process.env.HTTPS_PROXY);const r=require('http').request({host:u.hostname,port:u.port,method:'CONNECT',path:'registry.npmjs.org:443',headers:{'Proxy-Authorization':'Basic '+Buffer.from(decodeURIComponent(u.username)+':'+decodeURIComponent(u.password)).toString('base64')}});r.on('connect',res=>{console.log('connect',res.statusCode);process.exit(0)});r.on('error',e=>{console.log('error',e.code);process.exit(1)});r.setTimeout(30000,()=>{console.log('timeout');process.exit(1)});r.end()");
        check(node.Output.Contains("connect 200"), "Node in the sandbox opens a tunnel through Mason's proxy: " + Last(node.Output));
        File.WriteAllText(Path.Combine(project, "package.json"), JsonSerializer.Serialize(new { name = "proxy-check", version = "1.0.0", @private = true }));
        var npm = await Sandboxed("npm", "install", "left-pad@1.3.0", "--no-audit", "--no-fund", "--loglevel=error");
        check(npm.ExitCode == 0 && File.Exists(Path.Combine(project, "node_modules", "left-pad", "package.json")), "npm in the sandbox installs a package through Mason's proxy: " + Last(npm.Output));
        var pip = await Sandboxed("python", "-m", "pip", "install", "--disable-pip-version-check", "--no-cache-dir", "--target", "pkgs", "six==1.16.0");
        check(pip.ExitCode == 0 && File.Exists(Path.Combine(project, "pkgs", "six.py")), "pip in the sandbox installs a package through Mason's proxy: " + Last(pip.Output));
    }

    static string Last(string text) { text = text.Trim().ReplaceLineEndings(" | "); return text.Length > 500 ? "…" + text[^500..] : text; }
}
