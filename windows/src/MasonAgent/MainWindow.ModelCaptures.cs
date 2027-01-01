using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mason.Code;

namespace Mason;

/// <summary>
/// Design review only (MASON_UI_CAPTURE with a throwaway MASON_DATA_HOME): the Models screens with stand-in files, readings
/// and loaded models, so every state in docs/design/models-page.md can be drawn without starting a model.
/// </summary>
public sealed partial class MainWindow
{
    sealed class StandInHost : IModelHost
    {
        public bool IsRunning => true; public uint ExitCode => 0; public int ProcessId => 0; public Guid? Lifetime => null; public bool Embedded => false;
        public void Stop() { } public void Dispose() { }
    }

    void AddModelCaptures()
    {
        if (Environment.GetEnvironmentVariable("MASON_UI_CAPTURE") is not { Length: > 0 }) return;
        const double GiB = 1024d * 1024 * 1024;
        var folder = Path.Combine(Store.Root, "Models"); const string added = @"D:\AI\models";
        LocalModel File(string name, string quant, double gib, bool own) => new(name, Path.Combine(own ? folder : added, $"{name}-{quant}.gguf"), "", "GGUF", "Chat", (long)(gib * GiB), "") { FileType = quant };
        var ink = File("Inkling-2-Mini", "IQ4_NL", 16.4, true); var inkXl = File("Inkling-2-Mini", "Q4_K_XL", 16.4, true);
        var gemma = File("gemma-4-26B-A4B-it", "Q5_K_S", 17.6, true); var lfm = File("LFM3-Omni-2B", "BF16", 3.2, true);
        var qwen = File("Qwen4-35B-A3B", "IQ1_S", 19.8, false); var ocr = File("OCRia-1", "Q8_0", 4.8, false); var coder = File("Qwen3-Coder-30B", "Q4_K_M", 18.0, true);
        var reader = File("mmproj-Inkling-2-Mini", "F16", 0.9, true) with { Role = AgentRole.Projector };
        LocalModel[] files = [ink, inkXl, gemma, lfm, qwen, ocr, coder];
        // What each needs at 16K, and how much 16K more takes.
        (LocalModel Model, double At16, double Per16)[] needs = [(ink, 18.2, .5), (inkXl, 18.2, .5), (gemma, 20.8, 1.75), (lfm, 4.9, 1), (qwen, 23.3, 2), (ocr, 6.5, 1), (coder, 21.2, 1.8)];

        void Scene(ServedModel[] loaded, Guid? used)
        {
            openPreview = null; newerPreview = null; discoverAlone = false; discoverArriving = null; discoverOpening.Clear(); discoverFailed.Clear(); discoverMissing.Clear(); discoverSearch = null; discoverSearchProblem = ""; hubCard = null;
            modelScan?.Cancel(); loadedPreview = loaded; libraryFiles = [.. files, reader]; setupDrafts.Clear(); cardPath = null; modelNote = null; filesFolder = null; filesFilter = ""; engineNote = "";
            downloadsPreview = null; engineWork = null; enginePart = null; serversFound = []; spacePreview = ((long)(27.5 * GiB), "C:"); llamaChecked = DateTimeOffset.Now; hubPreview = null; ClearHubSearch(); loadingModel = null; modelLoad = null;
            librarySettings = librarySettings with { Locations = [new("models", added, true)], IncludeCommon = true, LlamaServer = StandInServer() };
            llamaBuild = new(librarySettings.LlamaServer, 13019, "", new HashSet<string>(), "CUDA"); runtimeFacts = new(true, 13019, null, true, false, []); llamaCurrent = true; SetLlamaNotice(null);
            lastScan = DateTimeOffset.UtcNow.AddMinutes(-2); scanProblem = "";
            memoryProfiles = needs.ToDictionary(n => n.Model.Path, n => new ModelMemoryProfile(n.Model.Bytes, n.Per16 * GiB / 16384, (n.At16 - n.Per16) * GiB - n.Model.Bytes, 131072, "") { Blocks = 48 }, StringComparer.OrdinalIgnoreCase);
            double apps = 1.2, held = loaded.Sum(s => s.MemoryGiB ?? 0);
            gpuSample = new(DateTimeOffset.Now, [new("0", "NVIDIA GeForce RTX 4090", 4, 24 * 1024, (apps + held) * 1024, (24 - apps - held) * 1024)], [], null, null) { SystemTotalGiB = 64, SystemFreeGiB = 40 };
            declarations.Clear();
            foreach (var m in files)
            {
                bool code = m != ocr;
                var said = new ModelDeclaration { ToolCalls = code ? true : null, Thinks = code && m != lfm && m != coder ? true : null, Vision = !code ? null : m != coder };
                declarations[m.Path] = (said.Chips() is { Length: > 0 } chips ? [new(ModelDeclaration.SourceLabel("file"), chips)] : [], said, null);
            }
            modelRecords = new(StringComparer.OrdinalIgnoreCase)
            {
                [ModelAbilities.KeyFor(ink)] = new() { Contexts = { ["131072"] = new() { Starts = 1, MemoryGiB = 21.7 } } },
                [ModelAbilities.KeyFor(qwen)] = new() { Speed = new() { TokensPerSecond = 48 } },
                [ModelAbilities.KeyFor(coder)] = new() { Speed = new() { TokensPerSecond = 131.3 } }
            };
            modelInUse.Use(used); modelsSeen = ""; titleModelShown = "";
        }
        static string StandInServer()
        {
            var file = Path.Combine(LlamaRuntime.ManagedRoot, "b13019-cuda-12.4", "llama-server.exe"); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (!System.IO.File.Exists(file)) { System.IO.File.WriteAllText(file, ""); System.IO.File.WriteAllText(Path.Combine(Path.GetDirectoryName(file)!, "ggml-cuda.dll"), ""); }
            return file;
        }
        ServedModel Served(LocalModel m, int context)
        {
            var need = needs.First(n => n.Model == m); var id = ModelServing.ProfileId(m);
            return new(id, m, new AiEndpointProfile { Id = id, Name = ModelsPage.Name(m), Endpoint = "http://127.0.0.1:18310/", Model = ModelsPage.Name(m), ManagedCapability = AiCapability.Chat }, new StandInHost(), "", new(context)) { MemoryGiB = need.At16 + need.Per16 * (context / 16384 - 1) };
        }
        void Show(ServedModel[] loaded, ServedModel? used, ModelsView view = ModelsView.Card) { Scene(loaded, used?.Profile.Id); Navigate("Models"); OpenModels(view); ModelsChanged?.Invoke(); }
        void Press(string name, Action<Button>? with = null) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            await Task.Delay(250);
            if (modelsPage != null && Controls(modelsPage).OfType<Button>().FirstOrDefault(b => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(b).StartsWith(name, StringComparison.Ordinal)) is { } button)
                if (with != null) with(button); else ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button)).Invoke();
        });

        // The boards of docs/design/mockups-shared-memory: a 192 GB computer whose Radeon shares its memory.
        void Halo(string name, string quant, double gib, double context16, double extra, int most, string backend, int size, bool tools)
        {
            Show([], null); var folder2 = Path.Combine(Store.Root, "Models");
            var m = new LocalModel(name, Path.Combine(folder2, name + "-" + quant + ".gguf"), "", "GGUF", "Chat", (long)(gib * GiB), "") { FileType = quant };
            libraryFiles = [.. files, m]; memoryProfiles[m.Path] = new ModelMemoryProfile(m.Bytes, context16 * GiB / 16384, extra * GiB, most, "") { Blocks = 60 };
            var said = new ModelDeclaration { ToolCalls = tools ? true : null, Vision = true }; declarations[m.Path] = ([], said, null);
            EngineDevice[] found = backend == "cpu" ? [] : [new("Vulkan0", "AMD Radeon 8065S (RADV STRIX_HALO)", 163840, 154010) { Shared = true }];
            gpuSample = EngineDevices.Combine(found, backend, new(DateTimeOffset.Now, [], [], "", null), [new("AMD Radeon(TM) 8065S Graphics", backend == "cpu" ? 163840 : 0, 0)], (182.4, 172.8));
            llamaBuild = llamaBuild! with { Backend = backend == "cpu" ? "CPU" : "Vulkan" }; cardPath = m.Path; if (size > 0) setupDrafts[m.Path] = PlaceFor(m, size, FitChoice.SystemMemory).Setup; ModelsChanged?.Invoke();
        }
        extraCaptures.Add(("models-shared-fits", () => Halo("NemoChonk-Nano-95B-A7B-Preview", "Q8_K_XL", 54, 3.4, 1.1, 32768, "vulkan", 0, true)));
        extraCaptures.Add(("models-shared-too-big", () => Halo("Example-Large-230B", "Q6_K", 140, 2.8, 2.1, 262144, "vulkan", 131072, true)));
        extraCaptures.Add(("models-engine-cannot", () => Halo("NemoChonk-Nano-95B-A7B-Preview", "Q8_K_XL", 54, 3.4, 1.1, 32768, "cpu", 0, true)));
        extraCaptures.Add(("models-engine-fix", () => { Halo("NemoChonk-Nano-95B-A7B-Preview", "Q8_K_XL", 54, 3.4, 1.1, 32768, "cpu", 0, true); OpenModels(ModelsView.Engine); }));
        extraCaptures.Add(("models-too-big-computer", () => Halo("Example-Huge-240B", "Q8_0", 243, 1, 3.1, 131072, "vulkan", 0, true)));

        // Discover shows the list in this data folder (discover-cache.json); without one it reads today's.
        DiscoverDay? keptDay = null;
        void Find(string search = "", Func<DiscoverModel[], DiscoverSpot>? at = null)
        {
            if (keptDay != null) { discoverDay = keptDay; keptDay = null; discoverOpened.Clear(); }
            var live = Served(ink, 32768); Show([live], live, ModelsView.Discover); discoverBack.Clear(); discoverKeep = new(); discoverOrder = DiscoverOrder.BestMatch; discoverFound = null; SetSearchText(""); Enter(new(DiscoverStep.Home), 0);
            if (search.Length > 0) { SetSearchText(search); StartSearch(false); discoverFound = KnownDay()?.Models; ModelsChanged?.Invoke(); }
            if (at != null && KnownDay() is { Models.Length: > 0 } day) GoTo(at([.. DayHits().Where(h => h.Fit is { Enough: true, Here.Length: 0 }).OrderByDescending(h => h.Model.Trending).Select(h => h.Model).Concat(day.Models)]));
        }
        extraCaptures.Add(("models-discover", () => Find()));
        extraCaptures.Add(("models-discover-lower", () => { Find(); DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () => { await Task.Delay(400); modelsScroll?.ChangeView(null, 9999, null, true); }); }));
        extraCaptures.Add(("models-discover-search", () => Find("reads images, under 20 GB")));
        extraCaptures.Add(("models-discover-model", () => Find(at: m => new(DiscoverStep.Model, m[0].Id))));
        // docs/design/model-pages.md: choosing a build on the card, slow lines, the search and "nothing else open".
        void Builds(LocalModel on, bool other)
        {
            var live = Served(coder, 16384); Show([live], live); const string repo = "maker/Qwen3-Coder-30B-GGUF"; HubVariant V(string quant, double gib) => new($"Qwen3-Coder-30B-{quant}.gguf", "GGUF", [new($"Qwen3-Coder-30B-{quant}.gguf", (long)(gib * GiB), "", true)], "");
            var small = File("Qwen3-Coder-30B", "IQ3_XXS", 12.3, true) with { Source = repo }; var used = coder with { Source = repo }; libraryFiles = [.. libraryFiles.Where(f => f != coder), used, small];
            memoryProfiles[small.Path] = new ModelMemoryProfile(small.Bytes, 1.8 * GiB / 16384, 1.4 * GiB, 262144, "") { Blocks = 48 }; declarations[small.Path] = declarations[coder.Path];
            discoverOpened["maker/Qwen3-Coder-30B"] = new() { Id = "maker/Qwen3-Coder-30B", Architecture = "qwen3moe", Parameters = 30_500_000_000, Context = 262144, Build = new(repo, "", "", false, [V("IQ1_S", 8.4), V("IQ1_M", 8.7), V("IQ2_XXS", 9.1), V("Q2_K_XL", 9.7), V("IQ3_XXS", 12.3), V("Q3_K_XL", 14.2), V("IQ4_XS", 16.3), V("Q4_K_M", 18), V("Q4_K_XL", 18.8), V("Q8_K_XL", 23.5)]) };
            if (other) cardPath = small.Path; ModelsChanged?.Invoke();
        }
        extraCaptures.Add(("models-builds", () => { Builds(coder, false); Press("Choose a build"); }));
        extraCaptures.Add(("models-build-switch", () => Builds(coder, true)));
        extraCaptures.Add(("models-build-get", () => { Builds(coder, false); if (CardModel() is { } m && FamilyOf(m) is { } family) PickOnCard(m, family, family.Build!.Variants[6]); if (hubCard is { } hub) hubCard = hub with { Profile = new ModelMemoryProfile(16.1 * GiB, 1.8 * GiB / 16384, .9 * GiB, 262144, "") { Blocks = 48 } }; ModelsChanged?.Invoke(); }));
        // Other apps hold 8.2 GB of graphics memory; the least they ever held is 0.8.
        void Busy2()
        {
            double held = loadedPreview!.Sum(s => s.MemoryGiB ?? 0); var chip = gpuSample!.Adapters[0] with { UsedMiB = (8.2 + held) * 1024, FreeMiB = Math.Max(0, 24 - 8.2 - held) * 1024 };
            gpuSample = gpuSample with { Adapters = [chip], SystemFreeGiB = 22.4 }; openPreview = new(new Dictionary<string, double> { [LeastUse.Key(chip)] = .8 * 1024 }, 10); fitsFor = null;
        }
        extraCaptures.Add(("models-room", () => { var s = Served(ocr, 32768); Show([s], s); Busy2(); ModelsChanged?.Invoke(); }));
        void Room(bool alone, Func<DiscoverModel[], DiscoverSpot>? at = null) { Find(at: at); Show([], null, ModelsView.Discover); Busy2(); discoverAlone = alone; modelsSeen = ""; ModelsChanged?.Invoke(); }
        extraCaptures.Add(("models-discover-room", () => { Room(false); DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () => { await Task.Delay(400); if (modelsTools.Content is Button open) OpenWhatFits(open); }); }));
        extraCaptures.Add(("models-discover-room-on", () => Room(true)));
        extraCaptures.Add(("models-discover-room-search", () => { Room(false); SetSearchText("qwen"); StartSearch(false); discoverFound = []; modelsSeen = ""; ModelsChanged?.Invoke(); }));
        extraCaptures.Add(("models-discover-room-model", () => Room(false, m => new(DiscoverStep.Model, m.FirstOrDefault(x => OtherFit(x) != null)?.Id ?? m[0].Id))));
        extraCaptures.Add(("models-discover-room-model-on", () => Room(true, m => new(DiscoverStep.Model, m[0].Id))));
        void First(int there, int total) { Find(); var day = KnownDay(); discoverDay = null; discoverArriving = ([.. (day?.Models ?? []).Take(there)], total); keptDay = day; modelsSeen = ""; ModelsChanged?.Invoke(); }
        extraCaptures.Add(("models-discover-arriving", () => First(3, 24)));
        extraCaptures.Add(("models-discover-first", () => First(0, 0)));
        void Unread(bool reading) { Find(at: m => new(DiscoverStep.Model, m[0].Id)); if (ModelOf(discoverAt.Id) is not { } m) return; discoverOpened[m.Id] = m with { Unread = true, Missed = true, Build = null }; var day = KnownDay()!; keptDay = day; discoverDay = day with { Models = [.. day.Models.Where(x => x.Id != m.Id)] }; if (reading) discoverOpening[m.Id] = DateTime.UtcNow.AddSeconds(-20); else discoverFailed.Add(m.Id); modelsSeen = ""; ModelsChanged?.Invoke(); }
        extraCaptures.Add(("models-discover-loading", () => Unread(true)));
        extraCaptures.Add(("models-discover-failed", () => Unread(false)));
        void Asked(string words, bool asking, string problem, bool found = false) { Find(words); discoverFound = found ? [] : null; if (asking) discoverSearch = new(); discoverSearchProblem = problem; modelsSeen = ""; ModelsChanged?.Invoke(); }
        extraCaptures.Add(("models-discover-searching", () => Asked("qwen", true, "")));
        extraCaptures.Add(("models-discover-no-answer", () => Asked("qwen", false, "Hugging Face didn’t answer.")));
        extraCaptures.Add(("models-discover-no-match", () => Asked("quasar 900b", false, "", true)));
        extraCaptures.Add(("models-discover-title", () => { Find(); OpenTitleList(); }));

        // A model running without the image reader beside it, with and without a newer llama.cpp that may read it.
        void WithoutReader(bool newer)
        {
            var live = Served(gemma, 32768) with { ReaderNote = ModelLoadLog.ReaderOff(true, true) };
            Show([live], live); if (newer) SetLlamaNotice(new(13638, 13019, "CUDA", "b13638", new Uri("https://github.com/ggml-org/llama.cpp/releases/tag/b13638"), "cuda-12.4")); ModelsChanged?.Invoke();
        }
        extraCaptures.Add(("models-reader-off", () => WithoutReader(true)));
        extraCaptures.Add(("models-reader-off-newest", () => WithoutReader(false)));
        extraCaptures.Add(("models-start", () => Show([], null)));
        extraCaptures.Add(("models-picker", () => { Show([], null); Press("Choose a model"); }));
        extraCaptures.Add(("models-picker-hub", () =>
        {
            Show([], null);
            HubRow Row(string id, string quant, double gib, string fit, string why) { var v = new HubVariant(quant, "GGUF", [new(id + "-" + quant + ".gguf", (long)(gib * GiB), "", true)], ""); return new(new(id, "", [], 0, ""), new(id, "", "", false, [v]), v, fit, why, true); }
            hubPreview = [Row("unsloth/Qwen3-Coder-30B-A3B-Instruct", "Q4_K_M", 18, "Up to 16K", "Best fit for this PC"), Row("unsloth/Qwen3.8-27B", "Q4_K_XL", 17.7, "Up to 16K", "Calls tools, thinks"),
                Row("bartowski/Qwen2.5-Coder-7B-Instruct", "Q5_K_M", 5.7, "Up to 32K", "Leaves room for other apps"), Row("Qwen/Qwen3.5-4B", "Q8_0", 4.8, "Up to 128K", "Small and quick")];
            Press("Choose a model", b => OpenPicker(b, false, "qwen"));
        }));
        // A Hugging Face model on the card before it is downloaded: being read, read, and unreadable.
        void Hub(bool read, bool failed)
        {
            Show([], null); var v = new HubVariant("Q4_K_M", "GGUF", [new("Qwen3-Coder-30B-A3B-Instruct-Q4_K_M.gguf", (long)(17.3 * GiB), "", true)], ""); const string id = "unsloth/Qwen3-Coder-30B-A3B-Instruct-GGUF";
            hubPreview = []; OpenHub(new(id, "", [], 0, ""), new(id, "0123456789abcdef0123456789abcdef01234567", "", false, [v]), v);
            if (hubCard is not { } hub) return;
            hubCard = hub with
            {
                Failed = failed, Model = read ? hub.Model with { FileType = "Q4_K_M", Architecture = "qwen3moe" } : hub.Model,
                Profile = read ? new ModelMemoryProfile(17.1 * GiB, 1.8 * GiB / 16384, .9 * GiB, 262144, "") { Blocks = 48, HostWeightBytes = .2 * GiB, LayerBytes = [.. Enumerable.Repeat(.35 * GiB, 48)] } : null,
                About = read ? ([], new ModelDeclaration { ToolCalls = true }, null) : null
            };
            ModelsChanged?.Invoke();
        }
        extraCaptures.Add(("models-hub-reading", () => Hub(false, false)));
        extraCaptures.Add(("models-hub-card", () => Hub(true, false)));
        extraCaptures.Add(("models-hub-failed", () => Hub(false, true)));
        extraCaptures.Add(("models-too-big", () => { Show([], null); cardPath = qwen.Path; setupDrafts[qwen.Path] = PlaceFor(qwen, ModelLadder.Steps(ProfileOf(qwen))[^1], FitChoice.SystemMemory).Setup; ModelsChanged?.Invoke(); }));
        extraCaptures.Add(("models-loading", () => { Show([], null); loadingModel = ink.Path; modelLoad = new(); ModelsChanged?.Invoke(); }));
        extraCaptures.Add(("models-running", () => { var s = Served(coder, 16384); Show([s], s); }));
        extraCaptures.Add(("models-changed", () => { var s = Served(coder, 16384); Show([s], s); setupDrafts[coder.Path] = new(32768, true, new()); ModelsChanged?.Invoke(); }));
        extraCaptures.Add(("models-alongside", () => { var s = Served(lfm, 32768); Show([s], s); cardPath = ocr.Path; setupDrafts[ocr.Path] = new(16384, true, new()); ModelsChanged?.Invoke(); }));
        extraCaptures.Add(("models-both", () => { var s = Served(lfm, 32768); Show([s, Served(ocr, 16384)], s); }));
        extraCaptures.Add(("models-both-other", () => { var s = Served(lfm, 32768); Show([s, Served(ocr, 16384)], s); cardPath = ocr.Path; ModelsChanged?.Invoke(); }));
        // The Files and Engine panels (docs/design/mockups-files-engine).
        LlamaNotice Newer() => new(13102, 13019, "CUDA", "b13102", new Uri("https://github.com/ggml-org/llama.cpp/releases/tag/b13102"), "cuda-12.4");
        ModelDownload Glimmer(double got, string state = "Downloading") => new() { Repository = "maker/Muse-Glimmer-1.5-30B-GGUF", Variant = "Q5_K_L", Format = "GGUF", State = state, Files = [new("a", (long)(18.4 * GiB), "", true)], Received = (long)(got * GiB), BytesPerSecond = 58e6, LastByteAt = DateTimeOffset.UtcNow, Detail = state == "Needs attention" ? DownloadRetry.Stopped(new HttpRequestException()) : "" };
        extraCaptures.Add(("models-panels", () => { Show([], null); downloadsPreview = [Glimmer(9.6)]; SetLlamaNotice(Newer()); ModelsChanged?.Invoke(); }));
        extraCaptures.Add(("models-panels-full", () => { Show([], null); spacePreview = ((long)(3.1 * GiB), "C:"); engineWork = "Downloading"; engineTitle = "Downloading llama.cpp b13102"; enginePart = .64; ModelsChanged?.Invoke(); }));
        extraCaptures.Add(("models-panels-none", () => { Show([], null); libraryFiles = []; ModelsChanged?.Invoke(); }));
        extraCaptures.Add(("models-panels-stopped", () => { Show([], null); downloadsPreview = [Glimmer(9.6, "Needs attention"), Glimmer(1, "Paused") with { Id = Guid.NewGuid() }]; ModelsChanged?.Invoke(); }));
        ModelDownload Waiting() => Glimmer(9.6) with { BytesPerSecond = 0, Notice = DownloadRetry.Line("Connection lost.", 8) };
        extraCaptures.Add(("models-panels-waiting", () => { Show([], null); downloadsPreview = [Waiting()]; ModelsChanged?.Invoke(); }));
        extraCaptures.Add(("models-files-waiting", () => { Show([], null, ModelsView.Files); downloadsPreview = [Waiting()]; ModelsChanged?.Invoke(); }));
        extraCaptures.Add(("models-files-stopped", () => { Show([], null, ModelsView.Files); downloadsPreview = [Glimmer(9.6, "Needs attention") with { Detail = DownloadRetry.Stopped(new UnauthorizedAccessException()) }]; ModelsChanged?.Invoke(); }));
        extraCaptures.Add(("models-files", () => Show([], null, ModelsView.Files)));
        // A newer version of a model that is here (docs/design/model-pages.md §7): offered, on its way, and waiting for the model to be unloaded.
        void Newest2(ModelsView view, string state = "", string detail = "")
        {
            var home = Guid.NewGuid(); var here = coder with { Path = Path.Combine(folder, "mason-" + home.ToString("N"), Path.GetFileName(coder.Path)), Source = "maker/Qwen3-Coder-30B-GGUF" }; var build = new HubVariant("Qwen3-Coder-30B-Q4_K_M.gguf", "GGUF", [new("Qwen3-Coder-30B-Q4_K_M.gguf", (long)(18.3 * GiB), "", true)], "");
            var need = needs.First(n => n.Model == coder); needs = [.. needs, (here, need.At16, need.Per16)]; var live = Served(here, 16384); Show([live], live, view); libraryFiles = [.. libraryFiles.Where(f => f != coder), here]; declarations[here.Path] = declarations[coder.Path];
            newerPreview = m => state.Length == 0 && (m == here || m == ink) ? new("maker/Qwen3-Coder-30B-GGUF", build, (long)(6.8 * GiB), new ModelDownload { Id = home }) : null;
            if (state.Length > 0) downloadsPreview = [new() { Repository = "maker/Qwen3-Coder-30B-GGUF", Variant = build.Name, Format = "GGUF", StorageRoot = folder, Home = home, Files = [new("a", (long)(6.8 * GiB), "", true)], State = state, Detail = detail, Received = (long)((detail.Length > 0 ? 6.8 : 3.1) * GiB), BytesPerSecond = 58e6, LastByteAt = DateTimeOffset.UtcNow }];
            ModelsChanged?.Invoke();
        }
        extraCaptures.Add(("models-newer", () => Newest2(ModelsView.Card)));
        extraCaptures.Add(("models-newer-coming", () => Newest2(ModelsView.Card, "Downloading")));
        extraCaptures.Add(("models-newer-waiting", () => Newest2(ModelsView.Card, "Paused", ModelDownload.WaitsDetail)));
        extraCaptures.Add(("models-files-newer", () => Newest2(ModelsView.Files)));
        extraCaptures.Add(("models-files-newer-waiting", () => Newest2(ModelsView.Files, "Paused", ModelDownload.WaitsDetail)));
        extraCaptures.Add(("models-files-downloading", () =>
        {
            Show([], null, ModelsView.Files);
            downloadsPreview = [new() { Repository = "unsloth/Qwen3-Coder-30B-A3B-Instruct-GGUF", Variant = "Q4_K_M", Format = "GGUF", State = "Downloading", Files = [new("a", (long)(18 * GiB), "", true)], Received = (long)(7.4 * GiB), BytesPerSecond = 61e6, LastByteAt = DateTimeOffset.UtcNow }];
            libraryFiles = [.. files, new("nomic-embed-text", Path.Combine(added, "nomic-embed-text-Q8_0.gguf"), "", "GGUF", "Embeddings", (long)(.14 * GiB), "Turns text into numbers for search. It can’t chat or write code.") { FileType = "Q8_0" }];
            ModelsChanged?.Invoke();
        }));
        extraCaptures.Add(("models-engine", () =>
        {
            var s = Served(ink, 65536); serversFound = [(new("Ollama", "http://127.0.0.1:11434/", ["qwen3:8b"]), .1)]; Show([s], s, ModelsView.Engine);
        }));
        extraCaptures.Add(("models-engine-update", () => { Show([], null, ModelsView.Engine); SetLlamaNotice(new(13102, 13019, "CUDA", "b13102", new Uri("https://github.com/ggml-org/llama.cpp/releases/tag/b13102"), "cuda-12.4")); ModelsChanged?.Invoke(); }));

        // Chat and code share the model in use: the title bar list and the Thinking menu over both.
        void Over(string page, LocalModel m, int context, Action? then = null) { var s = Served(m, context); Scene([s], s.Profile.Id); Navigate(page); if (page == "Code") captureModelThread?.Invoke(false); else captureModelChat?.Invoke(); ModelsChanged?.Invoke(); UpdateTitleModel(); then?.Invoke(); }
        extraCaptures.Add(("title-list-chat", () => Over("Chat", ink, 65536, OpenTitleList)));
        extraCaptures.Add(("title-list-code", () => Over("Code", coder, 16384, OpenTitleList)));
        extraCaptures.Add(("title-list-two", () => { Over("Chat", lfm, 32768); loadedPreview = [Served(lfm, 32768), Served(ocr, 16384)]; ModelsChanged?.Invoke(); OpenTitleList(); }));
        extraCaptures.Add(("chat-thinking", () => Over("Chat", ink, 65536, () => captureThinking?.Invoke(false))));
        extraCaptures.Add(("code-thinking", () => Over("Code", ink, 65536, () => captureThinking?.Invoke(true))));
        extraCaptures.Add(("code-images", () => { Over("Code", coder, 16384); captureModelThread?.Invoke(true); }));
        extraCaptures.Add(("code-images-loading", () => { Over("Code", coder, 16384); loadingModel = ink.Path; modelLoad = new(); captureModelThread?.Invoke(true); ModelsChanged?.Invoke(); }));
    }
    /// <summary>Set by the code and chat pages for the captures above: the sample thread (with the images card), the sample
    /// chat, and opening the Thinking menu (true for code).</summary>
    Action<bool>? captureModelThread; Action? captureModelChat; Action<bool>? captureThinking;
}
