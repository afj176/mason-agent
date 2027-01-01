using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason;

public sealed record ModelLocation(string Name, string Path, bool Custom = false)
{
    public override string ToString() => $"{Name} · {Path}";
}
public sealed record LocalModel(string Name, string Path, string Source, string Format, string Task, long Bytes, string Support)
{
    /// <summary>GGUF general.architecture or Transformers model_type.</summary>
    public string Architecture {get;init;}="";
    /// <summary>GGUF general.file_type as llama.cpp names it ("IQ1_S", "Q4_K_M"); null when not declared.</summary>
    public string? FileType {get;init;}
    /// <summary>GGUF general.parameter_count; null when the converter did not write it (never estimated).</summary>
    public long? Parameters {get;init;}
    AgentRole? role;
    /// <summary>What kind of file it is.</summary>
    public AgentRole Role {get=>role??Task switch{"Chat"=>AgentRole.Implementer,"Embeddings"=>AgentRole.CodeSearch,"Reranking"=>AgentRole.Reranker,"Draft"=>AgentRole.Draft,"Adapter"=>AgentRole.Adapter,"Projector"=>AgentRole.Projector,_=>AgentRole.NotUsed};init=>role=value;}
    /// <summary>Mason runs chat models. Every other file stays listed, and <see cref="Support"/> says why it doesn't run.</summary>
    public bool Launchable => Task == "Chat";
    public static string TaskFor(AgentRole role) => role switch { AgentRole.Implementer or AgentRole.Vision => "Chat", AgentRole.CodeSearch => "Embeddings", AgentRole.Reranker => "Reranking", AgentRole.Draft => "Draft", AgentRole.Adapter => "Adapter", AgentRole.Projector => "Projector", _ => "Inventory only" };
    /// <summary>The image reader that lies with a GGUF and loads with it, and its size; empty and 0 when there is none.</summary>
    public string ImageReader {get;init;}="";
    public long ImageReaderBytes {get;init;}
    /// <summary>What the model takes on the disk: its own file and the image reader that goes with it. Every page shows this as its size.</summary>
    public long OnDisk => Bytes + ImageReaderBytes;
    /// <summary>What several take together. Builds of one model share an image reader, which counts once.</summary>
    public static long Together(IEnumerable<LocalModel> models)
    {
        long all = 0; var readers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in models) all += m.Bytes + (m.ImageReaderBytes > 0 && readers.Add(m.ImageReader) ? m.ImageReaderBytes : 0);
        return all;
    }
    public string Size => OnDisk >= 1L << 30 ? $"{OnDisk / (double)(1L << 30):0.0} GiB" : OnDisk>=1L<<20?$"{OnDisk / 1048576d:0.0} MiB":$"{OnDisk:N0} B";
    public override string ToString() => $"{Name}\n{Task} · {Format} · {Size} · {Source}\n{Support}";
}
public sealed record ModelInventory(LocalModel[] Models, string[] Notes, int FilesSeen, bool Limited, DateTimeOffset At)
{
    public bool RedirectionBlocked { get; init; }
}
public sealed record ModelLibrarySettings(List<ModelLocation> Locations, string LlamaServer, string Python, bool IncludeCommon = true, string QuantizedPython = "", bool EmbedGguf = true)
{
    public static ModelLibrarySettings? ReadSaved(string path)
    {
        // Only a settings file that is genuinely missing, or that has nothing in it, is allowed to trigger initial
        // discovery: one that can't be opened is an error here.
        if(File.Exists(path)&&new FileInfo(path).Length>1024*1024)throw new InvalidDataException("Model settings exceed 1 MiB.");
        try{return Mason.Code.CodeSavedFile.Read<ModelLibrarySettings>(path,"The model settings");}
        catch(IOException error){throw new IOException("The model settings could not be read. Repair or remove this file first: "+path,error);}
    }
    // Runtime edits affect only the explicitly selected field. Folder saves must not
    // overwrite a runtime selection made after this view was constructed.
    public ModelLibrarySettings MergeRuntimeSelection(ModelLibrarySettings saved, int edited = -1) => this with
    {
        LlamaServer=edited==0?LlamaServer:saved.LlamaServer,
        Python=edited==1?Python:saved.Python,
        QuantizedPython=edited==2?QuantizedPython:saved.QuantizedPython
    };
}

/// <summary>Read-only inventory. No imports, model loading, downloads, or directory-link traversal.</summary>
public static partial class ModelDiscovery
{
    /// <summary>Unverified partial downloads live here and are never inventoried.</summary>
    public const string StagingFolder = ".mason-downloads";
    // Staging name used by earlier releases; still skipped by scans and reused by downloads already in it.
    public const string LegacyStagingFolder = ".db-cowboy-downloads";
    public static bool IsStagingFolder(string name) => name.Equals(StagingFolder,StringComparison.OrdinalIgnoreCase) || name.Equals(LegacyStagingFolder,StringComparison.OrdinalIgnoreCase);
    public static List<ModelLocation> CommonLocations()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new List<ModelLocation>();
        void Add(string name, string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { roots.Add(new(name,System.IO.Path.GetFullPath(path))); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { roots.Add(new(name + " (invalid path)",path)); }
        }
        Add("Hugging Face", Environment.GetEnvironmentVariable("HF_HUB_CACHE"));
        Add("Hugging Face (legacy variable)", Environment.GetEnvironmentVariable("HUGGINGFACE_HUB_CACHE"));
        Add("Hugging Face home", System.IO.Path.Combine(Environment.GetEnvironmentVariable("HF_HOME") ?? System.IO.Path.Combine(home, ".cache", "huggingface"), "hub"));
        Add("Ollama", Environment.GetEnvironmentVariable("OLLAMA_MODELS") ?? System.IO.Path.Combine(home, ".ollama", "models"));
        Add("llama.cpp", Environment.GetEnvironmentVariable("LLAMA_CACHE") ?? System.IO.Path.Combine(local, "llama.cpp"));
        Add("llama.cpp user cache", System.IO.Path.Combine(home, ".cache", "llama.cpp"));
        Add("Unsloth", System.IO.Path.Combine(home, ".unsloth", "models"));
        Add("Unsloth Studio", System.IO.Path.Combine(home, ".unsloth", "studio", "models"));
        Add("ComfyUI", System.IO.Path.Combine(home, "ComfyUI", "models"));
        Add("ComfyUI Documents", System.IO.Path.Combine(home, "Documents", "ComfyUI", "models"));
        Add("ComfyUI portable", System.IO.Path.Combine(home, "ComfyUI_windows_portable", "ComfyUI", "models"));
        return roots.DistinctBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static ModelInventory Scan(IEnumerable<ModelLocation> locations, CancellationToken ct, int maxEntries = 60000, ModelList? last = null)
    {
        if (maxEntries is < 1 or > 100000) throw new ArgumentException("Invalid scan budget.");
        var models = new Dictionary<string, LocalModel>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>(); int count = 0; var roots = locations.Take(65).ToArray(); bool limited = roots.Length > 64; bool redirectionBlocked = false;
        foreach (var location in roots.Take(64))
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(location.Path)) continue;
            var pending = new Stack<(string Path, int Depth)>(); pending.Push((System.IO.Path.GetFullPath(location.Path), 0));
            while (pending.TryPop(out var current))
            {
                ct.ThrowIfCancellationRequested();
                if (current.Path.Split(System.IO.Path.DirectorySeparatorChar).Any(IsStagingFolder) || !visited.Add(current.Path)) continue;
                if (count >= maxEntries) { limited = true; break; }
                if (current.Depth > 14) { limited = true; continue; }
                try
                {
                    if ((File.GetAttributes(current.Path) & FileAttributes.ReparsePoint) != 0) { if (notes.Count < 100) notes.Add("Skipped directory link: " + current.Path); continue; }
                    foreach (var entry in Directory.EnumerateFileSystemEntries(current.Path))
                    {
                        ct.ThrowIfCancellationRequested(); if (++count > maxEntries) { limited = true; break; }
                        try
                        {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            var name = System.IO.Path.GetFileName(entry);
                            if ((attributes & FileAttributes.ReparsePoint) == 0 && name is not (".git" or "node_modules" or "venv" or ".venv" or "Lib" or "Scripts" or "__pycache__" or ".locks" or ".no_exist" or "blobs") && !IsStagingFolder(name)) pending.Push((entry, current.Depth + 1));
                            continue;
                        }
                        string ext = System.IO.Path.GetExtension(entry).ToLowerInvariant();
                        if (ext == ".gguf") AddGguf(entry, location.Name, System.IO.Path.GetFileNameWithoutExtension(entry));
                        else if (System.IO.Path.GetFileName(entry) == "config.json") AddTransformers(current.Path, location.Name);
                        else if (System.IO.Path.GetFileName(entry) == "adapter_config.json") AddAdapter(current.Path, location.Name);
                        else if (ext is ".safetensors" or ".ckpt" or ".pt" or ".pth" && !File.Exists(System.IO.Path.Combine(current.Path, "config.json")) && !File.Exists(System.IO.Path.Combine(current.Path, "adapter_config.json")))
                            models.TryAdd(entry, new(System.IO.Path.GetFileName(entry), entry, location.Name, ext[1..], "Inventory only", FileLength(entry), "Checkpoint without a model configuration, such as image-generation weights. These don't take part in coding work.") { Role = AgentRole.NotUsed });
                        else if (entry.Contains(System.IO.Path.DirectorySeparatorChar + "manifests" + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) AddOllama(entry, location.Path);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                        { redirectionBlocked |= IsRedirectionBlocked(e); if (notes.Count < 100) notes.Add("Skipped unreadable entry: " + entry + " · " + e.Message); }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                { redirectionBlocked |= IsRedirectionBlocked(e); if (notes.Count < 100) notes.Add("Skipped unreadable location: " + current.Path + " · " + e.Message); }
            }
            if (limited && count >= maxEntries) break;
        }
        return new(models.Values.Select(WithReader).OrderByDescending(x => x.Launchable).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Take(2000).ToArray(),
            notes.Take(100).ToArray(), count, limited || models.Count > 2000, DateTimeOffset.UtcNow) { RedirectionBlocked = redirectionBlocked };

        void AddGguf(string path, string source, string name)
        {
            var split = SplitPattern().Match(name);
            // llama.cpp loads every shard from the first one; later shards are part of that entry.
            if (split.Success && split.Groups[1].Value != "00001" && File.Exists(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, name[..split.Index] + "-00001-of-" + split.Groups[2].Value + ".gguf"))) return;
            // A model that was here last time and hasn't changed is not opened again.
            if (last?.Same(path) is { } same)
            {
                models.TryAdd(new FileInfo(path).ResolveLinkTarget(true)?.FullName ?? path, same with { Name = split.Success ? name[..^split.Length] : name, Path = path, Source = source });
                return;
            }
            using var stream = File.OpenRead(path); Span<byte> magic = stackalloc byte[4];
            if (stream.Read(magic) != 4 || !magic.SequenceEqual("GGUF"u8)) { models.TryAdd(path, new(name, path, source, "GGUF", "Inventory only", stream.Length, "Not a readable model file · the download may be incomplete.")); return; }
            var resolved = new FileInfo(path).ResolveLinkTarget(true)?.FullName ?? path;
            long bytes = stream.Length;
            if (split.Success)
            {
                var folder = System.IO.Path.GetDirectoryName(path)!; var stem = name[..^split.Length];
                var shards = Directory.EnumerateFiles(folder, stem + "-*-of-" + split.Groups[2].Value + ".gguf").ToArray();
                if (shards.Length != int.Parse(split.Groups[2].Value)) { models.TryAdd(resolved, new(stem, path, source, "GGUF", "Inventory only", bytes, $"Needs local files: {shards.Length} of {int.Parse(split.Groups[2].Value)} shards are present.") { Role = AgentRole.Implementer }); return; }
                bytes = shards.Sum(FileLength); name = stem;
            }
            var header = GgufHeader.TryRead(path);
            // A download that stopped, or a copy that is still going on, can't be loaded.
            if (GgufHeader.Incomplete(path) is { } partly) { models.TryAdd(resolved, new(name, path, source, "GGUF", "Inventory only", bytes, partly) { Role = AgentRole.Implementer, Architecture = header?.Architecture ?? "", FileType = header?.FileType, Parameters = header?.Parameters }); return; }
            var role = ModelCompatibility.ClassifyGguf(header, System.IO.Path.GetFileName(path));
            if (role == AgentRole.Implementer && System.IO.Path.GetDirectoryName(path) is { } dir && Directory.EnumerateFiles(dir, "*mmproj*.gguf").Any()) role = AgentRole.Vision;
            string support = role switch
            {
                AgentRole.CodeSearch => "Embeddings model · it turns text into numbers and can't chat.",
                AgentRole.Reranker => "Reranker · it scores search results and can't chat.",
                AgentRole.Draft => "Draft model · a helper file for a larger model. It can't run on its own.",
                AgentRole.Adapter => "LoRA adapter · an add-on for another model. It can't run on its own.",
                AgentRole.Projector => "Image reader · loaded with the chat model in this folder.",
                AgentRole.Vision => "Chat model · reads images with the image reader in this folder.",
                _ => split.Success ? "Split GGUF · llama.cpp loads all shards from the first file." : "Chat model · runs in llama.cpp."
            };
            models.TryAdd(resolved, new(name, path, source, "GGUF", LocalModel.TaskFor(role), bytes, support) { Role = role, Architecture = header?.Architecture ?? "", FileType = header?.FileType, Parameters = header?.Parameters });
        }
        void AddTransformers(string folder, string source)
        {
            var configPath = System.IO.Path.Combine(folder, "config.json");
            if (FileLength(configPath) > 262144) return;
            using var config = JsonDocument.Parse(File.ReadAllText(configPath));
            var root = config.RootElement; string type = root.TryGetProperty("model_type", out var t) ? t.GetString() ?? "unknown" : "unknown";
            var files = Directory.EnumerateFiles(folder, "*.safetensors").Take(257).ToArray(); if (files.Length == 0) return;
            string name = new DirectoryInfo(folder).Name;
            var parent = Directory.GetParent(folder);
            if (name.Length == 40 && name.All(Uri.IsHexDigit) && parent?.Name != "snapshots") name = parent?.Name ?? name;
            if (parent?.Name == "snapshots") name = parent.Parent?.Name.Replace("models--", "").Replace("--", "/") ?? name;
            string task = "Inventory only", support = "Transformers weights · this architecture has no managed serving adapter";
            var architectureNames = root.TryGetProperty("architectures", out var archs) && archs.ValueKind == JsonValueKind.Array ? string.Join(" ", archs.EnumerateArray().Select(x => x.GetString())) : "";
            var role = architectureNames.Contains("ForCausalLM") || architectureNames.Contains("ForConditionalGeneration") || architectureNames.Contains("LMHeadModel") ? AgentRole.Implementer
                : System.Text.RegularExpressions.Regex.IsMatch(name, "(?i)rerank") || architectureNames.Contains("ForSequenceClassification") ? AgentRole.Reranker
                : architectureNames.Contains("BertModel") || architectureNames.Contains("RobertaModel") || System.Text.RegularExpressions.Regex.IsMatch(name, "(?i)embed") ? AgentRole.CodeSearch
                : architectureNames.Length > 0 ? AgentRole.NotUsed : AgentRole.Unknown;
            if (role == AgentRole.Implementer && System.Text.RegularExpressions.Regex.IsMatch(name, "(?i)embed")) role = AgentRole.CodeSearch;
            if(role==AgentRole.Implementer && ModelAdapters.TextSupport(folder,root) is string textSupport)
            { support=textSupport; if(textSupport.StartsWith("Python ·"))task="Chat"; }
            else support = role switch
            {
                AgentRole.CodeSearch or AgentRole.Reranker => "Embeddings or reranking model · it can't chat.",
                AgentRole.Implementer => $"No local Transformers adapter for “{type}”. Download a GGUF build of this model to run it in llama.cpp.",
                AgentRole.NotUsed => $"{type} ({architectureNames}) isn't a chat model.",
                _ => "The configuration doesn't declare an architecture."
            };
            var quantization=ModelAdapters.Quantization(root);
            var format="safetensors · " + type+(quantization.StartsWith("GPTQ") || quantization.StartsWith("AWQ")?" · "+quantization:"");
            models.TryAdd(folder, new(name, folder, source, format, task, files.Sum(FileLength), support) { Role = role, Architecture = type });
        }
        void AddAdapter(string folder, string source)
        {
            var configPath = System.IO.Path.Combine(folder, "adapter_config.json");
            if (FileLength(configPath) > 262144) return;
            using var config = JsonDocument.Parse(File.ReadAllText(configPath));
            var baseModel = config.RootElement.TryGetProperty("base_model_name_or_path", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() ?? "" : "";
            var weights = Directory.EnumerateFiles(folder, "adapter_model.*").ToArray(); if (weights.Length == 0) return;
            models.TryAdd(folder, new(new DirectoryInfo(folder).Name, folder, source, "LoRA · safetensors", "Adapter", weights.Sum(FileLength),
                "LoRA adapter" + (baseModel.Length > 0 ? " for " + baseModel : "") + " · an add-on that can't run on its own.") { Role = AgentRole.Adapter });
        }
        void AddOllama(string manifestPath, string root)
        {
            if (FileLength(manifestPath) > 262144) return;
            try
            {
                for (var ancestor = Directory.GetParent(manifestPath); ancestor != null; ancestor = ancestor.Parent)
                {
                    if (Directory.Exists(System.IO.Path.Combine(ancestor.FullName,"blobs")) && Directory.Exists(System.IO.Path.Combine(ancestor.FullName,"manifests"))) { root = ancestor.FullName; break; }
                    if (ancestor.FullName.Equals(System.IO.Path.GetFullPath(root),StringComparison.OrdinalIgnoreCase)) break;
                }
                using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                if (!document.RootElement.TryGetProperty("layers", out var layers)) return;
                var entries = layers.EnumerateArray().Take(65).ToArray();
                if (entries.Length > 64) return;
                bool companion = entries.Any(x => x.TryGetProperty("mediaType", out var media) && (media.GetString()?.Contains("adapter", StringComparison.OrdinalIgnoreCase) == true || media.GetString()?.Contains("projector", StringComparison.OrdinalIgnoreCase) == true));
                foreach (var layer in entries)
                {
                    if (layer.GetProperty("mediaType").GetString() != "application/vnd.ollama.image.model") continue;
                    var digest = layer.GetProperty("digest").GetString() ?? "";
                    if (!DigestPattern().IsMatch(digest)) continue;
                    var blob = System.IO.Path.Combine(root, "blobs", digest.Replace(':', '-'));
                    if (File.Exists(blob))
                    {
                        var name = System.IO.Path.GetRelativePath(root, manifestPath).Replace("manifests" + System.IO.Path.DirectorySeparatorChar, "");
                        if (companion)
                        {
                            using var file = File.OpenRead(blob); Span<byte> header = new byte[4];
                            if (file.Read(header) == 4 && header.SequenceEqual("GGUF"u8))
                                models.TryAdd(manifestPath,new(name,blob,"Ollama","GGUF + companion","Inventory only",file.Length,"Ollama bundle with an adapter or projector. Mason doesn't rebuild Ollama bundles; connect to Ollama under Connections to use it.") { Role = AgentRole.Vision });
                        }
                        else
                        {
                            AddGguf(blob, "Ollama", name);
                            var resolved = new FileInfo(blob).ResolveLinkTarget(true)?.FullName ?? blob;
                            if (models.TryGetValue(resolved, out var found)) models[resolved] = found with {
                                Support = found.Support.Replace(OllamaNote, "") + OllamaNote };
                        }
                    }
                }
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        }
    }
    /// <summary>What deleting these really removes: each file or folder and, where one is a link, the files it leads to. In a
    /// Hugging Face cache a model's name under snapshots/ is a link to the stored file in blobs/, sometimes through a second
    /// link; without the stored file nothing is freed. A folder adds what the links directly in it keep outside it.</summary>
    public static string[] WithStored(IEnumerable<string> files)
    {
        var all = new List<string>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string path) { if (seen.Add(path)) all.Add(path); }
        var named = files.ToArray(); foreach (var file in named) Add(file);
        foreach (var file in named)
        {
            try
            {
                if (!Directory.Exists(file)) { foreach (var stored in Behind(file)) Add(stored); continue; }
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                var inside = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(file)) + System.IO.Path.DirectorySeparatorChar;
                foreach (var entry in Directory.EnumerateFiles(file)) foreach (var stored in Behind(entry)) if (!stored.StartsWith(inside, StringComparison.OrdinalIgnoreCase)) Add(stored);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return all.ToArray();
    }
    /// <summary>The files a link leads to, nearest first. None for a plain file, and a link to a folder is not followed.</summary>
    static List<string> Behind(string path)
    {
        var hops = new List<string>(); var at = path;
        for (int hop = 0; hop < 8 && new FileInfo(at).LinkTarget is { } target && System.IO.Path.GetDirectoryName(at) is { } folder; hop++)
        {
            at = System.IO.Path.GetFullPath(target, folder);
            if (!File.Exists(at) || at.Equals(path, StringComparison.OrdinalIgnoreCase) || hops.Contains(at, StringComparer.OrdinalIgnoreCase)) break;
            hops.Add(at);
        }
        return hops;
    }
    // ERROR_UNTRUSTED_MOUNT_POINT (448); classify by code, independent of OS language.
    public static bool IsRedirectionBlocked(Exception error) => error is IOException && error.HResult == unchecked((int)0x800701C0);
    const string OllamaNote = " · uses GGUF settings, not Ollama template/parameter overrides";
    /// <summary>The model with the image reader that is here now. Looked for every time: it can arrive after the model, or go.</summary>
    static LocalModel WithReader(LocalModel m)
    {
        string? reader = null; long bytes = 0;
        try { if (m.Launchable && m.Format == "GGUF" && (reader = ModelProjector.Find(m.Path)) != null) bytes = FileLength(reader); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { reader = null; }
        return m with { ImageReader = reader ?? "", ImageReaderBytes = bytes };
    }
    static long FileLength(string path)
    {
        var file = new FileInfo(path); return (file.ResolveLinkTarget(true) as FileInfo ?? file).Length;
    }
    [GeneratedRegex(@"-(\d{5})-of-(\d{5})$")] private static partial Regex SplitPattern();
    [GeneratedRegex(@"^sha256:[0-9a-f]{64}$")] private static partial Regex DigestPattern();
}

/// <summary>
/// The models that were on this computer last time, kept in model-list.json (docs/design/models-page.md, "The list is kept"):
/// shown at once when Mason starts, while the folders are checked again. A file with the same parts, sizes and times is not
/// opened again. It is only ever a shortcut: the check of the folders decides what is listed.
/// </summary>
public sealed class ModelList
{
    public const string FileName = "model-list.json";
    /// <summary>Raise it when Mason reads something else from a file, so every file is read again.</summary>
    const int Format = 2;
    sealed record Entry(LocalModel Model, string Stamp, ModelMemoryProfile? Memory);
    sealed record Kept(int Format, int Reader, DateTimeOffset At, Entry[] Models);

    readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset? At { get; private init; }
    public LocalModel[] Models => entries.Values.Select(e => e.Model).ToArray();
    public Dictionary<string, ModelMemoryProfile> Memory => entries.Values.Where(e => e.Memory != null).ToDictionary(e => e.Model.Path, e => e.Memory!, StringComparer.OrdinalIgnoreCase);

    /// <summary>The list as it was kept; empty when there is none or it can't be read.</summary>
    public static ModelList Read(string dataRoot)
    {
        try
        {
            var path = Path.Combine(dataRoot, FileName);
            if (File.Exists(path) && JsonSerializer.Deserialize<Kept>(File.ReadAllText(path)) is { Format: Format, Models: not null } kept && kept.Reader == Mason.Code.ModelDeclaration.FileReader)
            {
                var list = new ModelList { At = kept.At };
                foreach (var e in kept.Models) if (e?.Model is { Path.Length: > 0, Name: not null, Source: not null, Task: not null, Format: not null, Support: not null }) list.entries.TryAdd(e.Model.Path, e);
                return list;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
        return new();
    }
    /// <summary>Keeps the list. What a model needs in memory comes from <paramref name="memory"/>, else from this list while the file is the same.</summary>
    public void Save(string dataRoot, IEnumerable<LocalModel> models, DateTimeOffset at, IReadOnlyDictionary<string, ModelMemoryProfile>? memory = null)
    {
        var next = models.DistinctBy(m => m.Path, StringComparer.OrdinalIgnoreCase).Select(m =>
        {
            string stamp = m.Format == "GGUF" && m.Task != "Inventory only" ? Stamp(m.Path) : "";
            var needs = stamp.Length == 0 ? null : memory?.GetValueOrDefault(m.Path) ?? (entries.GetValueOrDefault(m.Path) is { } e && e.Stamp == stamp ? e.Memory : null);
            return new Entry(m, stamp, needs is { Unknown: null } ? needs : null);
        }).ToArray();
        try { Mason.Code.ModelRecords.WithFileLock(dataRoot, FileName, () => Mason.Code.ModelRecords.WriteAtomic(Path.Combine(dataRoot, FileName), JsonSerializer.Serialize(new Kept(Format, Mason.Code.ModelDeclaration.FileReader, at, next)))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }
    /// <summary>The model as it was read before, when none of its files changed.</summary>
    public LocalModel? Same(string path) => Unchanged(path)?.Model;
    /// <summary>What a model needs in memory: as it was read before when none of its files changed, else read now.</summary>
    public ModelMemoryProfile MemoryOf(LocalModel model, CancellationToken ct) => Unchanged(model.Path)?.Memory ?? ModelMemory.Read(model, ct);
    Entry? Unchanged(string path) => entries.TryGetValue(path, out var e) && e.Stamp.Length > 0 && e.Stamp == Stamp(path) ? e : null;

    /// <summary>The parts of a model and the image readers it could use, each with its size and time. Empty when one can't be read.</summary>
    static string Stamp(string path)
    {
        try
        {
            if (GgufHeader.Parts(path) is not { } parts || Path.GetDirectoryName(path) is not { } folder) return "";
            var readers = new[] { folder, Path.GetDirectoryName(folder) }.OfType<string>().SelectMany(f => Directory.EnumerateFiles(f, "*mmproj*.gguf")).Order(StringComparer.OrdinalIgnoreCase);
            return string.Join("|", parts.Concat(readers).Select(f =>
            {
                var file = new FileInfo(f); if (file.LinkTarget != null && file.ResolveLinkTarget(true) is FileInfo real) file = real;
                return Path.GetFileName(f) + ":" + file.Length + ":" + file.LastWriteTimeUtc.Ticks;
            }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }
    }
}

/// <summary>The vision projector (mmproj) that goes with a GGUF's weights (run-fixes.md §4).</summary>
public static class ModelProjector
{
    /// <summary>The projector beside the weights: an exact "mmproj-&lt;file&gt;" match, else the closest name, preferring F16,
    /// BF16, then F32. When there is none beside them and the weights sit in a quant's folder of a Hugging Face snapshot (or
    /// of a folder with one model's quants, such as UD-IQ1_S/), the parent folder is looked at too, generic names only
    /// (mmproj.gguf, mmproj-F16.gguf, mmproj-BF16.gguf, mmproj-F32.gguf, mmproj-model-…) or names sharing the model's stem.</summary>
    public static string? Find(string modelPath)
    {
        var folder = Path.GetDirectoryName(modelPath)!;
        if (Beside(modelPath, folder) is { } near) return near;
        var parent = Path.GetDirectoryName(folder);
        if (parent == null || !QuantFolder(folder)) return null;
        return Beside(modelPath, parent, parentOnly: true);
    }
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool Images, bool Audio)> reads = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>What a companion file reads, from its own header. One that says neither reads images.</summary>
    public static (bool Images, bool Audio) Reads(string projector) => reads.GetOrAdd(Mason.Code.ModelFileDeclarations.Version(projector) ?? projector, _ =>
        GgufHeader.TryRead(projector) is { } about ? (about.SeesImages ?? about.HearsAudio != true, about.HearsAudio == true) : (true, false));
    /// <summary>Weights in a subfolder of a Hugging Face snapshot (models--org--name/snapshots/&lt;hash&gt;/X/), or in a
    /// folder named for a quant (UD-IQ1_S, Q4_K_M, BF16).</summary>
    public static bool QuantFolder(string folder)
    {
        var parent = Path.GetDirectoryName(folder);
        var grand = parent == null ? null : Path.GetDirectoryName(parent);
        if (grand != null && Path.GetFileName(grand).Equals("snapshots", StringComparison.OrdinalIgnoreCase)) return true;
        return Regex.IsMatch(Path.GetFileName(folder), @"^(UD-)?(IQ\d_[A-Z0-9_]+|Q\d(_[A-Z0-9]+)*|BF16|F16|F32|MXFP4\w*)$", RegexOptions.IgnoreCase);
    }
    static string Stem(string file) => Regex.Replace(Path.GetFileNameWithoutExtension(file), @"(?i)(-\d{5}-of-\d{5})?$", "") is var s
        ? Regex.Replace(s, @"(?i)[-_.]((UD-)?(IQ\d_[A-Z0-9_]+|Q\d(_[A-Z0-9]+)*)|BF16|F16|F32)$", "") : "";
    static bool Generic(string p) => Regex.IsMatch(Path.GetFileNameWithoutExtension(p), @"(?i)^mmproj(-model(-.+)?)?(-(BF16|F16|F32|Q\d\w*))?$");
    static string? Beside(string modelPath, string folder, bool parentOnly = false)
    {
        if (!Directory.Exists(folder)) return null;
        var file = Path.GetFileNameWithoutExtension(modelPath);
        var candidates = Directory.EnumerateFiles(folder, "*mmproj*.gguf").Where(p => !p.Equals(modelPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.FirstOrDefault(p => Path.GetFileName(p).Equals("mmproj-" + Path.GetFileName(modelPath), StringComparison.OrdinalIgnoreCase)) is { } exact) return exact;
        int Shared(string p) { var bare = Regex.Replace(Path.GetFileNameWithoutExtension(p), "(?i)-?mmproj-?", ""); int n = 0; while (n < bare.Length && n < file.Length && char.ToLowerInvariant(bare[n]) == char.ToLowerInvariant(file[n])) n++; return n; }
        // A projector belongs to this model only if it is generic (mmproj-F16.gguf) or shares the model's name.
        var stem = Stem(modelPath);
        candidates = parentOnly
            ? candidates.Where(p => Generic(p) || stem.Length >= 4 && Path.GetFileNameWithoutExtension(p).Contains(stem, StringComparison.OrdinalIgnoreCase)).ToArray()
            : candidates.Where(p => Generic(p) || Shared(p) >= Math.Min(8, file.Length)).ToArray();
        if (candidates.Length <= 1) return candidates.FirstOrDefault();
        int Precision(string p) { var n = Path.GetFileNameWithoutExtension(p); return n.EndsWith("-F16", StringComparison.OrdinalIgnoreCase) ? 0 : n.EndsWith("-BF16", StringComparison.OrdinalIgnoreCase) ? 1 : n.EndsWith("-F32", StringComparison.OrdinalIgnoreCase) ? 2 : 3; }
        return candidates.OrderByDescending(Shared).ThenBy(Precision).First();
    }
}

