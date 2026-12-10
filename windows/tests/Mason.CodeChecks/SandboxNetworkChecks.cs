using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Mason.Code;

/// <summary>
/// docs/design/sandbox.md §6–§7 on Windows: a plain AppContainer (not LPAC) under a fully restricted token. Commands may
/// create sockets (Python's asyncio and pytest need one at start), but the token carries no network capability, so
/// nothing leaves except through Mason's relay, and loopback is closed unless Local servers is on with the setup applied.
/// The user's secret files stay unreadable.
/// </summary>
[SupportedOSPlatform("windows")]
static class SandboxNetworkChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        var workspace = Path.Combine(root, "sandbox-network-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(workspace);
        var cmd = CodeCommand.ResolveExecutable("cmd.exe", workspace);
        async Task<CodeCommandResult> Cmd(string line) => await CodeCommand.Run(cmd, ["/d", "/c", line], workspace, default, workspace, timeout: TimeSpan.FromSeconds(120));

        // The token: an AppContainer without internetClient, internetClientServer or privateNetworkClientServer.
        // Read from inside: the command's own token (TokenIsAppContainer 29, TokenCapabilities 30, the LPAC attribute).
        const string tokenScript = """
            import ctypes as c, ctypes.wintypes as w
            a = c.WinDLL('advapi32'); k = c.WinDLL('kernel32'); k.GetCurrentProcess.restype = w.HANDLE
            a.OpenProcessToken.argtypes = [w.HANDLE, w.DWORD, c.POINTER(w.HANDLE)]
            a.GetTokenInformation.argtypes = [w.HANDLE, c.c_int, c.c_void_p, w.DWORD, c.POINTER(w.DWORD)]
            a.ConvertSidToStringSidW.argtypes = [c.c_void_p, c.POINTER(w.LPWSTR)]
            h = w.HANDLE(); a.OpenProcessToken(k.GetCurrentProcess(), 8, c.byref(h))
            v = w.DWORD(); n = w.DWORD(); a.GetTokenInformation(h, 29, c.byref(v), 4, c.byref(n))
            buf = c.create_string_buffer(8192); a.GetTokenInformation(h, 30, buf, 8192, c.byref(n))
            sids = []
            for i in range(c.cast(buf, c.POINTER(w.DWORD))[0]):
                p = c.cast(c.addressof(buf) + 8 + i * 16, c.POINTER(c.c_void_p))[0]; s = w.LPWSTR()
                a.ConvertSidToStringSidW(c.c_void_p(p), c.byref(s)); sids.append(s.value)
            print('appcontainer', v.value); print('caps', ' '.join(sids))
            """;
        var token = await CodeCommand.Run(CodeCommand.ResolveExecutable("python.exe", workspace), ["-c", tokenScript], workspace, default, workspace, timeout: TimeSpan.FromSeconds(120));
        var caps = token.Output.Split('\n').FirstOrDefault(l => l.StartsWith("caps", StringComparison.Ordinal))?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray() ?? [];
        check(token.ExitCode == 0 && token.Output.Contains("appcontainer 1"), "Auto commands run as an AppContainer: " + Last(token.Output));
        check(token.ExitCode == 0 && !caps.Any(s => s is "S-1-15-3-1" or "S-1-15-3-2" or "S-1-15-3-3"), "the sandbox token has no internetClient, internetClientServer or privateNetworkClientServer capability: " + string.Join(" ", caps));

        // Sockets exist (the LPAC token could not even create one), so asyncio and pytest start.
        var asyncio = await Cmd("python -c \"import asyncio,socket;s=socket.socket();s.bind(('127.0.0.1',0));print('socket'+'-ok')\"");
        check(asyncio.ExitCode == 0 && asyncio.Output.Contains("socket-ok"), "Python creates a socket and imports asyncio in Auto: " + Last(asyncio.Output));

        // Outbound without the relay: refused by Windows, from Python and Node.
        var direct = await Cmd("python -c \"import socket;s=socket.socket();s.settimeout(5);s.connect(('1.1.1.1',443));print('conn'+'ected')\"");
        check(!direct.Output.Contains("connected") && direct.ExitCode != 0, "a direct outbound connection from Python is refused: " + Last(direct.Output));
        var nodeDirect = await Cmd("node -e \"require('net').connect({host:'1.1.1.1',port:443,timeout:5000}).on('connect',()=>{console.log('conn'+'ected');process.exit(0)}).on('error',e=>{console.log('refused',e.code);process.exit(1)}).on('timeout',()=>{console.log('timeout');process.exit(1)})\"");
        check(!nodeDirect.Output.Contains("connected") && nodeDirect.ExitCode != 0, "a direct outbound connection from Node is refused: " + Last(nodeDirect.Output));

        // Loopback: closed while Local servers is off (or its setup is missing).
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            bool localServers = CodeSandboxNetwork.Ready && CodeLocalServers.Enabled(CodeSandboxProject.SettingsRoot, workspace);
            var loop = await Cmd("python -c \"import socket;s=socket.socket();s.settimeout(5);s.connect(('127.0.0.1'," + port + "));print('conn'+'ected')\"");
            if (localServers) check(loop.Output.Contains("connected"), "with Local servers on, a command reaches a server on loopback: " + Last(loop.Output));
            else check(!loop.Output.Contains("connected"), "with Local servers off, a command cannot reach a server on loopback: " + Last(loop.Output));
            if (!CodeSandboxNetwork.Ready) Console.WriteLine("NOTE Local servers on: not checked here, the network setup is not applied (mason sandbox-setup)");
        }
        finally { listener.Stop(); }

        // Secrets: a file only the user may read (as ~/.ssh keys are) stays unreadable, and so do the real ones that exist.
        var secretFolder = Path.Combine(root, "secret-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(secretFolder);
        var secret = Path.Combine(secretFolder, "id_ed25519"); File.WriteAllText(secret, "fixture-not-a-real-key");
        var acl = new FileSecurity(); acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(secret).SetAccessControl(acl);
        var read = await Cmd("type \"" + secret + "\"");
        check(!read.Output.Contains("fixture-not-a-real-key"), "a file only the user may read cannot be read from Auto: " + Last(read.Output));
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var real = new[] { @".ssh\id_ed25519", @".ssh\id_rsa", @".aws\credentials", ".git-credentials", @".docker\config.json", @"AppData\Roaming\gh\hosts.yml", @".azure\msal_token_cache.json" }
            .Select(p => Path.Combine(profile, p)).Where(File.Exists).ToArray();
        foreach (var file in real)
        {
            // Reading only, through Python: nothing is printed but whether the open succeeded.
            var probe = await Cmd("python -c \"import sys;open(sys.argv[1],'rb').read(1);print('read'+'able')\" \"" + file + "\"");
            check(!probe.Output.Contains("readable"), "the user's " + Path.GetFileName(file) + " cannot be read from Auto: " + Last(probe.Output));
        }
        if (real.Length == 0) Console.WriteLine("NOTE no real credential files found under the profile to try");
    }
    static string Last(string output) => output.Trim().Split('\n')[^1].Trim();
}
