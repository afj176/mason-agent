using System.IO.Pipes;
using System.Text;
using Mason;
using Mason.Code;

/// <summary>Model server logs stay bounded: old server folders are pruned, a running process's log is cut back while
/// it keeps writing, and the embedded server's piped log is capped and still reports that the server is listening.</summary>
static class ModelLogChecks
{
    static string Read(string path) { using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var r = new StreamReader(s); return r.ReadToEnd(); }

    public static async Task Run(string root, Action<bool, string> check)
    {
        Directory.CreateDirectory(root);

        // Prune: twelve old folders, one with its log held open, leaves the ten newest plus the open one.
        var servers = Path.Combine(root, "model-servers");
        Directory.CreateDirectory(servers);
        var folders = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            var folder = Path.Combine(servers, "s" + i.ToString("D2"));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "runtime.log"), "line\n");
            Directory.SetCreationTimeUtc(folder, DateTime.UtcNow.AddMinutes(-100 + i));
            folders.Add(folder);
        }
        using (new FileStream(Path.Combine(folders[0], "runtime.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            ModelLog.Prune(servers);
        check(Directory.Exists(folders[0]), "a server folder whose log is open is kept");
        check(!Directory.Exists(folders[1]), "an old server folder is removed");
        check(Directory.GetDirectories(servers).Length == 11, "the ten newest server folders are kept");

        // A real child process appending to its log: cut while it runs, and it carries on at the new end.
        var log = Path.Combine(root, "process", "runtime.log");
        var node = CodeCommand.ResolveExecutable("node", root);
        using (var owner = OwnedModelProcess.Start(node, ["-e", "let n=0;const t=setInterval(()=>{let s='';for(let i=0;i<100;i++)s+='line '+(n++)+' '+'x'.repeat(200)+'\\n';process.stdout.write(s);if(n>=6000)clearInterval(t)},20)"], log))
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (new FileInfo(log).Length < 400_000 && DateTime.UtcNow < deadline) await Task.Delay(50);
            ModelLog.Trim(log, cap: 200_000, tail: 50_000);
            var cut = new FileInfo(log).Length;
            check(cut < 120_000, "a running process's log is cut back past the cap");
            owner.Process.WaitForExit(30_000);
        }
        var text = Read(log);
        check(!text.Contains('\0'), "the process kept writing at the new end, with no gap of zeros");
        check(text.StartsWith("[Mason kept the newest", StringComparison.Ordinal), "the cut log says older lines were removed");
        check(text.TrimEnd().EndsWith("x", StringComparison.Ordinal) && text.Contains("line 5999 "), "the newest lines are all there");

        // The embedded server's log arrives through a pipe: capped as it is written, and "listening on" is remembered.
        var piped = Path.Combine(root, "embedded", "runtime.log");
        Directory.CreateDirectory(Path.GetDirectoryName(piped)!);
        using (var pipeLog = new PipedModelLog(piped, cap: 100_000, tail: 20_000))
        {
            var name = pipeLog.PipePath[@"\\.\pipe\".Length..];
            using (var client = new NamedPipeClientStream(".", name, PipeDirection.Out))
            {
                await client.ConnectAsync(5000);
                var start = Encoding.UTF8.GetBytes("I srv  server_on_li: list");
                var end = Encoding.UTF8.GetBytes("ening on http://127.0.0.1:18310\n");
                await client.WriteAsync(start); await client.FlushAsync(); await Task.Delay(100);
                await client.WriteAsync(end); await client.FlushAsync();
                var line = Encoding.UTF8.GetBytes("I slot request done " + new string('y', 180) + "\n");
                for (int i = 0; i < 2000; i++) await client.WriteAsync(line);
                await client.FlushAsync();
            }
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!Read(piped).Contains("request done") && DateTime.UtcNow < until) await Task.Delay(50);
            await Task.Delay(300);
            check(pipeLog.Listening, "listening is noticed even when the words arrive in two parts");
            pipeLog.Note("E embedded server failed: test\n");
        }
        var embedded = Read(piped);
        check(new FileInfo(piped).Length <= 100_000 + 4_000, "the piped log stays under the cap");
        check(!embedded.Contains("listening on"), "the cap removed the oldest lines");
        check(embedded.Contains("E embedded server failed: test"), "Mason's own note is in the log");
    }
}
