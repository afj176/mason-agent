using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Mason.Code;

namespace Mason;

/// <summary>
/// The one model state every screen shares (docs/design/models-page.md): the files found on this PC, what each declares and
/// needs, the loaded models, the one in use, and loading and unloading them. The Models pages, the title bar list, chat and
/// code only read this and redraw on <see cref="ModelsChanged"/>; none keeps its own copy.
/// </summary>
public sealed partial class MainWindow
{
    readonly ModelServing modelServing = new();
    readonly ModelInUse modelInUse = new(Store.Root);
    /// <summary>Raised on the UI thread when files, loaded models, the model in use, readings or settings changed.</summary>
    event Action? ModelsChanged;

    ModelLibrarySettings librarySettings = new([], "", "");
    bool libraryReadable = true;
    LocalModel[] libraryFiles = [];
    Dictionary<string, ModelMemoryProfile> memoryProfiles = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<Guid, LocalModel[]> registeredDownloads = [];
    readonly HashSet<Guid> registeringDownloads = [];
    /// <summary>What each file declares, read off the UI thread and kept until the next scan or start.</summary>
    readonly Dictionary<string, (AbilityGroup[] Groups, ModelDeclaration? Merged, string? Specialty)> declarations = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, ModelRecord> modelRecords = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(string Path, CachePlan Cache, string Device), FitHistory?> fitHistories = [];
    /// <summary>Settings changed on the card but not loaded yet, by file.</summary>
    readonly Dictionary<string, LaunchPreset> setupDrafts = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The answer to "How should it fit?" given on the card, by file, until the app closes; the loaded setup keeps it after.</summary>
    readonly Dictionary<string, FitChoice> fitAnswers = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<Guid> unloading = [];
    RuntimeFacts runtimeFacts = RuntimeFacts.None;
    LlamaBuildInfo? llamaBuild;
    GpuSample? gpuSample;
    DateTimeOffset? lastScan;
    string scanProblem = "", scanDetails = "";
    /// <summary>What the last load has to say about a file: a smaller size was used, or why it didn't load.</summary>
    (string Path, string Text)? modelNote;
    CancellationTokenSource? modelScan, modelLoad, gpuRead;
    /// <summary>The file being loaded, from the press of the button until it answers.</summary>
    string? loadingModel;
    bool describing; int describeGeneration;
    /// <summary>Design review only: stand-in loaded models instead of the real servers; readings and files stay as set.</summary>
    ServedModel[]? loadedPreview;

    // ---- settings ---------------------------------------------------------------------------------------------------

    static string LibraryFile => Path.Combine(Store.Root, "model-library.json");
    static ModelLibrarySettings DiscoveredSettings()
    {
        var runtime = RuntimeDiscovery.Find();
        return new([], runtime.LlamaServer, runtime.Python);
    }
    static ModelLibrarySettings NormalizeRuntimePaths(ModelLibrarySettings selected) => selected with
    {
        LlamaServer = selected.LlamaServer ?? "",
        Python = selected.Python ?? "",
        QuantizedPython = string.IsNullOrEmpty(selected.QuantizedPython) && QuantizedRuntime.IsPrepared ? QuantizedRuntime.ManagedPython : selected.QuantizedPython ?? ""
    };
    void ReadLibrarySettings()
    {
        try
        {
            var read = ModelLibrarySettings.ReadSaved(LibraryFile) ?? DiscoveredSettings();
            if (read.Locations == null || read.Locations.Count > 30 || read.Locations.Any(x => x == null || string.IsNullOrWhiteSpace(x.Path) || !Path.IsPathFullyQualified(x.Path))) throw new InvalidDataException("Invalid model location settings.");
            librarySettings = NormalizeRuntimePaths(read); libraryReadable = true;
        }
        catch { librarySettings = new([], "", ""); libraryReadable = false; }
    }
    static string LibraryUnread => "The model settings could not be read. Repair or remove this file first: " + LibraryFile;
    /// <summary>Saves the library settings. A runtime path chosen elsewhere meanwhile is kept unless this call edits it
    /// (0 llama.cpp, 1 Python, 2 the quantized runtime).</summary>
    void SaveLibrary(ModelLibrarySettings next, int editedRuntime = -1)
    {
        if (!libraryReadable) throw new InvalidOperationException(LibraryUnread);
        next = next.MergeRuntimeSelection(ModelLibrarySettings.ReadSaved(LibraryFile) ?? next, editedRuntime);
        Store.Write("model-library.json", next);
        librarySettings = next;
    }
    /// <summary>Picks up runtime paths another window or the terminal saved since.</summary>
    void ReloadRuntimePaths()
    {
        if (libraryReadable) librarySettings = librarySettings.MergeRuntimeSelection(NormalizeRuntimePaths(ModelLibrarySettings.ReadSaved(LibraryFile) ?? DiscoveredSettings()));
    }
    /// <summary>The build in use is gone: the terminal installed another one, and removed this one when that had answered.</summary>
    async Task FollowRuntime()
    {
        var before = librarySettings.LlamaServer;
        if (before.Length == 0 || File.Exists(before)) return;
        try { ReloadRuntimePaths(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { return; }
        if (librarySettings.LlamaServer != before) await RefreshRuntimeFacts();
    }
    async Task RefreshRuntimeFacts()
    {
        var settings = librarySettings;
        try
        {
            llamaBuild = await LlamaRuntime.Inspect(settings.LlamaServer, CancellationToken.None);
            runtimeFacts = new(llamaBuild != null, llamaBuild?.Build, llamaBuild is { Architectures.Count: > 0 } ? llamaBuild.Architectures : null, File.Exists(settings.Python), File.Exists(settings.QuantizedPython), ModelAdapters.TextFamilies);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { runtimeFacts = runtimeFacts with { LlamaServer = File.Exists(settings.LlamaServer) }; }
        ModelsChanged?.Invoke();
    }

    // ---- files ------------------------------------------------------------------------------------------------------

    /// <summary>What the file's header says it needs, with llama.cpp's own figures where Mason has them.</summary>
    ModelMemoryProfile? ProfileOf(LocalModel m)
    {
        if (HubOf(m) is { } hub) return hub.Profile;
        if (memoryProfiles.GetValueOrDefault(m.Path) is not { } profile) return null;
        if (m.Format != "GGUF" || loadedPreview != null) return profile;
        var key = (m.Path, librarySettings.LlamaServer, gpuSample?.Adapters.FirstOrDefault()?.Device ?? "");
        if (!exactNeeds.TryGetValue(key, out var exact)) exactNeeds[key] = exact = ModelNeeds.For(Store.Root, key.Path, key.LlamaServer, key.Item3);
        return exact == null ? profile : profile with { Exact = exact };
    }
    readonly Dictionary<(string Path, string LlamaServer, string), ModelNeedTable?> exactNeeds = [];
    (string, string, bool)? measuring; CancellationTokenSource? measure;
    /// <summary>Asks llama.cpp in the background what the model on the card needs, the sizes on show first. One model at a time:
    /// another one on the card, or a load, ends it.</summary>
    void MeasureNeeds(LocalModel m, IEnumerable<int> shown, IEnumerable<int> all, int chosen)
    {
        if (loadedPreview != null || m.Format != "GGUF" || gpuSample is not { Error: null, Engine: not EngineGraphics.Unasked } || modelLoad != null) return;
        var room = RoomFor(m); bool cpu = ModelsCard.OnProcessor(ProfileOf(m), room); var device = room?.Adapters.FirstOrDefault()?.Device ?? "";
        if (!cpu && device.Length == 0) return;
        var asked = (m.Path, EngineDevices.Key(librarySettings.LlamaServer) + "|" + device, cpu);
        if (measuring == asked) { MeasureFiles(); return; }
        StopMeasuring(); measuring = asked; var ct = measure = new();
        var sizes = shown.Prepend(chosen).Concat(all).Distinct().Select(t => ("f16", t)).ToList();
        if (!cpu) sizes.InsertRange(1, [("q8_0", chosen), ("q4_0", chosen)]);
        string server = librarySettings.LlamaServer; measureRuns = true;
        _ = Task.Run(async () => { try { await ModelNeeds.Measure(Store.Root, m.Path, server, device, cpu, sizes, ct.Token); } catch (OperationCanceledException) { } })
            .ContinueWith(_ => DispatcherQueue.Later(() => { if (measure != ct) return; measureRuns = false; MeasureFiles(); }));
    }
    bool measureRuns; readonly HashSet<string> filesMeasured = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Then the other models here, at a few sizes each, so a list says what the card would say. One at a time, after the model on the
    /// card and never beside a load. Asked for whenever a page is drawn: each file is measured once.</summary>
    void MeasureFiles()
    {
        if (measureRuns || loadedPreview != null || gpuSample is not { Error: null, Engine: not EngineGraphics.Unasked } || modelLoad != null || ModelNeeds.Tool(librarySettings.LlamaServer) == null) return;
        string server = librarySettings.LlamaServer, engine = EngineDevices.Key(server) + "|"; var files = new List<(string Key, string Path, string Device, bool Cpu, int[] Sizes)>();
        foreach (var m in ListedFiles())
        {
            // One whose header isn't read yet waits for the next time.
            if (m.Format != "GGUF" || !m.Launchable || memoryProfiles.GetValueOrDefault(m.Path) is not { } profile || filesMeasured.Contains(engine + m.Path + "|" + m.Bytes)) continue;
            var room = RoomFor(m); bool cpu = ModelsCard.OnProcessor(profile, room); var device = room?.Adapters.FirstOrDefault()?.Device ?? "";
            if (cpu || device.Length > 0) files.Add((engine + m.Path + "|" + m.Bytes, m.Path, device, cpu, ModelNeeds.FewSizes(profile)));
        }
        if (files.Count == 0) return;
        foreach (var file in files) filesMeasured.Add(file.Key);
        var ct = measure = new(); measureRuns = true; int done = 0;
        _ = Task.Run(async () => { try { foreach (var file in files) { await ModelNeeds.Measure(Store.Root, file.Path, server, file.Device, file.Cpu, file.Sizes.Select(t => ("f16", t)), ct.Token); done++; } } catch (OperationCanceledException) { } })
            .ContinueWith(_ => DispatcherQueue.Later(() => { foreach (var file in files.Skip(done)) filesMeasured.Remove(file.Key); if (measure == ct) measureRuns = false; }));
    }
    void StopMeasuring() { measure?.Cancel(); measure = null; measuring = null; measureRuns = false; }
    (AbilityGroup[] Groups, ModelDeclaration? Merged, string? Specialty)? Described(LocalModel m) => HubOf(m) is { } hub ? hub.About : declarations.TryGetValue(m.Path, out var about) ? about : null;
    ModelRecord? RecordOf(LocalModel m) => modelRecords.GetValueOrDefault(ModelAbilities.KeyFor(m));
    bool? ReadsImages(LocalModel m) => ReaderOff(m) ? false : ModelsCard.ReadsImages(Described(m)?.Merged, (HubOf(m)?.Profile ?? memoryProfiles.GetValueOrDefault(m.Path))?.ReaderSees == true);
    /// <summary>The models the engine in use is too old for, wholly or for their images (runtime-check.json).</summary>
    IReadOnlySet<string> engineLacks = new HashSet<string>();
    /// <summary>The reader beside this model isn't used: it runs without it, or did the last time on this engine.</summary>
    bool ReaderOff(LocalModel m) => LoadedModel(m)?.ReaderNote != null || engineLacks.Contains(m.Path);
    /// <summary>The files a model list shows: everything but the image readers, which belong to the model beside them.</summary>
    LocalModel[] ListedFiles() => libraryFiles.Where(m => m.Role != AgentRole.Projector).OrderBy(ModelsPage.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Bytes).ToArray();
    /// <summary>Why a listed file can't be loaded now, in plain words; null when it can.</summary>
    string? CantRun(LocalModel m)
    {
        if (!m.Launchable) return ModelCompatibility.Assess(m, runtimeFacts) is { Reason.Length: > 0 } verdict ? verdict.Reason : m.Support;
        return ModelPickState(m) is { CanPick: false } pick ? pick.Text : null;
    }

    /// <summary>Reads what every chat model declares and Mason's record of it in the background, then redraws.</summary>
    void DescribeAll()
    {
        if (describing || loadedPreview != null) return;
        var pending = libraryFiles.Where(m => m.Launchable && !declarations.ContainsKey(m.Path)).ToArray();
        if (pending.Length == 0) return;
        describing = true; int generation = describeGeneration;
        _ = Task.Run(() => (About: pending.Select(m => (m.Path, Value: ModelAbilities.Describe(m))).ToArray(), Records: ModelRecords.Load(Store.Root).Models)).ContinueWith(done => DispatcherQueue.Later(() =>
        {
            describing = false;
            if (generation != describeGeneration) { DescribeAll(); return; }
            if (done.Status != TaskStatus.RanToCompletion) return;
            foreach (var (path, value) in done.Result.About) declarations[path] = value;
            modelRecords = new(done.Result.Records, StringComparer.OrdinalIgnoreCase);
            ModelsChanged?.Invoke();
        }));
    }
    /// <summary>Forgets what was read about the files, so a model started since shows what its server declared.</summary>
    void ForgetDeclarations() { if (loadedPreview != null) return; declarations.Clear(); fitHistories.Clear(); exactNeeds.Clear(); describeGeneration++; DescribeAll(); }

    ModelLocation[] ScanRoots() => (librarySettings.IncludeCommon ? ModelDiscovery.CommonLocations() : []).Concat(librarySettings.Locations)
        .Append(new ModelLocation("Mason's folder", downloadSettings.Folder))
        .Concat(CompletedDownloads().Select(j => new ModelLocation("Downloaded · " + j.Repository, j.Folder)))
        .DistinctBy(x => Path.TrimEndingDirectorySeparator(x.Path), StringComparer.OrdinalIgnoreCase).ToArray();

    Task listKept = Task.CompletedTask;
    /// <summary>Keeps the list of models for the next start, one write after another.</summary>
    void KeepModelList()
    {
        if (loadedPreview != null || lastScan is not { } at) return;
        var files = libraryFiles.ToArray(); var needs = new Dictionary<string, ModelMemoryProfile>(memoryProfiles, StringComparer.OrdinalIgnoreCase); var home = Store.Root;
        listKept = listKept.ContinueWith(_ => ModelList.Read(home).Save(home, files, at, needs), TaskScheduler.Default);
    }
    /// <summary>The models from last time, shown until the folders are checked. Only those in folders that are still chosen.</summary>
    async Task ShowLastModels()
    {
        if (loadedPreview != null || lastScan != null) return;
        var roots = ScanRoots().Select(r => Path.TrimEndingDirectorySeparator(r.Path) + Path.DirectorySeparatorChar).ToArray(); var home = Store.Root; var downloads = CompletedDownloads();
        var (at, models, needs) = await Task.Run(() =>
        {
            var last = ModelList.Read(home); var models = last.Models.Where(m => roots.Any(r => m.Path.StartsWith(r, StringComparison.OrdinalIgnoreCase))).Select(m => DownloadIdentity(m, downloads)).ToArray();
            return (last.At, models, last.Memory);
        });
        if (at == null || models.Length == 0 || lastScan != null || modelScan != null) return;
        libraryFiles = models; memoryProfiles = needs; lastScan = at; ForgetDeclarations(); ModelsChanged?.Invoke();
    }
    async Task ScanModels()
    {
        if (modelScan != null || loadedPreview != null) return;
        using var ct = new CancellationTokenSource(); modelScan = ct; ModelsChanged?.Invoke();
        try
        {
            var roots = ScanRoots(); var downloads = CompletedDownloads(); var home = Store.Root;
            var (result, models, profiles) = await Task.Run(() =>
            {
                var last = ModelList.Read(home); var found = ModelDiscovery.Scan(roots, ct.Token, last: last);
                var named = found.Models.Select(m => DownloadIdentity(m, downloads)).ToArray();
                return (found, named, named.Where(x => x.Launchable).DistinctBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Path, x => last.MemoryOf(x, ct.Token), StringComparer.OrdinalIgnoreCase));
            }, ct.Token);
            foreach (var m in registeredDownloads.Values.SelectMany(m => m)) if (memoryProfiles.TryGetValue(m.Path, out var known)) profiles.TryAdd(m.Path, known);
            memoryProfiles = profiles; lastScan = result.At;
            libraryFiles = models.Concat(registeredDownloads.Values.SelectMany(m => m)).DistinctBy(m => m.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            scanProblem = result.RedirectionBlocked ? "Windows blocked some model links. Close Mason, open it from the Start menu and check again."
                : result.Limited ? "There was too much to check. Add a folder closer to your models to find the rest."
                : result.Notes.Length > 0 ? $"{result.Notes.Length} {(result.Notes.Length == 1 ? "place" : "places")} couldn't be read." : "";
            scanDetails = string.Join("\n", result.Notes);
            ForgetDeclarations(); KeepModelList();
            // Cards for models from the Hugging Face cache (and older downloads) are fetched once and kept, so what
            // their card declares shows like a Mason download's.
            var cards = ModelAbilities.ReposWithoutCards(libraryFiles.Where(m => m.Launchable));
            if (cards.Length > 0) _ = Task.Run(async () => { try { using var http = new HttpClient(); if (await ModelCards.FetchMissing(http, Store.Root, cards, CancellationToken.None) > 0) DispatcherQueue.Later(ForgetDeclarations); } catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException) { } });
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { scanProblem = "Some folders couldn't be checked."; scanDetails = e.Message; }
        finally { modelScan = null; ModelsChanged?.Invoke(); }
    }
    static LocalModel DownloadIdentity(LocalModel model, DownloadedFolder[] downloads)
    {
        var job = ModelDownloadFolders.Owner(downloads, model.Path);
        // One clean name from the file ("gemma-4-26B-A4B-it · UD-Q4_K_M"); the repository id is the source.
        return job == null ? model : model with { Name = job.Format == "GGUF" || model.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? ModelNames.FromFile(Path.GetFileName(model.Path)) : job.Repository.Split('/').Last(), Source = job.Repository };
    }
    /// <summary>Adds a finished download to the list at once, without a full check of every folder.</summary>
    async Task RegisterDownload(ModelDownload job)
    {
        if (registeredDownloads.ContainsKey(job.Id) || !registeringDownloads.Add(job.Id)) return;
        try
        {
            var downloads = CompletedDownloads();
            var (models, profiles) = await Task.Run(() =>
            {
                var found = ModelDiscovery.Scan([new("Downloaded · " + job.Repository, job.Folder)], CancellationToken.None).Models.Select(m => DownloadIdentity(m, downloads)).ToArray();
                if (found.Length == 0) found = [new(job.Name, job.Folder, "Downloaded · " + job.Repository, job.Format, "Inventory only", job.Total, "Mason has no way to run this kind of file.")];
                return (found, found.Where(m => m.Launchable).DistinctBy(m => m.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(m => m.Path, m => ModelMemory.Read(m, CancellationToken.None), StringComparer.OrdinalIgnoreCase));
            });
            registeredDownloads[job.Id] = models;
            foreach (var (path, profile) in profiles) memoryProfiles[path] = profile;
            libraryFiles = models.Concat(libraryFiles).DistinctBy(m => m.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            DescribeAll(); KeepModelList(); ModelsChanged?.Invoke();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { status.Text = "The download finished but couldn't be listed: " + e.Message; }
        finally { registeringDownloads.Remove(job.Id); }
    }
    async Task SaveFolders(ModelLibrarySettings next)
    {
        SaveLibrary(next);
        modelScan?.Cancel(); while (modelScan != null) await Task.Delay(50);
        await ScanModels();
    }
    /// <summary>Asks for a folder and starts looking in it. Returns its path, or null when nothing was chosen.</summary>
    async Task<string?> AddModelFolder()
    {
        try
        {
            var folder = await new FolderPicker(AppWindow.Id).PickSingleFolderAsync();
            if (folder == null) return null;
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Path));
            if (librarySettings.Locations.FirstOrDefault(x => string.Equals(Path.TrimEndingDirectorySeparator(x.Path), path, StringComparison.OrdinalIgnoreCase)) is { } known) return known.Path;
            if (librarySettings.Locations.Count >= 30) throw new ArgumentException("Mason looks in up to 30 folders of yours. Stop looking in one first.");
            var name = Path.GetFileName(path);
            await SaveFolders(librarySettings with { Locations = librarySettings.Locations.Append(new(name.Length == 0 ? path : name, path, true)).ToList() });
            return path;
        }
        catch (Exception e) { await Notice("Model folder", e.Message); return null; }
    }
    /// <summary>What deleting a model removes: the whole folder Mason made for a download, else the model's own files.</summary>
    string[] FilesToDelete(LocalModel m)
    {
        if (ModelDownloadFolders.Owner(CompletedDownloads(), m.Path) is { } job)
        {
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(job.Folder)); var leaf = Path.GetFileName(folder);
            if ((leaf.StartsWith("mason-", StringComparison.Ordinal) || leaf.StartsWith("db-cowboy-", StringComparison.Ordinal)) && Directory.Exists(folder)) return [folder];
        }
        return ModelFiles(m);
    }
    /// <summary>Moves a model to the Recycle Bin after asking. A loaded one has to be unloaded first.</summary>
    async Task DeleteModel(LocalModel m)
    {
        if (LoadedModel(m) != null || modelServing.Starting?.Model.Path == m.Path) { await Notice("Delete model", "Unload " + ModelsPage.Name(m) + " first."); return; }
        // The image reader goes only when all of the download's folder does; other builds may use it.
        var own = FilesToDelete(m); bool reader = m.ImageReaderBytes > 0 && own.Any(f => Under(m.ImageReader, f));
        if (!await ConfirmRecycle(ModelsPage.Name(m), ModelsPage.Size(reader ? m.OnDisk : m.Bytes))) return;
        // In a Hugging Face cache the name is a link: the stored file behind it goes too, or nothing is freed.
        var files = ModelDiscovery.WithStored(own);
        try
        {
            await Task.Run(() =>
            {
                foreach (var file in files)
                    if (Directory.Exists(file)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(file, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(file, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { await Notice("Delete model", e.Message); return; }
        // The model is gone, so its finished download is too: it never comes back as a download to retry.
        try { modelDownloads?.ForgetDeleted(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        bool Same(LocalModel x) => x.Path.Equals(m.Path, StringComparison.OrdinalIgnoreCase);
        libraryFiles = libraryFiles.Where(x => !Same(x)).ToArray(); memoryProfiles.Remove(m.Path); setupDrafts.Remove(m.Path); fitAnswers.Remove(m.Path);
        foreach (var key in registeredDownloads.Keys.ToArray()) registeredDownloads[key] = registeredDownloads[key].Where(x => !Same(x)).ToArray();
        KeepModelList(); ModelsChanged?.Invoke();
    }

    // ---- loaded models and the one in use ---------------------------------------------------------------------------

    ServedModel[] Loaded() => loadedPreview ?? modelServing.Running.Where(s => s.Owner.IsRunning).ToArray();
    ServedModel? LoadedModel(LocalModel m) => Loaded().FirstOrDefault(s => s.Model.Path.Equals(m.Path, StringComparison.OrdinalIgnoreCase));
    ComposerModels ModelChoices()
    {
        List<AiEndpointProfile> saved; try { saved = Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []; } catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { saved = []; }
        return new(saved, Loaded().Select(s => s.Profile));
    }
    /// <summary>The model chat and code use now: a loaded model or a connected server. A stopped one is still named, so the
    /// message box can offer to load it.</summary>
    AiEndpointProfile? CurrentModel() => ModelChoices().Resolve(modelInUse.Id);
    ServedModel? ModelInUseNow() => CurrentModel()?.Id is { } id ? Loaded().FirstOrDefault(s => s.Profile.Id == id) : null;
    /// <summary>The file behind a connection Mason loads, when it is still on this PC.</summary>
    LocalModel? FileOf(AiEndpointProfile? profile) => profile?.ManagedCapability == null ? null
        : Loaded().FirstOrDefault(s => s.Profile.Id == profile.Id)?.Model ?? libraryFiles.FirstOrDefault(m => m.Launchable && ModelServing.ProfileId(m) == profile.Id);
    /// <summary>The name shown for a connection: its file's when Mason loads it.</summary>
    string NameOf(AiEndpointProfile profile) => FileOf(profile) is { } file ? ModelsPage.Name(file) : profile.DisplayName;

    string KeyOf(AiEndpointProfile profile) => aiSessionKeys.GetValueOrDefault(profile.Id) ?? Store.Unprotect(profile.Secret);
    /// <summary>The model one code request works with, from its first step to its review.</summary>
    SessionModel ModelFor(CodeSession session, AiEndpointProfile profile, Action<string> budget, Action<string> progress) =>
        new(new CodeLocalModel(profile, KeyOf(profile), CodeThinking.ForCode(session), budget, progress: progress), Store.Root, progress);

    /// <summary>Uses a loaded model or a connected server from the next message on. Nothing is loaded or stopped.</summary>
    void UseModel(Guid id) { modelInUse.Use(id); ModelsChanged?.Invoke(); }
    /// <summary>The first time, when nothing was ever chosen: the connected server an older session or chat used.</summary>
    void AdoptModel(Guid? saved) { if (modelInUse.Id == null && saved is { } id && ModelChoices().Choices.Any(p => p.Id == id && p.ManagedCapability == null)) UseModel(id); }
    /// <summary>Keeps the saved choice on a model that can answer: when the one in use stopped, another loaded one takes over.</summary>
    void SettleModelInUse() { if (loadedPreview == null && ModelInUseNow() is { } now) modelInUse.Use(now.Profile.Id); }

    /// <summary>A model picked to use: a loaded one switches at once, any other loads and replaces the one in use.</summary>
    async Task<bool> PickModel(LocalModel m)
    {
        if (LoadedModel(m) is { } loaded) { UseModel(loaded.Profile.Id); return true; }
        return await LoadModel(m) != null;
    }

    /// <summary>The setup the card shows for a file: changes not loaded yet, what it runs with, or the size that worked
    /// last time (the best fit when there is none), placed by Mason for the memory there is now. A setup placed by hand
    /// in the terminal is kept as it is.</summary>
    LaunchPreset SetupFor(LocalModel m)
    {
        if (setupDrafts.TryGetValue(m.Path, out var draft))
            return draft.ByHand ? draft : PlaceFor(m, draft.Context, AnswerFor(m, draft)).Setup;
        if (LoadedModel(m) is { } live) return SetupOf(live);
        var saved = LaunchPreset.Read(Store.Root, m.Path) is { } kept ? ModelsCard.Valid(kept, ProfileOf(m)) : null;
        if (saved is { ByHand: true }) return saved;
        return PlaceFor(m, saved?.Context ?? BestOf(m), fitAnswers.TryGetValue(m.Path, out var answer) ? answer : saved?.Cache is { Kv: not "f16" } ? FitChoice.Pack : FitChoice.SystemMemory).Setup;
    }
    static LaunchPreset SetupOf(ServedModel s) => new(s.Options?.ContextTokens ?? new ModelLaunchOptions().ContextTokens, s.OnGpu, s.Options?.Cache ?? new()) { ByHand = s.Options?.ByHand ?? false };
    /// <summary>The answer in force for a file: the one given on the card, else the one its setup shows.</summary>
    FitChoice AnswerFor(LocalModel m, LaunchPreset setup) => fitAnswers.TryGetValue(m.Path, out var answer) ? answer : setup.Cache is { Kv: not "f16" } ? FitChoice.Pack : FitChoice.SystemMemory;

    /// <summary>Loads a file with a setup (its own when null). It replaces the one in use, or the same file's running copy;
    /// <paramref name="alongside"/> keeps the others. A request being answered keeps its model until it ends.</summary>
    async Task<ServedModel?> LoadModel(LocalModel m, LaunchPreset? chosen = null, bool alongside = false)
    {
        if (modelLoad != null) { status.Text = "Another model is loading. Wait for it or cancel it first."; return null; }
        modelNote = null;
        if (CantRun(m) is { } reason)
        {
            // A build Mason manages is updated first, and then the same load goes ahead.
            if (m.Launchable && ModelPickState(m).Kind == ModelPickKind.NeedsRuntime && await UpdateFor(m) && CantRun(m) is not { }) return await LoadModel(m, chosen, alongside);
            if (CantRun(m) is { } still && !(m.Launchable && ModelPickState(m).Kind == ModelPickKind.NeedsRuntime)) await Notice("Model", still.Length > 0 ? still : reason);
            return null;
        }
        try { ReloadRuntimePaths(); } catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException) { await Notice("Model settings", "Your model settings couldn't be read: " + error.Message); return null; }
        if (!libraryReadable) ReadLibrarySettings();
        if (!libraryReadable) { await Notice("Model settings", LibraryUnread); return null; }
        if (!ModelServing.HasRuntime(m, librarySettings)) { engineNote = "Set up the engine for " + ModelsPage.Name(m) + " here, then load it."; OpenModels(ModelsView.Engine); return null; }

        var setup = ModelsCard.Valid(chosen ?? SetupFor(m), ProfileOf(m));
        var loaded = Loaded(); var current = CurrentModel(); var ids = loaded.Select(s => s.Profile.Id).ToArray(); var id = ModelServing.ProfileId(m);
        var replacing = ModelInUse.Replaces(id, current?.Id, ids, alongside) is { } stop ? loaded.First(s => s.Profile.Id == stop) : null;
        bool takesOver = ModelInUse.TakesOver(id, current?.Id, ids, alongside, current is { ManagedCapability: null });
        StopMeasuring();
        // The device is the one the room says; the start chooses again if it is gone.
        var device = setup.Gpu && m.Format == "GGUF" ? RoomFor(m)?.Adapters.FirstOrDefault()?.Device ?? "" : "";
        using var ct = new CancellationTokenSource(); modelLoad = ct; modelLoaded = false; loadingModel = m.Path; if (takesOver) cardPath = m.Path; modelServing.ClearFailure(); ModelsChanged?.Invoke();
        try
        {
            Task<ServedModel> Start(bool gpu) => modelServing.Start(m, librarySettings, gpu, Path.Combine(AppContext.BaseDirectory, "model-runtime"), ct.Token, null,
                new ModelLaunchOptions(setup.Context) { Cache = setup.Cache ?? new(), ByHand = setup.ByHand, Device = device }, null, replacing);
            ServedModel served;
            try { served = await Start(setup.Gpu); }
            catch (ModelGpuUnavailableException error)
            {
                ct.Token.ThrowIfCancellationRequested();
                if (!await OfferModelCpuRetry(error.Message)) throw;
                served = await Start(false);
            }
            // The model runs, whatever is wrong with the list of connections (docs/design/review-fixes.md §26); its note says so.
            string? unsaved = null;
            try { SaveConnection(served.Profile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { unsaved = "It loaded, but its connection isn’t saved. " + e.Message; }
            var ran = SetupOf(served);
            LaunchPreset.Save(Store.Root, m.Path, ran.Context, ran.Gpu, ran.Gpu ? ran.Cache : null, ran.ByHand);
            setupDrafts.Remove(m.Path);
            if (takesOver) modelInUse.Use(served.Profile.Id);
            var note = served.Profile.Checks.LastOrDefault() is { } check && check.State != "Passed" ? "It loaded, but its test reply needs attention: " + check.Detail : served.StartNote;
            if ((unsaved ?? note) != null) modelNote = (m.Path, string.Join("\n", new[] { unsaved, note }.Where(n => n != null)));
            if (served.ReaderNote != null) _ = RefreshLlamaNotice(false);
            modelLoaded = true;
            return served;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception e) { modelNote = (m.Path, "It didn’t load. " + e.Message.ReplaceLineEndings(" ").Trim()); return null; }
        finally { modelLoad = null; loadingModel = null; SettleModelInUse(); ForgetDeclarations(); AfterModelsMoved(); _ = RefreshGpu(); }
    }
    void SaveConnection(AiEndpointProfile profile)
    {
        aiSessionKeys[profile.Id] = "";
        var saved = Store.ToChange<List<AiEndpointProfile>>("ai-connections.json") ?? [];
        Store.Write("ai-connections.json", saved.Where(x => x.Id != profile.Id).Append(profile with { Sampling = profile.Sampling ?? saved.FirstOrDefault(x => x.Id == profile.Id)?.Sampling }).ToList());
    }
    /// <summary>Stops a loaded model, after the request it is answering. Another loaded one is used next, if there is one.</summary>
    async Task UnloadModel(ServedModel s)
    {
        if (!unloading.Add(s.Id)) return;
        ModelsChanged?.Invoke();
        try
        {
            await modelServing.Idle(s.Profile.Id, CancellationToken.None);
            if (modelServing.Running.Any(x => x.Id == s.Id)) modelServing.Stop(s);
            var saved = Store.ToChange<List<AiEndpointProfile>>("ai-connections.json") ?? [];
            if (saved.Any(x => x.Id == s.Profile.Id && x.Endpoint == s.Profile.Endpoint)) Store.Write("ai-connections.json", saved.Select(x => x.Id == s.Profile.Id ? x with { Checks = [] } : x).ToList());
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { await Notice("Unload", e.Message); }
        finally { unloading.Remove(s.Id); SettleModelInUse(); AfterModelsMoved(); _ = RefreshGpu(); }
    }
    void AfterModelsMoved() { refreshAiConnectionList?.Invoke(); UpdateTitleModel(); ModelsChanged?.Invoke(); }

    // ---- memory -----------------------------------------------------------------------------------------------------

    /// <param name="room">The reading of the device it goes on, when that is known.</param>
    FitHistory? HistoryOf(LocalModel m, LaunchPreset setup, GpuSample? room = null)
    {
        if (!setup.Gpu) return null;
        var key = (m.Path, setup.Cache ?? new(), FitHistory.Device(room ?? gpuSample));
        if (!fitHistories.TryGetValue(key, out var history)) fitHistories[key] = history = FitHistory.Open(Store.Root, m, librarySettings.LlamaServer, key.Item3, key.Item2);
        return history;
    }
    ModelMemoryProfile? TunedProfile(LocalModel m, LaunchPreset setup, GpuSample? room = null) => ModelsCard.Tuned(ProfileOf(m), setup, HistoryOf(m, setup, room));
    /// <summary>What a loaded model holds where it runs: measured while it loaded, else the estimate for its setup.</summary>
    double HeldGiB(ServedModel s) => (s.OnGpu ? s.MemoryGiB : null) ?? ModelMemory.Assess(TunedProfile(s.Model, SetupOf(s)), null, SetupOf(s).Context).LowGiB ?? 0;
    HeldMemory Held(ServedModel s) => new(HeldGiB(s), s.Options?.Device ?? "", !s.OnGpu);
    /// <summary>The loaded models that stay while this one is used: all others, except the one it would replace.</summary>
    ServedModel[] Staying(LocalModel m)
    {
        var replaced = LoadedModel(m) == null ? ModelInUseNow()?.Id : null;
        return Loaded().Where(s => s.Id != replaced && !s.Model.Path.Equals(m.Path, StringComparison.OrdinalIgnoreCase)).ToArray();
    }
    /// <summary>The reading as it will be when this file loads, with the device it goes on: the models that stay and other
    /// apps keep theirs.</summary>
    GpuSample? RoomFor(LocalModel m) => ModelsCard.Room(m.Format == "GGUF" ? gpuSample : EngineDevices.ForTransformers(gpuSample), Loaded().Select(Held).ToArray(), Staying(m).Select(Held).ToArray(), ProfileOf(m));
    /// <summary>The same with nothing else open; null when that would give back too little to speak of.</summary>
    GpuSample? OpenRoomFor(LocalModel m) => OpenRoom(m.Format == "GGUF" ? gpuSample : EngineDevices.ForTransformers(gpuSample), Loaded().Select(Held).ToArray(), Staying(m).Select(Held).ToArray(), ProfileOf(m));
    /// <summary>The file's sizes (and any other size asked for), each as it would sit wholly on the graphics card.</summary>
    ContextTile[] Tiles(LocalModel m, params int[] also) => TilesIn(m, RoomFor(m), also);
    ContextTile[] TilesIn(LocalModel m, GpuSample? room, params int[] also)
    {
        var whole = new LaunchPreset(0, true, new()); var tuned = TunedProfile(m, whole, room); var history = HistoryOf(m, whole, room); var record = RecordOf(m);
        return ModelsCard.Tiles(ProfileOf(m), tuned, room, t => ModelsCard.Past(record, history, whole, t), m.Format == "GGUF", history, room?.SystemFreeGiB, also);
    }
    /// <summary>The best fit for this computer among the file's sizes.</summary>
    int BestOf(LocalModel m) => ModelsCard.Best(Tiles(m), RecordOf(m)).Tokens;
    /// <summary>Where Mason puts a size of this file with the memory there is now.</summary>
    Placement PlaceFor(LocalModel m, int tokens, FitChoice choice) => RoomFor(m) is var room ?
        ModelsCard.Place(ProfileOf(m), room, tokens, choice, m.Format == "GGUF", HistoryOf(m, new(tokens, true, new()), room), room?.SystemFreeGiB,
            ModelsCard.Past(RecordOf(m), HistoryOf(m, new(tokens, true, new()), room), new(tokens, true, new()), tokens) == true) : null!;
    /// <summary>The fit in a list row: "Up to 64K" or "Spills at 16K".</summary>
    (string Text, bool Good) FitOf(LocalModel m) => ModelsCard.Short(Tiles(m), RecordOf(m));
    /// <summary>The largest context that fits, for choosing between models; 0 when none is known to.</summary>
    int RoomOf(LocalModel m) => Tiles(m).LastOrDefault(t => t.Good)?.Tokens ?? 0;

    /// <summary>A reading taken after this call: one already under way may have asked the engine that was just replaced.</summary>
    async Task RefreshGpuNow() { while (gpuRead != null) await Task.Delay(100); await RefreshGpu(); }
    async Task RefreshGpu()
    {
        if (gpuRead != null || loadedPreview != null) return;
        // Every program it asks has a limit of its own, so a slow engine still gives a reading: the computer's own.
        using var ct = new CancellationTokenSource(); gpuRead = ct;
        try { await FollowRuntime(); var sample = await EngineDevices.Read(librarySettings.LlamaServer, librarySettings.Python, ct.Token); if (loadedPreview != null) return; LeastUsed.Learn(Store.Root, sample); gpuSample = GpuTelemetry.Steady(gpuSample, sample); }
        catch (OperationCanceledException) { return; }
        finally { gpuRead = null; }
        ModelsChanged?.Invoke();
    }

    // ---- start ------------------------------------------------------------------------------------------------------

    FrameworkElement BuildModels(FrameworkElement connections)
    {
        ReadLibrarySettings();
        StartDownloads();
        modelScanBusy = () => modelScan != null || modelLoad != null;
        modelScanCancel = () => { modelScan?.Cancel(); CancelModelLoad(); };
        var page = BuildModelsPage(connections);
        // Readings follow while a Models page is open; the title bar list asks for its own when it opens.
        var readings = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        readings.Tick += async (_, _) => await WindowWork.Run(RefreshGpu);
        page.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (page.Visibility == Visibility.Visible) { readings.Start(); _ = RefreshGpu(); } else readings.Stop();
        });
        // Downloads move the pages, and a finished one joins the files wherever the user is.
        var downloads = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) }; string moved = "";
        downloads.Tick += (_, _) => WindowWork.Run(() =>
        {
            var jobs = Queue();
            if (downloadsPreview == null) foreach (var j in jobs) if (j.State == "Ready in library") _ = RegisterDownload(j);
            var now = string.Join(",", jobs.Where(j => !j.Terminal).Select(j => j.State + j.Received + j.Notice)) + "|" + jobs.Count(j => j.Terminal);
            if (now != moved) { moved = now; ModelsChanged?.Invoke(); }
        });
        downloads.Start();
        // The llama.cpp check is due once a day; looking every hour keeps a long-running window current.
        var runtime = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        runtime.Tick += async (_, _) => await WindowWork.Run(() => RefreshLlamaNotice(false)); runtime.Start();
        bool started = false;
        root.Loaded += async (_, _) =>
        {
            if (started) return; started = true;
            ModelNeeds.Changed += () => DispatcherQueue.Later(() => { exactNeeds.Clear(); discoverFits.Clear(); ModelsChanged?.Invoke(); });
            await ShowLastModels(); await RefreshRuntimeFacts(); _ = RefreshLlamaNotice(false); await RefreshGpu(); await ScanModels();
        };
        // Every server Mason started stops with it, loaded alongside or not.
        root.Unloaded += (_, _) => { modelScan?.Cancel(); StopMeasuring(); modelServing.Dispose(); };
        Closed += (_, _) => { readings.Stop(); downloads.Stop(); runtime.Stop(); gpuRead?.Cancel(); hubSearch?.Cancel(); CloseDiscover(); modelHub?.Dispose(); };
        return page;
    }
}
