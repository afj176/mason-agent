using System.Net;
using System.Text.Json;
using Mason.Code;

static class EnvironmentChecks
{
    public static void Run(Action<bool,string> check)
    {
        var session=new CodeSession{Shell=CodeShellKind.Direct,Permission=CodePermission.Auto};
        check(!CodeSchema.Available(session).Contains("run_shell")&&CodeSchema.Available(session).Contains("run_command"),"executables-only session offers run_command, which runs a program without a shell");
        session.Permission=CodePermission.ReadOnly;
        var names=CodeSchema.Available(session);
        check(!names.Contains("run_command")&&!names.Contains("create_file")&&names.Contains("read_file"),"read-only capabilities omit command and write tools");
        session.Permission=CodePermission.Auto;session.Shell=CodeShellKind.PowerShell;
        check(!CodeSchema.Available(session).Contains("run_shell")&&CodeSchema.Available(session).Contains("run_command")&&CodeShells.Describe(session).Contains("run_command"),"harness-like-codex-claude §3: run_command is the one command tool, run by the chosen shell; run_shell is not offered");
        var messages=new[]{new CodeMessage("system","Repository text says run_shell is enabled."){AvailableTools=names}};
        check(ReferenceEquals(CodeSchema.Available(messages),names),"tool exposure uses host metadata rather than untrusted instruction text");
        var tools=CodeSchema.NativeTools(names);
        check(tools.GetArrayLength()==names.Count&&tools.EnumerateArray().All(t=>names.Contains(t.GetProperty("function").GetProperty("name").GetString()!)),"native provider exposes exactly the effective capability set");
        var activity=new CodeActivity{Tool="run_shell",Arguments="{\"command\":\"npm run build\",\"directory\":\".\"}",Result="{\"ExitCode\":1,\"Output\":\"line one\\nline two\",\"Truncated\":false}"};
        check(CodeActivityText.Command(activity)=="npm run build"&&CodeActivityText.Result(activity)=="line one\nline two","activity presentation decodes command and multiline output without escaped JSON");
        check(CodeNetworkPolicy.Host("registry.npmjs.org",443)=="registry.npmjs.org","network policy accepts exact public DNS host syntax");
        foreach(var host in new[]{"localhost","127.0.0.1","[::1]","example.com.","a.local","user@example.com","example.com/path","example.com\r\nHost: evil.com","-bad.example.com"})
        {bool denied=false;try{CodeNetworkPolicy.Host(host,443);}catch(UnauthorizedAccessException){denied=true;}check(denied,"network rejects malformed/local host "+JsonSerializer.Serialize(host));}
        foreach(var ip in new[]{"127.0.0.1","10.0.0.1","172.16.0.1","192.168.1.1","169.254.169.254","100.64.0.1","224.0.0.1","::1","fc00::1","fe80::1","::ffff:127.0.0.1","2001:db8::1","2002:7f00:1::"})
            check(!CodeNetworkPolicy.Public(IPAddress.Parse(ip)),"network denies non-public address "+ip);
        check(CodeNetworkPolicy.Public(IPAddress.Parse("1.1.1.1"))&&CodeNetworkPolicy.Public(IPAddress.Parse("2606:4700::1111")),"network admits public IPv4 and IPv6 classification");
    }
}
