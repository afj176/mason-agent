using System.IO.Pipes;
using System.Text;

namespace Mason;

/// <summary>
/// Keeps model server logs bounded, as on macOS and Linux: each start removes all but the newest ten server folders,
/// and a running log that passes 10 MB is cut back to its newest megabyte, starting at a whole line.
/// </summary>
public static class ModelLog
{
    public const int Kept = 10;
    public const long Cap = 10L << 20, Tail = 1L << 20;

    /// <summary>Removes all but the newest <paramref name="keep"/> server folders. A folder whose log is still open
    /// (a model running in this or another Mason process) is left alone.</summary>
    public static void Prune(string servers, int keep = Kept)
    {
        if (!Directory.Exists(servers)) return;
        foreach (var folder in new DirectoryInfo(servers).GetDirectories().OrderByDescending(d => d.CreationTimeUtc).Skip(keep))
        {
            try
            {
                var log = Path.Combine(folder.FullName, "runtime.log");
                if (File.Exists(log)) using (new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                folder.Delete(true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Cuts an open log back to its newest part once it passes the cap. The writer must append (each write
    /// goes to the current end), so it carries on after the cut.</summary>
    public static void Trim(FileStream file, long cap = Cap, long tail = Tail)
    {
        if (file.Length <= cap) return;
        var kept = new byte[tail];
        file.Seek(-tail, SeekOrigin.End);
        file.ReadExactly(kept);
        int start = Array.IndexOf(kept, (byte)'\n') + 1;
        var note = Encoding.UTF8.GetBytes($"[Mason kept the newest {tail >> 20} MB of this log; older lines were removed.]\n");
        file.SetLength(0);
        file.Write(note);
        file.Write(kept, start, kept.Length - start);
        file.Flush();
    }

    /// <summary>Trims a log another process appends to.</summary>
    public static void Trim(string path, long cap = Cap, long tail = Tail)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            Trim(file, cap, tail);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// The log of a model running inside Mason. llama.cpp opens its log file itself and writes at its own position, so a
/// file it holds could not be cut safely; it writes into a pipe instead, and this copies each chunk to the log file
/// as it arrives (Mason reads the log while a model starts) and keeps the file under the cap.
/// </summary>
public sealed class PipedModelLog : IDisposable
{
    readonly NamedPipeServerStream pipe;
    readonly FileStream file;
    readonly object gate = new();
    readonly long cap, tail;
    string recent = "";
    public string PipePath { get; }
    /// <summary>True once llama.cpp has said it is listening. Remembered here because trimming may drop that line.</summary>
    public bool Listening { get; private set; }

    public PipedModelLog(string path, long cap = ModelLog.Cap, long tail = ModelLog.Tail)
    {
        this.cap = cap; this.tail = tail;
        var name = "mason-model-log-" + Guid.NewGuid().ToString("N");
        PipePath = @"\\.\pipe\" + name;
        pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
        _ = Task.Run(Pump);
    }

    async Task Pump()
    {
        var buffer = new byte[16 * 1024];
        try
        {
            await pipe.WaitForConnectionAsync().ConfigureAwait(false);
            int read;
            while ((read = await pipe.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                if (!Listening)
                {
                    // The words may arrive split across two reads, so the end of the previous read is kept.
                    var text = recent + Encoding.UTF8.GetString(buffer, 0, read);
                    if (text.Contains("listening on ", StringComparison.Ordinal)) Listening = true;
                    recent = text.Length > 32 ? text[^32..] : text;
                }
                Write(buffer, 0, read);
            }
        }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }

    void Write(byte[] bytes, int offset, int count)
    {
        lock (gate)
        {
            if (!file.CanWrite) return;
            file.Seek(0, SeekOrigin.End);
            file.Write(bytes, offset, count);
            file.Flush();
            ModelLog.Trim(file, cap, tail);
        }
    }

    /// <summary>Adds Mason's own line to the log.</summary>
    public void Note(string text) { var bytes = Encoding.UTF8.GetBytes(text); try { Write(bytes, 0, bytes.Length); } catch (IOException) { } catch (ObjectDisposedException) { } }

    public void Dispose()
    {
        try { pipe.Dispose(); } catch (IOException) { }
        lock (gate) file.Dispose();
    }
}
