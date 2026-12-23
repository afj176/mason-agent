using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mason;

/// <summary>What a download does when something goes wrong (docs/design/review-fixes.md §21): it keeps what it has, waits
/// and goes on by itself, and says so. A stand-in for Hugging Face on this computer; no second really passes.</summary>
internal static class DownloadBreakChecks
{
    sealed record Asked(bool Cdn, int Number, string? Range, string? IfRange);
    /// <summary>What the stand-in does instead of its normal answer: a status, a cut connection, or silence.</summary>
    sealed record Odd(int Status = 0, string Headers = "", long Until = -1, bool Hang = false, bool Close = false, string? Tag = null, bool Whole = false);

    /// <summary>/resolve/ sends on to the host that keeps the files, as Hugging Face does; that one honours Range and If-Range.</summary>
    sealed class Hub : IDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0); readonly byte[] content; int hub, cdn;
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public Func<Asked, Odd?> Script = _ => null;
        public readonly List<Asked> Log = [];
        public string?[] Ranges { get { lock (Log) return Log.Where(a => a.Cdn).Select(a => a.Range).ToArray(); } }
        public Hub(byte[] content) { this.content = content; listener.Start(); _ = Accept(); }
        public void Forget() { lock (Log) { Log.Clear(); hub = cdn = 0; } }
        async Task Accept()
        {
            while (true)
            {
                TcpClient client; try { client = await listener.AcceptTcpClientAsync(); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { return; }
                _ = Task.Run(() => Serve(client));
            }
        }
        async Task Serve(TcpClient client)
        {
            using (client)
            try
            {
                var stream = client.GetStream(); var head = new StringBuilder(); var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) { if (await stream.ReadAsync(one) == 0) return; head.Append((char)one[0]); }
                var lines = head.ToString().Split("\r\n"); var path = lines[0].Split(' ')[1]; bool resolve = path.Contains("/resolve/", StringComparison.Ordinal);
                string? Header(string name) => lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p[1].Trim()).FirstOrDefault();
                Asked asked; lock (Log) { asked = new(!resolve, resolve ? ++hub : ++cdn, Header("Range"), Header("If-Range")); Log.Add(asked); }
                var odd = Script(asked); if (odd?.Close == true) return;
                Task Say(string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();
                if (odd?.Status > 0) { await Say($"HTTP/1.1 {odd.Status} Odd\r\n{odd.Headers}Content-Length: 0\r\nConnection: close\r\n\r\n"); return; }
                if (resolve) { await Say("HTTP/1.1 302 Found\r\nLocation: https://cas-bridge.xethub.hf.co/blob/model\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); return; }
                string tag = odd?.Tag ?? "\"v1\""; long from = 0; bool part = asked.Range != null && odd?.Whole != true && (asked.IfRange == null || asked.IfRange == tag);
                if (part) from = long.Parse(asked.Range!["bytes=".Length..].TrimEnd('-'));
                await Say((part ? $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {from}-{content.Length - 1}/{content.Length}\r\n" : "HTTP/1.1 200 OK\r\n") + $"Content-Length: {content.Length - from}\r\nETag: {tag}\r\nConnection: close\r\n\r\n");
                long to = odd is { Until: >= 0 } ? odd.Until : content.Length;
                for (long at = from; at < to;) { int n = (int)Math.Min(65536, to - at); await stream.WriteAsync(content.AsMemory((int)at, n)); at += n; }
                await stream.FlushAsync(); if (odd?.Hang == true) await Task.Delay(TimeSpan.FromSeconds(20));
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        }
        public void Dispose() => listener.Stop();
    }
    sealed class ToStub(int port) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { request.RequestUri = new Uri($"http://127.0.0.1:{port}" + request.RequestUri!.PathAndQuery); return base.SendAsync(request, ct); }
    }
    /// <summary>A disk with room for so many bytes; <paramref name="written"/> is called for each piece.</summary>
    sealed class SmallDisk(Stream inner, long room, Action written) : Stream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            written(); if (inner.Position + buffer.Length > room) throw new IOException("There is not enough space on the disk. : 'C:\\secret\\path'", unchecked((int)0x80070070));
            await inner.WriteAsync(buffer, ct);
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => true;
        public override long Length => inner.Length; public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush(); public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin); public override void SetLength(long value) => inner.SetLength(value);
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    /// <summary>A queue whose seconds pass at once. What it says while it waits is written down, one line for each second.</summary>
    static ModelDownloads Open(string data, HubClient hub, List<string> said, Func<TimeSpan, CancellationToken, Task>? sleep = null, long room = long.MaxValue, TimeSpan? quiet = null)
    {
        ModelDownloads queue = null!; void Listen() { var notice = queue.Snapshot().Single().Notice; lock (said) if (notice.Length > 0 && said.LastOrDefault() != notice) said.Add(notice); }
        return queue = new ModelDownloads(data, hub)
        {
            Sleep = (time, ct) => { Listen(); return (sleep ?? ((_, stop) => Task.Delay(1, stop)))(time, ct); },
            Disk = stream => new SmallDisk(stream, room, Listen), Quiet = quiet ?? TimeSpan.FromSeconds(45)
        };
    }

    internal static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "download-breaks-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(area);
        var content = new byte[3 << 20]; new Random(11).NextBytes(content); const long mb = 1 << 20;
        var file = new HubFile("model-Q4_K_M.gguf", content.Length, Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(), true);
        var repo = new HubRepository("owner/model", new string('a', 40), "mit", false, [new HubVariant("model-Q4_K_M.gguf", "GGUF", [file], "")]);
        using var stub = new Hub(content); int number = 0;
        HubClient Client() => new(() => "", new ToStub(stub.Port));
        string Partial(ModelDownload job) => Path.Combine(job.Staging, file.Path + ModelDownload.PartialSuffix);
        long Kept(ModelDownload job) => File.Exists(Partial(job)) ? new FileInfo(Partial(job)).Length : -1;
        bool Whole(ModelDownload job) => job.State == "Ready in library" && File.ReadAllBytes(Path.Combine(job.Folder, file.Path)).AsSpan().SequenceEqual(content);
        static async Task<ModelDownload> Until(ModelDownloads queue, Func<ModelDownload, bool> done)
        {
            for (var end = DateTime.UtcNow.AddSeconds(40); ; await Task.Delay(20)) { var job = queue.Snapshot().Single(); if (done(job)) return job; if (DateTime.UtcNow > end) throw new Exception($"FAIL waited too long: {job.State} · {job.Detail} · {job.Notice}"); }
        }
        static bool Over(ModelDownload job) => job.State is "Ready in library" or "Needs attention";
        // Downloads under a script; the stand-in then answers normally again, and Retry is pressed when it stopped.
        async Task<(ModelDownload First, string[] Said, string?[] Ranges, long Kept, ModelDownload Then)> Get(Func<Asked, Odd?> script, long room = long.MaxValue, TimeSpan? quiet = null, string? folder = null)
        {
            var data = Path.Combine(area, "data-" + ++number); var said = new List<string>(); stub.Script = script; stub.Forget(); using var hub = Client();
            ModelDownload first; long kept; string?[] ranges;
            await using (var queue = Open(data, hub, said, room: room, quiet: quiet)) { queue.Enqueue(repo, repo.Variants[0], folder ?? Path.Combine(data, "Models")); first = await Until(queue, Over); kept = Kept(first); ranges = stub.Ranges; }
            if (first.State == "Ready in library") return (first, [.. said], ranges, kept, first);
            stub.Script = _ => null; stub.Forget();
            await using (var queue = Open(data, hub, [])) { queue.Resume(first.Id); return (first, [.. said], ranges, kept, await Until(queue, Over)); }
        }
        string Said(IEnumerable<string> lines) => string.Join(" | ", lines);

        {
            var (job, said, ranges, _, _) = await Get(a => a.Cdn && a.Number < 3 ? new(Until: a.Number * mb) : null);
            check(Whole(job) && ranges.SequenceEqual([null, $"bytes={mb}-", $"bytes={2 * mb}-"]), $"A connection that drops twice: the download goes on from where it stopped: {job.State} {job.Detail} {Said(ranges.Select(r => r ?? "all"))}");
            check(said.SequenceEqual(["Connection lost. Trying again in 1 second.", "Connection lost. Trying again now.", "Connection lost. Trying again in 1 second.", "Connection lost. Trying again now."]), "Bytes arrived in between, so the second wait is one second again: " + Said(said));
        }
        {
            var (job, said, ranges, kept, then) = await Get(a => a.Number > 1 ? new(Close: true) : a.Cdn ? new(Until: mb) : null);
            // Where the number goes up a new wait begins.
            static int Left(string line) => int.Parse(string.Concat(line.Where(char.IsDigit)));
            var starts = said.Where((line, i) => i == 0 || Left(line) > Left(said[i - 1])).ToArray();
            check(job.State == "Needs attention" && job.Detail == "Connection lost. What is here so far is kept." && kept == mb && ranges.Length == 1, $"No connection: it stops after the waits and keeps what it has: {job.State} {job.Detail} {kept}");
            check(starts.SequenceEqual(new[] { "1 second", "2 seconds", "4 seconds", "8 seconds", "16 seconds" }.Select(t => $"Connection lost. Trying again in {t}.")) && said.Contains("Connection lost. Trying again in 7 seconds."), "The waits are 1, 2, 4, 8 and 16 seconds, and the seconds are counted down: " + Said(starts));
            check(Whole(then) && stub.Ranges.SequenceEqual([$"bytes={mb}-"]), "Retry goes on from the same place: " + then.State + " " + Said(stub.Ranges.Select(r => r ?? "all")));
        }
        foreach (var (how, headers, words) in new[] { ("in seconds", "Retry-After: 30\r\n", "30 seconds"), ("as a date", "Date: Tue, 22 Dec 2026 10:00:00 GMT\r\nRetry-After: Tue, 22 Dec 2026 10:05:00 GMT\r\n", "5 minutes"), ("in Hugging Face's own header", "RateLimit: \"resolvers\";r=0;t=90\r\n", "90 seconds") })
        {
            var (job, said, ranges, _, _) = await Get(a => a.Cdn && a.Number == 1 ? new(Until: mb) : !a.Cdn && a.Number == 2 ? new(429, headers) : null);
            check(Whole(job) && ranges.SequenceEqual([null, $"bytes={mb}-"]) && said.Contains($"Hugging Face asked Mason to wait. Trying again in {words}."), $"Too many requests, with the wait {how}: it waits that long and keeps what it has: {job.State} {job.Detail} " + Said(said.Take(3)));
        }
        {
            var (job, said, _, kept, then) = await Get(a => !a.Cdn && a.Number > 1 ? new(429) : a.Cdn ? new(Until: mb) : null);
            check(job.State == "Needs attention" && job.Detail == "Hugging Face asked Mason to wait. What is here so far is kept." && kept == mb && Whole(then), $"Too many requests without a time: the usual waits, then Retry: {job.State} {job.Detail} {kept}");
        }
        {
            var (job, said, ranges, _, _) = await Get(a => a.Cdn && a.Number == 1 ? new(Until: mb) : a.Cdn && a.Number == 2 ? new(503) : null);
            check(Whole(job) && ranges.Length == 3 && said.Contains("Hugging Face didn’t answer. Trying again in 2 seconds."), "A server in trouble (503): asked again, and nothing is lost: " + job.State + " " + Said(said));
        }
        {
            var (job, _, _, kept, then) = await Get(a => a.Cdn ? new(Until: mb) : a.Number > 1 ? new(403) : null);
            check(job.State == "Needs attention" && job.Detail.StartsWith("Access required.", StringComparison.Ordinal) && kept == mb && Whole(then), $"A refusal by Hugging Face says what to do and keeps the part: {job.State} {job.Detail} {kept}");
        }
        {
            var (job, _, ranges, _, _) = await Get(a => a.Cdn && a.Number == 1 ? new(Until: mb) : a.Cdn && a.Number == 2 ? new(403) : null);
            check(Whole(job) && ranges.SequenceEqual([null, $"bytes={mb}-", $"bytes={mb}-"]), "A refusal by the host that keeps the files: its address ran out, and Hugging Face gives a new one: " + job.State + " " + job.Detail);
        }
        {
            var (job, said, ranges, _, _) = await Get(a => a.Cdn && a.Number == 1 ? new(Until: mb) : a.Cdn && a.Number == 2 ? new(416) : null);
            check(Whole(job) && ranges.SequenceEqual([null, $"bytes={mb}-", null]) && said.Contains("The file changed on Hugging Face. Starting over."), "No more of this file there (416): it starts over and says so: " + job.State + " " + Said(said));
            (job, said, ranges, _, _) = await Get(a => a.Cdn && a.Number == 1 ? new(Until: mb) : a.Cdn ? new(Tag: "\"v2\"") : null);
            check(Whole(job) && ranges.SequenceEqual([null, $"bytes={mb}-"]) && said.Contains("The file changed on Hugging Face. Starting over."), "Another version of the file: it starts over and says so: " + job.State + " " + Said(said));
            (job, said, _, _, _) = await Get(a => a.Cdn ? new(Until: mb, Whole: true) : null);
            check(job.State == "Needs attention" && job.Detail == "The file had to start over too often. Retry when the connection is steady." && said.Contains(DownloadRetry.NotContinued), "A server that can't go on and a connection that keeps dropping don't fetch the same bytes for ever: " + job.State + " " + job.Detail);
        }
        {
            var (job, _, ranges, kept, then) = await Get(_ => null, room: 2 * mb);
            check(job.State == "Needs attention" && job.Detail == "The disk is full. Free some space, then retry." && kept is > 0 and <= 2 * mb - 256 * 1024 && ranges.Length == 1, $"A full disk, where the end of the file makes room for the list of downloads: {job.State} {job.Detail} {kept}");
            check(Whole(then) && stub.Ranges.SequenceEqual([$"bytes={kept}-"]), "Retry after making room goes on from there: " + then.State + " " + Said(stub.Ranges.Select(r => r ?? "all")));
        }
        {
            var (job, _, ranges, _, _) = await Get(a => a.Cdn && a.Number == 1 ? new(Until: mb, Hang: true) : null, quiet: TimeSpan.FromMilliseconds(400));
            check(Whole(job) && ranges.SequenceEqual([null, $"bytes={mb}-"]), "A connection that brings nothing any more counts as lost: " + job.State + " " + job.Detail);
        }

        // Pause and Cancel work while Mason waits.
        {
            var data = Path.Combine(area, "data-waiting"); stub.Forget(); stub.Script = a => a.Cdn && a.Number == 1 ? new(Until: mb) : new(Close: a.Number > 1); using var hub = Client();
            await using var queue = Open(data, hub, [], sleep: (_, ct) => Task.Delay(Timeout.Infinite, ct)); var id = queue.Enqueue(repo, repo.Variants[0], Path.Combine(data, "Models")).Id;
            var job = await Until(queue, j => j.Notice.Length > 0); check(job is { State: "Downloading", BytesPerSecond: 0 } && ModelPanels.Says(job) == "Connection lost. Trying again in 1 second." && ModelsPage.DownloadLine(job.Received, job.Total, job.State, job.BytesPerSecond) == "0.0 of 0.0 GB", "While it waits the line shows how far it is and the sentence why: " + ModelPanels.Says(job));
            check(!File.ReadAllText(Path.Combine(data, "model-downloads.json")).Contains("Trying again"), "The sentence belongs to the moment and isn't saved");
            queue.Pause(id); job = await Until(queue, j => j.State == "Paused"); check(Kept(job) == mb && job.Notice.Length == 0 && ModelPanels.Says(job) == "", "Pause during a wait stops at once and keeps the part: " + Kept(job));
            queue.Resume(id); await Until(queue, j => j.Notice.Length > 0); queue.Pause(id, cancel: true); job = await Until(queue, j => j.State == "Cancelled"); check(!Directory.Exists(job.Staging), "Cancel during a wait deletes the part");
        }

        // While the list of downloads can't be saved, as on a full disk, the download stops; Retry goes on once it can.
        {
            var data = Path.Combine(area, "data-unsaved"); FileStream? held = null; stub.Forget(); using var hub = Client();
            stub.Script = a => { if (a.Cdn) held ??= new FileStream(Path.Combine(data, "model-downloads.json"), FileMode.Open, FileAccess.Read, FileShare.Read); return null; };
            await using var queue = Open(data, hub, []); var id = queue.Enqueue(repo, repo.Variants[0], Path.Combine(data, "Models")).Id;
            var job = await Until(queue, Over); check(job.State == "Needs attention" && job.Detail.StartsWith("Cannot save download state.", StringComparison.Ordinal), "The list of downloads can't be saved: " + job.State + " " + job.Detail);
            held?.Dispose(); string refused = ""; try { queue.Resume(id); } catch (InvalidOperationException e) { refused = e.Message; }
            check(refused == "" && Whole(job = await Until(queue, Over)), "Retry goes on once it can be saved again: " + job.State + " " + refused);
        }

        // A folder on another computer. This computer's own share stands in for it where Windows lets us in.
        var share = @"\\localhost\" + area[0] + "$" + area[2..];
        check(DiskSpace.Free(area) is > 0 && DiskSpace.Free(Path.Combine(area, "not", "there", "yet")) is > 0 && DiskSpace.Name(area) == area[..2] && !DiskSpace.Remote(area), "Free space of a folder, also of one that isn't there yet");
        check(DiskSpace.Name(@"\\server\share\models") == @"\\server\share" && DiskSpace.Remote(@"\\server\share\models") && DiskSpace.Free("\0") == null, "A network folder is named as it is typed, and an unknown disk is unknown");
        if (Directory.Exists(share))
        {
            check(DiskSpace.Free(share) is > 0 && ModelPanels.Space(share) is { Drive: var drive } && drive == @"\\localhost\" + area[0] + "$", "A network folder says what it has left");
            var (job, _, _, _, _) = await Get(_ => null, folder: Path.Combine(share, "models")); check(Whole(job), "A model downloads to a network folder: " + job.State + " " + job.Detail);
        }
        else Console.WriteLine("SKIP this computer's own share can't be reached");
    }
}
