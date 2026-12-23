using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;

namespace Mason;

/// <summary>
/// The Engine page (docs/design/models-page.md): what runs the model files on this PC (llama.cpp, Transformers, the
/// quantized runtime), the model servers found here or saved, and what llama.cpp printed. Also the llama.cpp update.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>Why the page was opened, or what its last action did.</summary>
    string engineNote = "";
    /// <summary>The install or setup in progress, in words; null when there is none.</summary>
    string? engineWork; CancellationTokenSource? engineCancel;
    bool llamaCurrent; DateTimeOffset? llamaChecked;
    /// <summary>What a llama.cpp install is called and how far it is; null for work that can't say.</summary>
    string engineTitle = ""; double? enginePart;
    (LocalAiClient.FoundServer Server, double Seconds)[]? serversFound; bool serversLooking;

    FrameworkElement EnginePage()
    {
        bool busy = engineWork != null;
        Button Do(string text, Action click, bool accent = false) { var b = Act(text, click, accent); b.IsEnabled = !busy; return b; }
        var page = Down(18);
        if (engineNote.Length > 0 && !busy) page.Children.Add(Wrapped(engineNote, 13, Ink.Muted));
        // The tab says Fix: this is what.
        if (GraphicsProblem() is { } problem) page.Children.Add(EngineProblem(problem));
        if (busy) page.Children.Add(Panel(Columns("auto * auto", 14, Pose(PoseDownloading, 46, "setting up"), Wrapped(engineWork!, 13, Ink.Text), Act("Cancel", () => engineCancel?.Cancel())), new Thickness(16, 10, 16, 10)));
        else if (llamaNotice is { } update)
        {
            var title = Txt($"llama.cpp b{update.New} is out", 15, strong: true); title.FontFamily = DisplayFont; title.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
            var get = Act("Update llama.cpp", () => _ = InstallLatestLlama(true), true, 32); get.FontSize = 13;
            page.Children.Add(TintBox(Columns("* auto", 16, Down(4, title, Across(12, Txt($"You have b{update.Old}. A loaded model keeps using it until you reload it.", 13, Ink.Muted), Link("Release notes", () => _ = Windows.System.Launcher.LaunchUriAsync(update.Page), 13))), get), Ink.Accent, new Thickness(24, 16, 24, 16), 12, title.Text));
        }

        // llama.cpp
        var llama = librarySettings.LlamaServer; bool installed = File.Exists(llama), managed = LlamaRuntime.IsManaged(llama);
        var cant = installed ? ListedFiles().Where(m => m.Format == "GGUF" && m.Launchable && !ModelPickState(m).CanPick).Select(ModelsPage.Name).Distinct().ToArray() : [];
        string whose = !installed ? "Not set up" : managed ? "managed by Mason" : "your own at " + Path.GetDirectoryName(llama);
        var name = Down(3, Txt("llama.cpp", 14, strong: true), Txt(string.Join(" · ", new[] { llamaBuild?.Build is { } b ? "b" + b : "", installed ? llamaBuild?.Backend ?? "" : "", whose }.Where(s => s.Length > 0)), 12, Ink.Muted),
            Wrapped("Runs GGUF files." + (cant.Length == 0 ? "" : $" Can’t run {string.Join(", ", cant.Take(3))}{(cant.Length > 3 ? $" and {cant.Length - 3} more" : "")}."), 12, cant.Length > 0 ? Ink.Warn : Ink.Muted));
        var news = Down(3);
        if (installed && GraphicsProblem() == null) news.Children.Add(Across(6, Spot(Ink.Good, 7), Txt(llamaCurrent && llamaNotice == null ? "Up to date" : "Working", 12, Ink.Good)));
        var build = Columns("auto auto auto auto *", 6, Txt("Build for this PC:", 12, Ink.Muted), Txt(LlamaRuntime.BackendLabel(QuickSetup.Backend(gpuSample)), 12, strong: true), Txt((gpuSample?.Adapters.FirstOrDefault() ?? gpuSample?.Chip)?.Name is { } card ? "(" + EngineDevices.ShortName(card) + ")" : "", 12, Ink.Muted), Link("Other choices", () => { }));
        ((HyperlinkButton)build.Children[3]).Click += (sender, e) => OptionMenu(LlamaRuntime.Backends.Select(x => (LlamaRuntime.BackendLabel(x), "Download and use this build")).ToArray(), -1, i => _ = InstallLatestLlama(true, LlamaRuntime.Backends[i]), 300).ShowAt((FrameworkElement)sender);
        var inside = new ToggleSwitch { IsOn = librarySettings.EmbedGguf, OnContent = "", OffContent = "", MinWidth = 0, Width = 44, IsEnabled = libraryReadable && !busy }; Accessible(inside, "Run GGUF models inside Mason");
        inside.Toggled += async (_, _) => { try { SaveLibrary(librarySettings with { EmbedGguf = inside.IsOn }); ModelsChanged?.Invoke(); } catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { await Notice("Engine", e.Message); } };
        var embed = Columns("* 44", 12, Down(2, Txt("Run GGUF models inside Mason", 13), Txt(librarySettings.EmbedGguf ? "No separate server process for the first one. Used from the next load." : "Each model runs in its own process. Used from the next load.", 12, Ink.Muted)), inside);
        var llamaRow = Rule(Down(12, Columns("* auto auto", 16, name, news, llamaNotice != null ? Do("Choose my own…", () => _ = ChooseRuntime(0)) : Across(8, Do("Choose my own…", () => _ = ChooseRuntime(0)), Do(installed ? "Update llama.cpp" : "Set up llama.cpp", () => _ = InstallLatestLlama(true), !installed))), build, embed), new Thickness(0, 0, 0, 16));

        bool python = File.Exists(librarySettings.Python), packed = File.Exists(librarySettings.QuantizedPython);
        FrameworkElement Other(string title, string what, bool ready, params Button[] buttons) => Columns("* auto auto", 16, Down(3, Txt(title, 14, strong: true), Wrapped(what, 12)), Across(6, Spot(ready ? Ink.Good : Ink.Bar, 7), Txt(ready ? "Ready" : "Not set up", 12, ready ? Ink.Good : Ink.Muted)), Across(8, buttons));
        var transformers = Rule(Other("Transformers", "Runs safetensors releases with PyTorch, using a Python you choose.", python, Do(python ? "Choose another Python…" : "Choose Python…", () => _ = ChooseRuntime(1))), new Thickness(0, 16, 0, 16));
        var quantized = Other("Quantized (GPTQ and AWQ)", "Runs 4-bit safetensors releases. Set up once. Your Python and your model files stay unchanged.", packed, Do("Choose my own…", () => _ = ChooseRuntime(2)), Do(packed ? "Set up again" : "Set up", () => _ = PrepareQuantized()));
        quantized.Margin = new Thickness(0, 16, 0, 0);
        page.Children.Add(Section("Engines", "What runs the model files on this PC", llamaRow, transformers, quantized));

        // Servers on this PC's usual ports, and the saved ones.
        if (serversFound == null && !serversLooking && loadedPreview == null) _ = DetectServers();
        var rows = Down(0); var current = CurrentModel();
        void Server(string title, string where, string state, bool good, UIElement act) => rows.Children.Add(Rule(Columns("* auto auto", 16, Down(2, Txt(title, 13, strong: true), Txt(where, 12, Ink.Muted)), Across(6, Spot(good ? Ink.Good : Ink.Bar, 7), Txt(state, 12, good ? Ink.Good : Ink.Muted)), act), new Thickness(0, 10, 0, 10)));
        foreach (var (server, seconds) in serversFound ?? [])
        {
            var s = server; bool one = s.Models.Length == 1;
            var use = Act(one ? "Use" : "Show models", () => { }); Accessible(use, (one ? "Use " : "Show models of ") + s.Name);
            use.Click += (_, _) => { if (one) UseServer(s, s.Models[0]); else if (s.Models.Length > 0) OptionMenu(s.Models.Select(m => (m, s.Name)).ToArray(), -1, i => UseServer(s, s.Models[i]), 320).ShowAt(use); };
            use.IsEnabled = s.Models.Length > 0;
            Server(s.Name, new Uri(s.Endpoint).Authority + " · " + (one ? s.Models[0] : $"{s.Models.Length} models"), $"Answered in {seconds:0.0} s", true, use);
        }
        var connections = SavedConnections(out var unread);
        foreach (var p in connections.Where(p => serversFound?.Any(f => p.Endpoint.TrimEnd('/').StartsWith(f.Server.Endpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) != true))
        {
            bool used = p.Id == current?.Id;
            var use = Act("Use", () => UseModel(p.Id)); use.IsEnabled = !used && p.ForChat; Accessible(use, "Use " + p.DisplayName);
            var edit = Act("Edit", () => { selectManagedAiConnection?.Invoke(p.Id); OpenModels(ModelsView.Connections); }); Accessible(edit, "Edit " + p.DisplayName);
            Server(p.DisplayName, (Uri.TryCreate(p.Endpoint, UriKind.Absolute, out var u) ? u.Authority : p.Endpoint) + (p.Model.Length > 0 ? " · " + p.Model : ""), used ? "In use" : "Saved", used, Across(8, edit, use));
        }
        bool none = rows.Children.Count == 0; if (none) rows.Children.Add(Txt(serversLooking ? "Looking for model servers on this PC…" : "No other model servers found on this PC.", 13, Ink.Muted));
        if (unread != null) rows.Children.Insert(0, Wrapped(unread, 13, Ink.Warn));
        var more = Across(8, Act("Look again", () => { serversFound = null; _ = DetectServers(); }), Act("Add a server…", () => OpenModels(ModelsView.Connections))); if (!none) more.Margin = new Thickness(0, 12, 0, 0);
        page.Children.Add(Section("Connections", "Model servers Mason can use but doesn’t start or stop", none ? [Columns("* auto", 12, rows, more)] : [rows, more]));

        var log = ModelInUseNow()?.Log is { Length: > 0 } running && File.Exists(running) ? running : NewestLog();
        var openLog = Act("Open log", () => { if (log != null) try { Process.Start(new ProcessStartInfo(log) { UseShellExecute = true }); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { status.Text = e.Message; } }); openLog.IsEnabled = log != null;
        page.Children.Add(Section("Engine output", null, Columns("* auto", 12, Wrapped($"What the engine printed while loading and running {(ModelInUseNow() is { } l ? ModelsPage.Name(l.Model) : "the last model")}. Kept under 10 MB per model.", 12), openLog)));
        return page;
    }
    Border Section(string title, string? note, params UIElement[] rows)
    {
        var heading = Txt(title, 15, strong: true); heading.FontFamily = DisplayFont; heading.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        var head = Down(2, heading); if (note != null) head.Children.Add(Txt(note, 12, Ink.Muted)); head.Margin = new Thickness(0, 0, 0, 14);
        return Panel(Down(0, [head, .. rows]), new Thickness(24, 20, 24, 20));
    }
    /// <param name="unread">Why there are none although some may be saved: docs/design/review-fixes.md §26.</param>
    List<AiEndpointProfile> SavedConnections(out string? unread)
    {
        unread = null;
        try { return (Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []).Where(p => p.ManagedCapability == null).ToList(); }
        catch (IOException e) { unread = e.Message; return []; }
    }
    static string? NewestLog()
    {
        try
        {
            var folder = Path.Combine(Store.Root, "model-servers");
            return Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles("*.log", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // ---- connected servers --------------------------------------------------------------------------------------------

    async Task DetectServers()
    {
        if (serversLooking) return; serversLooking = true; ModelsChanged?.Invoke();
        try
        {
            using var client = new LocalAiClient(); using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var clock = Stopwatch.StartNew(); var found = await client.Detect(ct.Token);
            serversFound = found.Select(f => (f, clock.Elapsed.TotalSeconds)).ToArray();
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { serversFound = []; }
        finally { serversLooking = false; ModelsChanged?.Invoke(); }
    }
    /// <summary>Uses a model of a server found on this PC, saving the connection the first time.</summary>
    void UseServer(LocalAiClient.FoundServer server, string model)
    {
        AiEndpointProfile? connection;
        try
        {
            var saved = Store.ToChange<List<AiEndpointProfile>>("ai-connections.json") ?? [];
            connection = saved.FirstOrDefault(p => p.Endpoint.TrimEnd('/') == server.Endpoint.TrimEnd('/') && p.Model == model);
            if (connection == null) { connection = new AiEndpointProfile { Name = server.Name + " · " + model, Endpoint = server.Endpoint, Model = model }; Store.Write("ai-connections.json", saved.Append(connection).ToList()); refreshAiConnectionList?.Invoke(); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _ = Notice("AI connection", e.Message); return; }
        UseModel(connection.Id);
    }

    // ---- runtimes ---------------------------------------------------------------------------------------------------

    /// <summary>Uses a runtime the user points at: 0 llama-server.exe, 1 Python, 2 a prepared quantized runtime.</summary>
    async Task ChooseRuntime(int which)
    {
        if (engineWork != null) return;
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id); picker.FileTypeFilter.Add(".exe");
            var file = await picker.PickSingleFileAsync(); if (file == null) return;
            SaveLibrary(which switch { 0 => librarySettings with { LlamaServer = file.Path }, 1 => librarySettings with { Python = file.Path }, _ => librarySettings with { QuantizedPython = file.Path } }, which);
            engineNote = "Saved. It is used from the next load."; llamaCurrent = false;
            await RefreshRuntimeFacts(); await RefreshLlamaNotice(true);
        }
        catch (Exception e) { await Notice("Engine", e.Message); }
    }
    async Task PrepareQuantized()
    {
        if (engineWork != null) return;
        if (Loaded().Any(x => ModelAdapters.IsQuantized(x.Model))) { await Notice("Quantized runtime", "Unload your quantized models before updating their runtime."); return; }
        if (!File.Exists(librarySettings.Python)) { await ChooseRuntime(1); if (!File.Exists(librarySettings.Python)) return; }
        if (!await AskFirst("Set up the quantized runtime?", "Mason downloads its Python packages into a folder of its own, based on the Python you chose. It needs Python 3.10 to 3.13 and PyTorch 2.8 or newer with CUDA. Model files are not downloaded.", "Set up")) return;
        await EngineWork("Setting up the quantized runtime…", async ct =>
        {
            var path = await QuantizedRuntime.Prepare(librarySettings.Python, Path.Combine(AppContext.BaseDirectory, "model-runtime"), ct, message => DispatcherQueue.TryEnqueue(() => SayEngine(message)));
            SaveLibrary(librarySettings with { QuantizedPython = path }, 2); await RefreshRuntimeFacts();
            return "The quantized runtime is ready. Load a GPTQ or AWQ model on the Models page.";
        });
    }
    void SayEngine(string message) { if (engineWork == null) return; engineWork = message; ModelsChanged?.Invoke(); }
    /// <summary>One install or setup at a time, with its progress and Cancel on the page. Returns whether it worked.</summary>
    async Task<bool> EngineWork(string start, Func<CancellationToken, Task<string>> work)
    {
        using var ct = new CancellationTokenSource(); engineCancel = ct; engineWork = start; engineTitle = start.TrimEnd('…'); enginePart = null; engineNote = ""; ModelsChanged?.Invoke();
        try { engineNote = await work(ct.Token); return true; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { engineNote = "Cancelled. What you had is unchanged."; return false; }
        catch (Exception e) { engineNote = "That didn’t work: " + e.Message + " What you had is unchanged."; return false; }
        finally { engineWork = null; engineCancel = null; enginePart = null; ModelsChanged?.Invoke(); }
    }

    // ---- llama.cpp updates --------------------------------------------------------------------------------------------

    /// <summary>Checked at start and once a day (runtime-check.json); only the build Mason manages gets a notice.</summary>
    async Task RefreshLlamaNotice(bool force)
    {
        if (loadedPreview != null) return;
        await FollowRuntime();
        var server = librarySettings.LlamaServer;
        try
        {
            var check = await Task.Run(() => LlamaRuntime.CheckDaily(Store.Root, server, force, CancellationToken.None));
            engineLacks = LlamaRuntime.Lacks(Store.Root, server);
            SetLlamaNotice(LlamaRuntime.Notice(llamaBuild, check)); llamaChecked = LlamaRuntime.IsManaged(server) ? check.Checked : null;
            llamaCurrent = llamaNotice == null && LlamaRuntime.IsManaged(server) && check.Build is { } latest && llamaBuild?.Build >= latest && check.Backend == LlamaRuntime.BackendKey(server);
            ModelsChanged?.Invoke();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { }
    }
    /// <summary>Installs the newest llama.cpp for a build (the one in use, or what suits this PC) and, when asked, offers to
    /// reload the model in use on it. Used by this page, the card's "Update llama.cpp and load" and the title bar.</summary>
    async Task<bool> InstallLatestLlama(bool askReload, string? chosen = null)
    {
        if (engineWork != null) return false;
        var backend = chosen ?? llamaNotice?.Backend ?? (File.Exists(librarySettings.LlamaServer) ? LlamaRuntime.BackendKey(librarySettings.LlamaServer) : QuickSetup.Backend(gpuSample ?? await EngineDevices.Read(librarySettings.LlamaServer, librarySettings.Python, CancellationToken.None)));
        LlamaRelease? release; int beyond = await LlamaRuntime.Beyond(Store.Root, librarySettings.LlamaServer, CancellationToken.None);
        try { using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) }; release = await LlamaRuntime.Latest(http, backend, CancellationToken.None, beyond); }
        catch (Exception e) when (e is IOException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { await Notice("llama.cpp", "Couldn't reach GitHub to find the newest llama.cpp: " + e.Message); return false; }
        if (release?.For(backend) is not { } files) { await Notice("llama.cpp", "No llama.cpp release has a " + LlamaRuntime.BackendLabel(backend) + " build for Windows yet."); return false; }
        if (beyond > 0 && release.Build <= beyond && backend == LlamaRuntime.BackendKey(librarySettings.LlamaServer)) { await Notice("llama.cpp", $"You have b{beyond}, the newest llama.cpp there is. Mason looks for a newer one every day."); return false; }
        if (!await AskFirst("Install llama.cpp " + release.Tag + "?", LlamaRuntime.BackendLabel(backend) + "\n" + string.Join("\n", files.Select(a => a.Name + " · " + HubFormat.Size(a.Size)))
            + "\n\nFrom github.com/ggml-org/llama.cpp. Each file is checked against the release before it is unpacked. Your current build stays " + (LlamaRuntime.IsManaged(librarySettings.LlamaServer) ? "installed until the new one has served a reply" : "on disk") + ", and a loaded model keeps using it until you reload it.", "Download and install")) return false;
        var before = librarySettings.LlamaServer; var label = runtimeFacts.BuildLabel;
        bool worked = await EngineWork($"Downloading llama.cpp {release.Tag}…", async ct =>
        {
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            var path = await LlamaRuntime.Install(http, release, backend, message => DispatcherQueue.TryEnqueue(() => SayEngine(message)), ct, part => DispatcherQueue.TryEnqueue(() => { if (engineWork != null) enginePart = part; }));
            SaveLibrary(librarySettings with { LlamaServer = path }, 0); await RefreshRuntimeFacts();
            return $"Installed llama.cpp {release.Tag}. It is used from the next load.";
        });
        if (worked) await RefreshGpuNow();
        await RefreshLlamaNotice(true);
        if (worked && askReload && ModelInUseNow() is { } live && !ModelAdapters.UsesPython(live.Model)) await ReloadOnNewBuild(live, before, label, release.Tag);
        return worked;
    }
    /// <summary>The engine is too old for a model: the build that may run it, stable or not, is offered.</summary>
    async Task<bool> UpdateFor(LocalModel m) { LlamaRuntime.SaveLack(Store.Root, librarySettings.LlamaServer, m.Path); return await InstallLatestLlama(false); }
    /// <summary>"Reload NAME on b13019?": if the new build can't run it, Mason goes back to the old one.</summary>
    async Task ReloadOnNewBuild(ServedModel live, string before, string label, string tag)
    {
        var name = ModelsPage.Name(live.Model);
        if (!await AskFirst($"Reload {name} on {tag}?", $"It keeps running on {label} until you reload it. If {tag} can't run it, Mason goes back to {label}.", "Reload")) return;
        // The new engine may use the graphics chip where the old one couldn't, so Mason places it again.
        var setup = SetupOf(live); var placed = setup.ByHand ? setup : PlaceFor(live.Model, setup.Context, AnswerFor(live.Model, setup)).Setup;
        if (await LoadModel(live.Model, placed) != null) { engineNote = $"{name} answered on {tag}."; ModelsChanged?.Invoke(); return; }
        if (modelNote is not { } failed) return;   // cancelled: it stays stopped
        try { SaveLibrary(librarySettings with { LlamaServer = before }, 0); } catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { return; }
        await RefreshRuntimeFacts(); await RefreshGpuNow(); await RefreshLlamaNotice(true);
        await LoadModel(live.Model, setup);
        engineNote = $"{tag} couldn’t run {name}, so Mason went back to {label}. {failed.Text}"; ModelsChanged?.Invoke();
    }
}
