using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason;

public sealed record HubModel(string Id, string Task, string[] Tags, long Downloads, string Updated)
{
    public string Library { get; init; } = "";
    /// <summary>GGUF architecture or Transformers model_type, when the Hub reports one.</summary>
    public string Architecture { get; init; } = "";
    public long Parameters { get; init; }
    public long Likes { get; init; }
    public bool HasChatTemplate { get; init; }
    public bool Gated { get; init; }
    /// <summary>What the Hugging Face entry declares (gguf.total, gguf.context_length, gguf.chat_template, pipeline tag, card tags).</summary>
    public Mason.Code.ModelDeclaration? Declared { get; init; }
    public string Name => Id.Split('/').Last();
    public string Publisher => Id.Contains('/') ? Id.Split('/')[0] : "";
    public string Format => Tags.Contains("gguf") ? "GGUF" : Tags.Contains("mlx") || Library == "mlx" ? "MLX" : Tags.Contains("safetensors") ? "Safetensors" : Tags.Contains("onnx") ? "ONNX" : "Inspect files";
    public AgentRole Role => ModelCompatibility.Classify(Task, Tags, Id, Library);
    public string Inputs => Task switch { "image-text-to-text" => "Text + image", "audio-text-to-text" => "Text + audio", "video-text-to-text" => "Text + video", "any-to-any" => "Multimodal", _ => Tags.Contains("audio-text-to-text") ? "Text + audio" : "Text" };
    public string Size => Parameters <= 0 ? "" : Parameters >= 1_000_000_000 ? $"{Parameters / 1e9:0.#}B" : $"{Parameters / 1e6:0}M";
    public string Signals => Compact(Downloads) + " downloads" + (Likes > 0 ? " · " + Compact(Likes) + " likes" : "");
    static string Compact(long n) => n >= 1_000_000 ? $"{n / 1e6:0.#}M" : n >= 1000 ? $"{n / 1e3:0.#}k" : n.ToString();
}
public sealed record HubFile(string Path, long Size, string Hash, bool Lfs);
public sealed record HubVariant(string Name, string Format, HubFile[] Files, string Note)
{
    public AgentRole Role { get; init; } = AgentRole.Implementer;
    public long Bytes => Files.Sum(f => f.Size);
    /// <summary>The GGUF weights, without an image reader that comes with them.</summary>
    public HubFile[] Weights => Files.Where(f => f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && !System.IO.Path.GetFileName(f.Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase)).ToArray();
    public long WeightBytes => Weights.Sum(f => f.Size);
    public string Quality => ModelCompatibility.QuantQuality(Name);
    public override string ToString() => Name + " · " + HubFormat.Size(Bytes) + (Quality.Length > 0 ? " · " + Quality : "");
}
public sealed record HubRepository(string Id, string Revision, string License, bool Gated, HubVariant[] Variants)
{
    /// <summary>The card's pipeline_tag and tags, saved with a download so the library can show what the card declares.</summary>
    public string PipelineTag { get; init; } = "";
    public string[] Tags { get; init; } = [];
}
public static class HubFormat
{
    public static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GiB" : bytes >= 1L << 20 ? $"{bytes / 1048576d:0.0} MiB" : $"{bytes:N0} B";
    public static bool IsRepo(string value) => Regex.IsMatch(value, @"^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,95}/[a-zA-Z0-9][a-zA-Z0-9_.-]{0,95}$") && !value.Contains("..");
    public static string Repo(string value)
    {
        if (!IsRepo(value)) throw new InvalidDataException("Enter an exact Hugging Face owner/model ID.");
        return value;
    }
    public static string Relative(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 220 || value.Contains('\\') || value.StartsWith('/') || value.Split('/').Any(p => p.Length == 0 || p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ') || p.Any(c => c < 32 || "<>:\"|?*".Contains(c)) || Regex.IsMatch(p, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|$)", RegexOptions.IgnoreCase))) throw new InvalidDataException("Repository contains a path that cannot be safely stored on Windows.");
        return value;
    }
    public static string Under(string root, string relative)
    {
        Relative(relative);
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relative.Replace('/', System.IO.Path.DirectorySeparatorChar)));
        var basePath = System.IO.Path.GetFullPath(root).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        if (!full.StartsWith(basePath, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("File escaped model storage.");
        return full;
    }
    public static void NoLinks(string path)
    {
        for (var current = System.IO.Path.GetFullPath(path); current != null; current = System.IO.Path.GetDirectoryName(current))
        {
            try{if((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)throw new IOException("Choose storage without directory links or reparse points.");}
            catch(FileNotFoundException){}
            catch(DirectoryNotFoundException){}
        }
    }
}

/// <summary>What the header of a build on Hugging Face says.</summary>
public sealed record HubHeader(GgufHeader File, GgufTensors? Tensors, double Bytes)
{
    /// <summary>Every file has its stand-in, so the engine can be asked (<see cref="FitCheck"/>).</summary>
    public bool Copied { get; init; }
    /// <summary>The estimate for this build, or for another of the same repository: the context costs the same, and the
    /// weights follow the size.</summary>
    public ModelMemoryProfile Profile(HubVariant variant) => Scale(ModelMemory.FromHeader(File, Tensors, Bytes), Bytes, variant);
    /// <summary>What one build of a model needs, from the figures of another whose weights take <paramref name="Bytes"/>.</summary>
    public static ModelMemoryProfile Scale(ModelMemoryProfile profile, double Bytes, HubVariant variant)
    {
        double size = variant.Weights.Sum(f => (double)f.Size), scale = Bytes > 0 ? size / Bytes : 1;
        if (scale != 1)
        {
            // The tables in system memory may be the same in every build, so they never grow with it: the rest counts on the chip.
            double host = profile.HostWeightBytes * Math.Min(1, scale), card = Bytes > profile.HostWeightBytes ? (size - host) / (Bytes - profile.HostWeightBytes) : scale;
            profile = profile with { WeightBytes = profile.WeightBytes * card, HostWeightBytes = host, TiedBytes = profile.TiedBytes * card, LayerBytes = [.. profile.LayerBytes.Select(b => b * card)], ExpertBytes = [.. profile.ExpertBytes.Select(b => b * card)],
                Prediction = profile.Prediction is { } ahead ? ahead with { WeightBytes = ahead.WeightBytes * card } : null, LayerBits = profile.LayerBits * card };
        }
        double reader = variant.Files.Except(variant.Weights).Where(f => f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)).Sum(f => (double)f.Size);
        return reader > 0 ? profile with { ProjectorBytes = reader, ReaderSees = true, WorkspaceBytes = profile.WorkspaceBytes + reader } : profile;
    }
    public Mason.Code.ModelDeclaration Declared => Mason.Code.ModelDeclaration.FromFiles(File.Architecture, File.ContextLength, File.Parameters, false, File.AllTemplates);
}
/// <summary>A file read from the network, front to back: it knows how long the whole file is and stops at a limit. What arrives is
/// also written to <paramref name="copy"/>.</summary>
sealed class ForwardStream(Stream source, long length, long limit, FitCheck.Part? copy = null) : Stream
{
    readonly byte[] buffer = new byte[1 << 16]; int start, end; long position;
    public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
    bool Fill() { if (start < end) return true; start = 0; end = source.Read(buffer, 0, buffer.Length); copy?.Write(buffer.AsSpan(0, end)); return end > 0; }
    public override int Read(byte[] into, int offset, int count) => Read(into.AsSpan(offset, count));
    public override int Read(Span<byte> into)
    {
        if (into.Length == 0) return 0; if (position >= limit) throw new InvalidDataException("The file's header is too large to read before the download.");
        if (!Fill()) return 0;
        int take = Math.Min(into.Length, end - start); buffer.AsSpan(start, take).CopyTo(into); start += take; position += take; return take;
    }
    public override long Seek(long offset, SeekOrigin origin)
    {
        long to = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, _ => length + offset };
        if (to < position) throw new NotSupportedException();
        if (to > limit) throw new InvalidDataException("The file's header is too large to read before the download.");
        while (position < to) { if (!Fill()) throw new EndOfStreamException(); int skip = (int)Math.Min(to - position, end - start); start += skip; position += skip; }
        return position;
    }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] from, int offset, int count) => throw new NotSupportedException();
}
/// <summary>Hub metadata and HTTPS file transport. Endpoint credentials are never used here.</summary>
public sealed class HubClient : IDisposable
{
    readonly HttpClient client;
    readonly Func<string> token;
    /// <summary>How long one answer may take. Past it the request failed; only the caller's own token means Stop
    /// (docs/design/review-fixes.md §21).</summary>
    public TimeSpan Limit { get; init; } = TimeSpan.FromSeconds(45);
    public HubClient(Func<string>? token = null, HttpMessageHandler? handler = null)
    {
        this.token = token ?? (() => "");
        client = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None });
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MasonAgent/1.1");
    }
    public static Uri ModelPage(string id) => new("https://huggingface.co/" + HubFormat.Repo(id));
    public static Uri FileUrl(string id, string revision, string path)
    {
        HubFormat.Repo(id); HubFormat.Relative(path);
        if (!Regex.IsMatch(revision, "^[a-fA-F0-9]{40}$")) throw new InvalidDataException("Download requires a pinned commit.");
        return new("https://huggingface.co/" + id + "/resolve/" + revision + "/" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString)));
    }
    /// <summary>GET over HTTPS to the Hub and its CDN hosts only. <paramref name="offset"/> asks for the rest of a file
    /// (Range); <paramref name="ifRange"/> (a strong ETag from the earlier transfer) makes the server send the whole file
    /// instead when it has changed since; <paramref name="upTo"/> asks for no more than up to that byte.</summary>
    public async Task<HttpResponseMessage> Send(Uri uri, long offset, CancellationToken ct, string? ifRange = null, long? upTo = null)
    {
        for (int redirects = 0; redirects < 6; redirects++)
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length > 0 || !(uri.Host == "huggingface.co" || uri.Host.EndsWith(".huggingface.co", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".hf.co", StringComparison.OrdinalIgnoreCase))) throw new IOException("The Hub returned an unsupported download host.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            // Bearer tokens are only sent to the Hub, never its redirected CDN URLs.
            if (uri.Host == "huggingface.co" && token() is { Length: > 0 } secret) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            if (offset > 0 || upTo != null) request.Headers.Range = new RangeHeaderValue(offset, upTo);
            if (offset > 0 && ifRange is { Length: > 2 } tag && tag.StartsWith('"') && tag.EndsWith('"')) request.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue(tag));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(Limit);
            HttpResponseMessage response;
            try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { throw new HubSilentException(e); }
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is {} next) { uri = next.IsAbsoluteUri ? next : new Uri(uri, next); response.Dispose(); continue; }
            if (!response.IsSuccessStatusCode)
            {
                var code = response.StatusCode; var wait = Asked(response); response.Dispose();
                if (code == HttpStatusCode.TooManyRequests || code == HttpStatusCode.ServiceUnavailable && wait != null) throw new HubBusyException("Hugging Face rate limit reached. Wait before retrying.", wait);
                if (code == HttpStatusCode.RequestedRangeNotSatisfiable) throw new HubRangeException();
                // A refusal by the host that keeps the files is about the address, which runs out; Hugging Face gives a new one.
                if ((int)code >= 500 || code == HttpStatusCode.RequestTimeout || code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && uri.Host != "huggingface.co") throw new HubSilentException();
                if (code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound) throw new HubMissingException(code == HttpStatusCode.NotFound ? "Repository, revision or file was not found, or your account cannot access it." : "Access required. Open the model page to accept its access terms, then add a Hugging Face read token.");
                throw new IOException("Hugging Face request failed (HTTP " + (int)code + "). Retry when the connection is available.");
            }
            return response;
        }
        throw new IOException("Too many download redirects.");
    }
    /// <summary>How long an answer asks to wait: Retry-After in seconds or as a date, by the server's own clock, else when
    /// Hugging Face's RateLimit header says the count starts again ("resolvers";r=0;t=120).</summary>
    static TimeSpan? Asked(HttpResponseMessage response)
    {
        var after = response.Headers.RetryAfter; var wait = after?.Delta ?? after?.Date - (response.Headers.Date ?? DateTimeOffset.UtcNow);
        if (wait == null && response.Headers.TryGetValues("RateLimit", out var limits) && Regex.Match(string.Join(',', limits), @";\s*t=(\d{1,6})") is { Success: true } reset) wait = TimeSpan.FromSeconds(int.Parse(reset.Groups[1].Value));
        return wait is { } asked ? TimeSpan.FromSeconds(Math.Clamp(Math.Ceiling(asked.TotalSeconds), 1, 86400)) : null;
    }
    async Task<(JsonDocument Document, string? Next)> Json(Uri uri, CancellationToken ct)
    {
        using var response = await Send(uri, 0, ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(Limit);
        using var buffer = new MemoryStream(); var bytes = new byte[65536]; int read;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            while ((read = await stream.ReadAsync(bytes, timeout.Token).ConfigureAwait(false)) > 0) { if (buffer.Length + read > 16 * 1024 * 1024) throw new IOException("Hub metadata exceeds the supported size."); buffer.Write(bytes, 0, read); }
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { throw new HubSilentException(e); }
        string? next = null;
        if (response.Headers.TryGetValues("Link", out var links)) foreach (var link in links.SelectMany(l => l.Split(','))) { var match = Regex.Match(link, "<([^>]+)>;\\s*rel=\"next\""); if (match.Success) next = match.Groups[1].Value; }
        return (JsonDocument.Parse(buffer.ToArray()), next);
    }
    /// <summary>One answer of the Hub's API ("models/ID?..."), for Discover.</summary>
    public async Task<JsonElement> Api(string path, CancellationToken ct)
    {
        try { var result = await Json(new Uri("https://huggingface.co/api/" + path), ct).ConfigureAwait(false); using var doc = result.Document; return doc.RootElement.Clone(); }
        catch (HttpRequestException e) { throw new HubSilentException(e); }
    }
    /// <summary>The words of a model's own page (its README), at most 400 KB of it.</summary>
    public async Task<string> PageText(string id, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await Send(new Uri("https://huggingface.co/" + HubFormat.Repo(id) + "/raw/main/README.md"), 0, timeout.Token).ConfigureAwait(false);
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var kept = new MemoryStream(); var part = new byte[32768]; int read;
            while (kept.Length < 400_000 && (read = await body.ReadAsync(part, timeout.Token).ConfigureAwait(false)) > 0) kept.Write(part, 0, read);
            return Encoding.UTF8.GetString(kept.ToArray());
        }
        catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested) { throw new HubSilentException(e); }
    }
    public static readonly string[] Publishers = ["unsloth", "ggml-org", "bartowski", "lmstudio-community", "Qwen", "google", "mistralai", "microsoft", "nomic-ai", "BAAI"];
    const string Fields = "&expand[]=pipeline_tag&expand[]=tags&expand[]=downloads&expand[]=likes&expand[]=lastModified&expand[]=library_name&expand[]=gguf&expand[]=safetensors&expand[]=config&expand[]=gated";
    /// <summary>Every matching repository is returned. Compatibility is explained per result, never used to hide it.</summary>
    public async Task<HubModel[]> Search(string query, string publisher, string format, CancellationToken ct, string sort = "downloads")
    {
        query = query.Trim();
        if (Uri.TryCreate(query, UriKind.Absolute, out var page) && page.Host is "huggingface.co" or "hf.co" && page.AbsolutePath.Trim('/').Split('/') is [var owner, var name, ..]) query = owner + "/" + name;
        string? author = Publishers.FirstOrDefault(p => p.Equals(publisher, StringComparison.OrdinalIgnoreCase));
        bool Keep(HubModel m) => (author == null || m.Publisher.Equals(author, StringComparison.OrdinalIgnoreCase)) && (format is not ("GGUF" or "Safetensors") || m.Format == format);
        string Filters() => (author == null ? "" : "&author=" + author) + (format is "GGUF" or "Safetensors" ? "&filter=" + format.ToLowerInvariant() : "");
        if (Regex.IsMatch(query, "^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$"))
        {
            HubFormat.Repo(query);
            HubModel? exact = null;
            try { var direct = await Json(new Uri("https://huggingface.co/api/models/" + query + "?" + Fields.TrimStart('&')), ct).ConfigureAwait(false); using var doc = direct.Document; exact = ReadModel(doc.RootElement); }
            catch (IOException) { }
            // An exact repository also lists its quantizations and adapters, so local builds are one click away.
            var derived = exact == null ? Array.Empty<HubModel>() : await List("&filter=" + Uri.EscapeDataString("base_model:quantized:" + exact.Id) + Filters(), "downloads", ct).ConfigureAwait(false);
            var adapters = exact == null ? Array.Empty<HubModel>() : await List("&filter=" + Uri.EscapeDataString("base_model:adapter:" + exact.Id) + Filters(), "downloads", ct, 10).ConfigureAwait(false);
            var fallback = exact != null ? Array.Empty<HubModel>() : await List("&search=" + Uri.EscapeDataString(query.Split('/')[1]) + Filters(), sort, ct).ConfigureAwait(false);
            return new[] { exact }.OfType<HubModel>().Concat(derived).Concat(adapters).Concat(fallback).Where(Keep).DistinctBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return await List((query.Length == 0 ? "" : "&search=" + Uri.EscapeDataString(query)) + Filters(), sort, ct).ConfigureAwait(false);
    }
    /// <summary>Picks for this PC: one publisher's 100 most-downloaded GGUF repositories (ModelsPage.PickQuery).</summary>
    public async Task<HubModel[]> ByPublisher(string publisher, CancellationToken ct) =>
        await List("&author=" + Uri.EscapeDataString(publisher) + "&filter=gguf", "downloads", ct, 100).ConfigureAwait(false);
    /// <summary>Landing lists: what is trending for one agent job.</summary>
    public Task<HubModel[]> Trending(string pipelineTag, CancellationToken ct, string filter = "") =>
        List((pipelineTag.Length == 0 ? "" : "&pipeline_tag=" + Uri.EscapeDataString(pipelineTag)) + (filter.Length == 0 ? "" : "&filter=" + Uri.EscapeDataString(filter)), "trendingScore", ct, 24);
    async Task<HubModel[]> List(string parameters, string sort, CancellationToken ct, int limit = 50)
    {
        if (sort is not ("downloads" or "likes" or "lastModified" or "trendingScore" or "createdAt")) sort = "downloads";
        var result = await Json(new Uri($"https://huggingface.co/api/models?limit={limit}&sort={sort}&direction=-1" + parameters + Fields), ct).ConfigureAwait(false); using var document = result.Document;
        return document.RootElement.EnumerateArray().Select(ReadModel).Where(m => m.Id.Contains('/')).ToArray();
    }
    static HubModel ReadModel(JsonElement m)
    {
        var tags = m.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
        long Long(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
        var gguf = m.TryGetProperty("gguf", out var g) && g.ValueKind == JsonValueKind.Object ? g : default;
        var tensors = m.TryGetProperty("safetensors", out var st) && st.ValueKind == JsonValueKind.Object ? st : default;
        var config = m.TryGetProperty("config", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
        string architecture = gguf.ValueKind == JsonValueKind.Object ? String(gguf, "architecture") : "";
        if (architecture.Length == 0 && config.ValueKind == JsonValueKind.Object) architecture = String(config, "model_type");
        bool gated = m.TryGetProperty("gated", out var gate) && gate.ValueKind is not (JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined);
        return new(m.GetProperty("id").GetString()!, String(m, "pipeline_tag"), tags, m.TryGetProperty("downloads", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt64() : 0, String(m, "lastModified"))
        { HasChatTemplate = gguf.ValueKind == JsonValueKind.Object && String(gguf, "chat_template").Length > 0,
          Library = String(m, "library_name"), Architecture = architecture, Parameters = Math.Max(Long(gguf, "total"), Long(tensors, "total")), Likes = m.TryGetProperty("likes", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt64() : 0, Gated = gated, Declared = Mason.Code.ModelDeclaration.FromHub(m) };
    }
    static string String(JsonElement e, string key) => e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    public static string CardText(string text)
    {
        if (text.Length > 200_000) text = text[..200_000];
        text = text.ReplaceLineEndings("\n");
        text = Regex.Replace(text, @"\A---\n[\s\S]*?\n---\n", "");
        text = Regex.Replace(text, @"<[^>]{1,400}>", "");
        text = Regex.Replace(text, @"!\[[^\]]*\]\([^)]*\)", "");
        text = Regex.Replace(text, @"\[([^\]]+)\]\([^)]*\)", "$1");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }
    /// <summary>The most Mason reads of a file that isn't downloaded.</summary>
    public const long HeaderLimit = 64 * 1024 * 1024;
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, HubHeader> headers = new(StringComparer.Ordinal);
    /// <summary>The header of a GGUF build that isn't downloaded (docs/design/model-fit.md, section 9), kept while Mason is
    /// open: a ranged request for each part, stopped as soon as the list of tensors ends.</summary>
    /// <param name="copies">Keeps the headers as stand-ins for the files; they are read again for it.</param>
    public async Task<HubHeader> Header(string id, string revision, HubVariant variant, CancellationToken ct, FitCheck? copies = null)
    {
        var weights = variant.Weights; if (variant.Format != "GGUF" || weights.Length is 0 or > 200) throw new InvalidDataException("This build has no GGUF file.");
        if (weights.Any(f => f.Size <= 0)) throw new InvalidDataException("This build has an empty file.");
        string key = id + "/" + revision + "/" + weights[0].Path;
        if (copies == null && headers.TryGetValue(key, out var known)) return known;
        int copied = 0;
        using var few = new SemaphoreSlim(4);
        var parts = await Task.WhenAll(weights.Select(async file =>
        {
            await few.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(60));
                using var response = await Send(FileUrl(id, revision, file.Path), 0, timeout.Token, upTo: Math.Min(file.Size, HeaderLimit) - 1).ConfigureAwait(false);
                await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var stop = timeout.Token.Register(response.Dispose);
                return await Task.Run(() =>
                {
                    using var copy = copies?.Add(file.Path, file.Size); var header = GgufHeader.Read(new ForwardStream(body, file.Size, HeaderLimit, copy));
                    if (header.Tensors != null) copy?.Finish(); if (copy?.Whole == true) Interlocked.Increment(ref copied); return header;
                }, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                // Stopping closes the connection under the reader, so either can come out.
                ct.ThrowIfCancellationRequested(); throw new IOException("Hugging Face took too long to answer.");
            }
            finally { few.Release(); }
        })).ConfigureAwait(false);
        var first = parts[0]; if (first.Architecture.Length == 0) throw new InvalidDataException("The file's header couldn't be read.");
        return headers[key] = new(first, GgufTensors.Sum(parts.Select(p => p.Tensors)), weights.Sum(f => (double)f.Size)) { Copied = copied == weights.Length };
    }
    /// <summary>How much is read around the place where another build has its list: their metadata differ by a few words.</summary>
    const int ListBefore = 8192, ListAfter = 16384, PartHeader = 1 << 20, MostParts = 12;
    /// <summary>The tensors of another build of a model whose header is known (docs/design/model-pages.md §4): about 80 KB instead of a
    /// header of 11 MB. Null when they aren't where that one has them.</summary>
    public async Task<GgufTensors?> Tensors(string id, string revision, HubVariant variant, GgufPlace like, CancellationToken ct)
    {
        var weights = variant.Weights; if (variant.Format != "GGUF" || weights.Length is 0 or > MostParts || weights.Any(f => f.Size <= 0) || like.End - like.Start > HeaderLimit) return null;
        var parts = new GgufTensors?[weights.Length];
        for (int i = 0; i < weights.Length; i++)
        {
            var file = weights[i];
            // Only the first part has the model's metadata, and in some split builds it has nothing else.
            if (i == 0 && weights.Length > 1 && file.Size <= like.Start + ListAfter) { parts[i] = new(0, 0, false, 0, [], 0, file.Size); continue; }
            long from = i == 0 ? Math.Max(0, like.Start - ListBefore) : 0, to = Math.Min(file.Size, i == 0 ? like.End + ListAfter : PartHeader);
            if (from >= to) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(Limit);
            try
            {
                using var response = await Send(FileUrl(id, revision, file.Path), from, timeout.Token, upTo: to - 1).ConfigureAwait(false);
                if (from > 0 && response.StatusCode != HttpStatusCode.PartialContent) return null;
                await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false); var part = new byte[to - from];
                int read = await body.ReadAtLeastAsync(part, part.Length, false, timeout.Token).ConfigureAwait(false); if (read < part.Length) Array.Resize(ref part, read);
                parts[i] = i == 0 ? GgufHeader.ListIn(part, from, like, file.Size) : GgufHeader.Read(new ForwardStream(new MemoryStream(part), file.Size, part.Length)).Tensors;
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { throw new HubSilentException(e); }
            if (parts[i] == null) return null;
        }
        return GgufTensors.Sum(parts);
    }
    /// <summary>B1b: the entry's declarations before any download (GET /api/models/ID?expand[]=gguf&amp;expand[]=pipeline_tag&amp;expand[]=tags).</summary>
    public async Task<Mason.Code.ModelDeclaration> Declared(string id, CancellationToken ct)
    {
        HubFormat.Repo(id);
        var result = await Json(new Uri("https://huggingface.co/api/models/" + id + "?expand[]=gguf&expand[]=pipeline_tag&expand[]=tags"), ct).ConfigureAwait(false);
        using var doc = result.Document;
        return Mason.Code.ModelDeclaration.FromHub(doc.RootElement);
    }
    public async Task<HubRepository> Inspect(string id, CancellationToken ct)
    {
        HubFormat.Repo(id);
        var info = await Json(new("https://huggingface.co/api/models/" + id), ct).ConfigureAwait(false); using var doc = info.Document;
        string revision = String(doc.RootElement, "sha");
        if (!Regex.IsMatch(revision, "^[a-fA-F0-9]{40}$")) throw new InvalidDataException("Hub did not return a pinned commit.");
        string license = doc.RootElement.TryGetProperty("cardData", out var card) ? String(card,"license") : "";
        bool gated = doc.RootElement.TryGetProperty("gated", out var gate) && gate.ValueKind != JsonValueKind.False && gate.ValueKind != JsonValueKind.Null;
        string? next = "https://huggingface.co/api/models/" + id + "/tree/" + revision + "?recursive=true&limit=1000";
        var files = new List<HubFile>(); int pages = 0;
        while (next != null)
        {
            if (++pages > 30) throw new IOException("Repository has too many files to review safely.");
            var uri = new Uri(next); if (uri.Host != "huggingface.co" || !uri.AbsolutePath.StartsWith("/api/models/" + id + "/tree/" + revision, StringComparison.Ordinal)) throw new IOException("Invalid Hub pagination link.");
            var result = await Json(uri, ct).ConfigureAwait(false); using var page = result.Document;
            foreach (var item in page.RootElement.EnumerateArray())
            {
                if (String(item,"type") != "file") continue;
                string path = HubFormat.Relative(String(item,"path")); long size = item.GetProperty("size").GetInt64();
                bool lfs = item.TryGetProperty("lfs",out var large) && large.ValueKind == JsonValueKind.Object;
                string hash = lfs ? String(large,"oid") : String(item,"oid");
                if (size < 0 || !Regex.IsMatch(hash,lfs?"^[a-fA-F0-9]{64}$":"^[a-fA-F0-9]{40}$")) throw new InvalidDataException("File integrity metadata is missing or unsupported.");
                files.Add(new(path,size,hash.ToLowerInvariant(),lfs));
            }
            next = result.Next;
        }
        if (files.Select(f=>f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=files.Count) throw new InvalidDataException("Repository paths collide on Windows.");
        var variants=Variants(files);
        if(files.FirstOrDefault(f=>f.Path=="model.safetensors.index.json") is {} index)
        {
            if(index.Size>16*1024*1024)throw new InvalidDataException("Weight index is too large to validate.");
            var indexed=await Json(FileUrl(id,revision,index.Path),ct).ConfigureAwait(false);using var indexDoc=indexed.Document;
            if(!indexDoc.RootElement.TryGetProperty("weight_map",out var map)||map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Weight index has no file map.");
            var required=map.EnumerateObject().Select(p=>HubFormat.Relative(p.Value.GetString()??"")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if(required.Length==0||required.Any(p=>p.Contains('/')||!p.EndsWith(".safetensors",StringComparison.Ordinal)||!files.Any(f=>f.Path==p)))throw new InvalidDataException("Safetensors index references missing or unsupported weight files.");
            variants=variants.Select(v=>v.Format!="Safetensors"?v:v with{Files=v.Files.Where(f=>!f.Path.EndsWith(".safetensors",StringComparison.OrdinalIgnoreCase)||required.Contains(f.Path)).ToArray()}).ToArray();
        }
        string pipeline = String(doc.RootElement, "pipeline_tag");
        string[] tags = doc.RootElement.TryGetProperty("tags", out var tagList) && tagList.ValueKind == JsonValueKind.Array ? tagList.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).Where(t => t.Length < 100).Take(80).ToArray() : [];
        return new(id,revision,string.IsNullOrEmpty(license)?"Not declared · review model card":license,gated,variants){PipelineTag=pipeline,Tags=tags};
    }
    public static HubVariant[] Variants(IEnumerable<HubFile> source)
    {
        var files = source.ToArray(); var variants = new List<HubVariant>();
        var ggufs = files.Where(f => f.Path.EndsWith(".gguf",StringComparison.OrdinalIgnoreCase)).ToArray();
        static bool IsProjector(HubFile f) => System.IO.Path.GetFileName(f.Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase);
        var projectors = ggufs.Where(IsProjector).ToArray();
        if (projectors.Length > 0 && ggufs.Any(f => !IsProjector(f))) ggufs = ggufs.Where(f => !IsProjector(f)).Concat(projectors.OrderBy(p => System.IO.Path.GetFileNameWithoutExtension(p.Path).EndsWith("-F16", StringComparison.OrdinalIgnoreCase) ? 0 : System.IO.Path.GetFileNameWithoutExtension(p.Path).EndsWith("-BF16", StringComparison.OrdinalIgnoreCase) ? 1 : 2).Take(1)).ToArray();
        // Vision models need their projector beside the weights; prefer an exact name match, then F16, BF16, F32 in the same folder.
        HubFile? Projector(HubFile weights)
        {
            string folder = weights.Path.Contains('/') ? weights.Path[..weights.Path.LastIndexOf('/')] : "";
            var near = projectors.Where(p => (p.Path.Contains('/') ? p.Path[..p.Path.LastIndexOf('/')] : "") == folder).ToArray();
            // Weights in a folder (unsloth's BF16/) use the projector at the top of the repository when their folder has none.
            if (near.Length == 0) near = projectors.Where(p => !p.Path.Contains('/')).ToArray();
            return near.FirstOrDefault(p => System.IO.Path.GetFileName(p.Path).Equals("mmproj-" + System.IO.Path.GetFileName(weights.Path), StringComparison.OrdinalIgnoreCase))
                ?? new[] { "F16", "BF16", "F32" }.Select(precision => near.FirstOrDefault(p => System.IO.Path.GetFileNameWithoutExtension(p.Path).EndsWith("-" + precision, StringComparison.OrdinalIgnoreCase))).OfType<HubFile>().FirstOrDefault()
                ?? near.OrderBy(p => p.Size).FirstOrDefault();
        }
        foreach(var group in ggufs.GroupBy(f=>(Name:Regex.Replace(f.Path,@"-\d{5}-of-\d{5}\.gguf$",".gguf",RegexOptions.IgnoreCase),Split:Regex.IsMatch(f.Path,@"-\d{5}-of-\d{5}\.gguf$",RegexOptions.IgnoreCase))))
        {
            var ordered=group.OrderBy(f=>f.Path,StringComparer.Ordinal).ToArray(); var split=Regex.Match(ordered[0].Path,@"-(\d{5})-of-(\d{5})\.gguf$",RegexOptions.IgnoreCase);
            if(split.Success && (int.Parse(split.Groups[2].Value)!=ordered.Length || ordered.Where((f,i)=>!f.Path.EndsWith($"-{i+1:00000}-of-{ordered.Length:00000}.gguf",StringComparison.OrdinalIgnoreCase)).Any())) continue;
            var role = ModelCompatibility.ClassifyGguf(null, System.IO.Path.GetFileName(ordered[0].Path));
            // Prediction heads (mtp-) and importance matrices ride beside a model; they never carry a projector.
            var projector = role is AgentRole.Implementer && !ModelsPage.Companion(System.IO.Path.GetFileName(ordered[0].Path)) ? Projector(ordered[0]) : null;
            string note = role switch
            {
                AgentRole.Projector => "Image reader. It comes with each chat build; download it alone only to add it to weights you already have.",
                _ when ModelVerdict.CantChat(role) is { } reason => reason,
                _ => split.Success ? "Every shard is included; llama.cpp loads them from the first file." : "Runs in llama.cpp" + (projector != null ? " with image input (projector " + System.IO.Path.GetFileName(projector.Path) + " included)." : ".")
            };
            variants.Add(new(group.Key.Name + (split.Success ? " (split)" : "") + (projector == null ? "" : " + vision"), "GGUF", projector == null ? ordered : [.. ordered, projector], note) { Role = projector != null ? AgentRole.Vision : role });
        }
        // Only coherent root bundles are offered; custom code and unrelated binary formats are never executed or fetched.
        var rootWeights=files.Where(f=>!f.Path.Contains('/')&&f.Path.EndsWith(".safetensors",StringComparison.OrdinalIgnoreCase)).ToArray();
        if (files.Any(f=>f.Path=="config.json") && rootWeights.Length>0 && (rootWeights.Length==1&&!Regex.IsMatch(rootWeights[0].Path,@"-\d+-of-\d+\.safetensors$")||files.Any(f=>f.Path=="model.safetensors.index.json")))
        {
            var bundle=files.Where(f=>!f.Path.StartsWith(".git") && ((!f.Path.Contains('/')&&new[]{".safetensors",".json",".model",".txt",".tiktoken"}.Any(ext=>f.Path.EndsWith(ext,StringComparison.OrdinalIgnoreCase)))||Regex.IsMatch(f.Path,@"^\d+_[A-Za-z]+/config\.json$")||f.Path is "README.md" or "LICENSE" or "LICENSE.md")).ToArray();
            variants.Add(new("Safetensors bundle","Safetensors",bundle,"Weights, tokenizer and configuration. Architecture support is checked locally; no repository Python code is run."));
        }
        return variants.OrderBy(v=>v.Bytes).ToArray();
    }
    public void Dispose()=>client.Dispose();
}
