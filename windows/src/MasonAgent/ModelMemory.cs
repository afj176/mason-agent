using System.Text;
using System.Text.Json;

namespace Mason;

/// GGUF single-slot settings. Layers = -1 requests the runtime's full offload.
public sealed record CachePlan(string Kv = "f16", int Layers = -1)
{
    /// <summary>The first layers whose experts stay in system memory, with every layer on the card (docs/design/faster-replies.md §3).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] public int ExpertsOut { get; init; }
    /// <summary>The model's own prediction layers are loaded and guess ahead (docs/design/faster-replies.md §2).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] public bool Predicts { get; init; }
    /// <summary>A part of the model stays off the card.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Split => Layers > 0 || ExpertsOut > 0;
    public static readonly string[] Formats = ["f16", "q8_0", "q4_0"];
    public void Validate(int blocks)
    {
        if (!Formats.Contains(Kv) || Layers != -1 && (Layers < 1 || Layers > blocks) || ExpertsOut < 0 || ExpertsOut > 0 && (Layers != -1 || ExpertsOut > blocks))
            throw new ArgumentException("Use --kv f16, q8_0 or q4_0 and --gpu-layers between 1 and the model's block count.");
    }
    public static CachePlan Parse(string? kv, string? layers, CachePlan? saved, int blocks)
    {
        var plan = new CachePlan(kv ?? saved?.Kv ?? "f16", layers == null ? saved?.Layers ?? -1 :
            int.TryParse(layers, out int n) && n > 0 ? n : throw new ArgumentException("Choose a positive GPU layer count."));
        plan.Validate(blocks);
        return plan;
    }
    /// <summary>What a packed conversation takes of a full one.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public double ContextScale => Kv switch { "q8_0" => 34d/64, "q4_0" => 18d/64, _ => 1 };
    [System.Text.Json.Serialization.JsonIgnore] public string[] Arguments => Kv == "f16" ? [] : ["-ctk", Kv, "-ctv", Kv, "-fa", "on"];
    public ModelMemoryProfile Apply(ModelMemoryProfile p)
    {
        Validate(p.Blocks);
        // 32 values plus one FP16 scale per quantization block. Keep the compute and projector allocations intact.
        double scale = ContextScale;
        double share = Layers < 0 ? 1 : (double)Layers / p.Blocks, weights = p.ShareOf(this);
        return p with { Plan = this, WeightShare = weights, WeightBytes = p.WeightBytes * weights, KvBytesPerToken = p.KvBytesPerToken * scale * share,
            WorkspaceBytes = p.WorkspaceBytes + p.WindowBytes * (share * scale - 1) };
    }
    public string Explain(ModelMemoryProfile p)
    {
        string away = $"about {p.WeightBytes*(1d-p.ShareOf(this))/(1L<<30):0.0} GiB weights in RAM";
        var layers = ExpertsOut > 0 ? $"all layers, the experts of {ExpertsOut} in RAM, {away}" : Layers < 0 ? "all layers" : $"{Layers}/{p.Blocks} layers, {away}";
        return $"KV {Kv} / {layers}" + (p.ProjectorBytes > 0 ? $" / projector {p.ProjectorBytes/(1L<<30):0.00} GiB" : "")
            + (p.Experts ? " / all expert weights counted" : "");
    }
}

/// Scope evidence to a versioned model, device, runtime and allocation plan. Never use a CPU measurement as VRAM.
public sealed class FitHistory
{
    public record Observation(int Tokens, double GiB, long Time);
    readonly string path;
    readonly List<Observation> starts;
    const long Lifetime = 30 * 86400;
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    FitHistory(string file)
    {
        path = file;
        starts = new FileInfo(path) is { Exists:true, Length:<65536 }
            ? (JsonSerializer.Deserialize<List<Observation>>(File.ReadAllText(path)) ?? []).Where(x => x != null && x.Time >= Now-Lifetime && x.Time <= Now && x.GiB >= 0).TakeLast(24).ToList() : [];
    }
    public static FitHistory? Open(string home, LocalModel model, string runtime, string device, CachePlan plan)
    {
        if (model.Format != "GGUF" || device.Length == 0 || !File.Exists(runtime)) return null;
        try
        {
            var files = new List<string> { runtime, model.Path };
            var split = System.Text.RegularExpressions.Regex.Match(model.Path, @"-00001-of-(\d{5})\.gguf$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (split.Success)
            {
                int count = int.Parse(split.Groups[1].Value);
                if (count > 999) return null;
                for (int i = 2; i <= count; i++) files.Add(model.Path[..split.Index] + $"-{i:00000}-of-{count:00000}.gguf");
            }
            if (ModelProjector.Find(model.Path) is {} projector) files.Add(projector);
            var key = JsonSerializer.Serialize(new { version=1, device, plan, batch=ModelMemory.MicroBatchTokens(true),
                files = files.Select(f => { var info = new FileInfo(f); if (info.ResolveLinkTarget(true) is FileInfo target) info = target;
                    return new { f, info.FullName, info.Length, info.LastWriteTimeUtc }; }) });
            return new FitHistory(Path.Combine(home,"fit-history",Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)))+".json"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }
    public static string Device(GpuSample? sample) => sample is {Error:null, Adapters.Length:1}
        // What a shared chip may use follows the system's free memory, so its total is not part of what it is.
        ? $"{sample.Adapters[0].Id}|{sample.Adapters[0].Name}|{(sample.Adapters[0].Shared ? 0 : sample.Adapters[0].TotalMiB)}" : "";
    public void Save(int tokens, double? gib)
    {
        try
        {
            starts.Add(new(tokens, gib is >0 and <65536 ? gib.Value : 0, Now));
            Mason.Code.ModelRecords.WriteAtomic(path, JsonSerializer.Serialize(starts.TakeLast(24)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    public string Evidence(int tokens) => starts.LastOrDefault(s => s.Tokens == tokens) is {} hit
        ? "Verified start" + (hit.GiB > 0 ? $" / {hit.GiB:0.0} GiB observed" : "") : "";
    public (double,double)? Range(int tokens, double low, double high)
    {
        var values = starts.Where(s => s.Tokens == tokens && s.GiB >= low*.65 && s.GiB <= high*1.5 && s.GiB > 0).TakeLast(3).Select(s => s.GiB).ToArray();
        if (values.Length < 2 || values.Max() > values.Min()*1.15) return null;
        return (values.Min()*.97, values.Max()*1.10);
    }
}

/// <summary>How a model is started. Thinking is not part of it: every message chooses its own (<see cref="Mason.Code.CodeThinking"/>).</summary>
public sealed record ModelLaunchOptions(int ContextTokens=2048)
{
    public CachePlan Cache { get; init; } = new();
    /// <summary>Placed by hand in the terminal (--kv, --gpu-layers or cpu) instead of by Mason.</summary>
    public bool ByHand { get; init; }
    /// <summary>The engine's name for the device or devices the model goes on ("Vulkan0", "CUDA0,CUDA1").</summary>
    public string Device { get; init; } = "";
    /// <summary>Guesses what comes next from the conversation (docs/design/faster-replies.md §1).</summary>
    public bool GuessAhead { get; init; }
    /// <summary>Where llama-server puts the model. Several cards share the layers the engine's own way; one card takes them all.</summary>
    public string[] Placed(bool gpu) => !gpu ? ["--device", "none", "--split-mode", "none", "-ngl", "0"]
        : ["--device", Device.Length > 0 ? Device : "CUDA0", .. Device.Contains(',') ? [] : new[] { "--split-mode", "none" }, "-ngl", Cache.Layers > 0 ? Cache.Layers.ToString() : "999",
            .. Cache.ExpertsOut > 0 ? new[] { EngineOptions.Experts, Cache.ExpertsOut.ToString() } : []];
    public void Validate()
    {
        if(ContextTokens < 64)throw new ArgumentException("Choose a whole context window of at least 64 tokens, within the model's declared capacity.");
    }
}
public sealed record LaunchPreset(int Context, bool Gpu, CachePlan? Cache = null)
{
    /// <summary>Placed by hand in the terminal (--kv, --gpu-layers or cpu). Mason places every other setup itself.</summary>
    public bool ByHand { get; init; }
    static string FilePath(string home, string model) => Path.Combine(home,"model-setups",Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(model).ToUpperInvariant())))+".json");
    public static LaunchPreset? Read(string home, string model)
    {
        try { var path=FilePath(home,model);return File.Exists(path)?JsonSerializer.Deserialize<LaunchPreset>(File.ReadAllText(path)):null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    public static void Save(string home, string model, int context, bool gpu, CachePlan? cache = null, bool byHand = false)
    {
        try { Mason.Code.ModelRecords.WriteAtomic(FilePath(home,model),JsonSerializer.Serialize(new LaunchPreset(context,gpu,cache){ByHand=byHand})); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(e); }
    }
}
/// <summary>The layers a model has to guess its own next tokens: how many, and what they weigh, what they add to each token of
/// context, and the model's embedding length, which their working memory follows.</summary>
public sealed record ModelPrediction(int Layers, double WeightBytes, double KvBytesPerToken, double Hidden);
public sealed record ModelMemoryProfile(double WeightBytes,double KvBytesPerToken,double WorkspaceBytes,int MaxContext,string Basis,string? Unknown=null,double WorkspacePerToken=0,bool ContextDeclared=true)
{
    public int Blocks { get; init; }
    /// <summary>False for a model that runs some layers several times: split, its working memory is larger than the model.</summary>
    public bool Splits { get; init; } = true;
    /// <summary>Tables llama.cpp keeps in system memory, whatever goes on the chip (<see cref="ModelMemoryProfile.WeightBytes"/>
    /// leaves them out).</summary>
    public double HostWeightBytes { get; init; }
    /// <summary>The part of the weights that is a copy of the token table for the output; the processor needs no copy.</summary>
    public double TiedBytes { get; init; }
    /// <summary>What each layer weighs; empty when the file's list of tensors doesn't say.</summary>
    public double[] LayerBytes { get; init; } = [];
    /// <summary>How many numbers the model has and the bits for each in its layers, from the file's list of tensors; 0 when it
    /// doesn't say.</summary>
    public double Numbers { get; init; }
    public double LayerBits { get; init; }
    /// <summary>docs/design/repeating-replies.md §2: a model this small, with this few bits, no longer follows instructions. A
    /// large one with as few still does.</summary>
    public const double SmallNumbers = 10e9, FewBits = 3;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SqueezedTooFar => Numbers is > 0 and < SmallNumbers && LayerBits is > 0 and < FewBits;
    /// <summary>What the experts of each layer weigh, the prediction layers' too; empty when there are none or the list of
    /// tensors doesn't say.</summary>
    public double[] ExpertBytes { get; init; } = [];
    /// <summary>The file's own prediction layers, which <see cref="WeightBytes"/> leaves out; null when it has none.</summary>
    public ModelPrediction? Prediction { get; init; }
    /// <summary>Which facts this was read with: one kept by an earlier version is read again.</summary>
    public int Facts { get; init; }
    public const int CurrentFacts = 2;
    /// <summary>The part of the weights on the chip with a plan: without the experts of the first layers, or <see cref="ShareOf(int)"/>.</summary>
    public double ShareOf(CachePlan plan) => plan.ExpertsOut == 0 ? ShareOf(plan.Layers)
        : WeightBytes > 0 ? 1 - Math.Min(WeightBytes, ExpertBytes.Take(Math.Min(plan.ExpertsOut, Blocks - (Prediction?.Layers ?? 0))).Sum()) / WeightBytes : 1;
    /// <summary>What the prediction layers add where the model runs, when the plan uses them: their weights, working memory and,
    /// beside a figure of the engine's, their context, which the estimate from the header already counts.</summary>
    public double PredictionBytes(int tokens, bool context)
    {
        if (!Plan.Predicts || Prediction is not { } ahead) return 0;
        double away = OnProcessor ? 0 : ExpertBytes.Take(Plan.ExpertsOut).Skip(Blocks - ahead.Layers).Sum();
        return ahead.WeightBytes - away + ModelMemory.MicroBatchTokens(!OnProcessor) * ahead.Hidden * 128 + (context ? ahead.KvBytesPerToken * Plan.ContextScale * tokens : 0);
    }
    /// <summary>The part of the weights on the chip with the plan applied.</summary>
    public double WeightShare { get; init; } = 1;
    /// <summary>The part of the weights that goes on the chip with -ngl N: the output and the last N-1 layers.</summary>
    public double ShareOf(int layers)
    {
        if (layers < 0 || layers > Blocks) return 1;
        double all = LayerBytes.Sum();
        return LayerBytes.Length != Blocks || WeightBytes < all || WeightBytes <= 0 ? (double)layers / Blocks : (WeightBytes - all + LayerBytes.TakeLast(layers - 1).Sum()) / WeightBytes;
    }
    public double WindowBytes { get; init; }
    public double ProjectorBytes { get; init; }
    public bool Experts { get; init; }
    public FitHistory? History { get; init; }
    /// <summary>What llama.cpp itself says the model needs (<see cref="ModelNeeds"/>), and the setup this profile stands for.</summary>
    public ModelNeedTable? Exact { get; init; }
    public CachePlan Plan { get; init; } = new();
    public bool OnProcessor { get; init; }
    /// <summary>The companion file beside the weights reads images (one with only an audio encoder doesn't).</summary>
    public bool ReaderSees { get; init; }
}
/// <summary>A fit verdict. <see cref="Estimated"/> is false when only the weights are known (a lower bound), and
/// <see cref="FreeGiB"/>/<see cref="SpareGiB"/> are set whenever a usable memory reading was compared.</summary>
public sealed record ModelFit(string State,string Detail,double? LowGiB=null,double? HighGiB=null,double? FreeGiB=null,double? SpareGiB=null,bool Estimated=true)
{
    public const string Fits="Likely fits",Tight="Tight fit",TooLarge="Too large for free memory",Unverified="Fit unverified",Waiting="Waiting for a memory reading";
    public string Summary=>LowGiB.HasValue?(Estimated?$"{State} · {LowGiB:0.0}–{HighGiB:0.0} GiB estimated":$"{State} · {LowGiB:0.0}+ GiB"):State;
}

/// <summary>Bounded, metadata-only estimates for the actual single-request serving routes. Never reads tensor payloads.</summary>
public static class ModelMemory
{
    const double GiB=1073741824;
    const long HeaderLimit=GgufHeader.HeaderLimit;
    /// <summary>llama-server's logical batch (-b) for chat models.</summary>
    public const int BatchTokens=2048;
    /// <summary>llama-server's physical batch (-ub) for chat models: 1024 on the GPU, 512 on the CPU.</summary>
    public static int MicroBatchTokens(bool gpu)=>gpu?1024:512;
    /// <summary>llama-server's batch flags for a chat model, and --cache-reuse 256 so a prompt that only moved a chunk keeps
    /// its cached KV (harness-speed §4). 16K prompt on the audit machine: 1,585 → 2,463 tok/s.</summary>
    public static string[] ChatBatchArguments(bool gpu)=>["-b",BatchTokens.ToString(),"-ub",MicroBatchTokens(gpu).ToString(),"--cache-reuse","256"];
    /// <summary>The micro-batch the fixed 0.75 GiB working allowance was measured at; larger batches add to it.</summary>
    const int BaseMicroBatch=128;
    /// <summary>The vocabulary assumed when a GGUF does not list its tokens (a large modern one, so the estimate errs high).</summary>
    const double AssumedVocabulary=152064;
    /// <summary>The extra compute buffer of a GPU micro-batch over the one the base allowance covers: per token the logits
    /// (vocabulary × 4 bytes) and a few FP32 activations of the hidden size.</summary>
    public static double ComputeBufferBytes(double vocabulary,double hidden)=>(MicroBatchTokens(true)-BaseMicroBatch)*(vocabulary+hidden*8)*4;
    public static ModelMemoryProfile Read(LocalModel model,CancellationToken ct=default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if(!model.Launchable)return Unknown("This file has no managed serving adapter.");
            if(model.Format=="GGUF")
            {
                var profile = ReadGguf(model.Path,ct);
                if (model.Task == "Chat" && ModelProjector.Find(model.Path) is { } projector)
                {
                    long bytes = FileBytes(projector);
                    profile = profile with { ProjectorBytes = bytes, ReaderSees = ModelProjector.Reads(projector).Images, WorkspaceBytes = profile.WorkspaceBytes + bytes };
                }
                return profile;
            }
            using var config=ReadJson(Path.Combine(model.Path,"config.json"),1024*1024);
            var c=config.RootElement;var family=String(c,"model_type");
            if(family is "t5" or "bart" or "qwen3_moe" or "mixtral")return Unknown("Encoder-decoder and expert-model peaks need a runtime-specific estimate.");
            double weights=0;long headerBudget=HeaderLimit;
            string[] files;
            var index=Path.Combine(model.Path,"model.safetensors.index.json");
            if(File.Exists(index)) {using var doc=ReadJson(index,4*1024*1024);files=doc.RootElement.GetProperty("weight_map").EnumerateObject().Select(x=>x.Value.GetString()!).Distinct().Take(257).ToArray();}
            else files=["model.safetensors"];
            if(files.Length is 0 or >256)throw new InvalidDataException();
            const int floatBytes=2;
            foreach(var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if(file!=Path.GetFileName(file) || !file.EndsWith(".safetensors",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();
                using var input=File.OpenRead(Path.Combine(model.Path,file));using var reader=new BinaryReader(input);
                var size=reader.ReadUInt64();if(size==0 || size>(ulong)headerBudget || size>(ulong)Math.Max(0,input.Length-8))throw new InvalidDataException();
                headerBudget-=(long)size;using var doc=JsonDocument.Parse(reader.ReadBytes((int)size));
                foreach(var tensor in doc.RootElement.EnumerateObject())
                {
                    if(tensor.Name=="__metadata__")continue;
                    var t=tensor.Value;var shape=t.GetProperty("shape");double elements=1;
                    if(shape.GetArrayLength()>8)throw new InvalidDataException();
                    foreach(var dimension in shape.EnumerateArray()){var n=dimension.GetInt64();if(n<0 || n>1_000_000_000)throw new InvalidDataException();elements*=n;}
                    var dtype=String(t,"dtype");var offsets=t.GetProperty("data_offsets");var begin=offsets[0].GetInt64();var end=offsets[1].GetInt64();
                    if(begin<0 || end<begin || end>input.Length-8-(long)size || !double.IsFinite(elements))throw new InvalidDataException();
                    if(dtype is "F16" or "BF16" or "F32" or "F64")weights+=elements*floatBytes;
                    else if(dtype is "I64" or "I32" or "I16" or "I8" or "U8" or "U16" or "U32" or "U64" or "BOOL")weights+=end-begin;
                    else throw new InvalidDataException();
                }
            }
            if(weights<=0 || weights>1e15)throw new InvalidDataException();
            var layers=Number(c,"num_hidden_layers",Number(c,"n_layer"));var heads=Number(c,"num_attention_heads",Number(c,"n_head"));var hidden=Number(c,"hidden_size",Number(c,"n_embd"));
            var kvHeads=Number(c,"num_key_value_heads",heads);var headDim=Number(c,"head_dim",heads>0?hidden/heads:0);
            var positions=Number(c,"max_position_embeddings",Number(c,"n_positions"));bool positionsDeclared=positions>=64;int capacity=positionsDeclared?(int)Math.Min(positions,int.MaxValue):0;
            if(layers<=0 || layers>1000 || heads<=0 || heads>1024 || kvHeads<=0 || kvHeads>heads || headDim<=0 || headDim>8192 || hidden<=0 || hidden>1_000_000 || Number(c,"vocab_size")>1_000_000 || Number(c,"intermediate_size")>10_000_000 || new[]{layers,heads,kvHeads,headDim,hidden}.Any(x=>x!=Math.Floor(x)))return Unknown("Attention geometry is missing or outside the supported estimate.");
            var workspace=GiB*.75;
            if(ModelAdapters.IsQuantized(model))workspace+=Math.Max(hidden*Number(c,"intermediate_size",hidden*4)*4,GiB*.25);
            return new(weights,2*layers*kvHeads*headDim*2,workspace,capacity,"Tensor headers, FP16/BF16 activations and full-context KV cache"+(ModelAdapters.IsQuantized(model)?"; packed weights plus temporary dequantization":""),WorkspacePerToken:hidden*12+Number(c,"vocab_size")*4,ContextDeclared:positionsDeclared);
        }
        catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or OverflowException){return Unknown("Model metadata could not be read safely. Check files and compatibility; no fit claim is made.");}
    }
    static ModelMemoryProfile Unknown(string why)=>new(0,0,0,0,"",why,ContextDeclared:false);
    static JsonDocument ReadJson(string file,long max){using var stream=File.OpenRead(file);if(stream.Length>max)throw new InvalidDataException();return JsonDocument.Parse(stream);}
    static double Number(JsonElement value,string key,double fallback=0)=>value.TryGetProperty(key,out var n)&&n.ValueKind==JsonValueKind.Number&&n.TryGetDouble(out var d)&&double.IsFinite(d)&&d>=0?d:fallback;
    static string String(JsonElement value,string key)=>value.TryGetProperty(key,out var s)&&s.ValueKind==JsonValueKind.String?s.GetString()!:"";

    static ModelMemoryProfile ReadGguf(string file,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var header=GgufHeader.TryRead(file)??throw new InvalidDataException();
        return FromHeader(header,GgufHeader.AllTensors(file),SplitBytes(file,FileBytes(file)));
    }
    /// <summary>The estimate for a GGUF from its header, its tensors and its size, whether it is on this PC or not.</summary>
    public static ModelMemoryProfile FromHeader(GgufHeader header,GgufTensors? tensors,double bytes)=>
        Needs(header,tensors,bytes) with { Facts=ModelMemoryProfile.CurrentFacts, Numbers=tensors?.Numbers??0, LayerBits=tensors?.LayerBits??0 };
    static ModelMemoryProfile Needs(GgufHeader header,GgufTensors? tensors,double bytes)
    {
        var values=header.Values;
        var architecture=values.GetValueOrDefault("general.architecture") as string??"";
        bool contextDeclared=values.TryGetValue(architecture+".context_length",out var declared)&&declared is not string and not bool&&double.IsFinite(Convert.ToDouble(declared))&&Convert.ToDouble(declared)>=64;
        int capacity=contextDeclared?(int)Math.Clamp(Convert.ToDouble(declared),64,int.MaxValue):0;
        // The weights are still known when the context cost is not, so a lower bound can be compared with free memory.
        ModelMemoryProfile Unavailable(string why)=>Unknown(why) with {MaxContext=capacity,ContextDeclared=contextDeclared,WeightBytes=bytes};
        double N(string key,double fallback=0){var v=values.GetValueOrDefault(architecture+"."+key);if(v==null || v is string or bool or double[])return fallback;var n=Convert.ToDouble(v);return double.IsFinite(n)&&n>0?n:fallback;}
        var layers=N("block_count");var heads=N("attention.head_count");var kvHeads=N("attention.head_count_kv",heads);var hidden=N("embedding_length");
        var keyLength=N("attention.key_length",heads>0?hidden/heads:0);var valueLength=N("attention.value_length",keyLength);
        // The fixed allowance plus the larger compute buffer of the GPU micro-batch (ModelServing's -ub).
        var vocabulary=header.Vocabulary is {} listed?listed:N("vocab_size",AssumedVocabulary);
        var working=GiB*.75+ComputeBufferBytes(vocabulary,hidden);
        // run-fixes.md §3: these architectures keep their own, more exact formulas; any other is estimated from the header
        // fields it has. The list no longer decides whether a model can have more than 32K.
        bool exact=architecture is "qwen35" or "llama" or "qwen2" or "qwen3" or "gemma" or "gemma2" or "gemma3" or "phi2" or "phi3" or "mistral" or "gptneox" or "gpt2" or "qwen2moe" or "qwen3moe";
        var blocks = layers is >0 and <=1000 ? (int)layers : 0;
        bool experts = N("expert_count") > 1;
        // llama.cpp loads the prediction layers only when it is told to guess with them, so they are counted apart.
        ModelPrediction? prediction = null; double[] expertBytes = experts && tensors?.Experts.Sum() > 0 ? [.. Enumerable.Range(0, blocks).Select(tensors.Experts.ElementAtOrDefault)] : [];
        if (tensors != null && N("nextn_predict_layers") is > 0 and var ahead && ahead < blocks && ahead == Math.Floor(ahead))
        {
            int trunk = blocks - (int)ahead;
            // A file may leave them out altogether, whatever its header says: the list is as long as block_count either way.
            if (tensors.Predicts && tensors.Layers.Skip(trunk).Sum() is > 0 and var weight)
                prediction = new((int)ahead, weight, Enumerable.Range(trunk, (int)ahead).Sum(i => (values.GetValueOrDefault(architecture+".attention.head_count_kv") is double[] each ? each.ElementAtOrDefault(i) : kvHeads) * (keyLength + valueLength) * 2), hidden);
            else expertBytes = [.. expertBytes.Select((b, i) => i < trunk ? b : 0)];
            tensors = tensors with { Layers = [.. Enumerable.Range(0, Math.Max(blocks, tensors.Layers.Length)).Select(i => i >= trunk ? 0 : tensors.Layers.ElementAtOrDefault(i))] };
        }
        bool splits = N("loop.count") <= 1;
        // With the list of tensors the weights are known: the tables that stay in system memory apart, and each layer's own.
        ModelMemoryProfile Layout(ModelMemoryProfile p) => p.Unknown != null || tensors is not { Card: > 0 } ? p with { Blocks = blocks, Experts = experts, Splits = splits }
            : p with { Blocks = blocks, Experts = experts, Splits = splits, WeightBytes = tensors.Card, HostWeightBytes = tensors.Host, TiedBytes = tensors.Tied, LayerBytes = tensors.Layers.Length == blocks ? tensors.Layers : [], ExpertBytes = expertBytes, Prediction = prediction };
        if(!exact || values.ContainsKey(architecture+".attention.sliding_window_pattern") || values.ContainsKey(architecture+".attention.shared_kv_layers") ||
           values.GetValueOrDefault(architecture+".attention.head_count_kv") is double[] || values.ContainsKey(architecture+".attention.recurrent_layers"))
            return Layout(General(values,architecture,capacity,contextDeclared,bytes,working) ?? Unavailable("The GGUF header does not give the attention sizes, so context memory is measured when it starts."));
        if(layers<=0 || layers>1000 || kvHeads<=0 || kvHeads>1024 || keyLength<=0 || keyLength>8192 || valueLength<=0 || valueLength>8192)return Unavailable("GGUF attention metadata is insufficient for a fit estimate.");
        if(architecture=="qwen35")
        {
            // One request/slot. Include a second FP32 state allowance.
            var mtp=N("nextn_predict_layers");var trunk=layers-mtp;var interval=N("full_attention_interval");
            var state=N("ssm.state_size");var inner=N("ssm.inner_size");var groups=N("ssm.group_count");var kernel=N("ssm.conv_kernel");var rank=N("ssm.time_step_rank");
            var geometry=new[]{layers,mtp,trunk,interval,state,inner,groups,kernel,rank};
            if(geometry.Any(x=>x!=Math.Floor(x)) || mtp>8 || trunk<=0 || interval<1 || interval>trunk || state<=0 || state>4096 || inner<=0 || inner>1_000_000 || groups<=0 || groups>1024 || kernel<1 || kernel>64 || rank<=0 || rank>1024 || inner!=state*rank)return Unavailable("Qwen hybrid metadata is missing or outside the supported estimate.");
            var attention=Math.Floor(trunk/interval);var recurrent=trunk-attention;
            var stateBytes=recurrent*(state*inner+(kernel-1)*(inner+2*groups*state))*4*2;
            return Layout(new(bytes,(attention+mtp)*kvHeads*(keyLength+valueLength)*2,working+stateBytes,capacity,$"Qwen hybrid: {attention:0} full-attention + {recurrent:0} recurrent layers; {mtp:0} prediction blocks' context counted. FP16 KV + two FP32 recurrent-state allowances; one slot",ContextDeclared:contextDeclared));
        }
        return Layout(new(bytes,layers*kvHeads*(keyLength+valueLength)*2,working,capacity,$"GGUF file size, FP16 KV cache and the {BatchTokens}/{MicroBatchTokens(true)} prompt batch's compute buffer",ContextDeclared:contextDeclared));
    }
    /// <summary>run-fixes.md §3: the context memory of any architecture from the header fields it has: the layers, the KV
    /// heads (one number, or one per layer where 0 means no cache), the key and value lengths (or embedding length / heads),
    /// and the recurrent or SSM layers, which keep a fixed state and no per-token cache. Null when the fields are missing.</summary>
    internal static ModelMemoryProfile? General(IReadOnlyDictionary<string,object> values,string architecture,int capacity,bool contextDeclared,double weights,double working)
    {
        object? Raw(string key)=>values.GetValueOrDefault(architecture+"."+key);
        double N(string key,double fallback=0){var v=Raw(key);if(v==null || v is string or bool or double[])return fallback;var n=Convert.ToDouble(v,System.Globalization.CultureInfo.InvariantCulture);return double.IsFinite(n)&&n>0?n:fallback;}
        double[]? A(string key)=>Raw(key) as double[];
        var layers=N("block_count");
        if(layers<=0 || layers>1000 || layers!=Math.Floor(layers))return null;
        int count=(int)layers;
        var heads=N("attention.head_count");var hidden=N("embedding_length");
        var kvList=A("attention.head_count_kv");var kvOne=N("attention.head_count_kv",kvList==null?heads:0);
        var keyLength=N("attention.key_length",heads>0&&hidden>0?hidden/heads:0);var valueLength=N("attention.value_length",keyLength);
        bool ssm=N("ssm.state_size")>0 || N("ssm.inner_size")>0;
        var mtp=N("nextn_predict_layers");var interval=N("full_attention_interval");
        // llama.cpp unrolls the loop, but only global attention retains the entire context.
        if (architecture == "inkling2_loop" || A("attention.sliding_window_pattern") != null || Raw("loop.count") != null)
        {
            var mask = A("attention.sliding_window_pattern");
            bool loop = architecture == "inkling2_loop" || Raw("loop.count") != null;
            double begin = loop ? N("loop.start", Raw("loop.start") == null ? -1 : 0) : 0;
            double end = loop ? N("loop.end") : count, repeats = loop ? N("loop.count") : 1;
            if (kvList == null && kvOne > 0) kvList = Enumerable.Repeat(kvOne, count).ToArray();
            double shared = N("attention.shared_kv_layers");
            if (shared >= count || shared != Math.Floor(shared) || ssm) return null;
            double window = N("attention.sliding_window");
            double localKey = N("attention.key_length_swa", keyLength), localValue = N("attention.value_length_swa", valueLength);
            if (mask?.Length != count || kvList?.Length != count || begin < 0 || end <= begin || end > count ||
                repeats < 1 || repeats > 64 || window < 1 || window > int.MaxValue ||
                new[] { begin, end, repeats, window, keyLength, valueLength, localKey, localValue }.Any(n => n != Math.Floor(n)) ||
                new[] { keyLength, valueLength, localKey, localValue }.Any(n => n <= 0 || n > 8192)) return null;
            double globalBytes = 0, windowBytes = 0;
            for (int i = 0; i < count; i++)
            {
                double headsHere = kvList[i];
                if (headsHere is <= 0 or > 1024 || headsHere != Math.Floor(headsHere) || mask[i] is not (0 or 1)) return null;
                if (i >= count - shared) continue;
                double scale = 2 * headsHere * (i >= begin && i < end ? repeats : 1);
                if (mask[i] == 1) windowBytes += scale * (localKey + localValue);
                else globalBytes += scale * (keyLength + valueLength);
            }
            return new(weights, globalBytes, working + windowBytes * (window + MicroBatchTokens(true)), capacity,
                "Full and sliding-window KV caches, one slot", ContextDeclared: contextDeclared)
                { WindowBytes = windowBytes * (window + MicroBatchTokens(true)) };
        }
        if (kvList != null && (kvList.Length != count || kvList.Any(n => n < 0 || n > 1024 || n != Math.Floor(n)))) return null;
        var sharedCount = N("attention.shared_kv_layers");
        if (sharedCount >= count || sharedCount != Math.Floor(sharedCount)) return null;
        // Which layers keep a per-token cache.
        var cached=new bool[count];
        if (A("attention.recurrent_layers") is {} map && (map.Length != count || map.Any(n => n is not (0 or 1)))) return null;
        if(A("attention.recurrent_layers") is {} recurrentMap&&recurrentMap.Length==count)for(int i=0;i<count;i++)cached[i]=recurrentMap[i]==0;
        else if(ssm&&interval>=1&&mtp>=0&&mtp<count){int trunk=count-(int)mtp;for(int i=0;i<count;i++)cached[i]=i>=trunk || (i+1)%(int)interval==0;}
        else if(ssm&&kvList==null&&kvOne<=0){}
        else Array.Fill(cached,true);
        double Heads(int layer)=>kvList is {} list?(layer<list.Length?list[layer]:0):kvOne;
        int attention=0;double perToken=0;
        for(int i=0;i<count;i++)
        {
            if(i >= count-sharedCount || !cached[i] || Heads(i)<=0)continue;
            attention++;perToken+=Heads(i)*(keyLength+valueLength)*2;
        }
        if(attention>0&&(keyLength<=0 || keyLength>8192 || valueLength<=0 || valueLength>8192 || Enumerable.Range(0,count).Any(i=>cached[i]&&Heads(i)>1024)))return null;
        if(attention==0&&!ssm)return null;
        int recurrent=Enumerable.Range(0,count).Count(i=>!cached[i] || Heads(i)==0);
        double stateBytes=0;
        if(ssm&&recurrent>0)
        {
            var state=N("ssm.state_size");var inner=N("ssm.inner_size");var groups=N("ssm.group_count",1);var kernel=N("ssm.conv_kernel",4);
            if(state>0&&inner>0&&state<=4096&&inner<=1_000_000&&kernel<=64)stateBytes=recurrent*(state*inner+(kernel-1)*(inner+2*groups*state))*4*2;
        }
        return new(weights,perToken,working+stateBytes,capacity,
            $"Estimated from the GGUF header: {attention} layers with a per-token cache" + (recurrent>0?$", {recurrent} recurrent layers without one":"") + $". FP16 KV cache and the {BatchTokens}/{MicroBatchTokens(true)} prompt batch's compute buffer",
            ContextDeclared:contextDeclared);
    }
    /// <summary>The bytes of every part of a split GGUF ("-00001-of-00003"), or the one file's size. A Hugging Face cache
    /// keeps parts as links to blobs, so each part's size is its target's.</summary>
    static double SplitBytes(string file,long first)
    {
        var match=System.Text.RegularExpressions.Regex.Match(Path.GetFileName(file),@"^(?<stem>.+)-00001-of-(?<count>\d{5})\.gguf$",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if(!match.Success)return first;
        int count=int.Parse(match.Groups["count"].Value);double total=0;
        for(int part=1;part<=count;part++)
        {
            var path=Path.Combine(Path.GetDirectoryName(file)??"",$"{match.Groups["stem"].Value}-{part:00000}-of-{match.Groups["count"].Value}.gguf");
            if(!File.Exists(path))return first;
            total+=FileBytes(path);
        }
        return total;
    }
    /// <summary>A file's size, following a link to its target.</summary>
    internal static long FileBytes(string path)
    {
        var info=new FileInfo(path);
        try{if(info.LinkTarget!=null&&info.ResolveLinkTarget(true) is FileInfo target&&target.Exists)return target.Length;}
        catch(IOException){}
        return info.Length;
    }
    /// <summary>The weights where the model runs: a chip that shares the computer's memory, and the processor, hold the tables too.</summary>
    public static double WeightsAt(ModelMemoryProfile p,bool shared)=>p.OnProcessor?p.WeightBytes-p.TiedBytes+p.HostWeightBytes:p.WeightBytes+(shared?p.HostWeightBytes:0);
    public static ModelFit Assess(ModelMemoryProfile? profile,GpuSample? sample,int context,DateTimeOffset? now=null)
    {
        if(profile==null)return new("Estimate unavailable","Scan the library to read model metadata.");
        bool estimated=profile.Unknown==null;
        if(!estimated && profile.WeightBytes<=0)return new("Estimate unavailable",profile.Unknown!);
        var tokens=profile is {ContextDeclared:true,MaxContext:>0}?Math.Min(context,profile.MaxContext):context;var cache=profile.KvBytesPerToken*tokens;
        var workspace=profile.WorkspaceBytes+profile.WorkspacePerToken*tokens;
        bool shared=sample?.Adapters is [{Shared:true}];
        var weights=WeightsAt(profile,shared);
        double low=estimated?(weights+cache+workspace)/GiB:weights/GiB;
        // Weights added up from the file's list are known; a size taken for all of them is a guess.
        double high=estimated?(weights*(profile.LayerBytes.Length>0?1.02:1.12)+cache*1.15+workspace*1.5)/GiB:low;
        if (estimated && profile.PredictionBytes(tokens,false)/GiB is > 0 and var guessing) { low+=guessing; high+=guessing; }
        // llama.cpp's own figure replaces the estimate; the image reader is loaded beside it, and the prediction layers, which it can't be asked about.
        if (profile.Exact?.Bytes(profile.Plan,profile.OnProcessor,tokens,profile.Blocks,profile.WeightShare) is { } exact) { estimated=true; low=high=(exact+profile.PredictionBytes(tokens,true)+profile.ProjectorBytes+(shared?profile.Exact.HostBytes(profile.Plan,profile.OnProcessor,tokens):0))/GiB; }
        if (estimated && profile.History?.Range(tokens,low,high) is { } learned)
            (low,high) = learned;
        var range=estimated?$"Estimated {low:0.0}–{high:0.0} GiB at {tokens:N0} context tokens.":$"The weights alone are {low:0.0} GiB.";
        if(sample==null || sample.Error!=null || (now??DateTimeOffset.Now)-sample.At>TimeSpan.FromSeconds(15))return new(ModelFit.Waiting,range+" A fresh driver reading is needed.",low,high,Estimated:estimated);
        if(sample.Adapters.Length!=1)return new("Estimate unavailable",range+" There is no one graphics reading to compare with.",low,high,Estimated:estimated);
        var gpu=sample.Adapters[0];
        if(!gpu.FreeMiB.HasValue || !gpu.TotalMiB.HasValue || gpu.TotalMiB<=0 || gpu.FreeMiB<0 || gpu.FreeMiB>gpu.TotalMiB)return new("GPU memory unavailable",range+" The driver did not report usable free memory.",low,high,Estimated:estimated);
        double free=gpu.FreeMiB.Value/1024,reserve=Math.Max(.5,gpu.TotalMiB.Value/1024*.05);
        if(!estimated)
            return low>free
                ?new(ModelFit.TooLarge,$"{range} {free:0.0} GiB is free. {profile.Unknown}",low,high,free,reserve,false)
                :new(ModelFit.Unverified,$"{range} {profile.Unknown} Fit is checked when it starts.",low,high,free,reserve,false);
        string state=high+reserve<=free?ModelFit.Fits:low<=free?ModelFit.Tight:ModelFit.TooLarge;
        return new(state,$"{range} {free:0.0} GiB free. Suggested reserve {reserve:0.0} GiB.",low,high,free,reserve);
    }
}

public enum FitTone{Fits,Tight,TooLarge,Muted}

/// <summary>The context sizes offered for a model and the words shown for each fit, shared by the Library panel and the CLI.</summary>
public static class ModelLadder
{
    /// <summary>How long a load may take: five minutes, and one more for every 5 GiB, so a large model on a slow disk gets there.</summary>
    public static TimeSpan LoadLimit(long bytes)=>TimeSpan.FromMinutes(5+Math.Ceiling(Math.Max(0,bytes)/(5*1073741824d)));
    /// <summary>run-fixes.md §3: a start that fails for memory starts again at half the size, down to the coding floor:
    /// null at the floor or below.</summary>
    public static int? StepDown(int tokens){int floor=Mason.Code.ContextSizes.CodingFloor();return tokens>floor?Math.Max(floor,tokens/2):null;}
    /// <summary>Whether a start failed for memory (out-of-memory or failed to allocate in the runtime log, in Mason's words or llama.cpp's).</summary>
    public static bool OutOfMemory(string message)=>message.StartsWith("Not enough GPU memory",StringComparison.Ordinal) || System.Text.RegularExpressions.Regex.IsMatch(message,@"(?i)out of memory|failed to allocate|cudaMalloc failed|ErrorOutOfDeviceMemory");
    /// <summary>What a start that stepped down says: "Started at 64K: 128K did not fit in the graphics card's memory."</summary>
    public static string StartedNote(int started,int asked)=>$"Started at {Label(started)}: {Label(asked)} did not fit in the graphics card's memory.";
    /// <summary>The model's declared context, or null when its file declares none.</summary>
    public static int? Declared(ModelMemoryProfile? profile)=>profile is {ContextDeclared:true,MaxContext:>0}?profile.MaxContext:null;
    /// <summary>Every size the model offers (<see cref="Mason.Code.ContextSizes.Ladder"/>).</summary>
    public static int[] Steps(ModelMemoryProfile? profile)=>Mason.Code.ContextSizes.Ladder(Declared(profile));
    /// <summary>"16K", "128K", "1M" (<see cref="Mason.Code.ContextSizes.Label"/>).</summary>
    public static string Label(int tokens)=>Mason.Code.ContextSizes.Label(tokens);
    /// <summary>Reads 16384, 16k or 1m (<see cref="Mason.Code.ContextSizes.Parse"/>).</summary>
    public static int? Parse(string text)=>Mason.Code.ContextSizes.Parse(text);
    public static FitTone Tone(ModelFit fit)=>fit.State switch{ModelFit.Fits=>FitTone.Fits,ModelFit.Tight=>FitTone.Tight,ModelFit.TooLarge=>FitTone.TooLarge,_=>FitTone.Muted};
    /// <summary>The memory shown under a step: the low estimate, the weights as a lower bound, or a dash.</summary>
    public static string Memory(ModelFit fit)=>fit.LowGiB is not {} low?"— GiB":fit.Estimated?$"{low:0.0} GiB":$"{low:0.0}+ GiB";
    /// <summary>The fit card's one-line explanation.</summary>
    public static string Detail(ModelFit fit,int tokens,string architecture,bool cpu)
    {
        if(cpu)return "Runs from system RAM. Available RAM is not checked here, and CPU turns are much slower.";
        string label=Label(tokens),arch=architecture.Length>0?architecture:"this architecture";
        string range=fit.LowGiB.HasValue?$"{fit.LowGiB:0.0}–{fit.HighGiB:0.0} GiB at {label}":"";
        return fit.State switch
        {
            ModelFit.Fits=>$"{range} · {fit.SpareGiB:0.0} GiB kept spare. An estimate, not a guarantee.",
            ModelFit.Tight=>$"{range} · other apps could push it over. Try a smaller context or close apps using the GPU.",
            ModelFit.TooLarge when fit.Estimated=>$"{range} · more than the {fit.FreeGiB:0.0} GiB free.",
            ModelFit.TooLarge=>$"The weights alone are {fit.LowGiB:0.0} GiB and {fit.FreeGiB:0.0} GiB is free. Context memory for {arch} is not estimated yet.",
            ModelFit.Unverified=>$"The weights are {fit.LowGiB:0.0} GiB. Context memory for {arch} is not estimated, so fit is checked when it starts.",
            _=>fit.Detail
        };
    }
    /// <summary>"RTX 4070 · 8.2 GiB free", from the one adapter Assess compares against.</summary>
    public static string Device(GpuSample? sample)
    {
        if(sample is not {Error:null,Adapters.Length:1})return "GPU memory unavailable";
        var gpu=sample.Adapters[0];
        return gpu.FreeMiB is {} free?$"{Short(gpu.Name)} · {free/1024:0.0} GiB free":Short(gpu.Name);
    }
    /// <summary>The quantisation in a GGUF file name, such as Q4_K_M, IQ4_XS or UD-Q4_K_XL.</summary>
    public static string? Quant(LocalModel model)
    {
        var match=System.Text.RegularExpressions.Regex.Match(Path.GetFileNameWithoutExtension(model.Path),@"(?<![A-Za-z0-9])((UD-)?(IQ\d_[A-Z0-9_]+|Q\d(_[A-Z0-9]+)*)|BF16|F16|F32)(?![A-Za-z0-9])",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success?match.Value.ToUpperInvariant():null;
    }
    /// <summary>The quant label (from the file name, else general.file_type) and bits per weight (bytes of every shard × 8 /
    /// general.parameter_count). A model scanned before these were kept has its header read once (bounded, cached).</summary>
    public static (string? Quant,double? Bits) Precision(LocalModel model)
    {
        if(model.Format!="GGUF")return (Quant(model),null);
        var (type,parameters)=model.FileType!=null||model.Parameters!=null?(model.FileType,model.Parameters)
            :GgufHeader.TryRead(model.Path) is {} h?(h.FileType,h.Parameters):(null,null);
        return (Quant(model)??type,GgufHeader.BitsPerWeight(model.Bytes,parameters));
    }
    /// <summary>"IQ1_S · 1.6 bits/weight", "Q4_K_M" when the parameter count is unknown, or null.</summary>
    public static string? QuantLabel(LocalModel model)=>QuantLabel(Precision(model));
    public static string? QuantLabel((string? Quant,double? Bits) precision)
    {
        var parts=new[]{precision.Quant,precision.Bits is {} bits?bits.ToString("0.0",System.Globalization.CultureInfo.InvariantCulture)+" bits/weight":null}.Where(x=>!string.IsNullOrEmpty(x)).ToArray();
        return parts.Length==0?null:string.Join(" · ",parts);
    }
    /// <summary>The Hugging Face repository a local file came from: a Mason download record or the hub cache folder name.</summary>
    public static string? Repository(LocalModel model)
    {
        if(System.Text.RegularExpressions.Regex.IsMatch(model.Source,@"^[\w.-]+/[\w.-]+$"))return model.Source;
        var cache=System.Text.RegularExpressions.Regex.Match(model.Path,@"models--(?<org>[^\\/]+?)--(?<name>[^\\/]+)");
        return cache.Success?cache.Groups["org"].Value+"/"+cache.Groups["name"].Value:null;
    }
    /// <summary>"NVIDIA GeForce RTX 4070 Laptop GPU" → "RTX 4070 Laptop" (<see cref="EngineDevices.ShortName"/>).</summary>
    public static string Short(string name)=>EngineDevices.ShortName(name);
}
