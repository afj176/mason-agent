using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Mason.Code;

/// <summary>A server started as a program: one JSON message per line on its standard input and output. It stays running
/// for the session (docs/design/harness-parity.md §11); each request has the server's own time limit. What it writes is
/// always read, so its own requests are answered and it never waits for Mason. Only its end, or a broken stream, is the
/// end of it: not an error it answers with, and not a request it takes too long over (docs/design/review-fixes.md §20).</summary>
internal sealed class CodeMcpStdio : IDisposable
{
    readonly Process child;
    readonly CodeMcpPrograms.Tree tree;
    readonly string name;
    readonly CancellationTokenSource lifetime = new();
    readonly Task drain, reading, ready;
    readonly SemaphoreSlim writing = new(1, 1);
    readonly Dictionary<int, TaskCompletionSource<JsonElement>> waiting = [];
    volatile bool ended, silent;
    int disposed;

    public CodeMcpStdio(McpRegistration server)
    {
        name = server.Name;
        var start = CodeMcpPrograms.Start(server.Executable!, server.Arguments ?? [], name);
        start.UseShellExecute = false; start.CreateNoWindow = true; start.WorkingDirectory = Path.GetDirectoryName(server.Executable)!;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardInputEncoding = start.StandardOutputEncoding = new UTF8Encoding(false);
        foreach (var variable in new[] { "NODE_OPTIONS", "NODE_PATH", "PYTHONPATH", "PYTHONHOME" }) start.Environment.Remove(variable);
        foreach (var (variable, value) in server.Env ?? []) start.Environment[variable] = value;
        try { child = Process.Start(start) ?? throw new IOException(name + " could not be started."); }
        catch (System.ComponentModel.Win32Exception error) { throw new IOException(name + " could not be started.", error); }
        try { tree = new(child); }
        catch { try { child.Kill(true); } catch (InvalidOperationException) { } child.Dispose(); throw; }
        // Each on a thread of its own: a server is quiet most of the time, and a read that waits holds its thread.
        drain = CodeOwnedHelper.OnItsOwnThread(() => child.StandardError.BaseStream.CopyTo(Stream.Null));
        reading = CodeOwnedHelper.OnItsOwnThread(Read);
        // npx and uvx may have to download a server before it gives its first answer.
        ready = Greet(TimeSpan.FromSeconds(Math.Max(120, server.Timeout.TotalSeconds)));
        ready.ContinueWith(failed => failed.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>Whether the next request may go to this program. One that has said nothing since a request was given up,
    /// not even to the question whether it is still there, hangs and is started again.</summary>
    public bool Alive
    {
        get
        {
            if (Volatile.Read(ref disposed) != 0 || ended || silent) return false;
            try { return !child.HasExited; } catch (InvalidOperationException) { return false; }
        }
    }

    async Task Greet(TimeSpan limit)
    {
        try { await CodeMcpMessages.Greet((method, parameters, id) => Send(method, parameters, id, limit, CancellationToken.None)); }
        catch { ended = true; Dispose(); throw; }
    }

    /// <summary>Waits until the program has answered for the first time. It goes on starting when the wait is over, so
    /// trying again a little later finds it running.</summary>
    public async Task Ready(TimeSpan limit, CancellationToken token)
    {
        try { await ready.WaitAsync(limit, token); }
        catch (TimeoutException) { throw new IOException(name + " is still starting. Try again in a moment."); }
    }

    public async Task<JsonElement> Send(string method, object parameters, int? id, TimeSpan limit, CancellationToken token)
    {
        var line = CodeMcpMessages.Text(method, parameters, id);
        if (line.Length > 32768) throw new InvalidDataException("The request to " + name + " is larger than 32 KiB.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(limit);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (id is int number) lock (waiting) waiting[number] = answer;
        try
        {
            if (ended) throw new CodeMcpEndedException(name + " stopped before answering " + method + ".");
            try { await Write(line, deadline.Token); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { ended = true; throw new CodeMcpEndedException(name + " stopped before answering " + method + "."); }
            if (id == null) return default;
            return CodeMcpMessages.Result(await answer.Task.WaitAsync(deadline.Token), name);
        }
        catch (EndOfStreamException) { throw new IOException(name + " stopped before answering " + method + "."); }
        catch (OperationCanceledException)
        {
            // The program is told that nobody waits any more, and asked whether it is still there.
            if (id is int given && method != "initialize")
            {
                silent = true;
                _ = Tell(CodeMcpMessages.Text("notifications/cancelled", new { requestId = given, reason = token.IsCancellationRequested ? "Stopped by the user." : "Took too long." }, null), CodeMcpMessages.Text("ping", new { }, given + 1000000));
            }
            token.ThrowIfCancellationRequested();
            throw new IOException(name + " did not answer " + method + " within " + (int)limit.TotalSeconds + " seconds.");
        }
        finally { if (id is int done) lock (waiting) waiting.Remove(done); }
    }

    async Task Write(string line, CancellationToken token)
    {
        await writing.WaitAsync(token);
        try
        {
            await child.StandardInput.WriteAsync((line + "\n").AsMemory(), token);
            await child.StandardInput.FlushAsync(token);
        }
        catch (OperationCanceledException) { ended = true; throw; } // half a line may be out, so nothing can follow it
        finally { writing.Release(); }
    }

    /// <summary>Sends messages nobody waits for. A program that takes nothing in any more is found out by the next request.</summary>
    async Task Tell(params string[] lines)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); limit.CancelAfter(TimeSpan.FromSeconds(5));
        try { foreach (var line in lines) await Write(line, limit.Token); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
    }

    void Read()
    {
        var buffer = new byte[CodeMcpLines.Piece]; var lines = new CodeMcpLines(); int count;
        try
        {
            while ((count = child.StandardOutput.BaseStream.Read(buffer)) > 0)
            {
                silent = false;
                foreach (var (text, cut) in lines.Add(buffer.AsSpan(0, count))) Take(text, cut);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        ended = true;
        lock (waiting) foreach (var answer in waiting.Values) answer.TrySetException(new EndOfStreamException());
    }

    void Take(string text, bool cut)
    {
        if (cut)
        {
            if (CodeMcpMessages.StartsAnswer(text)) lock (waiting) foreach (var answer in waiting.Values) answer.TrySetException(CodeMcpMessages.TooLarge(name));
            return;
        }
        foreach (var message in CodeMcpMessages.Read(text))
            if (CodeMcpMessages.Reply(message) is { } reply) _ = Tell(reply);
            else lock (waiting)
                    foreach (var (id, answer) in waiting)
                        if (CodeMcpMessages.Answers(message, id)) answer.TrySetResult(message);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        // A well-behaved server exits when its input ends.
        try { child.StandardInput.Close(); } catch (IOException) { } catch (InvalidOperationException) { }
        try { if (!child.WaitForExit(250)) child.Kill(true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        tree.Dispose();
        lifetime.Cancel();
        try { Task.WaitAll([drain, reading], 2000); } catch (AggregateException) { }
        child.Dispose();
    }
}

/// <summary>The program had ended before it could take a request in, so the request can go to a new one.</summary>
internal sealed class CodeMcpEndedException(string message) : IOException(message);
