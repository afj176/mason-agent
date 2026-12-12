using System.Text;
using System.Text.Json;

namespace Mason;

/// GGUF single-slot settings. Layers = -1 requests the runtime's full offload.
public sealed record CachePlan(string Kv = "f16", int Layers = -1)
{
    public static readonly string[] Formats = ["f16", "q8_0", "q4_0"];
    public void Validate(int blocks)
    {
        if (!Formats.Contains(Kv) || Layers != -1 && (Layers < 1 || Layers > blocks))
            throw new ArgumentException("Use --kv f16, q8_0 or q4_0 and --gpu-layers between 1 and the model's block count.");
    }
    public static CachePlan Parse(string? kv, string? layers, CachePlan? saved, int blocks)
    {
        var plan = new CachePlan(kv ?? saved?.Kv ?? "f16", layers == null ? saved?.Layers ?? -1 :
            int.TryParse(layers, out int n) && n > 0 ? n : throw new ArgumentException("Choose a positive GPU layer count."));
        plan.Validate(blocks);
        return plan;
    }
    public string[] Arguments => Kv == "f16" ? [] : ["-ctk", Kv, "-ctv", Kv, "-fa", "on"];
    public ModelMemoryProfile Apply(ModelMemoryProfile p)
    {
        Validate(p.Blocks);
        // 32 values plus one FP16 scale per quantization block. Keep the compute and projector allocations intact.
        double scale = Kv switch { "q8_0" => 34d/64, "q4_0" => 18d/64, _ => 1 };
        double share = Layers < 0 ? 1 : (double)Layers / p.Blocks;
        return p with { WeightBytes = p.WeightBytes * share, KvBytesPerToken = p.KvBytesPerToken * scale * share,
            WorkspaceBytes = p.WorkspaceBytes + p.WindowBytes * (share * scale - 1) };
    }
    public string Explain(ModelMemoryProfile p)
    {
        var layers = Layers < 0 ? "all layers" : $"{Layers}/{p.Blocks} layers, about {p.WeightBytes*(1d-(double)Layers/p.Blocks)/(1L<<30):0.0} GiB weights in RAM";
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
    public static string Device(GpuSample? sample) => sample is {Error:null, Adapters.Length:1} && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES"))
        ? $"{sample.Adapters[0].Id}|{sample.Adapters[0].Name}|{sample.Adapters[0].TotalMiB}" : "";
    public void Save(int tokens, double? gib)
    {
        try
        {
            starts.Add(new(tokens, gib is >0 and <65536 ? gib.Value : 0, Now));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, JsonSerializer.Serialize(starts.TakeLast(24)));
            File.Move(tmp,path,true);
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

public sealed record ModelLaunchOptions(int ContextTokens=2048)
{
    public CachePlan Cache { get; init; } = new();
    /// <summary>Optional GGUF draft model for speculative decoding (faster agent turns).</summary>
    public string? DraftPath {get;init;}
    /// <summary>Optional GGUF LoRA adapter applied on top of the base weights.</summary>
    public string? LoraPath {get;init;}
    /// <summary>Whether the model may think before answering (llama-server --reasoning auto) or not (off).</summary>
    public bool Thinking {get;init;}=true;
    /// <summary>With <see cref="Thinking"/>: the server keeps reasoning available and each request says whether to use
    /// it — on for Mason's planning requests, off for tool-call steps (chat_template_kwargs.enable_thinking).</summary>
    public bool PlanningOnly {get;init;}
    [System.Text.Json.Serialization.JsonIgnore] public ThinkingMode Mode=>!Thinking?ThinkingMode.Off:PlanningOnly?ThinkingMode.Planning:ThinkingMode.On;
    public ModelLaunchOptions With(ThinkingMode mode)=>this with{Thinking=mode!=ThinkingMode.Off,PlanningOnly=mode==ThinkingMode.Planning};
    public void Validate()
    {
        if(ContextTokens < 64)throw new ArgumentException("Choose a whole context window of at least 64 tokens, within the model's declared capacity.");
        foreach(var path in new[]{DraftPath,LoraPath})if(path!=null&&(!Path.IsPathFullyQualified(path)||!File.Exists(path)||!path.EndsWith(".gguf",StringComparison.OrdinalIgnoreCase)))throw new ArgumentException("Draft models and adapters must be local GGUF files.");
    }
}
/// <summary>The In use Thinking select: Off, On for planning only, On.</summary>
public enum ThinkingMode { Off, Planning, On }
/// <summary>Each model's Thinking choice, kept in model-thinking.json under the data folder (keyed by the model's full
/// path) and shared by the app and the CLI. A model with no choice saved thinks (On), as before.</summary>
public static class ModelThinking
{
    static string File(string dataRoot) => Path.Combine(dataRoot, "model-thinking.json");
    static Dictionary<string, string> Load(string dataRoot)
    {
        try { return System.IO.File.Exists(File(dataRoot)) ? new(JsonSerializer.Deserialize<Dictionary<string, string>>(System.IO.File.ReadAllText(File(dataRoot))) ?? [], StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(StringComparer.OrdinalIgnoreCase); }
    }
    public static ThinkingMode Read(string dataRoot, string modelPath) =>
        Load(dataRoot).TryGetValue(Path.GetFullPath(modelPath), out var saved) && Parse(saved) is { } mode ? mode : ThinkingMode.On;
    public static void Save(string dataRoot, string modelPath, ThinkingMode mode)
    {
        var all = Load(dataRoot); all[Path.GetFullPath(modelPath)] = Key(mode);
        Directory.CreateDirectory(dataRoot);
        var temporary = File(dataRoot) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { System.IO.File.WriteAllText(temporary, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true })); System.IO.File.Move(temporary, File(dataRoot), true); }
        finally { if (System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary); }
    }
    /// <summary>The CLI and file words: off, planning, on.</summary>
    public static string Key(ThinkingMode mode) => mode switch { ThinkingMode.Off => "off", ThinkingMode.Planning => "planning", _ => "on" };
    public static ThinkingMode? Parse(string text) => text.Trim().ToLowerInvariant() switch { "off" => ThinkingMode.Off, "planning" or "plan" or "planning only" => ThinkingMode.Planning, "on" => ThinkingMode.On, _ => null };
}
public sealed record LaunchPreset(int Context, bool Gpu, CachePlan? Cache = null)
{
    static string FilePath(string home, string model) => Path.Combine(home,"model-setups",Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(model).ToUpperInvariant())))+".json");
    public static LaunchPreset? Read(string home, string model)
    {
        try { var path=FilePath(home,model);return File.Exists(path)?JsonSerializer.Deserialize<LaunchPreset>(File.ReadAllText(path)):null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    public static void Save(string home, string model, int context, bool gpu, CachePlan? cache = null)
    {
        var path=FilePath(home,model);
        var temp=path+"."+Guid.NewGuid().ToString("N");
        try { Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(temp,JsonSerializer.Serialize(new LaunchPreset(context,gpu,cache)));File.Move(temp,path,true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(e); }
    }
}
public sealed record ModelMemoryProfile(double WeightBytes,double KvBytesPerToken,double WorkspaceBytes,int MaxContext,string Basis,string? Unknown=null,double WorkspacePerToken=0,bool ContextDeclared=true)
{
    public int Blocks { get; init; }
    public double WindowBytes { get; init; }
    public double ProjectorBytes { get; init; }
    public bool Experts { get; init; }
    public FitHistory? History { get; init; }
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
    const long HeaderLimit=16*1024*1024;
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
                    profile = profile with { ProjectorBytes = bytes, WorkspaceBytes = profile.WorkspaceBytes + bytes };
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
            int capacity=(int)Math.Clamp(Number(c,"max_position_embeddings",Number(c,"n_positions",4096)),64,int.MaxValue);
            if(layers<=0 || layers>1000 || heads<=0 || heads>1024 || kvHeads<=0 || kvHeads>heads || headDim<=0 || headDim>8192 || hidden<=0 || hidden>1_000_000 || Number(c,"vocab_size")>1_000_000 || Number(c,"intermediate_size")>10_000_000 || new[]{layers,heads,kvHeads,headDim,hidden}.Any(x=>x!=Math.Floor(x)))return Unknown("Attention geometry is missing or outside the supported estimate.");
            var workspace=GiB*.75;
            if(ModelAdapters.IsQuantized(model))workspace+=Math.Max(hidden*Number(c,"intermediate_size",hidden*4)*4,GiB*.25);
            return new(weights,2*layers*kvHeads*headDim*2,workspace,capacity,"Tensor headers, FP16/BF16 activations and full-context KV cache"+(ModelAdapters.IsQuantized(model)?"; packed weights plus temporary dequantization":""),WorkspacePerToken:hidden*12+Number(c,"vocab_size")*4);
        }
        catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or OverflowException){return Unknown("Model metadata could not be read safely. Check files and compatibility; no fit claim is made.");}
    }
    static ModelMemoryProfile Unknown(string why)=>new(0,0,0,4096,"",why,ContextDeclared:false);
    static JsonDocument ReadJson(string file,long max){using var stream=File.OpenRead(file);if(stream.Length>max)throw new InvalidDataException();return JsonDocument.Parse(stream);}
    static double Number(JsonElement value,string key,double fallback=0)=>value.TryGetProperty(key,out var n)&&n.ValueKind==JsonValueKind.Number&&n.TryGetDouble(out var d)&&double.IsFinite(d)&&d>=0?d:fallback;
    static string String(JsonElement value,string key)=>value.TryGetProperty(key,out var s)&&s.ValueKind==JsonValueKind.String?s.GetString()!:"";

    static ModelMemoryProfile ReadGguf(string file,CancellationToken ct)
    {
        using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,1<<16);using var reader=new BinaryReader(input,Encoding.UTF8);long length=input.Length;
        if(reader.ReadUInt32()!=0x46554747 || reader.ReadUInt32() is not (2 or 3))throw new InvalidDataException();
        var tensors=reader.ReadUInt64();var count=reader.ReadUInt64();if(tensors==0 || tensors>200_000 || count>100_000)throw new InvalidDataException();
        var values=new Dictionary<string,object>();
        void Bound(){ct.ThrowIfCancellationRequested();if(input.Position>HeaderLimit || input.Position>length)throw new InvalidDataException();}
        string Text(bool keep){Bound();var size=reader.ReadUInt64();if(size>(ulong)Math.Min(HeaderLimit,length-input.Position))throw new InvalidDataException();if(keep&&size<=1024)return Encoding.UTF8.GetString(reader.ReadBytes((int)size));input.Seek((long)size,SeekOrigin.Current);Bound();return "";}
        object? Value(uint type,bool keep)
        {
            Bound();if(type==8)return Text(keep);
            if(type==9)
            {
                var element=reader.ReadUInt32();var length=reader.ReadUInt64();if(element==9 || length>1_000_000)throw new InvalidDataException();
                // A short array of numbers or flags (per-layer KV heads, which layers are recurrent) is kept as numbers.
                bool numbers=keep&&length<=4096&&element is not 8;var kept=numbers?new double[length]:null;
                for(ulong j=0;j<length;j++){var item=Value(element,false);if(kept!=null)kept[j]=item is bool flag?(flag?1:0):Convert.ToDouble(item,System.Globalization.CultureInfo.InvariantCulture);}
                return kept;
            }
            object v=type switch{0=>reader.ReadByte(),1=>reader.ReadSByte(),2=>reader.ReadUInt16(),3=>reader.ReadInt16(),4=>reader.ReadUInt32(),5=>reader.ReadInt32(),6=>reader.ReadSingle(),7=>reader.ReadBoolean(),10=>reader.ReadUInt64(),11=>reader.ReadInt64(),12=>reader.ReadDouble(),_=>throw new InvalidDataException()};Bound();return v;
        }
        for(ulong i=0;i<count;i++){var key=Text(true);var type=reader.ReadUInt32();var keep=key=="general.architecture" || key.EndsWith(".block_count") || key.EndsWith(".embedding_length") || key.Contains(".attention.head_count") || key.EndsWith(".attention.key_length") || key.EndsWith(".attention.value_length") || key.EndsWith(".context_length") || key.Contains(".ssm.") || key.EndsWith(".full_attention_interval") || key.EndsWith(".nextn_predict_layers") || key.EndsWith(".attention.recurrent_layers") || key.EndsWith(".vocab_size") || key.Contains(".attention.sliding_window") || key.EndsWith("_length_swa") || key.Contains(".loop.") || key.EndsWith(".expert_count") || key.EndsWith(".attention.shared_kv_layers");
            // The token list is skipped, but its length is the vocabulary (the logits part of the compute buffer).
            if(key=="tokenizer.ggml.tokens"&&type==9){var start=input.Position;reader.ReadUInt32();var tokens=reader.ReadUInt64();input.Position=start;if(tokens is >0 and <=10_000_000)values["vocabulary"]=(double)tokens;}
            var value=Value(type,keep);if(keep)values[key]=value??"unsupported array";}
        var architecture=values.GetValueOrDefault("general.architecture") as string??"";
        bool contextDeclared=values.TryGetValue(architecture+".context_length",out var declared)&&declared is not string and not bool&&double.IsFinite(Convert.ToDouble(declared))&&Convert.ToDouble(declared)>=64;
        int capacity=contextDeclared?(int)Math.Clamp(Convert.ToDouble(declared),64,int.MaxValue):4096;
        // The weights are still known when the context cost is not, so a lower bound can be compared with free memory.
        ModelMemoryProfile Unavailable(string why)=>Unknown(why) with {MaxContext=capacity,ContextDeclared=contextDeclared,WeightBytes=SplitBytes(file,input.Length)};
        double N(string key,double fallback=0){var v=values.GetValueOrDefault(architecture+"."+key);if(v==null || v is string or bool or double[])return fallback;var n=Convert.ToDouble(v);return double.IsFinite(n)&&n>0?n:fallback;}
        var layers=N("block_count");var heads=N("attention.head_count");var kvHeads=N("attention.head_count_kv",heads);var hidden=N("embedding_length");
        var keyLength=N("attention.key_length",heads>0?hidden/heads:0);var valueLength=N("attention.value_length",keyLength);
        // The fixed allowance plus the larger compute buffer of the GPU micro-batch (ModelServing's -ub).
        var vocabulary=values.GetValueOrDefault("vocabulary") is double listed?listed:N("vocab_size",AssumedVocabulary);
        var working=GiB*.75+ComputeBufferBytes(vocabulary,hidden);
        // run-fixes.md §3: these architectures keep their own, more exact formulas; any other is estimated from the header
        // fields it has. The list no longer decides whether a model can have more than 32K.
        bool exact=architecture is "qwen35" or "llama" or "qwen2" or "qwen3" or "gemma" or "gemma2" or "gemma3" or "phi2" or "phi3" or "mistral" or "gptneox" or "gpt2" or "qwen2moe" or "qwen3moe";
        var blocks = layers is >0 and <=1000 ? (int)layers : 0;
        bool experts = N("expert_count") > 1;
        ModelMemoryProfile Layout(ModelMemoryProfile p) => p with { Blocks = blocks, Experts = experts };
        if(!exact || values.ContainsKey(architecture+".attention.sliding_window_pattern") || values.ContainsKey(architecture+".attention.shared_kv_layers") ||
           values.GetValueOrDefault(architecture+".attention.head_count_kv") is double[] || values.ContainsKey(architecture+".attention.recurrent_layers"))
            return Layout(General(values,architecture,capacity,contextDeclared,SplitBytes(file,input.Length),working) ?? Unavailable("The GGUF header does not give the attention sizes, so context memory is measured when it starts."));
        if(layers<=0 || layers>1000 || kvHeads<=0 || kvHeads>1024 || keyLength<=0 || keyLength>8192 || valueLength<=0 || valueLength>8192)return Unavailable("GGUF attention metadata is insufficient for a fit estimate.");
        if(architecture=="qwen35")
        {
            // One request/slot, no speculative decoder. Include a second FP32 state allowance.
            var mtp=N("nextn_predict_layers");var trunk=layers-mtp;var interval=N("full_attention_interval");
            var state=N("ssm.state_size");var inner=N("ssm.inner_size");var groups=N("ssm.group_count");var kernel=N("ssm.conv_kernel");var rank=N("ssm.time_step_rank");
            var geometry=new[]{layers,mtp,trunk,interval,state,inner,groups,kernel,rank};
            if(geometry.Any(x=>x!=Math.Floor(x)) || mtp>8 || trunk<=0 || interval<1 || interval>trunk || state<=0 || state>4096 || inner<=0 || inner>1_000_000 || groups<=0 || groups>1024 || kernel<1 || kernel>64 || rank<=0 || rank>1024 || inner!=state*rank)return Unavailable("Qwen hybrid metadata is missing or outside the supported estimate.");
            var attention=Math.Floor(trunk/interval);var recurrent=trunk-attention;
            var stateBytes=recurrent*(state*inner+(kernel-1)*(inner+2*groups*state))*4*2;
            return Layout(new(SplitBytes(file,input.Length),(attention+mtp)*kvHeads*(keyLength+valueLength)*2,working+stateBytes,capacity,$"Qwen hybrid: {attention:0} full-attention + {recurrent:0} recurrent layers; {mtp:0} optional prediction blocks budgeted conservatively. FP16 KV + two FP32 recurrent-state allowances; one slot, no speculative decoding",ContextDeclared:contextDeclared));
        }
        return Layout(new(SplitBytes(file,input.Length),layers*kvHeads*(keyLength+valueLength)*2,working,capacity,$"GGUF file size, FP16 KV cache and the {BatchTokens}/{MicroBatchTokens(true)} prompt batch's compute buffer",ContextDeclared:contextDeclared));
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
                repeats < 1 || repeats > 64 || window < 1 || window > 1048576 ||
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
    public static ModelFit Assess(ModelMemoryProfile? profile,GpuSample? sample,int context,DateTimeOffset? now=null)
    {
        if(profile==null)return new("Estimate unavailable","Scan the library to read model metadata.");
        bool estimated=profile.Unknown==null;
        if(!estimated && profile.WeightBytes<=0)return new("Estimate unavailable",profile.Unknown!);
        var tokens=Math.Min(context,profile.MaxContext);var cache=profile.KvBytesPerToken*tokens;
        var workspace=profile.WorkspaceBytes+profile.WorkspacePerToken*tokens;
        double low=estimated?(profile.WeightBytes+cache+workspace)/GiB:profile.WeightBytes/GiB;
        double high=estimated?(profile.WeightBytes*1.12+cache*1.15+workspace*1.5)/GiB:low;
        if (estimated && profile.History?.Range(tokens,low,high) is { } learned)
            (low,high) = learned;
        var range=estimated?$"Estimated {low:0.0}–{high:0.0} GiB at {tokens:N0} context tokens.":$"The weights alone are {low:0.0} GiB.";
        if(sample==null || sample.Error!=null || (now??DateTimeOffset.Now)-sample.At>TimeSpan.FromSeconds(15))return new(ModelFit.Waiting,range+" A fresh driver reading is needed.",low,high,Estimated:estimated);
        if(sample.Adapters.Length!=1 || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES")))return new("Estimate unavailable",range+" GPU mapping is ambiguous; capacity is never pooled across adapters.",low,high,Estimated:estimated);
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
    /// <summary>The suggested start (B5, harness-speed §4): the largest ladder step that likely fits, up to the model's
    /// declared maximum and at most <see cref="ModelLadder.SuggestedMax"/>; the agent needs at least 16K. A size the model
    /// already ran at counts by what happened there (<paramref name="record"/>). Smaller sizes are "too small for the
    /// agent" unless the record shows a run there that did not run out of room. The user's own choice always wins.</summary>
    public static (bool Gpu,int Context,string Text) Recommend(ModelMemoryProfile? profile,GpuSample? sample,Mason.Code.ModelRecord? record=null)
    {
        var steps=ModelLadder.Steps(profile);
        var assessments = steps.ToDictionary(t => t, t => Assess(profile, sample, t).State);
        bool? Fits(int tokens)=>assessments[tokens] switch{ModelFit.Fits=>true,ModelFit.Tight or ModelFit.TooLarge=>false,_=>null};
        var (pick,known)=ModelLadder.Suggest(steps,Fits,record,measured:profile is {Unknown:not null,WeightBytes:>0}, exceedsMemory:t=>assessments[t]==ModelFit.TooLarge || profile?.History != null && assessments[t]==ModelFit.Tight);
        if(pick is {} tokens&&known)return (true,tokens,$"Suggested: {ModelLadder.Label(tokens)} on GPU · largest likely fit");
        // No size of at least 16K is known to fit on the GPU.
        int floor=pick??steps.Where(t=>t>=Mason.Code.ModelRecords.AgentMinimumContext).DefaultIfEmpty(steps[^1]).First();
        string small=floor<Mason.Code.ModelRecords.AgentMinimumContext&&!Mason.Code.ContextAdvice.Usable(floor,record)?" · "+Mason.Code.ContextAdvice.TooSmall:"";
        var fit=Assess(profile,sample,floor);
        if(fit.State==ModelFit.TooLarge)return (false,floor,(fit.Estimated?"Suggested: CPU · GPU headroom is limited":"Suggested: CPU · weights exceed free memory")+small);
        if(fit.State==ModelFit.Tight)return (false,floor,"Suggested: CPU · GPU headroom is limited"+small);
        if(pick==null && floor>=Mason.Code.ModelRecords.AgentMinimumContext)
            return (false,floor,"No reliable GPU context in the run history. Review the model or try CPU.");
        if(fit.State==ModelFit.Fits)return (true,floor,$"Suggested: {ModelLadder.Label(floor)} on GPU · likely fits"+small);
        return (true,floor,$"Suggested starting point: GPU · {ModelLadder.Label(floor)} · {Mason.Code.ContextAdvice.MeasuredWhenStarted}"+small);
    }
}

public enum FitTone{Fits,Tight,TooLarge,Muted}

/// <summary>The context sizes offered for a model and the words shown for each fit, shared by the Library panel and the CLI.</summary>
public static class ModelLadder
{
    static readonly int[] Candidates=[2048,4096,8192,16384,32768,65536,131072,262144];
    /// <summary>The largest context Mason suggests by itself (harness-speed §4). A larger one is the user's choice.</summary>
    public const int SuggestedMax=131072;
    /// <summary>The size to suggest: the largest usable size up to <see cref="SuggestedMax"/> that fits (<paramref name="fits"/>
    /// null: unknown). A recorded start at a size counts as fitting, a recorded failure to start as not fitting. When nothing
    /// is known to fit, the smallest size the agent can use, to be measured when started.</summary>
    public static (int? Tokens,bool Known) Suggest(IReadOnlyList<int> sizes,Func<int,bool?> fits,Mason.Code.ModelRecord? record=null,bool measured=false,Func<int,bool>? exceedsMemory=null)
        => Mason.Code.ContextAdvice.Suggest(sizes,fits,record,measured,exceedsMemory);
    /// <summary>run-fixes.md §3: a start that fails for memory starts again at half the size, down to this.</summary>
    public const int StepDownFloor=32768;
    /// <summary>The size to try after a start at <paramref name="tokens"/> ran out of memory: half, at least 32K; null at 32K or below.</summary>
    public static int? StepDown(int tokens)=>tokens>StepDownFloor?Math.Max(StepDownFloor,tokens/2):null;
    /// <summary>Whether a start failed for memory (out-of-memory or failed to allocate in the runtime log, in Mason's words or llama.cpp's).</summary>
    public static bool OutOfMemory(string message)=>message.StartsWith("Not enough GPU memory",StringComparison.Ordinal) || System.Text.RegularExpressions.Regex.IsMatch(message,@"(?i)out of memory|failed to allocate|cudaMalloc failed|ErrorOutOfDeviceMemory");
    /// <summary>What a start that stepped down says: "Started at 64K: 128K did not fit in the graphics card's memory."</summary>
    public static string StartedNote(int started,int asked)=>$"Started at {Label(started)}: {Label(asked)} did not fit in the graphics card's memory.";
    /// <summary>Up to six context sizes: powers of two up to the declared capacity (32K when none is declared), plus the capacity itself when it is not one of them.</summary>
    public static int[] Steps(ModelMemoryProfile? profile)
    {
        bool declared=profile is {ContextDeclared:true};
        int max=declared?profile!.MaxContext:32768;
        var steps=Candidates.Where(c=>c<=max).ToList();
        if(steps.Count==0)steps.Add(Math.Max(64,max));
        else if(declared&&max>steps[^1])steps.Add(max);
        return steps.Skip(Math.Max(0,steps.Count-6)).ToArray();
    }
    /// <summary>"16K" for 16,384; a capacity in whole thousands reads in thousands, so 128,000 is "128K" (not 125K).</summary>
    public static string Label(int tokens)=>tokens<1000?tokens.ToString():tokens%1000==0?$"{tokens/1000}K":$"{Math.Round(tokens/1024.0):0}K";
    /// <summary>Reads 16384, 16k or 16K. Returns null for anything else.</summary>
    public static int? Parse(string text)
    {
        text=text.Trim();
        if(text.EndsWith("k",StringComparison.OrdinalIgnoreCase)&&int.TryParse(text[..^1],out var k)&&k>0&&k<=1024)return k*1024;
        return int.TryParse(text,out var n)&&n>=512?n:null;
    }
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
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,(string? Type,long? Parameters)> Headers=new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The quant label (from the file name, else general.file_type) and bits per weight (bytes of every shard × 8 /
    /// general.parameter_count). A model scanned before these were kept has its header read once (bounded, cached).</summary>
    public static (string? Quant,double? Bits) Precision(LocalModel model)
    {
        if(model.Format!="GGUF")return (Quant(model),null);
        var (type,parameters)=model.FileType!=null||model.Parameters!=null?(model.FileType,model.Parameters)
            :Headers.GetOrAdd(model.Path+"|"+model.Bytes,_=>GgufHeader.TryRead(model.Path) is {} h?(h.FileType,h.Parameters):(null,null));
        return (Quant(model)??type,GgufHeader.BitsPerWeight(model.Bytes,parameters));
    }
    /// <summary>Below this many bits per weight the file is very low precision (a property of the file, not the family).</summary>
    public const double LowPrecisionBits=3.0;
    public const string LowPrecisionNote="Very low precision: coding tool calls are often unreliable.";
    /// <summary>"IQ1_S · 1.6 bits/weight", "Q4_K_M" when the parameter count is unknown, or null.</summary>
    public static string? QuantLabel(LocalModel model)=>QuantLabel(Precision(model));
    public static string? QuantLabel((string? Quant,double? Bits) precision)
    {
        var parts=new[]{precision.Quant,precision.Bits is {} bits?bits.ToString("0.0",System.Globalization.CultureInfo.InvariantCulture)+" bits/weight":null}.Where(x=>!string.IsNullOrEmpty(x)).ToArray();
        return parts.Length==0?null:string.Join(" · ",parts);
    }
    /// <summary><see cref="LowPrecisionNote"/> below <see cref="LowPrecisionBits"/>, else null.</summary>
    public static string? PrecisionWarning(LocalModel model)=>Precision(model).Bits is < LowPrecisionBits?LowPrecisionNote:null;
    /// <summary>The Hugging Face repository a local file came from: a Mason download record or the hub cache folder name.</summary>
    public static string? Repository(LocalModel model)
    {
        if(System.Text.RegularExpressions.Regex.IsMatch(model.Source,@"^[\w.-]+/[\w.-]+$"))return model.Source;
        var cache=System.Text.RegularExpressions.Regex.Match(model.Path,@"models--(?<org>[^\\/]+?)--(?<name>[^\\/]+)");
        return cache.Success?cache.Groups["org"].Value+"/"+cache.Groups["name"].Value:null;
    }
    /// <summary>"NVIDIA GeForce RTX 4070 Laptop GPU" → "RTX 4070 Laptop GPU".</summary>
    public static string Short(string name)=>System.Text.RegularExpressions.Regex.Replace(name,@"^(NVIDIA\s+)?(GeForce\s+)?","",System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
}
