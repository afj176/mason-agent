using System.Net;
using System.Net.Sockets;

namespace Mason;
/// <summary>The model a ModelServing is starting right now, for the title-bar chip: its stage and, when the log gives
/// one, its load percent.</summary>
public sealed record ModelStartState(LocalModel Model, ModelStartupPhase Phase, int? Percent);
/// <summary>The last start that failed, kept for the chip's "Couldn't load" and its "Why?".</summary>
public sealed record ModelStartFailure(LocalModel Model, string Reason, string? Architecture, string? Log);

/// <summary>The engine can't use the graphics chip the model was placed on.</summary>
public sealed class ModelGpuUnavailableException(string message) : InvalidOperationException(message) { }

public sealed record ServedModel(Guid Id, LocalModel Model, AiEndpointProfile Profile, IModelHost Owner, string Log, ModelLaunchOptions? Options=null)
{
    /// <summary>run-fixes.md §3: "Started at 64K: 128K did not fit in the graphics card's memory." when the start stepped down; else null.</summary>
    public string? StartNote { get; init; }
    /// <summary>"Images are off: …" when it runs without the reader beside it; else null.</summary>
    public string? ReaderNote { get; init; }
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

    public static string[] Arguments(LocalModel model, string alias, int port, bool gpu, string scriptDirectory, string manifest, ModelLaunchOptions? options=null, bool withReader=true)
    {
        if(!model.Launchable)throw new ArgumentException("Mason runs chat models. "+model.Support);
        options??=new(4096);options.Validate();
        if (!Path.IsPathFullyQualified(model.Path) || string.IsNullOrWhiteSpace(alias) || port is < 1024 or > 65535) throw new ArgumentException("Invalid model launch plan.");
        if (!ModelAdapters.UsesPython(model))
        {
            using var input = File.OpenRead(model.Path); Span<byte> header = stackalloc byte[4];
            if (input.Read(header) != 4 || !header.SequenceEqual("GGUF"u8)) throw new InvalidDataException("Model is no longer a GGUF file.");
            var companion=withReader?Projector(model.Path):null;
            var common=new List<string>{"-m", model.Path, "--host", "127.0.0.1", "--port", port.ToString(), "--alias", alias, "-c", options.ContextTokens.ToString(), "--parallel", "1", };
            common.AddRange(options.Placed(gpu));
            if (gpu) common.AddRange(options.Cache.Arguments);
            // Large batches read long prompts much faster; ModelMemory counts the bigger compute buffer.
            common.AddRange(ModelMemory.ChatBatchArguments(gpu)); // Thinking is always available: each message says how much to use (CodeThinking), so changing it never reloads.
            common.AddRange(new[] { "--reasoning", "auto" });
            common.AddRange(EngineOptions.Guessing(options.GuessAhead, options.Cache.Predicts));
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
            // A model whose reader this llama.cpp can't use still runs, without images. One found out before isn't tried again.
            string server = RuntimePath(model, settings); string? readerOff = null;
            var reader = ModelAdapters.UsesPython(model) ? null : Projector(model.Path);
            string Off(bool tooNew) => ModelLoadLog.ReaderOff(tooNew, GgufHeader.TryRead(reader!) is not { } read || (read.SeesImages ?? read.HearsAudio != true));
            if (reader != null && LlamaRuntime.Lacks(Store.Root, server).Contains(model.Path)) readerOff = Off(true);
            // Guessing ahead only makes replies sooner, so a start that fails goes again without it before anything else changes.
            bool conversation = true, unusable = false, layers = !ModelAdapters.UsesPython(model) && !LlamaRuntime.Unpredicted(Store.Root, server, model.Path);
            while (true)
            {
                try
                {
                    var served = await StartCore(model, settings, gpu, scriptDirectory, cancel.Token, progress, options, Phase, path => log = path, replacing, reader != null && readerOff == null, conversation, layers);
                    // Only now is it known that the prediction layers were the reason.
                    if (unusable) LlamaRuntime.SaveUnpredicted(Store.Root, server, model.Path);
                    if (readerOff != null) served = Update(served with { ReaderNote = readerOff });
                    if (options != null && options.ContextTokens < asked)
                    {
                        var note = ModelLadder.StartedNote(options.ContextTokens, asked);
                        progress?.Invoke(note);
                        return Update(served with { StartNote = note });
                    }
                    return served;
                }
                catch (ModelReaderException e) when (readerOff == null)
                {
                    if (e.TooNew) LlamaRuntime.SaveLack(Store.Root, server, model.Path);
                    readerOff = Off(e.TooNew);
                    progress?.Invoke(readerOff);
                }
                catch (ModelGuessException e) when (e.Layers ? layers : conversation)
                {
                    if (!e.Layers) conversation = unusable = false;
                    else { layers = false; unusable = !ModelLadder.OutOfMemory(e.Message); }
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

    async Task<ServedModel> StartCore(LocalModel model, ModelLibrarySettings settings, bool gpu, string scriptDirectory, CancellationToken ct, Action<string>? progress, ModelLaunchOptions? options, Action<ModelStartupPhase> phase, Action<string> logged, ServedModel? replacing, bool withReader, bool conversation, bool layers)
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
        bool python = ModelAdapters.UsesPython(model); GpuReading? chip = null; GpuSample? place = null;
        // The engine is asked what it knows beside the other questions, so it takes no time of its own.
        var asking = python ? Task.FromResult(EngineOptions.None) : EngineOptions.Ask(runtime, ct);
        // Every load path comes through here, so the architecture check here covers them all.
        await CheckArchitecture(model, runtime, ct);
        // The device is settled before anything is stopped: the one the caller placed it on, or the best there is.
        if (gpu && !python)
        {
            progress?.Invoke("Checking which graphics chips the engine can use…");
            var reading = await EngineDevices.Read(runtime, settings.Python, ct);
            if (reading.Engine != EngineGraphics.Ready || reading.Devices.Length == 0)
                throw new ModelGpuUnavailableException(ModelsCard.Problem(reading, metadata, options.ContextTokens) is { } problem ? problem.Title + ". " + problem.Text
                    : reading.Engine == EngineGraphics.None ? "This computer has no graphics chip the engine can use." : "The engine didn’t say which graphics chips it can use.");
            // A device that is gone since it was placed (another engine, an unplugged card) is placed again.
            var wanted = options.Device.Split(',', StringSplitOptions.RemoveEmptyEntries);
            var known = reading.Devices.Where(d => wanted.Contains(d.Device)).ToArray();
            if (wanted.Length == 0 || known.Length != wanted.Length) { known = [EngineDevices.Order(reading.Devices).First()]; options = options with { Device = known[0].Device }; }
            chip = known.Length == 1 ? known[0] : null;
            // The device as it will be without the model this one replaces.
            if ((chip ?? EngineDevices.Together(known)) is { } on) place = ModelsCard.Room(reading with { Devices = [on], Adapters = [on] }, running.Where(s => s.Id == replacing?.Id).Select(Held).ToArray(), []);
        }
        // Only now is the model it replaces stopped, so one that can't start never costs the one in use.
        if (replacing != null && running.Any(s => s.Id == replacing.Id))
        {
            if (Busy(replacing.Profile.Id)) progress?.Invoke(replacing.Model.Name + " is finishing its request first.");
            await Idle(replacing.Profile.Id, ct);
            if (running.Any(s => s.Id == replacing.Id))
            {
                int? ending = replacing.Owner is OwnedModelProcess { IsRunning: true } process ? process.ProcessId : null;
                Stop(replacing); replacing.Owner.Dispose();
                // Its memory is back once it has ended.
                if (ending is { } old) await OwnedModelProcess.Ended(old, TimeSpan.FromSeconds(5), ct);
            }
        }
        var id = Guid.NewGuid(); var alias = "mason-chat-" + id.ToString("N")[..12];
        int port = Enumerable.Range(18310,20).FirstOrDefault(Available);
        if (port == 0) throw new InvalidOperationException("Mason can keep up to 20 models loaded. Unload one first.");
        // Server folders are kept to the newest ten, this one included (ModelLog); running servers' folders stay.
        ModelLog.Prune(Path.Combine(Store.Root, "model-servers"), ModelLog.Kept - 1);
        var folder = Path.Combine(Store.Root, "model-servers", id.ToString("N"));
        Directory.CreateDirectory(folder); var log = Path.Combine(folder, "runtime.log"); logged(log);
        // GGUF models run inside Mason unless the setting is off or this build cannot be embedded now.
        string? processReason = null;
        bool embed = !python && settings.EmbedGguf;
        if (embed)
        {
            try { await EmbeddedLlamaServer.WaitForStopping(TimeSpan.FromSeconds(90), ct); }
            catch (TimeoutException) { }
            processReason = EmbeddedLlamaServer.Unavailable(runtime);
            if (processReason != null) { embed = false; progress?.Invoke(processReason + " Starting it as a separate process."); }
        }
        else if (!ModelAdapters.UsesPython(model)) processReason = "Run GGUF models inside Mason is off.";
        // Memory is measured, not estimated, where the driver says what is used (nvidia-smi): before the load and after the
        // server answers.
        var beforeReading = gpu ? GpuMiB(chip, python, ct) : Task.FromResult<(double? Used, double? Free, string Device)>((null,null,"CPU"));
        var cudaLibraries = !gpu || python ? null : embed ? CheckEmbedded(runtime, settings.Python, options.Device, progress) : EngineDevices.Libraries(runtime);
        var before = await beforeReading;
        var engine = await asking;
        // Where the driver measures the card, what it says now counts.
        if (place != null) place = place with { At = DateTimeOffset.Now, Options = engine, Adapters = [place.Adapters[0] is { Shared: false } card && before.Used != null ? card with { FreeMiB = before.Free } : place.Adapters[0]] };
        if (!python)
        {
            var (total, free) = SystemMemory.Read();
            metadata = metadata with { Exact = ModelNeeds.For(Store.Root, model.Path, runtime, options.Device) };
            var cache = options.Cache;
            // It was placed before this build was asked, and it can't leave only experts out: whole layers then.
            if (cache.ExpertsOut > 0 && !engine.ExpertsOut)
                cache = ModelsCard.Place(metadata, place, options.ContextTokens, systemFreeGiB: place?.SystemFreeGiB).Setup is { Gpu: true, Cache: { } other } ? other : new("f16", 1);
            // The room there is now says whether the model's own prediction layers are used, whoever placed the model.
            var setup = new LaunchPreset(options.ContextTokens, gpu, cache);
            setup = ModelsCard.Predicting(metadata, setup, gpu ? place : new(DateTimeOffset.Now, [], [], null, null) { Options = engine, SystemTotalGiB = total, SystemFreeGiB = free });
            if (!layers) setup = setup with { Cache = setup.Cache! with { Predicts = false } };
            options = options with { Cache = setup.Cache!, GuessAhead = conversation && engine.GuessAhead };
        }
        var argv = Arguments(model, alias, port, gpu, scriptDirectory, Path.Combine(folder, "manifest.json"),options,withReader);
        if (SavedPrompts.Limited(engine)) argv = [.. argv, .. SavedPrompts.Arguments(ModelsCard.SystemShare(metadata, new(options.ContextTokens, gpu, options.Cache), place))];
        File.WriteAllText(Path.Combine(folder,"launch.json"),System.Text.Json.JsonSerializer.Serialize(new { Runtime=runtime, Host=embed?"embedded":"process", ProcessReason=processReason, Arguments=argv, CudaLibraries=cudaLibraries, Python=settings.Python, SettingsRead=SettingsReadDiagnostics(), AppVersion=typeof(ModelServing).Assembly.GetName().Version?.ToString() },new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
        ct.ThrowIfCancellationRequested();
        phase(ModelStartupPhase.Loading);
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
            // A server of its own is stopped as soon as it says so; one inside Mason can't be, so it ends by itself.
            if (withReader && (owner.IsRunning ? !owner.Embedded && ModelLoadLog.UnknownReader(tail) : ModelLoadLog.ReaderFailed(tail)))
                throw new ModelReaderException(ModelLoadLog.UnknownReader(tail), ModelLoadLog.ReaderOff(ModelLoadLog.UnknownReader(tail), true));
            if (!owner.IsRunning) return (status == null ? "" : status + " ") + ModelLoadLog.Plain(tail, before.Free / 1024);
            if (current == ModelStartupPhase.Loading && ModelLoadLog.Percent(tail) is { } percent && starting?.Percent != percent) Stage(model, current, percent);
            return null;
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(ModelLadder.LoadLimit(model.Bytes));
            using var client = new LocalAiClient();
            var (listing, inference) = await client.WaitUntilReady(profile, AiCapability.Chat, Stopped, p => { current = p; phase(p); }, deadline.Token);
            profile = profile with { Checks = [listing, inference] };
            var served = new ServedModel(id, model, profile, owner, log,options) { OnGpu = gpu };
            running.Add(served);phase(ModelStartupPhase.Ready);
            // It has answered, so the builds this one replaces can go (docs/design/review-fixes.md §21).
            if (!python) _ = Task.Run(() => LlamaBuilds.PruneOlder(runtime));
            // The after reading and what llama.cpp declares (image input, tool calls, reasoning, trained context) are
            // asked at the same time.
            var afterReading = usedBefore != null ? GpuMiB(chip, python, CancellationToken.None) : null;
            var declaring = Declare(profile.Endpoint, alias, recordKey);
            var afterSample = afterReading != null ? await afterReading : default;
            double? usedAfter = afterSample.Device == before.Device ? afterSample.Used : null;
            double? memory = usedBefore is { } used && usedAfter is { } after && after > used ? (after - used) / 1024 : null;
            if (!string.IsNullOrEmpty(before.Device))
            {
                FitHistory.Open(Store.Root, model, runtime, before.Device, gpu ? options.Cache : new())?.Save(recordContext, memory);
                // It fits without its prediction layers too, which is what a size is judged by.
                if (gpu && options.Cache.Predicts) FitHistory.Open(Store.Root, model, runtime, before.Device, options.Cache with { Predicts = false })?.Save(recordContext, null);
            }
            Mason.Code.ModelRecords.RecordStart(Store.Root, recordKey, model.Name, recordContext, true, "", withReader || Projector(model.Path) == null ? memory : null); // what it took without its reader isn't what it takes
            Mason.Code.ModelRecords.SaveLaunch(Store.Root, profileId, model.Path);
            await declaring;
            return Update(served with { MemoryGiB = memory });
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested) {owner.Dispose();string slow=$"Loading took longer than {ModelLadder.LoadLimit(model.Bytes).TotalMinutes:0} minutes. Try a smaller model or a shorter context.";Mason.Code.ModelRecords.RecordStart(Store.Root,recordKey,model.Name,recordContext,false,slow);throw new ModelLoadException(slow,log);}
        catch (OperationCanceledException) { owner.Dispose(); throw; }
        catch (ModelReaderException) { owner.Dispose(); throw; }   // it starts again without the reader
        // Nothing is known to be wrong but the guessing: that goes first, and the try is not held against the model.
        catch (ModelLoadException e) when (e.Architecture == null && ModelCompatibility.UnknownArchitecture(Tail(log)) == null && (options.Cache.Predicts || options.GuessAhead && !ModelLadder.OutOfMemory(e.Message)))
        { owner.Dispose(); throw new ModelGuessException(options.Cache.Predicts, e.Message); }
        catch (ModelLoadException e) { owner.Dispose(); Mason.Code.ModelRecords.RecordStart(Store.Root,recordKey,model.Name,recordContext,false,FirstLine(e.Message)); throw new ModelLoadException(e.Message, log, ModelCompatibility.UnknownArchitecture(Tail(log)) ?? e.Architecture); }
        catch (Exception e) { owner.Dispose(); Mason.Code.ModelRecords.RecordStart(Store.Root,recordKey,model.Name,recordContext,false,FirstLine(e.Message)); throw; }
    }
    /// <summary>What a loaded model holds where it runs: measured while it loaded, else the estimate for its setup.</summary>
    static HeldMemory Held(ServedModel s)
    {
        var was = s.Options ?? new();
        return new(s.MemoryGiB ?? ModelMemory.Assess(ModelsCard.Tuned(ModelMemory.Read(s.Model), new(was.ContextTokens, s.OnGpu, was.Cache)), null, was.ContextTokens).LowGiB ?? 0, was.Device, !s.OnGpu);
    }
    static async Task Declare(string endpoint, string alias, string recordKey)
    {
        try { using var http = LocalAiClient.ToServer(); if (await Mason.Code.ModelDeclaration.Fetch(http, endpoint, alias, CancellationToken.None) is { } declared) Mason.Code.ModelDeclarations.Save(Store.Root, recordKey, declared); }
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
    /// <summary>Used and free MiB of the card the model goes on, when the NVIDIA driver measures it. <paramref name="chip"/> is the
    /// engine's device; a Transformers model uses the one NVIDIA card there is.</summary>
    static async Task<(double? Used, double? Free, string Device)> GpuMiB(GpuReading? chip, bool python, CancellationToken ct)
    {
        if (chip == null && !python) return default;
        try
        {
            var sample = await GpuTelemetry.Read(ct); if (sample.Error != null) return Unmeasured(chip);
            var card = chip != null ? sample.Adapters.FirstOrDefault(a => a.Id == chip.Id) : sample.Adapters.Length == 1 ? sample.Adapters[0] : null;
            return card == null ? Unmeasured(chip) : (card.UsedMiB, card.FreeMiB, FitHistory.Device(sample with { Adapters = [card] }));
        }
        catch (Exception e) when (e is not OperationCanceledException) { return Unmeasured(chip); }
        // The start still counts as one that worked on this device, without a measured size.
        static (double?, double?, string) Unmeasured(GpuReading? chip) => chip == null ? default : (null, chip.FreeMiB, FitHistory.Device(new(DateTimeOffset.Now, [chip], [], null, null)));
    }
    static string FirstLine(string text) { var line = text.ReplaceLineEndings(" ").Trim(); return line.Length > 300 ? line[..300] : line; }
    /// <summary>Loads the build into Mason and confirms it registered the devices the model goes on, without starting a process.</summary>
    static string? CheckEmbedded(string runtime, string python, string device, Action<string>? progress)
    {
        progress?.Invoke("Loading llama.cpp into Mason…");
        var folder = Path.GetDirectoryName(Path.GetFullPath(runtime))!;
        // CUDA runtime libraries beside the build win; otherwise use the selected PyTorch environment's copies.
        var libraries = Directory.EnumerateFiles(folder, "cudart64_*.dll").Any() ? null : RuntimeDiscovery.CudaLibraryCandidates(runtime, python).FirstOrDefault(x => x != null);
        IReadOnlyList<string> devices;
        try { devices = EmbeddedLlamaServer.Load(runtime, libraries); }
        catch (InvalidOperationException e) { throw new ModelGpuUnavailableException(e.Message); }
        if (device.Split(',').All(devices.Contains)) return libraries;
        throw new ModelGpuUnavailableException("The engine inside Mason can’t use " + device + ". It found: " + (devices.Count == 0 ? "none" : string.Join(", ", devices)) + ".");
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
