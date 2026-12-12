using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Mason.Code;

namespace Mason;

/// <summary>
/// The Models page (docs/design/models-page.md, boards M1–M5): a header with five tabs — In use, Picks for this PC,
/// Library, Discover, Engines — over the tab bodies. The page reads what the library closure in
/// MainWindow.ModelLibrary.cs knows (models found, memory profiles, declarations, records, the GPU reading) through
/// <see cref="ModelsHost"/>, and starts, stops and sets up models through the same code paths as before. Earlier panels
/// that keep working as they are (runtime setup, connection editor, model folders) open over the page from the tab that
/// owns them.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>What the Models page needs from the library closure.</summary>
    sealed class ModelsHost
    {
        public required Func<LocalModel[]> Models;
        public required Func<GpuSample?> Gpu;
        public required Func<LocalModel, ModelMemoryProfile?> Profile;
        public required Func<LocalModel, (AbilityGroup[] Groups, ModelDeclaration? Merged, string? Specialty)?> Described;
        public required Func<LocalModel, ModelRecord?> Record;
        /// <summary>Starts a model with a context, on the graphics card or not, a Thinking choice (null: the model's saved
        /// one), with an optional draft model.</summary>
        public required Func<LocalModel, int?, bool?, ThinkingMode?, string?, CachePlan?, Task<AiEndpointProfile?>> Start;
        public required Func<Task> Scan;
        public required Func<DateTimeOffset?> LastScan;
        public required Action AddFolder;
        public required Action OpenLocations;
        /// <summary>Shows one of the earlier panels (2 runtimes, 5 connections) over the page; -1 for the folders panel.</summary>
        public required Action<int> Classic;
        public required Func<string> LlamaPath, PythonPath, QuantizedPath;
        public required Func<Task> ChooseLlama;
        public required Func<Task> CheckRuntimes;
        public required Action<int> SetupRuntime;
        public required FrameworkElement Status;
    }

    Action<int>? selectModelsTab;
    Action? refreshModelsPage;
    readonly Dictionary<string, (double? Tps, double? First)> measuredSpeed = new(StringComparer.OrdinalIgnoreCase);

    FrameworkElement BuildModelsPage(ModelsHost h, FrameworkElement classic)
    {
        int tab = 0;
        string? setupPath = null;
        int origin = 0;
        var drafts = new Dictionary<string, (int Context, bool Gpu, ThinkingMode Thinking)>(StringComparer.OrdinalIgnoreCase);
        var cacheDrafts = new Dictionary<string, CachePlan>();
        var rememberSetup = true;
        async Task<bool> ConfirmAction(string title, string message, string action)
        {
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme,
                Title = title, Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = action, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        const double GiB = ModelsPage.GiB;
        double systemGiB = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / GiB;
        PcMemory Pc() => PcMemory.From(h.Gpu(), systemGiB, llamaBuild?.Backend ?? "");
        ServedModel[] Live() => modelServing.Running.Where(s => s.Owner.IsRunning).ToArray();
        ServedModel? LiveFor(LocalModel m) => Live().FirstOrDefault(s => s.Model.Path.Equals(m.Path, StringComparison.OrdinalIgnoreCase));
        HashSet<string> hidden;
        try { hidden = new(Store.Read<List<string>>("hidden-models.json") ?? [], StringComparer.OrdinalIgnoreCase); } catch { hidden = new(StringComparer.OrdinalIgnoreCase); }

        ModelItem Info(LocalModel m)
        {
            var about = h.Described(m); var profile = h.Profile(m); var pc = Pc();
            double? Need(int t) => ModelsPage.NeededGiB(profile, t) ?? ModelsPage.NeededGiB(m.Bytes, t);
            var folder = Path.GetDirectoryName(m.Path);
            var projector = h.Models().FirstOrDefault(x => x.Role == AgentRole.Projector && string.Equals(Path.GetDirectoryName(x.Path), folder, StringComparison.OrdinalIgnoreCase));
            return new(m, ModelsPage.Job(m, about?.Merged, about?.Specialty), about?.Merged, about?.Specialty, h.Record(m), profile,
                profile == null ? ModelsPage.Fit(Need, m.Bytes, pc) : ModelsPage.Fit(profile, m.Bytes, pc), ModelsPage.Room(Need, pc.UsableGiB, profile?.MaxContext), ModelPickState(m), projector);
        }
        ModelItem[] Items() => h.Models().Where(m => !hidden.Contains(m.Path)).Select(Info).ToArray();

        // ---- frame ------------------------------------------------------------------------------------------------
        var body = new Grid { VerticalAlignment = VerticalAlignment.Top };
        var bodyScroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(32, 24, 32, 24) };
        var tabRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 22 };
        var chipHost = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        var downloadsList = new StackPanel { Spacing = 14, Width = 400 };
        var downloadsFlyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight, Content = downloadsList };
        var downloadsButton = new Button { Height = 28, MinHeight = 28, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(14), Flyout = downloadsFlyout };
        var overlay = new Grid { Visibility = Visibility.Collapsed };
        var title = Txt("Models", 20, strong: true);
        var headerGrid = Columns("auto auto *  auto", 28, title, tabRow, new Border(), chipHost);
        var header = Painted(new Border { Child = headerGrid, Padding = new Thickness(32, 14, 32, 0), BorderThickness = new Thickness(0, 0, 0, 1) }, (b, dark) => b.BorderBrush = InkBrush(Ink.Hair, dark));
        var page = new Grid();
        page.RowDefinitions.Add(new() { Height = GridLength.Auto }); page.RowDefinitions.Add(new() { Height = GridLength.Auto }); page.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        page.Children.Add(header); Grid.SetRow(h.Status, 1); page.Children.Add(h.Status); Grid.SetRow(bodyScroll, 2); page.Children.Add(bodyScroll);
        Grid.SetRowSpan(overlay, 3); page.Children.Add(overlay);

        // An earlier panel over the page, closed with Close or Escape.
        var overlayTitle = Txt("", 17, strong: true);
        var overlayBody = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        var overlayGrid = new Grid { RowSpacing = 12 }; overlayGrid.RowDefinitions.Add(new() { Height = GridLength.Auto }); overlayGrid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        void CloseOverlay() { overlay.Visibility = Visibility.Collapsed; overlayBody.Content = null; Show(); }
        overlayGrid.Children.Add(Columns("* auto", 8, overlayTitle, Act("Close", CloseOverlay))); Grid.SetRow(overlayBody, 1); overlayGrid.Children.Add(overlayBody);
        var overlayPanel = Panel(overlayGrid, new Thickness(20), 12); overlayPanel.Margin = new Thickness(32, 24, 32, 24);
        overlay.Children.Add(new Border { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(75, 0, 0, 0)) }); overlay.Children.Add(overlayPanel);
        overlay.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Escape) { e.Handled = true; CloseOverlay(); } };
        void Open(string name, int classicPage)
        {
            overlayTitle.Text = name; overlayBody.Content = classic; overlay.Visibility = Visibility.Visible; h.Classic(classicPage);
            if (classicPage == -1) h.OpenLocations();
        }

        void Tabs()
        {
            tabRow.Children.Clear();
            int count = Items().Count(i => i.Job != ModelJob.Companion);
            for (int i = 0; i < ModelsPage.Tabs.Length; i++)
            {
                int at = i; bool on = i == tab;
                var label = Txt(ModelsPage.Tabs[i], 13, on ? Ink.Text : Ink.Muted, strong: on);
                var inner = Across(6, label);
                if (i == 2 && count > 0) inner.Children.Add(Txt(count.ToString(CultureInfo.InvariantCulture), 12, Ink.Faint));
                if (i == 4 && (RuntimeUpdateAvailable)) inner.Children.Add(Spot(Ink.Accent));
                var face = Painted(new Border { Child = inner, Height = 36, BorderThickness = new Thickness(0, 0, 0, 2) }, (b, dark) => b.BorderBrush = on ? InkBrush(Ink.Accent, dark) : new SolidColorBrush(Microsoft.UI.Colors.Transparent));
                var button = new Button { Content = face, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), MinHeight = 0 };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, ModelsPage.Tabs[i] + (i == 2 ? " " + count : "") + (on ? ", selected" : ""));
                button.Click += (_, _) => { tab = at; Show(); };
                tabRow.Children.Add(button);
            }
            DownloadsButton();
        }
        // models-page.md frame: the header's Downloads button, on every tab, while any download exists. While one runs it
        // is the progress chip; otherwise it says what waits ("Downloads · 2 paused", "Ready · <name>"). It opens the
        // Downloads flyout, which lists every download with its own actions.
        ModelDownload[] Queue() => downloadsPreview ?? modelDownloads?.Snapshot() ?? [];
        void DownloadsButton()
        {
            var shown = ModelsPage.DownloadsShown(Queue(), DateTimeOffset.UtcNow);
            if (shown.Length == 0) { downloadsButton.Content = Txt("Downloads", 12); chipHost.Content = downloadsButton; return; }
            if (ModelsPage.DownloadsLabel(shown) is { } words) downloadsButton.Content = Txt(words, 12, Ink.Muted);
            else
            {
                var job = shown.First(j => j.Active || j.State == "Queued");
                var bar = Meter(job.Percent / 100, Ink.Accent, 4); bar.Width = 44;
                downloadsButton.Content = Across(8, bar, Txt(ModelsPage.DownloadChip(job.Name, job.State, job.Percent) + (shown.Length > 1 ? " · +" + (shown.Length - 1).ToString(CultureInfo.InvariantCulture) + " more" : ""), 12, Ink.Muted));
            }
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(downloadsButton, "Downloads");
            chipHost.Content = downloadsButton;
            if (downloadsFlyout.IsOpen) DownloadsList();
        }
        void DownloadsList()
        {
            downloadsList.Children.Clear();
            downloadsList.Children.Add(Txt("Downloads", 14, strong: true));
            var shown = ModelsPage.DownloadsShown(Queue(), DateTimeOffset.UtcNow);
            if (shown.Length == 0) downloadsList.Children.Add(Txt("Nothing is downloading.", 12, Ink.Muted));
            foreach (var j in shown)
            {
                var id = j.Id;
                // Pause or Resume (Retry after a failure) and Cancel as links; a finished one offers Ready · Use for a minute.
                var actions = Across(12);
                if (j.State == "Ready in library") actions.Children.Add(Act("Set up model", () => { downloadsFlyout.Hide(); var m = h.Models().FirstOrDefault(x => x.Path.StartsWith(j.Folder, StringComparison.OrdinalIgnoreCase) && x.Task == "Chat") ?? h.Models().FirstOrDefault(x => x.Path.StartsWith(j.Folder, StringComparison.OrdinalIgnoreCase)); if (m != null) _ = Load(m); }, true, 26));
                foreach (var word in ModelsPage.DownloadActions(j.State))
                {
                    var w = word;
                    var link = Link(w, () => { try { if (w == "Pause") modelDownloads!.Pause(id); else if (w == "Cancel") modelDownloads!.Pause(id, true); else modelDownloads!.Resume(id); } catch (InvalidOperationException) { } DownloadsButton(); Show(); });
                    link.IsEnabled = j.State != "Pausing"; link.Padding = new Thickness(0);
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(link, w + " the download of " + j.Name);
                    actions.Children.Add(link);
                }
                var name = Txt(j.Name + " " + QuickSetup.Quant(j.Variant), 12, strong: true); name.TextTrimming = TextTrimming.CharacterEllipsis;
                downloadsList.Children.Add(Down(6, Columns("* auto", 12, name, actions), Meter(j.Percent / 100, j.State == "Downloading" ? Ink.Accent : j.State == "Ready in library" ? Ink.Good : Ink.Faint),
                    Txt(j.State == "Ready in library" ? "In the library · " + ModelsPage.Size(j.Total) : ModelsPage.DownloadLine(j.Received, j.Total, j.State, j.BytesPerSecond), 12, Ink.Muted)));
            }
        }
        void Show()
        {
            Tabs(); if (picksState == null && modelHub != null) _ = LoadPicks();
            body.Children.Clear();
            try
            {
                body.Children.Add(tab switch { 0 => InUse(), 1 => Picks(), 2 => Library(), 3 => Discover(), _ => Engines() });
            }
            catch (Exception e) { body.Children.Add(Wrapped("This tab couldn't be drawn: " + e.Message, 13, Ink.Bad)); }
        }
        selectModelsTab = i => { tab = Math.Clamp(i, 0, 4); if (overlay.Visibility == Visibility.Visible) { overlay.Visibility = Visibility.Collapsed; overlayBody.Content = null; } Show(); };
        // Earlier sections map to tabs: 0 library, 1 running, 2 runtimes, 3 discover, 4 downloads, 5 connections.
        selectModelView = old => selectModelsTab(old switch { 0 => 2, 1 => 0, 2 => 4, 3 or 4 => 3, 5 => 4, _ => 0 });
        refreshModelsPage = () => { if (overlay.Visibility != Visibility.Visible) Show(); else Tabs(); };
        findOnHub = query => { discoverQuery = query; discoverFound = null; selectModelsTab(3); _ = Search(); };
        discoverRole = role => { discoverJob = role switch { 1 => 0, 2 => 1, 3 => 2, _ => 3 }; selectModelsTab(3); _ = Search(); };
        // Design review only (MASON_UI_CAPTURE): the In use card for a stand-in loaded model that declares thinking, so
        // the Thinking select is captured without starting a model server. Nothing runs and nothing is saved.
        if (Environment.GetEnvironmentVariable("MASON_UI_CAPTURE") is { Length: > 0 })
            extraCaptures.Add(("models-inuse-thinking", () =>
            {
                var stand = new LocalModel("Qwen3-Coder-30B-A3B-Instruct-Q4_K_M", @"C:\models\Qwen3-Coder-30B-A3B-Instruct-Q4_K_M.gguf", "capture", "GGUF", "Chat", 18L << 30, "") { Role = AgentRole.Implementer, Architecture = "qwen3moe" };
                inUsePreview = new ServedModel(Guid.Empty, stand, new AiEndpointProfile { Name = "capture", Endpoint = "http://127.0.0.1:18310/", Model = "capture", ManagedCapability = AiCapability.Chat, PlanningOnlyThinking = true },
                    new PreviewHost(), "", new ModelLaunchOptions(16384).With(ThinkingMode.Planning));
                Navigate("Models and connections"); selectModelsTab(0);
            }));
        // Design review only: Discover on a repository with many quants (read from Hugging Face while the earlier screens
        // are captured), with stand-in downloads in the queue, and the header's Downloads flyout open. Nothing downloads.
        if (Environment.GetEnvironmentVariable("MASON_UI_CAPTURE") is { Length: > 0 })
        {
            const string Sample = "unsloth/Qwen3.8-27B-GGUF";
            if (modelHub != null) _ = PrefetchSample();
            async Task PrefetchSample() { discoverQuery = "Qwen3.8-27B"; discoverJob = 3; await Search(); discoverSelected = Sample; discoverRepo = null; await Inspect(Sample); }
            ModelDownload Stand(string quant, long size, string state, double share, double rate = 0) => new()
            {
                Repository = Sample, Variant = "Qwen3.8-27B-UD-" + quant + ".gguf", State = state, Received = (long)(size * share), BytesPerSecond = rate,
                Completed = state == "Ready in library" ? DateTimeOffset.UtcNow.AddHours(1) : null, Files = [new("Qwen3.8-27B-UD-" + quant + ".gguf", size, new string('0', 64), true)]
            };
            ModelDownload[] Stands() => [Stand("Q4_K_XL", 17659407264, "Downloading", .42, 48L << 20), Stand("Q6_K", 21980441504, "Paused", .18), Stand("Q5_K_M", 19870878624, "Needs attention", .73), Stand("Q4_K_M", 16564259744, "Ready in library", 1)];
            extraCaptures.Add(("models-discover-quants", () => { downloadsPreview = Stands(); Navigate("Models and connections"); selectModelsTab(3); }));
            extraCaptures.Add(("models-downloads", () =>
            {
                downloadsPreview = Stands(); Navigate("Models and connections"); selectModelsTab(3);
                DownloadsList(); downloadsFlyout.ShowAt(downloadsButton); captureFlyout = (downloadsList, downloadsFlyout);
            }));
        }

        // ---- shared rows ------------------------------------------------------------------------------------------
        FrameworkElement Section(string heading, string? caption, UIElement content, UIElement? right = null)
        {
            var top = Columns("* auto", 12, caption == null ? Txt(heading, 15, strong: true) : Down(2, Txt(heading, 15, strong: true), Txt(caption, 12, Ink.Muted)), right ?? new Border());
            return Down(10, top, content);
        }
        Grid TableHead(string widths, params string[] labels) => Columns(widths, 12, labels.Select(l => (UIElement)Caps(l)).ToArray());
        string StateWord(ModelItem i) => LiveFor(i.Model) != null ? "● Ready" : "";
        Ink FitInk(PcFitKind fit) => fit switch { PcFitKind.OnGraphicsCard or PcFitKind.Tiny => Ink.Good, PcFitKind.JustFits or PcFitKind.GraphicsAndMemory => Ink.Warn, PcFitKind.TooLarge => Ink.Bad, _ => Ink.Muted };
        async Task Load(LocalModel m, bool pages = false)
        {
            if (ModelPickState(m) is { Kind: ModelPickKind.NeedsRuntime }) { await UpdateRuntimeAndLoad(m); return; }
            if (!pages && m.Task == "Chat" && ModelsPage.Codes(Info(m).Job))
            {
                setupPath = m.Path;
                origin = tab;
                selectModelsTab?.Invoke(0);
                return;
            }
            await h.Start(m, null, null, null, null, null); Show();
        }
        async Task Say(string heading, string text) => await new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = heading, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, CloseButtonText = "OK" }.ShowAsync();

        // ---- M1 · In use ------------------------------------------------------------------------------------------
        UIElement SetupCard(ModelItem item, ServedModel? current)
        {
            var m = item.Model;
            var profile = item.Profile;
            var saved = LaunchPreset.Read(Store.Root, m.Path);
            var plan = cacheDrafts.GetValueOrDefault(m.Path, saved?.Cache ?? new CachePlan());
            int blocks = profile?.Blocks ?? 0;
            if (!CachePlan.Formats.Contains(plan.Kv) || plan.Layers > blocks || plan.Layers < -1 || plan.Layers == 0) plan = new();
            var counts = new[] { -1, plan.Layers, blocks / 4, blocks / 2, blocks * 3 / 4 }.Where(n => n != 0).Distinct().Order().ToArray();
            var layers = Select("GPU layers", counts.Select(n => n < 0 ? "All" : $"{n} of {blocks}").ToArray(), Array.IndexOf(counts,plan.Layers));
            var kv = Select("KV cache", CachePlan.Formats, Array.IndexOf(CachePlan.Formats,plan.Kv));
            ModelMemoryProfile? Tuned(CachePlan cache) => profile == null ? null : cache.Apply(profile) with {
                History = FitHistory.Open(Store.Root, m, h.LlamaPath(), FitHistory.Device(h.Gpu()), cache) };
            var best = ModelMemory.Recommend(Tuned(plan), h.Gpu(), item.Record);
            var steps = ModelLadder.Steps(profile).Append(best.Context).Distinct().Order().ToArray();
            var modes = ModelsPage.ThinkingChoices(item.Declared?.Thinks == true || item.Declared?.Reasoning.Length > 0);
            var initial = drafts.GetValueOrDefault(m.Path, (Context:saved?.Context ?? best.Context, Gpu:saved?.Gpu ?? best.Gpu, Thinking:ModelThinking.Read(Store.Root, m.Path)));
            int index = Array.IndexOf(steps, initial.Context);
            var context = Select("Context window", steps.Select(t => ModelLadder.Label(t) + " tokens").ToArray(), index < 0 ? Math.Max(0, Array.IndexOf(steps,best.Context)) : index);
            var compute = Select("Compute", ["GPU", "CPU only"], initial.Gpu ? 0 : 1);
            var thinking = Select("Thinking", modes.Select(ModelsPage.ThinkingWord).ToArray(), Math.Max(0,Array.IndexOf(modes, initial.Thinking)));
            var estimate = Down(8);
            var remember = new CheckBox { Content = "Remember context and compute after a successful load", IsChecked = rememberSetup };
            remember.Click += (_,_) => rememberSetup = remember.IsChecked == true;
            var load = Act(current == null ? "Load model" : "Switch model", () => {}, true, 34);
            var recommended = Act("Use recommended", () => {
                context.Box.SelectedIndex = Math.Max(0, Array.IndexOf(steps, best.Context));
                compute.Box.SelectedIndex = best.Gpu ? 0 : 1;
            });
            void Update()
            {
                int tokens = steps[Math.Max(0,context.Box.SelectedIndex)];
                bool gpu = compute.Box.SelectedIndex == 0;
                var mode = modes[Math.Max(0,thinking.Box.SelectedIndex)];
                drafts[m.Path] = (tokens, gpu, mode);
                kv.Box.IsEnabled = gpu;
                layers.Box.IsEnabled = gpu && blocks > 1;
                plan = new(CachePlan.Formats[Math.Max(0,kv.Box.SelectedIndex)],counts[Math.Max(0,layers.Box.SelectedIndex)]);
                cacheDrafts[m.Path] = plan;
                var tuned = Tuned(plan);
                best = ModelMemory.Recommend(tuned,h.Gpu(),item.Record);
                var fit = ModelMemory.Assess(tuned, h.Gpu(), tokens);
                estimate.Children.Clear();
                estimate.Children.Add(Caps(gpu ? "GPU MEMORY ESTIMATE" : "SYSTEM MEMORY"));
                if (gpu)
                {
                    if (tuned?.History?.Evidence(tokens) is { Length: >0 } history)
                        estimate.Children.Add(Wrapped(history, 13, Ink.Good));
                    if (profile != null) estimate.Children.Add(Wrapped(plan.Explain(profile),12,Ink.Muted));
                    estimate.Children.Add(Wrapped(fit.State == ModelFit.Tight ? "Possible / tight fit" : fit.State, 15, fit.State == ModelFit.Fits ? Ink.Good : Ink.Warn));
                    if (fit.FreeGiB is > 0 && fit.LowGiB is double low)
                        estimate.Children.Add(Meter(Math.Min(1, low/fit.FreeGiB.Value), fit.State == ModelFit.Fits ? Ink.Good : Ink.Warn, 8));
                    estimate.Children.Add(Wrapped(fit.Detail, 12, Ink.Muted));
                    if (fit.HighGiB is double high && fit.FreeGiB is double free && fit.LowGiB is double lower)
                    {
                        string room = free >= high ? $"At least {free - high:0.0} GiB estimated spare"
                            : free >= lower ? "May fit with little room for other apps" : "Try a shorter context or CPU";
                        estimate.Children.Add(Wrapped(room, 12, fit.State == ModelFit.Fits ? Ink.Good : Ink.Warn));
                    }
                    if (current != null) estimate.Children.Add(Wrapped("Includes current model usage. More memory may be available after switching.", 12));
                }
                else estimate.Children.Add(Wrapped($"CPU only. {systemGiB:0.0} GiB total RAM. Available RAM is not verified. Expect slower replies.", 13));
                if (item.Record?.At(tokens) is { } prior && (prior.Runs > 0 || prior.Starts > 0))
                    estimate.Children.Add(Wrapped(ContextAdvice.Note(tokens, item.Record, null), 12));
                context.Hint.Text = ModelLadder.Label(best.Context) + " suggested";
                compute.Hint.Text = best.Gpu ? "GPU suggested" : "CPU suggested";
                thinking.Hint.Text = ModelsPage.ThinkingHint(mode);
                recommended.IsEnabled = tokens != best.Context || gpu != best.Gpu;
            }
            context.Box.SelectionChanged += (_,_) => Update();
            compute.Box.SelectionChanged += (_,_) => Update();
            thinking.Box.SelectionChanged += (_,_) => Update();
            kv.Box.SelectionChanged += (_,_) => Update();
            layers.Box.SelectionChanged += (_,_) => Update();
            bool wasEdited = drafts.ContainsKey(m.Path);
            Update();
            if (!wasEdited) drafts.Remove(m.Path);
            load.Click += async (_,_) => {
                if (aiOperation != null || modelServing.Starting != null) { await Say("Model in use", "Wait for the current operation to finish before switching models."); return; }
                Update();
                var choice = drafts[m.Path];
                var fit = ModelMemory.Assess(Tuned(plan), h.Gpu(), choice.Context);
                bool risk = choice.Gpu && fit.State is ModelFit.Tight or ModelFit.TooLarge;
                if ((current != null || risk) && !await ConfirmAction("Review model setup",
                    (current == null ? "" : $"Stop {ModelsPage.Name(current.Model)} before loading {ModelsPage.Name(m)}?\n") +
                    $"{ModelLadder.Label(choice.Context)} / {(choice.Gpu ? "GPU" : "CPU")} / {ModelsPage.ThinkingWord(choice.Thinking)}\n" +
                    (risk ? fit.Detail : ""), current == null ? "Try anyway" : "Stop and load")) return;
                if (aiOperation != null || modelServing.Starting != null) return;
                if (current != null) try { modelServing.Stop(current); } catch (InvalidOperationException e) { await Say("Switch model", e.Message); return; }
                setupPath = m.Path;
                if (await h.Start(m, choice.Context, choice.Gpu, choice.Thinking, null, choice.Gpu ? plan : null) != null)
                {
                    if (rememberSetup && LiveFor(m) is { } actual)
                        LaunchPreset.Save(Store.Root, m.Path, actual.Options?.ContextTokens ?? choice.Context, actual.OnGpu, actual.OnGpu ? plan : null);
                    drafts.Remove(m.Path); cacheDrafts.Remove(m.Path); setupPath = null; origin = 0;
                }
                Show();
            };
            var left = Down(12);
            left.Children.Add(Columns("auto * auto",14, MascotImage(PoseChooseModel,76,"choosing a model"),
                Down(4,Caps("SET UP FOR CODING", Ink.Accent),Txt(ModelsPage.Name(m),20,strong:true),
                Txt($"{ModelLadder.QuantLabel(m)} / {ModelsPage.Size(m.Bytes)}",12,Ink.Muted)), Act("Choose model", () => { tab=2; libraryFilter=1; libraryText=""; Show(); })));
            if (current != null) left.Children.Add(Wrapped("Running now: " + ModelsPage.Name(current.Model),13,Ink.Good));
            if (modelServing.LastFailure is { } failure && failure.Model.Path == m.Path) left.Children.Add(Wrapped(failure.Reason,13,Ink.Bad));
            if (ModelLadder.PrecisionWarning(m) is { } warning) left.Children.Add(Wrapped(warning, 12, Ink.Warn));
            left.Children.Add(Columns("* * *",12, context.View, compute.View, thinking.View));
            if (m.Format == "GGUF")
            {
                kv.Hint.Text = "Quantized KV requires Flash Attention";
                layers.Hint.Text = "Fewer layers use more system RAM";
                left.Children.Add(Columns("* *",12,kv.View,layers.View));
            }
            left.Children.Add(remember);
            left.Children.Add(Across(8,load,recommended,Act("Engines",()=>{ Update(); setupPath=m.Path; tab=4; Show(); })));
            if (current != null || origin != 0) left.Children.Add(Link(current != null ? "Keep current model" : "Back to " + ModelsPage.Tabs[origin],()=>{setupPath=null;tab=origin;origin=0;Show();}));
            return Panel(Top(Columns("1.65* *",22,left,Panel(estimate,new Thickness(16)))),new Thickness(22));
        }

        FrameworkElement InUse()
        {
            var items = Items();
            var live = Live(); var chat = inUsePreview ?? live.FirstOrDefault(s => s.Model.Task == "Chat");
            var gpu = h.Gpu() is { Error: null } sample ? sample.Adapters.FirstOrDefault() : null;
            UIElement card;
            if (modelServing.Starting is { } starting)
            {
                card = Panel(Down(8, Across(8, Spot(Ink.Warn), Caps("LOADING · " + starting.Phase.ToString().ToUpperInvariant() + (starting.Percent is { } p ? $" · {p}%" : ""), Ink.Warn)),
                    Txt(ModelsPage.Name(starting.Model), 24, strong: true), Across(8, Act("Cancel", CancelModelLoad))), new Thickness(24));
            }
            else if (items.FirstOrDefault(i => i.Model.Path == setupPath && i.Model.Launchable && i.Pick.CanPick) is { } candidate && candidate.Model.Path != chat?.Model.Path)
                card = SetupCard(candidate, chat);
            else if (chat == null)
            {
                var best = items.Where(i => ModelsPage.Codes(i.Job) && i.Model.Launchable && i.Pick.CanPick)
                    .OrderByDescending(i => i.Fit == PcFitKind.OnGraphicsCard)
                    .ThenByDescending(i => i.Fit == PcFitKind.JustFits)
                    .ThenByDescending(i => i.Record?.Jobs.Coding.Completed ?? 0)
                    .ThenByDescending(i => ModelLadder.PrecisionWarning(i.Model) == null)
                    .ThenByDescending(i => i.Model.Bytes).FirstOrDefault();
                var failed = modelServing.LastFailure;
                var lines = Down(8, Txt("No model is loaded", 20, strong: true));
                if (failed != null) lines.Children.Add(Wrapped($"{ModelsPage.Name(failed.Model)} didn't load: {failed.Reason}", 13, Ink.Bad));
                if (best == null) lines.Children.Add(Across(8, Wrapped("Nothing on this PC is ready to write code yet.", 13), Act("Picks for this PC", () => { tab = 1; Show(); }, true)));
                card = best != null ? SetupCard(best, null) : Panel(Columns("auto *", 20, MascotImage(PoseChooseModel, 88, "choosing a model"), lines), new Thickness(24));
            }
            else card = LoadedCard(chat, Info(chat.Model), gpu);

            // Jobs: which model does what while Mason works.
            var jobs = Down(0, Columns("150 * 200 90", 12, Caps("JOB"), Caps("MODEL"), Caps("STATE"), new Border()));
            ModelItem? Best(Func<ModelItem, bool> wanted) => items.Where(wanted).OrderByDescending(i => i.Record?.Jobs.Coding.Completed ?? 0).ThenByDescending(i => i.Model.Bytes).FirstOrDefault();
            void JobRow(string job, string model, string detail, string state, Ink stateInk, Func<ModelItem, bool> fits, Action<ModelItem>? use, string action = "Change")
            {
                var name = Across(0, Txt(model, 13, strong: model != "None"), Txt(detail, 13, Ink.Muted));
                var change = Act(action, () => { });
                change.Click += (s, _) => Choices((FrameworkElement)s, job, items.Where(fits).Select(i => (ModelsPage.Name(i.Model) + " " + (ModelLadder.QuantLabel(i.Model) ?? ""), ModelsPage.Size(i.Model.Bytes) + " · " + ModelsPage.FitCell(i.Fit).TrimStart('●', '◐', ' '), (Action)(() => use?.Invoke(i)))));
                jobs.Children.Add(Rule(Columns("150 * 200 90", 12, Txt(job), name, Txt(state, 12, stateInk), change), new Thickness(0), 46));
            }
            var coder = chat != null ? Info(chat.Model) : null;
            var bestCoder = coder;
            JobRow("Writes code", bestCoder != null ? ModelsPage.Name(bestCoder.Model) : "None", coder != null ? " · loaded" : "", coder != null ? "● Ready" : "○ Not loaded", coder != null ? Ink.Good : Ink.Muted,
                i => ModelsPage.Codes(i.Job) && i.Model.Launchable, i => _ = Load(i.Model));
            var looker = coder != null && (coder.Declared?.ReadsImages == true || coder.Projector != null) ? coder : Best(i => ModelsPage.LooksAtPages(i.Job) && i.Model.Launchable);
            var lookerLive = looker != null && LiveFor(looker.Model) != null;
            var downloadingLooker = modelDownloads?.Snapshot().FirstOrDefault(j => j.Active && j.Tags.Contains("image-text-to-text"));
            JobRow("Looks at pages", looker != null ? ModelsPage.Name(looker.Model) : downloadingLooker?.Name ?? "None", looker == coder && looker != null ? " · loaded" : "",
                lookerLive ? "● Ready" : downloadingLooker != null ? $"◐ Downloading · {downloadingLooker.Percent:0}%" : looker != null ? "○ Not loaded" : "○ Optional", lookerLive ? Ink.Good : Ink.Muted,
                i => ModelsPage.LooksAtPages(i.Job) && i.Model.Launchable, i => _ = Load(i.Model, pages: true));
            var searchLive = live.FirstOrDefault(s => s.Model.Task is "Embeddings");
            var searcher = searchLive != null ? Info(searchLive.Model) : Best(i => i.Job == ModelJob.SearchesCode && i.Model.Launchable);
            JobRow("Searches code", searcher != null ? ModelsPage.Name(searcher.Model) : "None", searcher != null ? " · " + ModelsPage.Size(searcher.Model.Bytes) : "",
                searchLive != null || CodeSemanticIndex.Available ? "● Ready" : "○ Optional", searchLive != null || CodeSemanticIndex.Available ? Ink.Good : Ink.Muted,
                i => i.Job == ModelJob.SearchesCode && i.Model.Launchable, i => _ = Load(i.Model));
            // A draft model is suggested only when it matches the loaded model's architecture (same tokenizer family).
            var draft = coder == null ? null : items.FirstOrDefault(i => i.Model.Role == AgentRole.Draft && i.Model.Architecture.Length > 0 && i.Model.Architecture == coder.Model.Architecture);
            var draftOn = chat?.Options?.DraftPath is { } dp ? items.FirstOrDefault(i => i.Model.Path.Equals(dp, StringComparison.OrdinalIgnoreCase)) : null;
            JobRow("Drafts ahead", draftOn != null ? ModelsPage.Name(draftOn.Model) : "None", draftOn != null ? " · attached" : draft != null ? $" · {ModelsPage.Name(draft.Model)} ({ModelsPage.Size(draft.Model.Bytes)})" : "",
                draftOn != null ? "● Ready" : "○ Optional", draftOn != null ? Ink.Good : Ink.Muted,
                i => i.Model.Role == AgentRole.Draft && coder != null && i.Model.Architecture == coder.Model.Architecture,
                i => { if (chat != null) _ = Reload(chat, chat.Options?.ContextTokens, null, chat.Options?.Mode ?? ThinkingMode.On, i.Model.Path); }, draft != null && draftOn == null ? "Add · " + ModelsPage.Size(draft.Model.Bytes) : "Change");

            // This PC: graphics card, memory, processor, llama.cpp.
            UIElement Fact(string caps, string? badge, string big, string small, UIElement? extra = null)
            {
                var top = Across(8, Caps(caps)); if (badge != null) top.Children.Add(Pill2(badge, Ink.Good));
                var lines = Down(4, top, Txt(big, 14, strong: true), Txt(small, 12, Ink.Muted));
                if (extra != null) lines.Children.Add(extra);
                return Panel(lines, new Thickness(16, 14, 16, 14));
            }
            var info = GC.GetGCMemoryInfo();
            string cpu = "Processor"; try { cpu = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0")?.GetValue("ProcessorNameString") as string ?? cpu; } catch { }
            UIElement? update = llamaNotice is { } n ? Across(8, Txt($"b{n.New} is out", 12, Ink.Accent), Act("Update", () => { if (installLatestLlama != null) _ = installLatestLlama(true); })) : null;
            var strip = Columns("* * * *", 12,
                Fact("GRAPHICS CARD", gpu != null && live.Length > 0 ? "RUNS MODELS" : null, gpu?.Name.Replace("NVIDIA GeForce ", "") ?? "No graphics card reading", gpu?.TotalMiB is > 0 ? $"{(gpu.UsedMiB ?? 0) / 1024:0.0} / {gpu.TotalMiB / 1024:0.0} GB" + (gpu.Load is { } load ? $" · {load:0}%" : "") : ""),
                Fact("MEMORY", null, $"{systemGiB:0} GB", $"{info.MemoryLoadBytes / GiB:0.0} / {systemGiB:0.0} GB in use"),
                Fact("PROCESSOR", null, cpu.Trim(), $"{Environment.ProcessorCount} threads"),
                Fact("LLAMA.CPP", null, llamaBuild?.Build is { } b ? $"b{b} · {llamaBuild.Backend}" : File.Exists(h.LlamaPath()) ? "Installed" : "Not set up", LlamaRuntime.IsManaged(h.LlamaPath()) ? "managed by Mason" : h.LlamaPath().Length > 0 ? "your own" : "", update));
            return Down(24, card, Section("Jobs", "Which model does what while Mason works", jobs), strip);
        }

        async Task Reload(ServedModel served, int? context, bool? gpu, ThinkingMode thinking, string? draft)
        {
            if (!await ConfirmAction("Reload model", $"Stop {ModelsPage.Name(served.Model)} and apply the new settings?", "Reload")) return;
            if (aiOperation != null || modelServing.Starting != null) return;
            try { modelServing.Stop(served); } catch (InvalidOperationException e) { await Say("Reload model", e.Message); return; }
            await h.Start(served.Model, context, gpu, thinking, draft, served.Options?.Cache); Show();
        }

        UIElement LoadedCard(ServedModel served, ModelItem item, GpuReading? gpu)
        {
            var m = item.Model; var profile = item.Profile; var options = served.Options ?? new ModelLaunchOptions();
            measuredSpeed.TryGetValue(m.Path, out var speed);
            var left = Down(10);
            left.Children.Add(Across(8, Spot(Ink.Good), Caps(ModelsPage.StateLine(item.Job, speed.First), Ink.Good)));
            left.Children.Add(Txt(ModelsPage.Name(m), 24, strong: true));
            var publisher = ModelLadder.Repository(m)?.Split('/')[0];
            left.Children.Add(Txt(string.Join(" · ", new[] { ModelLadder.QuantLabel(m), publisher }.Where(x => !string.IsNullOrEmpty(x))), 12, Ink.Muted, mono: true));
            if (ModelLadder.PrecisionWarning(m) is { } lowPrecision) left.Children.Add(Wrapped(lowPrecision, 12, Ink.Warn));
            var tags = Across(6);
            if (m.Architecture.Length > 0) tags.Children.Add(Tag(m.Architecture));
            if (ModelsPage.Shape(item.Declared?.Parameters, null) is { Length: > 0 } shape) tags.Children.Add(Tag(shape));
            tags.Children.Add(Tag(ModelsPage.Size(m.Bytes)));
            if (profile?.MaxContext is > 0 && profile.ContextDeclared) tags.Children.Add(Tag(ModelsPage.K(profile.MaxContext) + " max context"));
            left.Children.Add(tags);
            if (served.OnGpu && profile != null && m.Format == "GGUF")
            {
                left.Children.Add(Wrapped(options.Cache.Explain(profile), 12, Ink.Muted));
                if (options.Cache.Layers <= profile.Blocks) profile = options.Cache.Apply(profile);
            }
            if (served.OnGpu && gpu?.TotalMiB is > 0 && gpu.UsedMiB is { } usedMiB)
            {
                double total = gpu.TotalMiB.Value / 1024, used = usedMiB / 1024;
                double weights = (profile?.WeightBytes ?? m.Bytes) / GiB, context = (profile?.KvBytesPerToken ?? 0) * options.ContextTokens / GiB;
                double others = Math.Max(0, used - weights - context);
                var bar = Segments(10, (weights / total, Ink.Weights), (context / total, Ink.Context), (others / total, Ink.Others));
                var (usedText, spare, spills) = ModelsPage.MemoryLine(used, total);
                left.Children.Add(Down(6, bar, Columns("auto * auto", 8, Txt(usedText + " graphics memory", 12, strong: true),
                    Txt($"weights {weights:0.0} · context {context:0.0} · other apps {others:0.0}", 12, Ink.Muted), Txt(spare, 12, spills ? Ink.Warn : Ink.Good))));
            }
            // Context window, layers and thinking, applied by reloading.
            var steps = ModelLadder.Steps(profile).Where(s => s >= 2048).ToArray(); if (steps.Length == 0) steps = [4096, 8192, 16384, 32768];
            if (!steps.Contains(options.ContextTokens)) steps = steps.Append(options.ContextTokens).Order().ToArray();
            var best = ModelMemory.Recommend(profile, h.Gpu(), item.Record);
            var contextSelect = Select("Context window", steps.Select(s => s.ToString("N0", CultureInfo.InvariantCulture) + " tokens").ToArray(), Array.IndexOf(steps, options.ContextTokens));
            bool onGpu = served.OnGpu;
            var layers = Select("On the graphics card", [options.Cache.Layers > 0 ? $"{options.Cache.Layers} layers" : "All layers", "None · processor only"], onGpu ? 0 : 1);
            // "On for planning only" is offered when the model declares thinking (its chat template or the server says so).
            bool declaresThinking = item.Declared?.Thinks == true || item.Declared?.Reasoning.Length > 0 || options.Mode == ThinkingMode.Planning;
            var thinkingModes = ModelsPage.ThinkingChoices(declaresThinking);
            var thinking = Select("Thinking", thinkingModes.Select(ModelsPage.ThinkingWord).ToArray(), Math.Max(0, Array.IndexOf(thinkingModes, options.Mode)));
            ThinkingMode Chosen() => thinkingModes[Math.Max(0, thinking.Box.SelectedIndex)];
            var reload = Act("Reload with changes", () => { }, true); reload.IsEnabled = false;
            void Hints()
            {
                bool bestContext = steps.ElementAtOrDefault(contextSelect.Box.SelectedIndex) == best.Context, bestLayers = (layers.Box.SelectedIndex == 0) == best.Gpu;
                contextSelect.Hint.Text = bestContext ? "Best for this PC" : ""; contextSelect.Hint.Foreground = InkBrush(Ink.Good, PageDark);
                layers.Hint.Text = bestLayers ? "Best for this PC" : ""; layers.Hint.Foreground = InkBrush(Ink.Good, PageDark);
                thinking.Hint.Text = ModelsPage.ThinkingHint(Chosen());
                reload.IsEnabled = steps.ElementAtOrDefault(contextSelect.Box.SelectedIndex) != options.ContextTokens || (layers.Box.SelectedIndex == 0) != onGpu || Chosen() != options.Mode;
            }
            contextSelect.Box.SelectionChanged += (_, _) => Hints(); layers.Box.SelectionChanged += (_, _) => Hints(); thinking.Box.SelectionChanged += (_, _) => Hints(); Hints();
            reload.Click += async (_, _) => await Reload(served, steps.ElementAtOrDefault(contextSelect.Box.SelectedIndex), layers.Box.SelectedIndex == 0, Chosen(), options.DraftPath);
            left.Children.Add(Columns("* * *", 12, contextSelect.View, layers.View, thinking.View));
            var lastRun = Txt(speed.Tps is { } tps ? $"Last run {tps:0} tok/s" + (speed.First is { } f ? $" · first token {f:0.00} s" : "") : "", 12, Ink.Muted);
            var test = Act("Test speed", () => { }); test.Click += async (_, _) =>
            {
                test.IsEnabled = false; lastRun.Text = "Testing…";
                try
                {
                    using var client = new LocalAiClient(); using var ct = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    var result = await client.StreamChat(served.Profile, aiSessionKeys.GetValueOrDefault(served.Profile.Id, ""), [new AiMessage("user", "Write three short sentences about building a web page.")], 160, _ => { }, ct.Token);
                    measuredSpeed[m.Path] = (result.GenerationTokensPerSecond, result.TimeToFirstTokenSeconds);
                    Show();
                }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException) { lastRun.Text = "The test reply didn't finish: " + e.Message; test.IsEnabled = true; }
            };
            var unload = Act("Unload", () => { try { modelServing.Stop(served); } catch (InvalidOperationException) { } refreshModelLibrary?.Invoke(); Show(); });
            left.Children.Add(Columns("auto auto auto * auto", 8, reload, test, unload, new Border(), lastRun));

            var table = Down(0, Caps("WHAT IT CAN DO"));
            foreach (var (ability, declared, proven, good) in ModelsPage.CanDo(item.Declared, item.Record, profile?.ContextDeclared == true ? profile.MaxContext : null, item.Projector != null))
            {
                UIElement provenCell = proven == "Pick a helper" ? Link(proven, () => { libraryFilter = 2; tab = 2; Show(); }) : Txt(proven, 12, good ? Ink.Good : Ink.Muted);
                table.Children.Add(Rule(Columns("* 100 120", 8, Txt(ability, 13), Txt(declared, 12, Ink.Muted), provenCell), new Thickness(0, 8, 0, 8)));
            }
            table.Children.Add(Wrapped(ModelsPage.CanDoFootnote, 11, Ink.Faint));
            var right = Panel(table, new Thickness(16, 14, 16, 14), 10, Ink.Hair, Ink.Paper);
            return Panel(Top(Columns("* 380", 28, left, right)), new Thickness(24));
        }

        // ---- M2 · Picks for this PC -------------------------------------------------------------------------------
        FrameworkElement Picks()
        {
            var items = Items(); var pc = Pc(); var chat = Live().FirstOrDefault(s => s.Model.Task == "Chat");
            if (picksState == null && modelHub != null) _ = LoadPicks();
            if (picksState is { Error: null })
            {
                // Sized to this PC as it is now (the graphics card reading can arrive after the candidates).
                bool Own(string id) => items.Any(i => i.Record is { Jobs.Coding.Completed: > 0 } && id.Split('/').Last().StartsWith(ModelsPage.Name(i.Model).Split('-')[0], StringComparison.OrdinalIgnoreCase));
                var sized = ModelsPage.PickOptions(picksCache, pc, Own);
                picksState = new(ModelsPage.Choose(sized.Select(o => o.Option)), sized.ToDictionary(o => o.Option, o => o.Repository), null);
            }
            var usable = pc.UsableGiB;
            var thisPc = Down(8, Caps("THIS PC"), Txt(pc.GpuName.Length > 0 ? pc.GpuName : "No graphics card reading", 15, strong: true),
                Txt(string.Join(" · ", new[] { pc.GpuGiB is { } g ? $"{g:0.0} GB graphics memory" : null, $"{systemGiB:0.0} GB system memory", llamaBuild?.Backend }.Where(x => !string.IsNullOrEmpty(x))), 12, Ink.Muted));
            if (usable is { } u)
            {
                double loaded = chat != null ? ModelsPage.NeededGiB(h.Profile(chat.Model), chat.Options?.ContextTokens ?? ModelsPage.PickContext) ?? chat.Model.Bytes / GiB : 0;
                var balanced = picksState?.Picks.Balanced;
                thisPc.Children.Add(Columns("* auto", 8, Txt("Graphics memory models can use", 12, Ink.Muted), Txt($"about {u:0.0} GB", 12, strong: true)));
                // As on board M2: the model in use in a neutral fill, the balanced pick laid over it in the accent.
                var bar = Meter(loaded / u, Ink.Neutral, 8);
                if (balanced != null)
                {
                    var over = Meter(balanced.NeededGiB / u, Ink.Accent, 8, Ink.Track);
                    over.Children.RemoveAt(0); over.Opacity = .85; bar.Children.Add(over);
                }
                thisPc.Children.Add(bar);
                var marks = Across(16);
                UIElement Dot(Ink ink) => Painted(new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center }, (b, dark) => b.Background = InkBrush(ink, dark));
                if (chat != null) marks.Children.Add(Across(5, Dot(Ink.Neutral), Txt($"In use now: {ModelsPage.Name(chat.Model)} · {loaded:0.0} GB", 12, Ink.Muted)));
                if (balanced != null) marks.Children.Add(Across(5, Dot(Ink.Accent), Txt($"Balanced pick · about {balanced.NeededGiB:0.0} GB", 12, Ink.Muted)));
                thisPc.Children.Add(marks);
            }
            var cards = new UIElement[3];
            var (quick, balancedPick, careful) = picksState?.Picks ?? (null, null, null);
            var slots = new (string Caps, string Purpose, PickOption? Pick, bool Recommended)[] { ("QUICK", "Fast replies for small fixes and questions", quick, false), ("BALANCED · RECOMMENDED", "The best fit for coding on this PC", balancedPick, true), ("MOST CAREFUL", "The largest that fits this PC", careful, false) };
            for (int i = 0; i < 3; i++)
            {
                var (caps, purpose, pick, recommended) = slots[i];
                var lines = Down(8, Caps(caps, recommended ? Ink.Accent : Ink.Faint), Txt(purpose, 12, Ink.Muted));
                if (pick == null) lines.Children.Add(Wrapped(picksState?.Error ?? (picksState == null ? "Finding models that fit this PC…" : "Nothing else fits this PC."), 13));
                else
                {
                    var onPc = items.FirstOrDefault(x => Path.GetFileName(x.Model.Path).Equals(Path.GetFileName(pick.Variant.Files[0].Path), StringComparison.OrdinalIgnoreCase));
                    lines.Children.Add(Txt(pick.Name, 17, strong: true));
                    lines.Children.Add(Txt(string.Join(" · ", new[] { pick.Publisher, QuickSetup.Quant(pick.Variant.Name) is { Length: > 0 } pq ? pq : pick.Variant.Name, ModelsPage.Size(pick.Variant.Bytes) }.Where(x => x.Length > 0)), 12, Ink.Muted, mono: true));
                    if (usable is { } uu) lines.Children.Add(Meter(pick.NeededGiB / uu, pick.Fit == PcFitKind.OnGraphicsCard ? Ink.Good : Ink.Warn));
                    lines.Children.Add(Txt(ModelsPage.FitSentence(pick.Fit, pick.Room), 12, pick.Fit == PcFitKind.OnGraphicsCard ? Ink.Good : Ink.Warn));
                    lines.Children.Add(Across(6, Txt(pick.ToolCalls ? "✓" : "○", 12, pick.ToolCalls ? Ink.Good : Ink.Faint), Txt(ModelsPage.Declares(pick.ToolCalls, pick.Thinking), 12)));
                    lines.Children.Add(Across(6, Txt(pick.PictureReader ? "✓" : "○", 12, pick.PictureReader ? Ink.Good : Ink.Faint), Txt(pick.PictureReader ? "Picture reader included" : "No picture reader", 12)));
                    var family = items.FirstOrDefault(x => x.Record is { Jobs.Coding.Runs: > 0 } && x.Model.Architecture.Length > 0 && pick.Name.Contains(ModelsPage.Name(x.Model).Split('-')[0], StringComparison.OrdinalIgnoreCase));
                    if (family != null) lines.Children.Add(Across(6, Txt("✓", 12, Ink.Good), Txt("Same family you use now: ", 12), Txt($"{family.Record!.Jobs.Coding.Completed} of {family.Record.Jobs.Coding.Runs} runs finished", 12, strong: true)));
                    var p = pick;
                    lines.Children.Add(Act(onPc != null ? "Set up model" : "Review download", () => { if (onPc != null) _ = Load(onPc.Model); else Get(p); }, recommended));
                }
                cards[i] = Panel(lines, new Thickness(18), 12, recommended ? Ink.Accent : Ink.Line);
            }
            // The coding test table: every model on this PC that could write code.
            var rows = Down(0, TableHead("* 120 150 90 90 120", "MODEL", "FINISHED", "TOOL CALLS", "SCENARIOS", "SPEED", ""));
            foreach (var i in items.Where(i => i.Job is not ModelJob.Companion and not ModelJob.SearchesCode && i.Model.Task == "Chat").OrderByDescending(i => LiveFor(i.Model) != null).ThenByDescending(i => i.Record?.Jobs.Test != null))
            {
                var name = Across(6, Txt(ModelsPage.Name(i.Model), 13, strong: true), Txt(ModelLadder.Quant(i.Model) ?? "", 11, Ink.Muted, mono: true));
                if (LiveFor(i.Model) != null) name.Children.Add(Txt("· in use", 12, Ink.Muted));
                UIElement[] cells;
                if (!ModelsPage.Codes(i.Job))
                {
                    name.Children.Add(Txt(i.Job == ModelJob.LooksAtPages ? "· reads pictures, can't write code" : "· " + (i.Specialty ?? "not for coding"), 12, Ink.Muted));
                    cells = [name, Txt("not for coding", 12, Ink.Faint), new Border(), new Border(), new Border(), new Border()];
                }
                else
                {
                    bool running = testRunning == i.Model.Path;
                    var item = i;
                    var go = Act(running ? testProgress : i.Record?.Jobs.Test == null ? ModelsPage.TestButton(i.Model.Bytes, measuredSpeed.GetValueOrDefault(i.Model.Path).Tps) : "Run again", () => _ = CodingTest(item.Model));
                    go.IsEnabled = testRunning == null && i.Pick.CanPick && i.Model.Launchable;
                    if (i.Record?.Jobs.Test is { } t)
                    {
                        var (finished, tools, tests, tps, good) = ModelsPage.TestRow(t);
                        cells = [name, Txt(finished, 12, good ? Ink.Good : Ink.Bad), Txt(tools, 12), Txt(tests, 12, t.Passing == t.Of ? Ink.Good : Ink.Warn), Txt(tps, 12, Ink.Muted), go];
                    }
                    else cells = [name, Txt("not tested", 12, Ink.Faint), new Border(), new Border(), new Border(), go];
                }
                rows.Children.Add(Rule(Columns("* 120 150 90 90 120", 12, cells), new Thickness(0), 46));
            }
            if (rows.Children.Count == 1) rows.Children.Add(Txt("No model on this PC writes code yet.", 13, Ink.Muted));
            // Searches code.
            var searcher = items.FirstOrDefault(i => i.Job == ModelJob.SearchesCode);
            var search = Panel(Columns("auto * auto", 12, Caps("SEARCHES CODE"),
                Txt(searcher != null ? $"{ModelsPage.Name(searcher.Model)} · {ModelsPage.Size(searcher.Model.Bytes)} · installed" + (CodeSemanticIndex.Available ? " · on" : "") : "No code-search model on this PC", 13),
                Link("See code-search models", () => { discoverJob = 2; discoverFound = null; tab = 3; Show(); _ = Search(); })), new Thickness(16, 12, 16, 12));
            return Down(20, Panel(thisPc, new Thickness(18)), Columns("* * *", 14, cards), Wrapped(ModelsPage.PicksFootnote, 12, Ink.Faint),
                Section("How your models do on Mason's coding test", ModelsPage.TestCaption, rows), search);
        }

        async Task LoadPicks()
        {
            if (modelHub == null || picksLoading) return;
            picksLoading = true;
            try
            {
                using var ct = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                picksCache = await ModelsPage.ReadPicks(modelHub, Store.Root, null, ct.Token);
                picksState = new((null, null, null), [], null);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidDataException) { picksState = new((null, null, null), [], "Picks need Hugging Face, which didn't answer: " + e.Message); }
            finally { picksLoading = false; }
            if (tab is 0 or 1 && overlay.Visibility != Visibility.Visible) Show();
        }
        async Task ReviewDownload(HubRepository repo, HubVariant variant)
        {
            var folder = downloadSettings.Folder;
            if (modelDownloads == null || !await ConfirmAction("Review download", $"{repo.Id}\n{string.Join("\n",variant.Files.Select(f=>f.Path))}\n{ModelsPage.Size(variant.Bytes)} to {folder}\nYour running model will not change.", "Download")) return;
            try { modelDownloads.Enqueue(repo, variant, folder); }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException) { await Say("Download", e.Message); }
            Show();
        }
        async void Get(PickOption pick)
        {
            if (modelDownloads == null || picksState?.Repos.GetValueOrDefault(pick) is not { } repo) return;
            await ReviewDownload(repo, pick.Variant);
        }

        async Task CodingTest(LocalModel m)
        {
            if (testRunning != null) return;
            testRunning = m.Path; testProgress = "Loading the model…"; Show();
            try
            {
                var served = LiveFor(m);
                var profile = served?.Profile ?? await h.Start(m, null, null, null, null, null);
                if (profile == null) { testProgress = ""; return; }
                using var ct = new CancellationTokenSource();
                var model = new CodeLocalModel(profile, aiSessionKeys.GetValueOrDefault(profile.Id, ""), "default", _ => { });
                await ModelCodingTest.Run(model, Store.Root, ModelAbilities.KeyFor(m), ModelsPage.Name(m), text => DispatcherQueue.TryEnqueue(() => { testProgress = text; if (tab == 1) Show(); }), ct.Token);
                refreshDeclarations?.Invoke(); refreshModelLibrary?.Invoke();
            }
            catch (Exception e) when (e is not OutOfMemoryException) { await Say("Coding test", "The test stopped: " + e.Message); }
            finally { testRunning = null; testProgress = ""; Show(); }
        }

        // ---- M3 · Library -----------------------------------------------------------------------------------------
        FrameworkElement Library()
        {
            var all = Items(); var shown = all.Where(i => i.Job != ModelJob.Companion).ToArray();
            var downloads = CompletedDownloads();
            bool Managed(LocalModel m) => downloads.Any(d => m.Path.StartsWith(d.Folder, StringComparison.OrdinalIgnoreCase));
            var places = shown.GroupBy(i => Managed(i.Model) ? "Mason downloads" : i.Model.Source.Split(" · ")[0]).ToArray();
            if (h.LastScan() is { } scanAt && scanAt != seenScan)
            {
                var paths = h.Models().Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                addedSinceScan = seenScan == null ? 0 : paths.Count(x => !knownPaths.Contains(x));
                knownPaths = paths; seenScan = scanAt;
            }
            var (count, detail) = ModelsPage.LibraryLine(shown.Length, shown.Sum(i => i.Model.Bytes), places.Length, h.LastScan(), addedSinceScan, DateTimeOffset.Now);
            var top = Columns("auto * auto auto", 10, Txt(count, 15, strong: true), Txt(detail, 12, Ink.Muted), Act("Look again", () => _ = h.Scan()), Act("Add a folder or drive…", h.AddFolder));
            var chips = Across(8);
            foreach (var place in places)
            {
                bool mason = place.Key == "Mason downloads";
                var folder = mason ? downloadSettings.Folder : Path.GetDirectoryName(place.First().Model.Path) ?? "";
                var chip = new Button { Height = 30, MinHeight = 30, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(15),
                    Content = Across(6, Txt(place.Key, 12, strong: true), Txt($"{place.Count()} {(place.Count() == 1 ? "model" : "models")} · {ModelsPage.Size(place.Sum(i => i.Model.Bytes))}", 12, Ink.Muted), Txt(mason ? "· the only ones Mason can delete" : "· used where they are, never copied", 12, Ink.Faint)) };
                ToolTipService.SetToolTip(chip, folder); chip.Click += (_, _) => Open("Model folders", -1);
                chips.Children.Add(chip);
            }
            var counts = ModelsPage.Counts(shown.Select(i => i.Job));
            var filterBox = new TextBox { PlaceholderText = "Filter models", Text = libraryText, Width = 220, Height = 30, MinHeight = 30, VerticalAlignment = VerticalAlignment.Center };
            var segments = Filters(ModelsPage.JobFilters.Select((_, i) => ModelsPage.FilterLabel(i, counts[i])).ToArray(), i => { libraryFilter = i; Show(); }, libraryFilter);
            var table = Down(0);
            const string Widths = "2.6* 1.1* 1.3* 1.2* 70 120";
            table.Children.Add(Rule(TableHead(Widths, "MODEL", "JOB", "FIT AT 16K", "YOUR RUNS", "SIZE", ""), new Thickness(12, 0, 12, 8)));
            var details = new ContentControl();
            ModelItem[] VisibleRows() => shown.Where(i => ModelsPage.InFilter(i.Job, libraryFilter) && (libraryText.Length == 0 || (i.Model.Name + " " + i.Model.Path).Contains(libraryText, StringComparison.OrdinalIgnoreCase))).OrderByDescending(i => LiveFor(i.Model) != null).ThenBy(i => i.Job).ThenByDescending(i => i.Model.Bytes).ToArray();
            void Rows()
            {
                while (table.Children.Count > 1) table.Children.RemoveAt(1);
                var rows = VisibleRows();
                var picked = rows.FirstOrDefault(i => i.Model.Path == librarySelected) ?? rows.FirstOrDefault();
                librarySelected = picked?.Model.Path;
                details.Content = picked == null ? null : Detail(picked,all,Managed(picked.Model));
                foreach (var i in rows)
                {
                    var item = i; bool selected = librarySelected == i.Model.Path;
                    string second = i.Pick.CanPick ? string.Join(" · ", new[] { ModelLadder.Repository(i.Model)?.Split('/')[0] ?? (Managed(i.Model) ? "Mason download" : null), i.Model.Architecture, ModelsPage.Shape(i.Declared?.Parameters, null), i.Projector != null ? "+ picture reader" : null }.Where(x => !string.IsNullOrEmpty(x))) : i.Pick.Text;
                    var name = Down(2, Across(6, Txt(ModelsPage.Name(i.Model), 13, strong: true), Txt(ModelLadder.QuantLabel(i.Model) ?? "", 11, Ink.Muted, mono: true)), Txt(second, 12, i.Pick.CanPick ? Ink.Muted : Ink.Warn));
                    var (runs, bad) = ModelsPage.Runs(i.Record);
                    var live = LiveFor(i.Model);
                    UIElement action = live != null ? Txt(i.Model.Task == "Chat" ? "Loaded" : "In use", 12, Ink.Good)
                        : i.Pick.Kind == ModelPickKind.NeedsRuntime ? Act("Update and load", () => _ = UpdateRuntimeAndLoad(item.Model))
                        : i.Job == ModelJob.NotForMason || !i.Pick.CanPick || !i.Model.Launchable ? Act("Why?", () => _ = Say(ModelsPage.Name(item.Model), item.Pick.CanPick ? item.Specialty != null ? $"Its model card says it is for {item.Specialty}, not for writing code." : item.Model.Support : item.Pick.Text + "."))
                        : Act(i.Job == ModelJob.LooksAtPages ? "Use for pages" : ModelsPage.Codes(i.Job) ? "Set up" : "Load", () => _ = Load(item.Model));
                    var cells = Columns(Widths, 12, name, Txt(i.Job == ModelJob.NotForMason ? "Not for Mason" : ModelsPage.JobLabel(i.Job), 12),
                        Txt(i.Job == ModelJob.NotForMason ? "—" : i.Fit switch { PcFitKind.OnGraphicsCard => "Likely fits", PcFitKind.JustFits => "Tight fit", PcFitKind.GraphicsAndMemory => "GPU + RAM", _ => ModelsPage.FitCell(i.Fit, Pc().GpuGiB != null) }, 12, FitInk(i.Fit)), Txt(i.Job == ModelJob.NotForMason ? "—" : runs, 12, bad ? Ink.Bad : Ink.Muted), Txt(ModelsPage.Size(i.Model.Bytes), 12, Ink.Muted), action);
                    var row = Painted(new Border { Child = cells, Height = 54, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0, 0, 0, 1) },
                        (b, dark) => { b.Background = selected ? InkBrush(Ink.Tint, dark) : new SolidColorBrush(Microsoft.UI.Colors.Transparent); b.BorderBrush = InkBrush(Ink.Hair, dark); });
                    row.Tapped += (_, _) => { librarySelected = item.Model.Path; Show(); };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, ModelsPage.Name(i.Model));
                    table.Children.Add(row);
                }
                if (table.Children.Count == 1) table.Children.Add(Wrapped(h.Models().Length == 0 ? "No models found yet. Look again, or add a folder or drive where you keep models." : "No models match.", 13, Ink.Muted));
            }
            Rows();
            filterBox.TextChanged += (_, _) => { libraryText = filterBox.Text.Trim(); Rows(); };
            var left = Down(14, top, chips, Columns("auto * auto", 10, segments.View, new Border(), filterBox), Panel(table, new Thickness(4, 12, 4, 4)));
            return Top(Columns("* 360", 20, left, details));
        }

        UIElement Detail(ModelItem i, ModelItem[] all, bool managed)
        {
            var m = i.Model; var lines = Down(12);
            lines.Children.Add(Down(2, Txt(ModelsPage.Name(m), 17, strong: true), Txt(ModelLadder.QuantLabel(m) ?? m.Format, 12, Ink.Muted, mono: true)));
            if (ModelLadder.PrecisionWarning(m) is { } lowPrecision) lines.Children.Add(Wrapped(lowPrecision, 12, Ink.Warn));
            var (right, wrong) = ModelsPage.Tools(i.Record);
            string sentence = i.Record is { Jobs.Coding.Runs: > 0 } r ? $"Finished {r.Jobs.Coding.Completed} of your {r.Jobs.Coding.Runs} coding runs" + (wrong > 0 ? $"; {wrong} tool calls went wrong." : ".")
                : i.Specialty != null ? $"Its model card says it is for {i.Specialty}." : ModelsPage.Codes(i.Job) ? "Not used for coding on this PC yet." : ModelsPage.JobLabel(i.Job) + ".";
            lines.Children.Add(Wrapped(sentence, 13));
            if (!i.Pick.CanPick) lines.Children.Add(Wrapped(i.Pick.Text, 12, Ink.Warn));
            var fit = Down(0, Caps("FIT ON THIS PC"));
            var pc = Pc(); int max = i.Profile is { MaxContext: > 0 } p && p.ContextDeclared ? p.MaxContext : 131072;
            foreach (var t in new[] { 8192, 16384, 32768, 65536, 131072, max }.Where(t => t <= max).Distinct())
            {
                var assessment = ModelMemory.Assess(i.Profile, h.Gpu(), t);
                if (assessment.Estimated && assessment.LowGiB is double low && assessment.HighGiB is double high)
                {
                    var color = assessment.State == ModelFit.Fits ? Ink.Good : Ink.Warn;
                    fit.Children.Add(Rule(Columns("48 *", 6, Txt(ModelLadder.Label(t), 12, mono: true),
                        Wrapped($"{low:0.0}\u2013{high:0.0} GiB \u00b7 {assessment.State}", 12, color)), new Thickness(0, 6, 0, 6)));
                    continue;
                }
                var need = ModelsPage.NeededGiB(i.Profile, t) ?? ModelsPage.NeededGiB(m.Bytes, t);
                // The same words as the Fits column and In use (ModelsPage.FitWords), per context size.
                var kind = pc.UsableGiB is not { } u ? PcFitKind.Unknown : need <= u * .92 ? PcFitKind.OnGraphicsCard : need <= u ? PcFitKind.JustFits : need <= u + pc.SystemGiB * .5 ? PcFitKind.GraphicsAndMemory : PcFitKind.TooLarge;
                fit.Children.Add(Rule(Columns("60 * auto", 8, Txt(ModelsPage.K(t), 12, mono: true), Txt($"about {need:0.0} GB", 12, Ink.Muted), Txt(ModelsPage.FitWords(kind), 12, FitInk(kind))), new Thickness(0, 6, 0, 6)));
            }
            lines.Children.Add(fit);
            var can = Down(6, Caps("WHAT IT CAN DO"));
            void Ability(bool on, string name, string detail) => can.Children.Add(Across(6, Txt(on ? "✓" : "○", 12, on ? Ink.Good : Ink.Faint), Txt(name, 12, strong: true), Txt("· " + detail, 12, Ink.Muted)));
            Ability(i.Declared?.ToolCalls == true, "Tool calls", (i.Declared?.ToolCalls == true ? "declared" : "not declared") + (right + wrong > 0 ? $" · {right} right, {wrong} wrong in your runs" : ""));
            bool pictures = i.Declared?.ReadsImages == true || i.Projector != null;
            Ability(pictures, "Reads pictures", pictures ? "declared" : "no picture reader");
            bool thinks = i.Declared?.Thinks == true || i.Declared?.Reasoning.Length > 0;
            Ability(thinks, "Thinking", thinks ? "declared" : "not declared");
            lines.Children.Add(can);
            var files = Down(4, Caps("FILES"), Txt($"{Path.GetFileName(m.Path)} · {ModelsPage.Size(m.Bytes)}", 12, Ink.Muted, mono: true));
            foreach (var c in all.Where(c => c.Job == ModelJob.Companion && string.Equals(Path.GetDirectoryName(c.Model.Path), Path.GetDirectoryName(m.Path), StringComparison.OrdinalIgnoreCase)))
                files.Children.Add(Txt($"{Path.GetFileName(c.Model.Path)} · {ModelsPage.Size(c.Model.Bytes)}", 12, Ink.Muted, mono: true));
            lines.Children.Add(files);
            var actions = Across(8);
            var live = LiveFor(m);
            if (live != null) actions.Children.Add(Act("Unload", () => { try { modelServing.Stop(live); } catch (InvalidOperationException) { } refreshModelLibrary?.Invoke(); Show(); }));
            else if (i.Pick.Kind == ModelPickKind.NeedsRuntime) actions.Children.Add(Act("Update and load", () => _ = UpdateRuntimeAndLoad(m), true));
            else if (m.Launchable && i.Pick.CanPick && i.Job != ModelJob.NotForMason)
            {
                // The accent action comes first (models-page.md, Library detail).
                if (ModelsPage.Codes(i.Job) || i.Job == ModelJob.SearchesCode) actions.Children.Add(Act(i.Job == ModelJob.SearchesCode ? "Load" : "Set up model", () => _ = Load(m), true));
                if (ModelsPage.LooksAtPages(i.Job)) actions.Children.Add(Act("Use for pages", () => _ = Load(m, pages: true), !ModelsPage.Codes(i.Job) && i.Job != ModelJob.SearchesCode));
            }
            var more = Act("⋯", () => { }); Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, "More actions");
            var menu = new MenuFlyout();
            void Entry(string text, Action go) { var entry = new MenuFlyoutItem { Text = text }; entry.Click += (_, _) => go(); menu.Items.Add(entry); }
            Entry("Show in folder", () => { try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + m.Path + "\"") { UseShellExecute = true }); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { } });
            Entry("Copy path", () => { var data = new Windows.ApplicationModel.DataTransfer.DataPackage(); data.SetText(m.Path); Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data); });
            if (managed) Entry("Delete", () => _ = DeleteDownload(m));
            Entry("Remove from library", () => { hidden.Add(m.Path); try { Store.Write("hidden-models.json", hidden.ToList()); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } librarySelected = null; Show(); });
            more.Flyout = menu; actions.Children.Add(more);
            lines.Children.Add(actions);
            if (hidden.Count > 0) lines.Children.Add(Link($"Show {hidden.Count} removed {(hidden.Count == 1 ? "model" : "models")} again", () => { hidden.Clear(); try { Store.Write("hidden-models.json", new List<string>()); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } Show(); }));
            return Panel(lines, new Thickness(18), 12);
        }

        // Deletes a Mason download's folder after asking: only folders Mason created under its download folder.
        async Task DeleteDownload(LocalModel m)
        {
            var job = CompletedDownloads().FirstOrDefault(d => m.Path.StartsWith(d.Folder, StringComparison.OrdinalIgnoreCase));
            if (job == null || LiveFor(m) != null) { await Say("Delete", LiveFor(m) != null ? "Unload the model first." : "Only models Mason downloaded can be deleted here."); return; }
            var folder = Path.GetFullPath(job.Folder);
            var rootFolder = Path.GetFullPath(downloadSettings.Folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var leaf = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
            if (!folder.StartsWith(rootFolder, StringComparison.OrdinalIgnoreCase) || !(leaf.StartsWith("mason-", StringComparison.Ordinal) || leaf.StartsWith("db-cowboy-", StringComparison.Ordinal))) { await Say("Delete", "This folder isn't one Mason created, so Mason won't delete it."); return; }
            var ask = new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = $"Delete {ModelsPage.Name(m)}?", Content = new TextBlock { Text = $"This deletes {folder} and its files ({ModelsPage.Size(m.Bytes)}). It can't be undone.", TextWrapping = TextWrapping.Wrap }, PrimaryButtonText = "Delete", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
            if (await ask.ShowAsync() != ContentDialogResult.Primary) return;
            try { Directory.Delete(folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Say("Delete", e.Message); return; }
            // The model is gone, so its finished download is too: it never comes back as a download to retry.
            try { modelDownloads?.ForgetDeleted(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            await h.Scan(); Show();
        }

        // ---- M4 · Discover ----------------------------------------------------------------------------------------
        FrameworkElement Discover()
        {
            var box = new TextBox { PlaceholderText = "Search Hugging Face", Text = discoverQuery, Height = 36, MinHeight = 36, VerticalContentAlignment = VerticalAlignment.Center };
            box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { discoverQuery = box.Text.Trim(); _ = Search(); } };
            var jobs = Filters(["Writes code", "Looks at pages", "Searches code", "Any"], i => { discoverJob = i; _ = Search(); }, discoverJob);
            var tries = Across(6, Txt("Try", 12, Ink.Muted));
            foreach (var t in new[] { "unsloth", "bartowski", "ggml-org", "Qwen" }) { var q = t; tries.Children.Add(Act(t, () => { discoverQuery = q; _ = Search(); }, false, 26)); }
            var top = Down(10, Columns("* auto", 12, box, jobs.View), Columns("auto * auto", 12, tries, new Border(), Txt($"Only GGUF releases that fit in {systemGiB:0} GB of memory", 12, Ink.Muted)));
            if (discoverFound == null && !discoverBusy) _ = Search();
            var list = Down(0);
            if (discoverBusy) list.Children.Add(Txt("Searching…", 13, Ink.Muted));
            else if (discoverError != null) list.Children.Add(Wrapped(discoverError, 13, Ink.Bad));
            else
            {
                list.Children.Add(Caps($"{discoverFound?.Length ?? 0} RESULTS · MOST DOWNLOADED"));
                var mine = h.Models();
                foreach (var hub in discoverFound ?? [])
                {
                    var facts = Across(10);
                    if (hub.Declared?.ToolCalls == true) facts.Children.Add(Txt("tool calls", 12, Ink.Muted)); else if (hub.Role == AgentRole.Implementer) facts.Children.Add(Txt("tool calls not declared", 12, Ink.Faint));
                    if (hub.Declared?.ReadsImages == true || hub.Role == AgentRole.Vision) facts.Children.Add(Txt("reads pictures", 12, Ink.Muted));
                    if (hub.Declared?.Thinks == true || hub.Declared?.Reasoning.Length > 0) facts.Children.Add(Txt("thinking", 12, Ink.Muted));
                    if (runtimeFacts.Loads(hub.Architecture) == false) facts.Children.Add(Txt("needs a newer llama.cpp", 12, Ink.Warn));
                    int here = mine.Count(x => ModelLadder.Repository(x)?.Equals(hub.Id, StringComparison.OrdinalIgnoreCase) == true);
                    if (here > 0) facts.Children.Add(Txt($"{here} on this PC", 12, Ink.Good));
                    bool selected = discoverSelected == hub.Id; var id = hub.Id;
                    string when = DateTimeOffset.TryParse(hub.Updated, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? ((DateTimeOffset.UtcNow - at).TotalDays < 7 ? $"{(int)Math.Max(1, (DateTimeOffset.UtcNow - at).TotalDays)} days ago" : at.ToLocalTime().ToString("d MMM", CultureInfo.CurrentCulture)) : "";
                    var cell = Down(3, Txt(hub.Name, 13, strong: true), Across(8, Txt(hub.Publisher, 12, Ink.Muted), Txt("↓ " + hub.Signals.Split(' ')[0], 12, Ink.Muted), Txt(when, 12, Ink.Muted)), facts);
                    var row = Painted(new Border { Child = cell, Padding = new Thickness(12, 9, 12, 9), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0, 0, 0, 1) },
                        (b, dark) => { b.Background = selected ? InkBrush(Ink.Tint, dark) : new SolidColorBrush(Microsoft.UI.Colors.Transparent); b.BorderBrush = InkBrush(Ink.Hair, dark); });
                    row.Tapped += (_, _) => { discoverSelected = id; discoverRepo = null; Show(); _ = Inspect(id); };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, hub.Name);
                    list.Children.Add(row);
                }
            }
            var panel = Down(12);
            var chosen = discoverFound?.FirstOrDefault(x => x.Id == discoverSelected);
            if (chosen == null) panel.Children.Add(Txt("Choose a result to see its files and how each fits this PC.", 13, Ink.Muted));
            else
            {
                panel.Children.Add(Columns("* auto", 8, Down(2, Txt(chosen.Name, 17, strong: true), Txt(chosen.Publisher, 12, Ink.Muted)), Link("Open on Hugging Face ↗", () => _ = Windows.System.Launcher.LaunchUriAsync(new Uri("https://huggingface.co/" + chosen.Id)))));
                var shape = ModelsPage.Shape(chosen.Parameters > 0 ? chosen.Parameters : chosen.Declared?.Parameters, null);
                var good = chosen.Role switch { AgentRole.Implementer => "Good for writing code", AgentRole.Vision => "Good for looking at pages", AgentRole.CodeSearch or AgentRole.Reranker => "Good for searching code", _ => "Not for Mason's jobs" };
                var mineHere = h.Models().Where(x => ModelLadder.Repository(x)?.Equals(chosen.Id, StringComparison.OrdinalIgnoreCase) == true).Select(Info).FirstOrDefault(x => x.Record is { Jobs.Coding.Runs: > 0 });
                panel.Children.Add(Wrapped((shape.Length > 0 ? shape + " parameters. " : "") + good + (chosen.Declared?.ToolCalls == true ? " — declares tool calls" + (chosen.Declared.Thinks == true || chosen.Declared.Reasoning.Length > 0 ? " and thinking." : ".") : ".")
                    + (mineHere != null ? $" Mason's record on this PC: the {ModelLadder.Quant(mineHere.Model)} file finished {mineHere.Record!.Jobs.Coding.Completed} of {mineHere.Record.Jobs.Coding.Runs} runs." : ""), 13));
                if (discoverRepo == null || discoverRepo.Id != chosen.Id) panel.Children.Add(Txt("Reading the files…", 13, Ink.Muted));
                else
                {
                    // Every quant of the repository, top level and folders; projectors come with the picture-reader box,
                    // prediction heads (mtp-) and importance matrices are never rows (ModelsPage.DiscoverRows).
                    var readerSize = ModelsPage.ReaderSize(discoverRepo.Variants);
                    if (readerSize > 0)
                    {
                        var check = new CheckBox { IsChecked = discoverReader, Content = $"Include the picture reader (+{ModelsPage.Size(readerSize)}) so it can also look at pages", FontSize = 12 };
                        check.Checked += (_, _) => { discoverReader = true; Show(); }; check.Unchecked += (_, _) => { discoverReader = false; Show(); };
                        panel.Children.Add(check);
                    }
                    var rows = ModelsPage.DiscoverRows(discoverRepo.Variants, discoverReader && readerSize > 0);
                    var pc = Pc(); var best = ModelsPage.BestFit(rows.Select(r => r.Variant), pc);
                    var measured = h.Models().Select(x => (x.Bytes, measuredSpeed.GetValueOrDefault(x.Path).Tps ?? 0)).ToArray();
                    var queue = Queue().Where(j => j.Repository.Equals(discoverRepo.Id, StringComparison.OrdinalIgnoreCase) && j.Files.Length > 0).ToArray();
                    var files = Down(0, Rule(TableHead("1.2* 80 2.6* 150", "FILE", "SIZE", "ON THIS PC", ""), new Thickness(0, 0, 0, 6)));
                    foreach (var (name, v) in rows)
                    {
                        var fitKind = ModelsPage.Fit(v.Bytes, pc); var room = ModelsPage.Room(t => ModelsPage.NeededGiB(v.Bytes, t), pc.UsableGiB);
                        // The weights decide "On this PC"; a projector shared by every quant would match them all.
                        var weights = Path.GetFileName(v.Files[0].Path);
                        bool onPc = h.Models().Any(x => Path.GetFileName(x.Path).Equals(weights, StringComparison.OrdinalIgnoreCase));
                        var inQueue = ModelsPage.QueueCell(queue.LastOrDefault(j => j.Files[0].Path == v.Files[0].Path && j.State != "Cancelled"));
                        var label = Across(6, Txt(name, 12, mono: true));
                        if (v == best) label.Children.Add(Pill2("BEST FIT", Ink.Accent));
                        var variant = v;
                        UIElement act = onPc ? Txt("✓ On this PC", 12, Ink.Good) : inQueue != null ? Txt("—", 12, Ink.Faint)
                            : Act("Review " + ModelsPage.Size(v.Bytes), () => { if (discoverRepo != null) _ = ReviewDownload(discoverRepo,variant); }, v == best);
                        var fit = inQueue != null && !onPc ? Txt(inQueue, 12, inQueue == "Needs attention" ? Ink.Warn : Ink.Accent) : Txt(ModelsPage.FileFit(fitKind, room, ModelsPage.SimilarSpeed(v.Bytes, measured)), 12, FitInk(fitKind));
                        files.Children.Add(Rule(Columns("1.2* 80 2.6* 150", 8, label, Txt(ModelsPage.Size(v.Bytes), 12, Ink.Muted), fit, act), new Thickness(0, 6, 0, 6)));
                    }
                    if (rows.Length == 0) files.Children.Add(Txt("No GGUF files in this repository.", 12, Ink.Muted));
                    panel.Children.Add(files);
                }
            }
            return Down(16, top, Top(Columns("440 *", 20, Panel(new ScrollViewer { Content = list, MaxHeight = 820, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, new Thickness(8)), Panel(panel, new Thickness(18)))));
        }

        async Task Search()
        {
            if (modelHub == null) { discoverError = "Discover isn't available in this window. Another Mason window may own the download queue."; Show(); return; }
            discoverBusy = true; discoverError = null; if (tab == 3) Show();
            try
            {
                using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                string query = discoverQuery.Length > 0 ? discoverQuery : discoverJob switch { 0 => "coder", 1 => "vl", 2 => "embedding", _ => "" };
                var found = await modelHub.Search(query, "", "GGUF", ct.Token);
                discoverFound = found.Where(m => discoverJob switch { 0 => m.Role == AgentRole.Implementer, 1 => m.Role == AgentRole.Vision, 2 => m.Role is AgentRole.CodeSearch or AgentRole.Reranker, _ => true }).Take(40).ToArray();
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidDataException) { discoverError = "Hugging Face didn't answer: " + e.Message; discoverFound = []; }
            finally { discoverBusy = false; }
            if (discoverSelected == null || discoverFound?.Any(x => x.Id == discoverSelected) != true) { discoverSelected = discoverFound?.FirstOrDefault()?.Id; discoverRepo = null; if (discoverSelected != null) _ = Inspect(discoverSelected); }
            if (tab == 3) Show();
        }
        async Task Inspect(string id)
        {
            if (modelHub == null) return;
            try { using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(45)); var repo = await modelHub.Inspect(id, ct.Token); if (discoverSelected == id) discoverRepo = repo; }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidDataException) { if (discoverSelected == id) discoverRepo = new HubRepository(id, "", "", false, []); }
            if (tab == 3) Show();
        }

        // ---- M5 · Engines -----------------------------------------------------------------------------------------
        FrameworkElement Engines()
        {
            var items = Items();
            var llama = h.LlamaPath(); bool managed = LlamaRuntime.IsManaged(llama), installed = File.Exists(llama);
            var cant = items.Where(i => i.Pick.Kind != ModelPickKind.Selectable).Select(i => ModelsPage.Name(i.Model)).Distinct().ToArray();
            string what = !installed ? "Runs GGUF files. Not set up yet." : cant.Length == 0 ? "Runs GGUF files. Loads every model in your library." : $"Runs GGUF files. Loads every model in your library except {string.Join(", ", cant.Take(3))}{(cant.Length > 3 ? $" and {cant.Length - 3} more" : "")}.";
            var name = Down(3, Txt("llama.cpp", 14, strong: true),
                Txt(llamaBuild?.Build is { } b ? $"b{b} · {llamaBuild.Backend} · " + (managed ? "managed by Mason" : $"your own at {Path.GetDirectoryName(llama)}") : installed ? (managed ? "managed by Mason" : $"your own at {Path.GetDirectoryName(llama)}") : "Not set up", 12, Ink.Muted),
                Wrapped(what, 12, cant.Length > 0 ? Ink.Warn : Ink.Muted));
            var update = Down(3);
            if (llamaNotice is { } n)
            {
                update.Children.Add(Txt($"b{n.New} is out", 12, Ink.Accent));
                update.Children.Add(Link("Release notes", () => _ = Windows.System.Launcher.LaunchUriAsync(n.Page)));
            }
            var buttons = Across(8, Act("Choose my own…", () => _ = h.ChooseLlama()), Act(installed ? "Update llama.cpp" : "Set up llama.cpp", () => { if (installLatestLlama != null) _ = installLatestLlama(true); }, llamaNotice != null || !installed));
            var gpuName = h.Gpu()?.Adapters.FirstOrDefault()?.Name?.Replace("NVIDIA GeForce ", "");
            var backend = QuickSetup.Backend(h.Gpu());
            var sub = Across(6, Txt("Build for this PC: ", 12, Ink.Muted), Txt(LlamaRuntime.BackendLabel(backend), 12, strong: true), Txt(gpuName != null ? $"({gpuName})" : "", 12, Ink.Muted), Link("Other choices", () => Open("Runtimes", 2)));
            var llamaRow = Rule(Down(10, Columns("* auto auto", 16, name, update, buttons), sub), new Thickness(0, 4, 0, 14));
            var python = h.PythonPath(); var quantized = h.QuantizedPath();
            var transformers = Rule(Columns("* auto auto", 16, Down(3, Txt("Transformers", 14, strong: true), Txt("Runs safetensors releases with PyTorch.", 12, Ink.Muted)),
                Txt(File.Exists(python) ? "● Ready · Python" : "○ Not set up", 12, File.Exists(python) ? Ink.Good : Ink.Muted), File.Exists(python) ? Act("Check again", () => _ = h.CheckRuntimes()) : Act("Set up", () => { h.SetupRuntime(1); Open("Runtimes", 2); })), new Thickness(0, 12, 0, 14));
            var quant = Columns("* auto auto", 16, Down(3, Txt("Quantized (GPTQ / AWQ)", 14, strong: true), Txt("For 4-bit safetensors releases. Set up once.", 12, Ink.Muted)),
                Txt(File.Exists(quantized) ? "● Ready" : "○ Not set up", 12, File.Exists(quantized) ? Ink.Good : Ink.Muted), File.Exists(quantized) ? Act("Check again", () => _ = h.CheckRuntimes()) : Act("Set up", () => { h.SetupRuntime(2); Open("Runtimes", 2); }));
            var engines = Panel(Section("Engines", "What runs the model files on this PC", Down(12, llamaRow, transformers, quant)), new Thickness(20));

            // Connections: servers found on this PC's usual ports (127.0.0.1:8099 isn't one of them) and the saved ones.
            if (connectionsFound == null && !connectionsBusy) _ = DetectServers();
            var rows = Down(0);
            List<AiEndpointProfile> saved; try { saved = Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []; } catch { saved = []; }
            foreach (var (server, seconds) in connectionsFound ?? [])
            {
                var s = server;
                var use = s.Models.Length == 1 ? Act("Use for code", () => UseServer(s, s.Models[0])) : Act("Show models", () => { });
                if (s.Models.Length != 1) use.Click += (o, _) => Choices((FrameworkElement)o, s.Name, s.Models.Select(m => (m, "", (Action)(() => UseServer(s, m)))));
                rows.Children.Add(Rule(Columns("* auto auto", 16, Down(2, Txt(s.Name, 13, strong: true), Txt(new Uri(s.Endpoint).Authority + " · " + (s.Models.Length == 1 ? s.Models[0] : $"{s.Models.Length} models"), 12, Ink.Muted)),
                    Txt($"● Answered in {seconds:0.0} s", 12, Ink.Good), use), new Thickness(0, 10, 0, 10)));
            }
            foreach (var p in saved.Where(p => p.ManagedCapability == null && connectionsFound?.Any(f => p.Endpoint.TrimEnd('/').StartsWith(f.Server.Endpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) != true))
            {
                var id = p.Id;
                rows.Children.Add(Rule(Columns("* auto auto", 16, Down(2, Txt(p.DisplayName, 13, strong: true), Txt((Uri.TryCreate(p.Endpoint, UriKind.Absolute, out var u) ? u.Authority : p.Endpoint) + (p.Model.Length > 0 ? " · " + p.Model : ""), 12, Ink.Muted)),
                    Txt("○ Saved", 12, Ink.Muted), Act("Use for code", () => openCodeWithModel?.Invoke(id))), new Thickness(0, 10, 0, 10)));
            }
            if (rows.Children.Count == 0) rows.Children.Add(Txt(connectionsBusy ? "Looking for model servers on this PC…" : "No other model servers found on this PC.", 13, Ink.Muted));
            var connections = Panel(Section("Connections", null, rows, Across(8, Act("Look again", () => { connectionsFound = null; Show(); }), Act("Add a server…", () => Open("Connections", 5)))), new Thickness(20));

            var newest = Live().FirstOrDefault()?.Log is { Length: > 0 } running && File.Exists(running) ? running : NewestLog();
            var logName = Live().FirstOrDefault() is { } l ? ModelsPage.Name(l.Model) : "the last model";
            // models-page.md M5: the runtime output row is a quiet dashed box, not a card. Border has no dash, so a dashed
            // rounded rectangle sits behind the row.
            var outputRow = Columns("* auto", 12, Down(2, Txt("Runtime output", 13, strong: true), Txt($"What llama.cpp printed while loading and running {logName}. Kept under 10 MB per model.", 12, Ink.Muted)),
                Act("Open log", () => { if (newest != null) try { Process.Start(new ProcessStartInfo(newest) { UseShellExecute = true }); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { } }));
            ((Button)outputRow.Children[1]).IsEnabled = newest != null;
            var dash = Painted(new Microsoft.UI.Xaml.Shapes.Rectangle { RadiusX = 12, RadiusY = 12, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 3 }, IsHitTestVisible = false },
                (r, dark) => r.Stroke = InkBrush(Ink.Line, dark));
            var output = new Grid(); output.Children.Add(dash); output.Children.Add(new Border { Padding = new Thickness(16, 12, 16, 12), Child = outputRow });
            var stack = Down(20, engines, connections, output);
            if (setupPath != null || drafts.Count > 0) stack.Children.Insert(0, Link("Return to model setup", () => { tab = 0; Show(); }));
            return stack;
        }
        string? NewestLog()
        {
            try
            {
                var folder = Path.Combine(Store.Root, "model-servers");
                return Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles("*.log", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
        async Task DetectServers()
        {
            connectionsBusy = true;
            try
            {
                using var client = new LocalAiClient(); using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var clock = Stopwatch.StartNew(); var found = await client.Detect(ct.Token);
                connectionsFound = found.Select(f => (f, clock.Elapsed.TotalSeconds)).ToArray();
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { connectionsFound = []; }
            finally { connectionsBusy = false; }
            if (tab == 4 && overlay.Visibility != Visibility.Visible) Show();
        }
        void UseServer(LocalAiClient.FoundServer server, string model)
        {
            List<AiEndpointProfile> saved; try { saved = Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []; } catch { saved = []; }
            var existing = saved.FirstOrDefault(p => p.Endpoint.TrimEnd('/') == server.Endpoint.TrimEnd('/') && p.Model == model);
            if (existing == null) { existing = new AiEndpointProfile { Name = server.Name + " · " + model, Endpoint = server.Endpoint, Model = model }; Store.Write("ai-connections.json", saved.Append(existing).ToList()); refreshAiConnectionList?.Invoke(); refreshCodeProfiles?.Invoke(); }
            openCodeWithModel?.Invoke(existing.Id);
        }

        // Downloads update the header and Discover without changing the running model.
        var tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tick.Tick += (_, _) =>
        {
            if (currentRoute != "Models and connections") return;
            var jobs = Queue();
            bool moving = jobs.Any(j => !j.Terminal && j.State != "Paused" && j.State != "Needs attention");
            // A state change (Pausing → Paused, Paused → Downloading) redraws too, not only moving bytes.
            // Discover's table shows each queued file's state, so it redraws on a state change; the Downloads button and
            // its flyout follow every second while bytes move. A finished one leaves the button after its minute.
            var states = string.Join(",", jobs.Select(j => j.State)) + "|" + ModelsPage.DownloadsShown(jobs, DateTimeOffset.UtcNow).Length;
            bool changed = jobs.Length != lastJobCount || states != lastJobStates;
            if (moving || changed) { lastJobCount = jobs.Length; lastJobStates = states; DownloadsButton(); }
            if (changed && tab == 3 && overlay.Visibility != Visibility.Visible && !downloadsFlyout.IsOpen) Show();
        };
        tick.Start(); Closed += (_, _) => tick.Stop();
        downloadsFlyout.Opening += (_, _) => DownloadsList();
        root.ActualThemeChanged += (_, _) => { if (overlay.Visibility != Visibility.Visible) Show(); };
        Show();
        return page;
    }

    sealed record ModelItem(LocalModel Model, ModelJob Job, ModelDeclaration? Declared, string? Specialty, ModelRecord? Record, ModelMemoryProfile? Profile, PcFitKind Fit, int? Room, ModelPick Pick, LocalModel? Projector);
    sealed record PicksResult((PickOption? Quick, PickOption? Balanced, PickOption? Careful) Picks, Dictionary<PickOption, HubRepository> Repos, string? Error);
    PicksResult? picksState; bool picksLoading; ModelsPage.PicksCache? picksCache;
    string? testRunning; string testProgress = "";
    int libraryFilter; string libraryText = ""; string? librarySelected;
    string discoverQuery = ""; int discoverJob; HubModel[]? discoverFound; bool discoverBusy; string? discoverError; string? discoverSelected; HubRepository? discoverRepo; bool discoverReader;
    (LocalAiClient.FoundServer Server, double Seconds)[]? connectionsFound; bool connectionsBusy;
    int lastJobCount = -1; string lastJobStates = "";
    /// <summary>Design review only: stand-in downloads shown instead of the real queue.</summary>
    ModelDownload[]? downloadsPreview;
    ServedModel? inUsePreview;
    /// <summary>The stand-in host of the design-review In use preview: reports running, owns nothing.</summary>
    sealed class PreviewHost : IModelHost
    {
        public bool IsRunning => true; public uint ExitCode => 0; public int ProcessId => 0; public Guid? Lifetime => null; public bool Embedded => true;
        public void Stop() { } public void Dispose() { }
    }
    DateTimeOffset? seenScan; int addedSinceScan; HashSet<string> knownPaths = new(StringComparer.OrdinalIgnoreCase);
}
