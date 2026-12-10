using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Mason.Code;

/// <summary>
/// §7: an HTTP proxy for one command, on loopback in Mason's port range, so any program that reads HTTP_PROXY reaches
/// the internet the way Mason's relay does: per host and port approvals (HTTPS by CONNECT on 443, plain HTTP on 80),
/// public addresses only. Only the command holding this proxy's token may use it.
/// </summary>
public sealed class CodeNetworkProxy : IDisposable
{
    readonly CodeNetworkAccess access; readonly TcpListener listener; readonly CancellationTokenSource lifetime;
    readonly string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    readonly Task accepting; readonly SemaphoreSlim slots = new(64); readonly List<Task> clients = [];
    public int Port { get; }
    /// <summary>The proxy URL with its credential, for HTTP_PROXY and friends.</summary>
    public string Url => $"http://mason:{token}@127.0.0.1:{Port}";

    public CodeNetworkProxy(CodeNetworkAccess access, CancellationToken cancellation)
    {
        this.access = access; lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        TcpListener? bound = null;
        for (int port = CodeSandboxNetwork.FirstProxyPort; port <= CodeSandboxNetwork.LastProxyPort && bound == null; port++)
        {
            var candidate = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            try { candidate.Start(64); bound = candidate; Port = port; } catch (SocketException) { }
        }
        listener = bound ?? throw new IOException($"No free port for Mason's proxy between {CodeSandboxNetwork.FirstProxyPort} and {CodeSandboxNetwork.LastProxyPort}.");
        accepting = Accept();
    }

    async Task Accept()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await slots.WaitAsync(lifetime.Token);
                var client = await listener.AcceptTcpClientAsync(lifetime.Token);
                var work = Serve(client); lock (clients) clients.Add(work);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    async Task Serve(TcpClient client)
    {
        using var owned = client; using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromMinutes(10)); var ct = deadline.Token;
        var stream = client.GetStream();
        try
        {
            var (head, rest) = await ReadHead(stream, ct);
            if (head == null) return;
            var lines = head.Split("\r\n");
            var request = lines[0].Split(' ');
            if (request.Length != 3 || !request[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) { await Reply(stream, 400, "Bad request", ct); return; }
            var headers = lines.Skip(1).Where(l => l.Length > 0).Select(l => { int c = l.IndexOf(':'); return c <= 0 ? ("", "") : (l[..c].Trim(), l[(c + 1)..].Trim()); }).ToList();
            var authorization = headers.FirstOrDefault(h => h.Item1.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)).Item2;
            if (authorization != "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("mason:" + token)))
            { await Reply(stream, 407, "Proxy authentication required", ct, "Proxy-Authenticate: Basic realm=\"Mason\"\r\n"); return; }
            string method = request[0], target = request[1], host; int port; string? originForm = null;
            if (method == "CONNECT")
            {
                int colon = target.LastIndexOf(':');
                if (colon <= 0 || !int.TryParse(target[(colon + 1)..], out port)) { await Reply(stream, 400, "Bad CONNECT target", ct); return; }
                host = target[..colon].Trim('[', ']');
            }
            else
            {
                if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.UserInfo.Length != 0) { await Reply(stream, 400, "Use CONNECT for HTTPS; plain requests must name an http:// URL", ct); return; }
                host = uri.IdnHost; port = uri.Port; originForm = uri.PathAndQuery;
            }
            try { host = CodeNetworkPolicy.Host(host, port); }
            catch (UnauthorizedAccessException refused) { access.Record("Denied " + host + ":" + port + " (" + refused.Message + ")"); await Reply(stream, 403, refused.Message, ct); return; }
            if (!await access.Allow(host, port, ct)) { await Reply(stream, 403, "Network access declined for " + CodeNetworkAccess.Destination(host, port) + ".", ct); return; }
            var addresses = await Dns.GetHostAddressesAsync(host, ct);
            if (addresses.Length == 0 || addresses.Any(a => !CodeNetworkPolicy.Public(a))) { await Reply(stream, 403, "Destination resolves to a private, local or reserved address.", ct); return; }
            using var socket = new Socket(addresses[0].AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(new IPEndPoint(addresses[0], port), ct);
            using var remote = new NetworkStream(socket, true);
            if (originForm == null)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"), ct);
                access.Record("Connected " + host + ":" + port + " (proxy)");
            }
            else
            {
                var forwarded = new StringBuilder($"{method} {originForm} {request[2]}\r\n");
                foreach (var (name, value) in headers)
                    if (name.Length > 0 && !name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) && !name.Equals("Connection", StringComparison.OrdinalIgnoreCase)) forwarded.Append(name).Append(": ").Append(value).Append("\r\n");
                forwarded.Append("Connection: close\r\n\r\n");
                await remote.WriteAsync(Encoding.ASCII.GetBytes(forwarded.ToString()), ct);
                access.Record("HTTP " + method + " " + host + ":" + port + " (proxy)");
            }
            if (rest.Length > 0) await remote.WriteAsync(rest, ct);
            var up = stream.CopyToAsync(remote, ct); var down = remote.CopyToAsync(stream, ct);
            await Task.WhenAny(up, down); deadline.Cancel();
            try { await Task.WhenAll(up, down); } catch (Exception e) when (e is OperationCanceledException or IOException or SocketException) { }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or UnauthorizedAccessException) { access.Record("Proxy connection ended: " + e.Message); }
        finally { slots.Release(); }
    }

    /// <summary>The request head (up to the blank line, at most 16 KiB) and any bytes read past it.</summary>
    static async Task<(string? Head, byte[] Extra)> ReadHead(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[16384]; int used = 0;
        while (used < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(used), ct);
            if (read == 0) return (null, []);
            used += read;
            int end = buffer.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return (Encoding.ASCII.GetString(buffer, 0, end), buffer[(end + 4)..used]);
        }
        return (null, []);
    }
    static Task Reply(NetworkStream stream, int status, string reason, CancellationToken ct, string extra = "")
    {
        var body = Encoding.UTF8.GetBytes(reason + "\n");
        var text = $"HTTP/1.1 {status} {(status switch { 400 => "Bad Request", 403 => "Forbidden", 407 => "Proxy Authentication Required", _ => "Error" })}\r\n{extra}Content-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        return stream.WriteAsync(Encoding.ASCII.GetBytes(text).Concat(body).ToArray(), ct).AsTask();
    }

    int disposed;
    /// <summary>Stops the proxy. Safe to call again: the command closes it early, before reading its log, and again on exit.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel(); listener.Stop();
        try { accepting.GetAwaiter().GetResult(); Task[] tasks; lock (clients) tasks = clients.ToArray(); Task.WhenAll(tasks).Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        lifetime.Dispose(); slots.Dispose();
    }
}
