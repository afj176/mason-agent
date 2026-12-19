using System.Net;
using System.Net.Sockets;

namespace Mason;
/// <summary>The model a ModelServing is starting right now, for the title-bar chip: its stage and, when the log gives
/// one, its load percent.</summary>
public sealed record ModelStartState(LocalModel Model, ModelStartupPhase Phase, int? Percent);
/// <summary>The last start that failed, kept for the chip's "Couldn't load" and its "Why?".</summary>
public sealed record ModelStartFailure(LocalModel Model, string Reason, string? Architecture, string? Log);

public sealed class ModelCudaUnavailableException(string message) : InvalidOperationException(message) { }

public sealed record ServedModel(Guid Id, LocalModel Model, AiEndpointProfile Profile, IModelHost Owner, string Log, ModelLaunchOptions? Options=null)
{
    /// <summary>run-fixes.md §3: "Started at 64K: 128K did not fit in the graphics card's memory." when the start stepped down; else null.</summary>
    public string? StartNote { get; init; }
    public bool OnGpu { get; init; } = true;
    /// <summary>The graphics memory it took, measured while it loaded. Null when there was no reading.</summary>
    public double? MemoryGiB { get; init; }
    public override string ToString() => $"{Model.Name}\n{Profile.Endpoint} · {(!Owner.IsRunning ? "Stopped unexpectedly" : Owner.Embedded ? "Running inside Mason Agent" : "Running · owned by Mason Agent")}";
}
public sealed class ModelServing : IDisposable
{
    readonly List<ServedModel> running = [];
    public IReadOnlyList<ServedModel> Running => running;
    volatile ModelStartState? starting;
    volatile ModelStartFailure? lastFailure;
    CancellationTokenSource? startCancel;
    /// <summary>The start in progress, or null. A model is in <see cref="Running"/> only after its warm-up reply.</summary>
    public ModelStartState? Starting => starting;
    /// <summary>The last start that failed, until the next start begins or <see cref="ClearFailure"/>.</summary>
    public ModelStartFailure? LastFailure => lastFailure;
    public void ClearFailure() { lastFailure = null; StateChanged?.Invoke(); }
    /// <summary>Raised (on any thread) when a start begins, changes stage or ends.</summary>
    public event Action? StateChanged;
    /// <summary>The saved connection id of a library model: the same file always gets the same id, so a stopped model's
    /// connection still names its file (small-model-harness.md §7: "Load Qwen4" from the composer).</summary>
    public static Guid ProfileId(LocalModel model) => new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(model.Task + "\n" + Path.GetFullPath(model.Path).ToUpperInvariant()))[..16]);
    /// <summary>Stops the start in progress at once: its server is stopped and Start throws OperationCanceledException.</summary>
    public void CancelStarting() { try { startCancel?.Cancel(); } catch (ObjectDisposedException) { } }
    /// <summary>The loaded model of this file, if Mason runs it now.</summary>
    public ServedModel? Find(string path) => running.ToArray().FirstOrDefault(s => s.Owner.IsRunning && s.Model.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    // Requests being answered, by connection: a request keeps the model it started with until it ends (models-page.md).
    readonly Dictionary<Guid, int> requests = [];
    sealed class Request(Action end) : IDisposable { Action? end = end; public void Dispose() => Interlocked.Exchange(ref end, null)?.Invoke(); }
    /// <summary>Marks a request as using this connection's model until the result is disposed.</summary>
    public IDisposable Hold(Guid connection)
    {
        lock (requests) requests[connection] = requests.GetValueOrDefault(connection) + 1;
        return new Request(() => { lock (requests) if (--requests[connection] <= 0) requests.Remove(connection); });
    }
    public bool Busy(Guid connection) { lock (requests) return requests.ContainsKey(connection); }
    /// <summary>Waits until no request is using this connection's model.</summary>
    public async Task Idle(Guid connection, CancellationToken ct) { while (Busy(connection)) await Task.Delay(100, ct); }

    void Stage(LocalModel model, ModelStartupPhase phase, int? percent) { starting = new(model, phase, percent); StateChanged?.Invoke(); }

    /// <summary>Checked before every load: a GGUF whose architecture the selected llama.cpp build lacks is refused with the
    /// words the picker uses, so no load is tried that can only fail.</summary>
    public static async Task CheckArchitecture(LocalModel model, string llamaServer, CancellationToken ct)
    {
        if (ModelAdapters.UsesPython(model) || model.Format != "GGUF") return;
        var architecture = model.Architecture.Length > 0 ? model.Architecture : GgufHeader.TryRead(model.Path)?.Architecture ?? "";
        if (architecture.Length == 0) return;
        LlamaBuildInfo? build;
        try { build = await LlamaRuntime.Inspect(llamaServer, ct); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        if (build is { Architectures.Count: > 0 } && !build.Architectures.Contains(architecture))
            throw new ModelLoadException(ModelCompatibility.CantRun(architecture), null, architecture);
    }

    static string RuntimePath(LocalModel model, ModelLibrarySettings settings) =>
        ModelAdapters.IsQuantized(model) ? settings.QuantizedPython : ModelAdapters.UsesPython(model) ? settings.Python : settings.LlamaServer;

    public static bool HasRuntime(LocalModel model, ModelLibrarySettings settings)
    {
        var path = RuntimePath(model, settings);
        return !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && File.Exists(path) &&
            (ModelAdapters.UsesPython(model) ? path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                : Path.GetFileName(path).Equals("llama-server.exe", StringComparison.OrdinalIgnoreCase));
    }

    public static string[] Arguments(LocalModel model, string alias, int port, bool gpu, string scriptDirectory, string manifest, ModelLaunchOptions? options=null)
    {
        if(!model.Launchable)throw new ArgumentException("Mason runs chat models. "+model.Support);
        options??=new(4096);options.Validate();
        if (!Path.IsPathFullyQualified(model.Path) || string.IsNullOrWhiteSpace(alias) || port is < 1024 or > 65535) throw new ArgumentException("Invalid model launch plan.");
        if (!ModelAdapters.UsesPython(model))
        {
            using var input = File.OpenRead(model.Path); Span<byte> header = stackalloc byte[4];
            if (input.Read(header) != 4 || !header.SequenceEqual("GGUF"u8)) throw new InvalidDataException("Model is no longer a GGUF file.");
            var companion=Projector(model.Path);
            var common=new List<string>{"-m", model.Path, "--host", "127.0.0.1", "--port", port.ToString(), "--alias", alias, "-c", options.ContextTokens.ToString(), "--parallel", "1", "--device", gpu?"CUDA0":"none", "--split-mode", "none", "-ngl", gpu ? (options.Cache.Layers > 0 ? options.Cache.Layers.ToString() : "99") : "0"};
            if (gpu) common.AddRange(options.Cache.Arguments);
            // Large batches read long prompts much faster; ModelMemory counts the bigger compute buffer.
            common.AddRange(ModelMemory.ChatBatchArguments(gpu)); // Thinking is always available: each message says how much to use (CodeThinking), so changing it never reloads.
            common.AddRange(new[] { "--reasoning", "auto" });
            common.AddRange(new[] { "--spec-type", "none" });
            if(companion!=null)common.AddRange(new[] { "--mmproj", companion });
            return common.ToArray();
        }
        var script=Path.Combine(scriptDirectory,"Serve-Transformers.py");
        if(!File.Exists(script))throw new FileNotFoundException("The packaged chat serving adapter is missing.",script);
        var argv=new List<string>{script,"--model-dir",model.Path,"--model-id",alias,"--device",gpu?"cuda":"cpu","--port",port.ToString(),"--manifest",manifest,"--context",options.ContextTokens.ToString()};
        return argv.ToArray();
    }
    /// <summary>The vision projector beside a GGUF: an exact "mmproj-&lt;file&gt;" match, else the closest name, preferring F16, BF16, then F32.</summary>
    public static string? Projector(string modelPath)=>ModelProjector.Find(modelPath);
    /// <summary>
    /// Starts a model and returns it only once it is ready for real: listed by the server, /health 200, and one warm-up
    /// reply answered. Until then it is not in <see cref="Running"/>. If any step fails the server it started is stopped
    /// and a <see cref="ModelLoadException"/> gives the reason in plain words. <see cref="CancelStarting"/> or
    /// <paramref name="outer"/> stops it at once. <paramref name="replacing"/> is the model to stop first, once this one is
    /// known to be startable and the request it is answering has ended; null loads alongside whatever is running.
    /// </summary>
    public async Task<ServedModel> Start(LocalModel model, ModelLibrarySettings settings, bool gpu, string scriptDirectory, CancellationToken outer, Action<string>? progress = null, ModelLaunchOptions? options=null,Action<ModelStartupPhase>? phase=null,ServedModel? replacing=null)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(outer);
        startCancel = cancel; lastFailure = null;
        string? log = null;
        void Phase(ModelStartupPhase p) { Stage(model, p, null); phase?.Invoke(p); }
        try
        {
            // run-fixes.md §3: a chat model that fails to start for memory (the failure is recorded at that size) starts
            // again at half the size, down to 32K, and says so.
            int asked = options?.ContextTokens ?? 0;
            while (true)
            {
                try
                {
                    var served = await StartCore(model, settings, gpu, scriptDirectory, cancel.Token, progress, options, Phase, path => log = path, replacing);
                    if (options != null && options.ContextTokens < asked)
                    {
                        var note = ModelLadder.StartedNote(options.ContextTokens, asked);
                        progress?.Invoke(note);
                        return Update(served with { StartNote = note });
                    }
                    return served;
                }
                catch (ModelLoadException e) when (gpu && options != null && ModelLadder.OutOfMemory(e.Message) && ModelLadder.StepDown(options.ContextTokens) is int smaller)
                {
                    progress?.Invoke($"{ModelLadder.Label(options.ContextTokens)} did not fit in the graphics card's memory · starting at {ModelLadder.Label(smaller)}");
                    options = options with { ContextTokens = smaller };
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            lastFailure = new(model, e.Message.ReplaceLineEndings(" ").Trim(), (e as ModelLoadException)?.Architecture, (e as ModelLoadException)?.Log ?? log);
            throw;
        }
        finally { if (startCancel == cancel) startCancel = null; starting = null; StateChanged?.Invoke(); }
    }

    async Task<ServedModel> StartCore(LocalModel model, ModelLibrarySettings settings, bool gpu, string scriptDirectory, CancellationToken ct, Action<string>? progress, ModelLaunchOptions? options, Action<ModelStartupPhase> phase, Action<string> logged, ServedModel? replacing)
    {
        phase(ModelStartupPhase.Inspecting);
        options ??= new(); options.Validate();
        if (!gpu) options = options with { Cache = new() };
        if(!model.Launchable)throw new ArgumentException("Mason runs chat models. "+model.Support);
        var metadata=await Task.Run(()=>ModelMemory.Read(model,ct),ct);
        options.Cache.Validate(metadata.Blocks);
        if(metadata.ContextDeclared&&options.ContextTokens>metadata.MaxContext)throw new ArgumentException($"Requested context {options.ContextTokens:N0} exceeds this model's declared {metadata.MaxContext:N0}-token capacity.");
        if (Find(model.Path) is { } same && same.Id != replacing?.Id) throw new InvalidOperationException("This model is already loaded.");
        var runtime = RuntimePath(model, settings);
        if (!HasRuntime(model, settings))
            throw new ArgumentException(ModelAdapters.UsesPython(model) ? "Choose an existing Python executable in Setup." : "Choose an existing llama-server.exe in Setup.");
        // Every load path comes through here, so the architecture check here covers them all.
        await CheckArchitecture(model, runtime, ct);
        // Only now is the model it replaces stopped, so one that can't start never costs the one in use.
        if (replacing != null && running.Any(s => s.Id == replacing.Id))
        {
            if (Busy(replacing.Profile.Id)) progress?.Invoke(replacing.Model.Name + " is finishing its request first.");
            await Idle(replacing.Profile.Id, ct);
            if (running.Any(s => s.Id == replacing.Id)) { Stop(replacing); replacing.Owner.Dispose(); }
        }
        var id = Guid.NewGuid(); var alias = "mason-chat-" + id.ToString("N")[..12];
        int port = Enumerable.Range(18310,20).FirstOrDefault(Available);
        if (port == 0) throw new InvalidOperationException("Mason can keep up to 20 models loaded. Unload one first.");
        // Server folders are kept to the newest ten, this one included (ModelLog); running servers' folders stay.
        ModelLog.Prune(Path.Combine(Store.Root, "model-servers"), ModelLog.Kept - 1);
        var folder = Path.Combine(Store.Root, "model-servers", id.ToString("N"));
        Directory.CreateDirectory(folder); var log = Path.Combine(folder, "runtime.log"); logged(log);
        var argv = Arguments(model, alias, port, gpu, scriptDirectory, Path.Combine(folder, "manifest.json"),options);
        // GGUF models run inside Mason unless the setting is off or this build cannot be embedded now.
        string? processReason = null;
        bool embed = !ModelAdapters.UsesPython(model) && settings.EmbedGguf;
        if (embed)
        {
            try { await EmbeddedLlamaServer.WaitForStopping(TimeSpan.FromSeconds(90), ct); }
            catch (TimeoutException) { }
            processReason = EmbeddedLlamaServer.Unavailable(runtime);
            if (processReason != null) { embed = false; progress?.Invoke(processReason + " Starting it as a separate process."); }
        }
        else if (!ModelAdapters.UsesPython(model)) processReason = "Run GGUF models inside Mason is off.";
        // Memory is measured, not estimated: the GPU's used memory before the load and after the server answers. The
        // driver reading (nvidia-smi) runs while the CUDA check does; both finish before the server starts.
        var beforeReading = gpu ? GpuMiB(ct) : Task.FromResult<(double? Used, double? Free, string Device)>((null,null,"CPU"));
        var cudaLibraries = !gpu || ModelAdapters.UsesPython(model) ? null
            : embed ? CheckEmbeddedCuda(runtime, settings.Python, progress)
            : await CheckCuda(runtime, settings.Python, folder, progress, ct);
        File.WriteAllText(Path.Combine(folder,"launch.json"),System.Text.Json.JsonSerializer.Serialize(new { Runtime=runtime, Host=embed?"embedded":"process", ProcessReason=processReason, Arguments=argv, CudaLibraries=cudaLibraries, Python=settings.Python, SettingsRead=SettingsReadDiagnostics(), AppVersion=typeof(ModelServing).Assembly.GetName().Version?.ToString() },new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
        ct.ThrowIfCancellationRequested();
        phase(ModelStartupPhase.Loading);
        var before = await beforeReading;
        double? usedBefore = before.Used;
        string recordKey = Mason.Code.ModelRecords.Key(model.Path, "", ""); int recordContext = options.ContextTokens;
        IModelHost owner = embed ? EmbeddedLlamaServer.Start(runtime, argv, log, cudaLibraries) : OwnedModelProcess.Start(runtime, argv, log,cudaLibraries);
        var profileId = ProfileId(model);
        var profile = new AiEndpointProfile { Id = profileId, Name = model.Name, ManagedCapability = AiCapability.Chat, Endpoint = $"http://127.0.0.1:{port}/", Model = alias };
        var current = ModelStartupPhase.Loading;
        // Asked between tries: the reason when the server has stopped, and meanwhile its load percent when the log gives one.
        string? Stopped()
        {
            var status = ReadStatus(Path.Combine(folder, "manifest.json"));
            if (status != null) progress?.Invoke(status);
            var tail = Tail(log);
            if (!owner.IsRunning) return (status == null ? "" : status + " ") + ModelLoadLog.Plain(tail, before.Free / 1024);
            if (current == ModelStartupPhase.Loading && ModelLoadLog.Percent(tail) is { } percent && starting?.Percent != percent) Stage(model, current, percent);
            return null;
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromMinutes(5));
            using var client = new LocalAiClient();
            var (listing, inference) = await client.WaitUntilReady(profile, AiCapability.Chat, Stopped, p => { current = p; phase(p); }, deadline.Token);
            profile = profile with { Checks = [listing, inference] };
            var served = new ServedModel(id, model, profile, owner, log,options) { OnGpu = gpu };
            running.Add(served);phase(ModelStartupPhase.Ready);
            // The after reading and what llama.cpp declares (image input, tool calls, reasoning, trained context) are
            // asked at the same time.
            var afterReading = usedBefore != null ? GpuMiB(CancellationToken.None) : null;
            var declaring = Declare(profile.Endpoint, alias, recordKey);
            var afterSample = afterReading != null ? await afterReading : default;
            double? usedAfter = afterSample.Device == before.Device ? afterSample.Used : null;
            double? memory = usedBefore is { } used && usedAfter is { } after && after > used ? (after - used) / 1024 : null;
            if (!string.IsNullOrEmpty(before.Device))
                FitHistory.Open(Store.Root, model, runtime, before.Device, gpu ? options.Cache : new())?.Save(recordContext, memory);
            Mason.Code.ModelRecords.RecordStart(Store.Root, recordKey, model.Name, recordContext, true, "", memory);
            Mason.Code.ModelRecords.SaveLaunch(Store.Root, profileId, model.Path);
            await declaring;
            return Update(served with { MemoryGiB = memory });
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested) {owner.Dispose();const string slow="Loading took longer than five minutes. Try a smaller model or a shorter context.";Mason.Code.ModelRecords.RecordStart(Store.Root,recordKey,model.Name,recordContext,false,slow);throw new ModelLoadException(slow,log);}
        catch (OperationCanceledException) { owner.Dispose(); throw; }
        catch (ModelLoadException e) { owner.Dispose(); Mason.Code.ModelRecords.RecordStart(Store.Root,recordKey,model.Name,recordContext,false,FirstLine(e.Message)); throw new ModelLoadException(e.Message, log, ModelCompatibility.UnknownArchitecture(Tail(log)) ?? (ModelCompatibility.UnknownWeightType(Tail(log)) && model.Architecture.Length > 0 ? model.Architecture : null) ?? e.Architecture); }
        catch (Exception e) { owner.Dispose(); Mason.Code.ModelRecords.RecordStart(Store.Root,recordKey,model.Name,recordContext,false,FirstLine(e.Message)); throw; }
    }
    static async Task Declare(string endpoint, string alias, string recordKey)
    {
        try { using var http = new HttpClient(); if (await Mason.Code.ModelDeclaration.Fetch(http, endpoint, alias, CancellationToken.None) is { } declared) Mason.Code.ModelDeclarations.Save(Store.Root, recordKey, declared); }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException) { }
    }
    /// <summary>The last 16 KiB of a log, read while the server may still be writing it.</summary>
    static string Tail(string log)
    {
        try
        {
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Position = Math.Max(0, stream.Length - 16384);
            using var reader = new StreamReader(stream); return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }
    /// <summary>Used and free MiB of the one GPU, when there is exactly one to read.</summary>
    static async Task<(double? Used, double? Free, string Device)> GpuMiB(CancellationToken ct)
    {
        try { var sample = await GpuTelemetry.Read(ct); return sample is { Error: null, Adapters.Length: 1 } ? (sample.Adapters[0].UsedMiB, sample.Adapters[0].FreeMiB, FitHistory.Device(sample)) : default; }
        catch (Exception e) when (e is not OperationCanceledException) { return default; }
    }
    static async Task<double?> UsedGpuMiB(CancellationToken ct)
    {
        try { var sample = await GpuTelemetry.Read(ct); return sample is { Error: null, Adapters.Length: 1 } ? sample.Adapters[0].UsedMiB : null; }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }
    static string FirstLine(string text) { var line = text.ReplaceLineEndings(" ").Trim(); return line.Length > 300 ? line[..300] : line; }
    /// <summary>Loads the build into Mason and confirms it registered CUDA0, without starting a process.</summary>
    static string? CheckEmbeddedCuda(string runtime, string python, Action<string>? progress)
    {
        progress?.Invoke("Loading llama.cpp into Mason and checking for CUDA…");
        var folder = Path.GetDirectoryName(Path.GetFullPath(runtime))!;
        // CUDA runtime libraries beside the build win; otherwise use the selected PyTorch environment's copies.
        var libraries = Directory.EnumerateFiles(folder, "cudart64_*.dll").Any() ? null : RuntimeDiscovery.CudaLibraryCandidates(runtime, python).FirstOrDefault(x => x != null);
        IReadOnlyList<string> devices;
        try { devices = EmbeddedLlamaServer.Load(runtime, libraries); }
        catch (InvalidOperationException e) { throw new ModelCudaUnavailableException(e.Message); }
        if (devices.Contains("CUDA0")) return libraries;
        throw new ModelCudaUnavailableException("The selected GGUF runtime did not register CUDA0 inside Mason. Devices found: " + (devices.Count == 0 ? "none" : string.Join(", ", devices)) + ".");
    }
    /// <summary>A passed CUDA device check per runtime file (path, size, write time) and Python, so later starts skip
    /// the --list-devices run (a few hundred ms each). Failures are not kept: they are checked again.</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> cudaChecked = new(StringComparer.OrdinalIgnoreCase);
    static string RuntimeKey(string runtime, string python) { var file = new FileInfo(runtime); return file.FullName + "|" + file.Length + "|" + file.LastWriteTimeUtc.Ticks + "|" + python; }
    static async Task<string?> CheckCuda(string runtime, string python, string folder, Action<string>? progress, CancellationToken ct)
    {
        var key = RuntimeKey(runtime, python);
        if (cudaChecked.TryGetValue(key, out var known)) return known;
        var libraries = await CheckCudaNow(runtime, python, folder, progress, ct);
        cudaChecked[key] = libraries;
        return libraries;
    }
    static async Task<string?> CheckCudaNow(string runtime, string python, string folder, Action<string>? progress, CancellationToken ct)
    {
        progress?.Invoke("Checking whether the selected GGUF runtime can use CUDA…");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        string? detail = null;
        int attempt = 0;
        foreach (var libraries in RuntimeDiscovery.CudaLibraryCandidates(runtime, python))
        {
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) break;
            var log = Path.Combine(folder, attempt++ == 0 ? "devices.log" : $"devices-retry-{attempt - 1}.log");
            using var probe = OwnedModelProcess.Start(runtime, new[] { "--list-devices" }, log, libraries);
            try { await probe.Process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ModelCudaUnavailableException("The CUDA device check exceeded 30 seconds. Log: " + log);
            }
            if (probe.ExitCode == 0 && System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(log), @"(?m)^\s*CUDA0\s*:"))
                return libraries;
            detail = RuntimeFailure(log, probe.ExitCode, "CUDA device check");
        }
        throw new ModelCudaUnavailableException("The selected GGUF runtime could not use CUDA0. " + detail);
    }

    static object SettingsReadDiagnostics()
    {
        var path=Path.Combine(Store.Root,"model-library.json");
        try
        {
            var bytes=File.ReadAllBytes(path);var text=System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            var saved=System.Text.Json.JsonSerializer.Deserialize<ModelLibrarySettings>(text);
            return new { Path=path, Exists=File.Exists(path), Sha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), Runtime=saved?.LlamaServer, Python=saved?.Python };
        }
        catch(Exception error){return new {Path=path,Exists=File.Exists(path),Error=error.GetType().Name,Detail=error.Message};}
    }
    public static string RuntimeFailure(string log,uint exitCode,string context="Runtime exited before readiness")
    {
        string detail="No runtime output was captured.";
        try
        {
            using var stream=new FileStream(log,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            var offset=Math.Max(0,stream.Length-16384);stream.Position=offset;
            using var reader=new StreamReader(stream);var tail=reader.ReadToEnd();
            if(offset>0){var newline=tail.IndexOf('\n');tail=newline<0?"":tail[(newline+1)..];}
            var lines=tail.Split('\n').Select(x=>new string(x.TrimEnd('\r').Where(c=>!char.IsControl(c)||c=='\t').ToArray())).Where(x=>!string.IsNullOrWhiteSpace(x)).ToArray();
            var errors=lines.Where(x=>System.Text.RegularExpressions.Regex.IsMatch(x,@"(?i)error|failed|invalid|fatal|exception|\bE\s")).Take(3).ToArray();
            var selected=errors.Length>0?errors:lines.TakeLast(5).ToArray();
            if(selected.Length>0)detail=string.Join("\n",selected);
            if(detail.Length>1800)detail=detail[..1800]+"…";
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { }
        return $"{context} (exit {exitCode}, 0x{exitCode:X8}).\n{detail}\nLog: {log}";
    }
    static string? ReadStatus(string path)
    {
        try { using var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));return doc.RootElement.TryGetProperty("status",out var status)?status.GetString():null; }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException){return null;}
    }
    static bool Available(int port) { try { var listener = new TcpListener(IPAddress.Loopback,port); listener.Start(); listener.Stop(); return true; } catch (SocketException) { return false; } }
    ServedModel Update(ServedModel next) { int at = running.FindIndex(s => s.Id == next.Id); if (at >= 0) running[at] = next; return next; }
    public void Stop(ServedModel server) { if (running.RemoveAll(s => s.Id == server.Id) == 0) throw new InvalidOperationException("This server is not owned by this app session."); server.Owner.Stop(); }
    public void Dispose() { foreach (var server in running) server.Owner.Dispose(); running.Clear(); }
}
