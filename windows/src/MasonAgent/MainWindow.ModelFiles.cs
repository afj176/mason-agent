using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Mason.Code;

namespace Mason;

/// <summary>
/// The Files tab (docs/design/models-page.md): the folders Mason looks in on the left, downloads and every file it
/// found on the right, and a model's details. Files Mason can't run stay in the list and say why.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>The folder shown: null for all models, "" for Mason's folder, else the added folder's path.</summary>
    string? filesFolder; string filesFilter = "";

    sealed record ModelFolder(string? Key, string Name, string Path, LocalModel[] Files);

    static bool Under(string path, string folder) => path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || path.Equals(Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase);
    bool InMasons(string path) => Under(path, downloadSettings.Folder) || Under(path, Path.Combine(Store.Root, "Models"));
    /// <summary>Mason's folder, then each folder the user added, with the models in them.</summary>
    ModelFolder[] ModelFolders()
    {
        var files = ListedFiles(); var downloads = CompletedDownloads();
        bool Ours(LocalModel m) => InMasons(m.Path) || ModelDownloadFolders.Owner(downloads, m.Path) != null;
        return [new("", "Mason’s folder", downloadSettings.Folder, files.Where(Ours).ToArray()),
            .. librarySettings.Locations.Where(l => !Path.TrimEndingDirectorySeparator(l.Path).Equals(Path.TrimEndingDirectorySeparator(downloadSettings.Folder), StringComparison.OrdinalIgnoreCase))
                .Select(l => new ModelFolder(l.Path, l.Path, l.Path, files.Where(m => Under(m.Path, l.Path)).ToArray()))];
    }
    /// <summary>Models found only in the usual places of other programs.</summary>
    LocalModel[] CommonFiles()
    {
        if (!librarySettings.IncludeCommon) return [];
        var common = ModelDiscovery.CommonLocations(); var known = ModelFolders().SelectMany(f => f.Files).ToHashSet();
        return ListedFiles().Where(m => !known.Contains(m) && common.Any(c => Under(m.Path, c.Path))).ToArray();
    }

    /// <summary>Filter and Add folder, beside the tabs.</summary>
    FrameworkElement FilesTools()
    {
        var filter = new TextBox { PlaceholderText = "Filter", Text = filesFilter, Width = 200, Height = 32, MinHeight = 32, FontSize = 13, CornerRadius = new CornerRadius(6), Padding = new Thickness(35, 5, 8, 0) };
        Painted(filter, (b, dark) => b.BorderBrush = InkBrush(Ink.Line, dark)); Accessible(filter, "Filter models"); filter.TextChanged += (_, _) => { filesFilter = filter.Text.Trim(); ShowModels(); };
        var glass = Sign("", 12, Ink.Muted); glass.HorizontalAlignment = HorizontalAlignment.Left; glass.Margin = new Thickness(12, 0, 0, 0); glass.IsHitTestVisible = false;
        var box = new Grid(); box.Children.Add(filter); box.Children.Add(glass);
        var add = Act("Add folder", () => { }, false, 32); add.FontSize = 13; add.Content = Across(8, Sign("", 11, Ink.Text), Txt("Add folder", 13, strong: true));
        add.Click += async (_, _) => { if (await AddModelFolder() is { } path) { filesFolder = path; ModelsChanged?.Invoke(); } };
        return Across(10, box, add);
    }

    FrameworkElement FilesPage()
    {
        var folders = ModelFolders(); var all = ListedFiles();
        var open = folders.FirstOrDefault(f => f.Key == filesFolder && filesFolder != null);
        if (open == null) filesFolder = null;

        var side = Down(4);
        Button Folder(string name, LocalModel[] files, string? key)
        {
            var row = RowButton(Columns("auto *", 12, Sign("", 14, Ink.Muted), Down(1, Txt(name, 13, strong: true), Txt(files.Length == 0 ? "No models" : ModelsPage.Count(files.Length, LocalModel.Together(files)), 12, Ink.Muted))), name, () => { filesFolder = key; ModelsChanged?.Invoke(); }, key == filesFolder, 53);
            ToolTipService.SetToolTip(row, name); return row;
        }
        side.Children.Add(Folder("All models", all, null));
        foreach (var f in folders) side.Children.Add(Folder(f.Name, f.Files, f.Key));

        bool ours = Path.TrimEndingDirectorySeparator(downloadSettings.Folder).Equals(Path.Combine(Store.Root, "Models"), StringComparison.OrdinalIgnoreCase);
        var change = Link("Change", async () => { if (await ChangeDownloadFolder()) await ScanModels(); }, 13); change.HorizontalAlignment = HorizontalAlignment.Left; Accessible(change, "Change where new downloads go");
        var target = Wrapped((ours ? "Mason’s folder" : downloadSettings.Folder) + FreeSpace(), 12); ToolTipService.SetToolTip(target, downloadSettings.Folder);
        var downloads = Down(3, Txt("New downloads go to", 13, strong: true), target, change);

        var common = CommonFiles();
        var usual = new ToggleSwitch { IsOn = librarySettings.IncludeCommon, OnContent = "", OffContent = "", MinWidth = 0, Width = 44, Margin = new Thickness(0, -6, 0, -6), IsEnabled = libraryReadable }; Accessible(usual, "Also look in the usual places");
        usual.Toggled += async (_, _) => { try { await SaveFolders(librarySettings with { IncludeCommon = usual.IsOn }); } catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException) { await Notice("Model folders", e.Message); } };
        var places = Down(2, Txt("Also look in the usual places", 13, strong: true), Wrapped("Hugging Face, Ollama, llama.cpp, Unsloth, ComfyUI", 12));
        if (librarySettings.IncludeCommon && lastScan != null) { var found = Txt(common.Length == 0 ? "Nothing found there yet." : ModelsPage.Count(common.Length, LocalModel.Together(common)) + " found there.", 12, Ink.Faint); found.Margin = new Thickness(0, 4, 0, 0); places.Children.Add(found); }
        var look = Columns("* 44", 12, places, usual);

        var check = Across(10, Txt(modelScan != null ? "Checking your folders…" : ModelsPage.Checked(lastScan, DateTimeOffset.Now), 12, Ink.Faint), modelScan != null ? Link("Cancel", () => modelScan?.Cancel(), 13) : Link("Check again", () => _ = ScanModels(), 13));
        var below = Down(20, downloads, look, check); below.Margin = new Thickness(12, 18, 12, 0);
        if (scanProblem.Length > 0) { var problem = Wrapped(scanProblem, 12, Ink.Warn); if (scanDetails.Length > 0) ToolTipService.SetToolTip(problem, scanDetails); below.Children.Add(problem); }
        // Without room for two columns: the folders, what is in them, then where to look.
        if (!ToolsUnder) side.Children.Add(below);

        // The chosen folder: what is in it, what can be done with it, downloads, then every file.
        var main = Down(0);
        string title = open?.Name ?? "All models";
        var actions = Across(8);
        if (open != null)
        {
            actions.Children.Add(Act("Show in File Explorer", () => ShowFolder(open.Path)));
            if (open.Key!.Length > 0) actions.Children.Add(Act("Stop looking here", async () =>
            {
                filesFolder = null;
                try { await SaveFolders(librarySettings with { Locations = librarySettings.Locations.Where(l => l.Path != open.Key).ToList() }); }
                catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException) { await Notice("Model folders", e.Message); }
            }));
        }
        var heading = Txt(title, 15, strong: true); heading.FontFamily = DisplayFont; heading.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        main.Children.Add(Columns("* auto", 12, Down(2, heading, Txt(open == null ? "Every model Mason found. Files stay where they are." : open.Key!.Length == 0 ? open.Path : "Files stay where they are.", 12, Ink.Muted)), actions));

        if ((downloadsProblem ?? modelDownloads?.Lost) is { } trouble && open?.Key is null or "") main.Children.Add(Padded(Wrapped(trouble, 12), 0, 10));
        foreach (var job in open == null || open.Key!.Length == 0 ? Queue().Where(j => !j.Terminal && Matched(j.Repository + " " + j.Variant)) : []) main.Children.Add(DownloadRow(job));

        const string widths = "36* 17* 17* 14* 16*";
        var head = Columns(widths, 12, Txt("Model", 12, Ink.Muted, strong: true), Txt("Reads images", 12, Ink.Muted, strong: true), Txt("Context that fits", 12, Ink.Muted, strong: true), Txt("Speed", 12, Ink.Muted, strong: true), Txt("Size", 12, Ink.Muted, strong: true));
        var top = Rule(head, new Thickness(10, 0, 10, 0), 34); top.Margin = new Thickness(0, 14, 0, 0); main.Children.Add(top);
        var rows = (open?.Files ?? all).Where(m => Matches(m, filesFilter)).ToArray();
        foreach (var m in rows) main.Children.Add(FileRow(m, widths));
        var beside = libraryFiles.Where(m => m.Role == AgentRole.Projector && (open == null || (open.Key!.Length == 0 ? InMasons(m.Path) : Under(m.Path, open.Path)))).ToArray();
        if (rows.Length > 0 && filesFilter.Length == 0 && beside.Length > 0) main.Children.Add(Padded(Wrapped(ModelsPage.VisionFiles(beside.Length, beside.Sum(m => m.Bytes)), 12), 10, 12));
        if (rows.Length == 0) main.Children.Add(Padded(Txt(modelScan != null && all.Length == 0 ? "Looking for models…" : filesFilter.Length > 0 ? "No models match that." : open == null ? "No models yet. Add a folder, or find one on the Models page." : "No models in this folder.", 13, Ink.Muted), 10, 16));

        return ToolsUnder ? Down(20, side, main, below) : Top(Columns("276 *", 28, side, main));
    }
    bool Matched(string text) => filesFilter.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
    string FreeSpace() => SpaceHere() is { } space ? " · " + ModelsPage.Size(space.Free) + " free on " + space.Drive : "";
    void ShowFolder(string path, bool select = false)
    {
        try
        {
            if (!select) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(CodePrograms.Explorer, select ? "/select,\"" + path + "\"" : "\"" + path + "\"") { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { status.Text = "Couldn't open File Explorer: " + e.Message; }
    }

    Border DownloadRow(ModelDownload job)
    {
        var actions = Across(8);
        foreach (var action in ModelsPage.DownloadActions(job.State))
        {
            var button = Act(action, () => DownloadAction(job.Id, action));
            Accessible(button, action + " " + job.Name); button.IsEnabled = job.State != "Pausing"; actions.Children.Add(button);
        }
        bool failed = job.State == "Needs attention";
        var name = System.Text.RegularExpressions.Regex.Replace(job.Name, "(?i)-GGUF$", "");
        var title = Txt(name, 13, strong: true); var quant = Txt(QuickSetup.Quant(job.Variant), 12, Ink.Muted, mono: true); var bar = Meter(job.Percent / 100, failed ? Ink.Warn : Ink.Accent, 4);
        var far = Txt(ModelsPage.DownloadLine(job.Received, job.Total, job.State, job.BytesPerSecond), 12, failed ? Ink.Warn : Ink.Muted);
        var words = ToolsUnder ? Down(6, Columns("auto *", 8, title, quant), bar, far) : Down(7, Columns("auto * auto", 8, title, quant, far), bar);
        if (ModelPanels.Says(job) is { Length: > 0 } says) words.Children.Add(Wrapped(says, 12));
        var row = Panel(Columns("auto * auto", 14, Pose(PoseDownloading, 40, "downloading"), words, actions), new Thickness(14, 10, 14, 10), 12); row.Margin = new Thickness(0, 12, 0, 0); row.Tag = job.Id; return row;
    }

    Border FileRow(LocalModel m, string widths)
    {
        var name = ModelsPage.Name(m); var live = LoadedModel(m); bool used = live != null && live.Id == ModelInUseNow()?.Id; var about = Described(m); var cant = live == null ? CantRun(m) : null;
        var words = Across(8, Txt(name, 13, strong: true), Txt(ModelLadder.QuantLabel(m) ?? m.Format, 12, Ink.Muted, mono: true));
        if (live != null) words.Children.Add(Txt(used ? "In use" : "Loaded", 12, used ? Ink.Good : Ink.Muted));
        ToolTipService.SetToolTip(words, m.Path);
        // A newer version stands under the name; while it is on its way the download above says how far it is.
        FrameworkElement named = words; var newer = NewerOf(m);
        if (newer != null && ModelUpdates.Coming(m, Queue()) == null) { var get = Link(newer.Button, () => GetNewer(m), 12); Accessible(get, newer.Button + ". " + name + " " + BuildNameOf(m)); ToolTipService.SetToolTip(get, newer.Hint); named = Down(0, words, Across(6, Txt(ModelUpdate.Title, 12, Ink.Muted), get)); }

        var more = new Button { Content = Sign("", 12, Ink.Muted), Style = Token("SubtleButtonStyle"), Padding = new Thickness(8, 5, 8, 5), HorizontalAlignment = HorizontalAlignment.Right }; Accessible(more, "More for " + name + " " + ModelLadder.QuantLabel(m));
        var menu = new MenuFlyout(); menu.Opening += (_, _) => openMenus++; menu.Closed += (_, _) => { openMenus--; ShowModels(); };
        MenuFlyoutItem Entry(string text, Action go) { var entry = new MenuFlyoutItem { Text = text }; entry.Click += (_, _) => go(); menu.Items.Add(entry); return entry; }
        Entry("Details", () => _ = ModelDetails(m));
        Entry("Show in folder", () => ShowFolder(m.Path, select: true));
        Entry("Delete", () => _ = DeleteModel(m));
        more.Flyout = menu;
        var size = Columns("* auto", 4, Txt(ModelsPage.Size(m.OnDisk), 13, Ink.Muted), more);

        Grid cells;
        if (cant != null)
        {
            var why = Txt(cant, 12, Ink.Warn); ToolTipService.SetToolTip(why, cant);
            cells = Columns(widths, 12, named, why); Grid.SetColumnSpan(why, 3);
            Grid.SetColumn(size, 4); size.VerticalAlignment = VerticalAlignment.Center; cells.Children.Add(size);
        }
        else
        {
            var (fit, good) = FitOf(m);
            cells = Columns(widths, 12, named, Txt(about == null ? "" : ModelsCard.ImagesCell(ReadsImages(m)), 13, Ink.Muted),
                Across(8, Spot(good ? Ink.Good : fit.StartsWith("Checked", StringComparison.Ordinal) ? Ink.Bar : Ink.Warn, 7), Txt(fit, 13, Ink.Muted)),
                Txt(ModelRecords.SpeedCell(RecordOf(m)), 13, Ink.Muted), size);
        }
        var row = Rule(cells, new Thickness(10, 0, 10, 0), 48); row.Tag = m.Path; return row;
    }

    /// <summary>What the file says it can do, how it fits, Mason's record of it and where it is.</summary>
    async Task ModelDetails(LocalModel m)
    {
        if (dialogOpen) return;
        var body = Down(14); body.Width = 460; var about = Described(m); var record = RecordOf(m);
        body.Children.Add(Txt((ModelLadder.QuantLabel(m) ?? m.Format) + " · " + ModelsPage.Size(m.OnDisk), 12, Ink.Muted, mono: true));
        if (CantRun(m) is { } reason) body.Children.Add(Wrapped(reason, 13, Ink.Warn));
        if (ProfileOf(m)?.SqueezedTooFar == true) body.Children.Add(Wrapped(ModelsCard.SqueezedTooFar, 13, Ink.Warn));
        if (m.Launchable)
        {
            var fits = Down(0, Txt("Context that fits", 13, strong: true));
            var tiles = Tiles(m); var sizes = tiles.Select(t => t.Tokens).ToArray(); int best = ModelsCard.Best(tiles, record).Tokens;
            foreach (var t in tiles)
            {
                var (line, tone) = ModelsCard.Line(t, best, sizes, record);
                fits.Children.Add(Rule(Columns("60 70 *", 8, Txt(t.Label, 13), Txt(t.Need, 12, Ink.Muted), Txt(line, 12, ToneInk(tone))), new Thickness(0, 6, 0, 6)));
            }
            body.Children.Add(fits);
            body.Children.Add(AbilitiesView(about?.Groups ?? [], about?.Specialty, record));
            if (record?.Speed is { TokensPerSecond: > 0 } speed) body.Children.Add(Down(2, Txt("Speed here", 13, strong: true), Wrapped(ModelRecords.Speed(speed.TokensPerSecond), 12)));
        }
        var where = Wrapped(string.Join("\n", FilesToDelete(m)), 12); where.IsTextSelectionEnabled = true;
        body.Children.Add(Down(2, Txt("Where it is", 13, strong: true), where));
        await ShowDialog(new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = ModelsPage.Name(m), Content = new ScrollViewer { Content = body, MaxHeight = 560, Padding = new Thickness(0, 0, 14, 0) }, CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close });
    }

    async Task<bool> AskFirst(string title, string message, string action) =>
        await ShowDialog(new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = title, Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = action, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close }) == ContentDialogResult.Primary;
}
