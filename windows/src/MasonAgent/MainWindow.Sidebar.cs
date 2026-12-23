using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace Mason;

/// <summary>
/// The window sidebar (docs/design/thread-first.md §1): New session, Search and Models; the sessions of each project,
/// newest first, with a dot on the ones that have something to review; Chats; then Add project and Settings. Ctrl+B folds
/// it to a 52 px rail, and it folds by itself while the review panel is open. Search opens as a centred palette (Ctrl+K).
/// </summary>
public sealed partial class MainWindow
{
    const double DefaultSidebarWidth = 252, RailWidth = 52;
    /// <summary>The open sidebar's width: 252 px unless its edge was dragged (200–400 px).</summary>
    double SidebarWidth => preferences.SidebarWidth > 0 ? Math.Clamp(preferences.SidebarWidth, 200, 400) : DefaultSidebarWidth;
    readonly PanelDivider sidebarSeam = new() { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, -3, 0) };
    readonly Border sidebar = new() { Style = Token("MasonSidebar") };
    // The open sidebar and its rail are made once. What changes later changes only its own rows, so the list keeps its place
    // and the focus (docs/design/review-fixes.md §25).
    FrameworkElement? sidebarRail, sidebarBody;
    KeptRows? sidebarGroups;
    readonly Grid paletteLayer = new() { Visibility = Visibility.Collapsed };
    bool sidebarFolded; // folded for the review panel, without changing the saved choice
    readonly HashSet<Guid> sidebarShowAll = [];
    bool sidebarAllChats;
    Button? sidebarModels, sidebarSettings;
    Ellipse? sidebarModelsDot;

    // Hooks the Code and Chat pages fill in.
    Func<CodeSession?>? currentCodeSession;
    Action<CodeProject?>? newCodeSession;
    Func<CodeSession, Task>? renameCodeSession, deleteCodeSession;
    Func<CodeProject, Task>? removeCodeProject;
    Func<ChatConversation?>? currentChat;
    Func<bool>? codeBusy;
    /// <summary>Whether the run or compaction that works is the one on screen.</summary>
    Func<bool>? codeRunOnScreen;
    /// <summary>Whether a session's run waits for an answer (docs/design/review-fixes.md §5).</summary>
    Func<Guid, bool>? codeAsks;

    /// <summary>Brings the sidebar's lists up to date; the pages call it when sessions, chats or the selection change.</summary>
    void RefreshSidebar() { if (sidebar.Child != null) DispatcherQueue.TryEnqueue(RenderSidebar); }

    FrameworkElement BuildSidebar()
    {
        AutomationProperties.SetName(sidebar, "Sidebar");
        RuntimeNoticeChanged += RefreshSidebar;
        RenderSidebar();
        // Its right edge drags while it is open; the rail keeps its width.
        AutomationProperties.SetName(sidebarSeam, "Resize sidebar");
        double dragged = 0;
        sidebarSeam.Moved += change => { dragged = Math.Clamp((dragged > 0 ? dragged : SidebarWidth) + change, 200, 400); sidebar.Width = dragged; };
        sidebarSeam.Finished += () => { if (dragged > 0) SaveSidebarWidth(dragged); dragged = 0; };
        sidebarSeam.Reset += () => { dragged = 0; SaveSidebarWidth(0); RenderSidebar(); };
        var holder = new Grid();
        holder.Children.Add(sidebar); holder.Children.Add(sidebarSeam);
        return holder;
    }

    bool SidebarRail => preferences.SidebarRail || sidebarFolded;

    void ToggleSidebar()
    {
        // While the review panel holds it folded, Ctrl+B opens it for now; otherwise it flips the saved choice.
        if (sidebarFolded) { sidebarFolded = false; if (preferences.SidebarRail) SaveSidebarChoice(false); }
        else SaveSidebarChoice(!preferences.SidebarRail);
        RenderSidebar();
    }

    void SaveSidebarWidth(double width)
    {
        preferences = preferences with { SidebarWidth = width };
        try { Store.Write("appearance.json", preferences); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void SaveSidebarChoice(bool rail)
    {
        preferences = preferences with { SidebarRail = rail };
        try { Store.Write("appearance.json", preferences); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The review panel folds the sidebar to the rail while it is open (§3).</summary>
    void FoldSidebarForPanel(bool fold)
    {
        // Acts when the panel opens or closes, so Ctrl+B can still open the sidebar while the panel stays open.
        if (panelFoldRequest == fold) return;
        panelFoldRequest = fold;
        if (sidebarFolded == fold) return;
        sidebarFolded = fold; RenderSidebar();
    }
    bool panelFoldRequest;

    static Button SidebarRow(string label, string? glyph, Action click, bool selected = false, string? name = null)
    {
        var text = new TextBlock { Text = label, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        FrameworkElement content = text;
        if (glyph != null) { var row = Row(Glyph(glyph, 14), text); row.Spacing = 8; content = row; }
        var button = new Button { Content = content, Style = Token(selected ? "MasonSidebarRowSelected" : "MasonSidebarAction") };
        if (glyph == null && !selected) button.Style = Token("MasonSidebarRow");
        button.Click += (_, _) => click();
        AutomationProperties.SetName(button, name ?? label);
        return button;
    }

    static Button RailButton(string glyph, string tooltip, Action click)
    {
        var button = new Button { Content = Glyph(glyph, 16), Style = Token("MasonRailButton") };
        button.Click += (_, _) => click();
        ToolTipService.SetToolTip(button, tooltip); AutomationProperties.SetName(button, tooltip);
        return button;
    }

    void RenderSidebar()
    {
        bool rail = SidebarRail;
        sidebar.Width = rail ? RailWidth : SidebarWidth;
        sidebarSeam.Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
        if (sidebar.Child == null)
        {
            var both = new Grid();
            both.Children.Add(sidebarBody = BuildSidebarBody()); both.Children.Add(sidebarRail = BuildRail());
            sidebar.Child = both;
        }
        sidebarRail!.Visibility = rail ? Visibility.Visible : Visibility.Collapsed;
        sidebarBody!.Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
        if (!rail) FillSidebar();
    }

    void FillSidebar()
    {
        sidebarModels!.Style = Token(currentRoute == "Models and connections" ? "MasonSidebarRowSelected" : "MasonSidebarAction");
        sidebarModelsDot!.Visibility = RuntimeUpdateAvailable ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(sidebarModels, RuntimeUpdateAvailable ? "Models, a runtime update is available" : "Models");
        sidebarSettings!.Style = Token(currentRoute == "Settings" ? "MasonSidebarRowSelected" : "MasonSidebarAction");
        var rows = new List<KeptRow>();
        FillSessionGroups(rows);
        FillChatGroup(rows);
        sidebarGroups!.Show(rows);
    }

    FrameworkElement BuildRail()
    {
        var top = new StackPanel { Spacing = 4, Padding = new Thickness(0, 10, 0, 0) };
        top.Children.Add(RailButton("", "Show sidebar (Ctrl+B)", ToggleSidebar));
        top.Children.Add(RailButton("", "New session (Ctrl+N)", () => newCodeSession?.Invoke(null)));
        top.Children.Add(RailButton("", "Search (Ctrl+K)", OpenSearchPalette));
        top.Children.Add(RailButton("", "Models", () => Navigate("Models")));
        var bottom = new StackPanel { Spacing = 4, Padding = new Thickness(0, 0, 0, 10), VerticalAlignment = VerticalAlignment.Bottom };
        bottom.Children.Add(RailButton("", "Settings", () => Navigate("Settings")));
        var grid = new Grid();
        grid.Children.Add(top); grid.Children.Add(bottom);
        return grid;
    }

    FrameworkElement BuildSidebarBody()
    {
        var grid = new Grid { Padding = new Thickness(8, 10, 8, 8) };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });

        var top = new StackPanel { Spacing = 2 };
        var plus = Glyph("", 13);
        var newLabel = new TextBlock { Text = "New session", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var keys = new TextBlock { Text = "Ctrl N", Style = Token("MasonCaptionTertiary"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var newGrid = new Grid { ColumnSpacing = 8 };
        newGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); newGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); newGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        newGrid.Children.Add(plus); Grid.SetColumn(newLabel, 1); newGrid.Children.Add(newLabel); Grid.SetColumn(keys, 2); newGrid.Children.Add(keys);
        var newSession = new Button { Content = newGrid, Style = Token("MasonToolButton"), Height = 32, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 4) };
        newSession.Click += (_, _) => newCodeSession?.Invoke(null);
        AutomationProperties.SetName(newSession, "New session"); ToolTipService.SetToolTip(newSession, "New session (Ctrl+N)");
        top.Children.Add(newSession);
        top.Children.Add(SidebarRow("Search", "", OpenSearchPalette, name: "Search (Ctrl+K)"));
        sidebarModels = SidebarRow("Models", "", () => Navigate("Models"));
        // A newer llama.cpp is ready to install: a 6 px dot at the right end of the Models row (board 5 B).
        sidebarModelsDot = new Ellipse { Style = Token("MasonDotAccent"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) };
        sidebarModelsDot.Width = sidebarModelsDot.Height = 6;
        var modelsLine = (FrameworkElement)sidebarModels.Content; sidebarModels.Content = null;
        var line = new Grid(); line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        line.Children.Add(modelsLine); Grid.SetColumn(sidebarModelsDot, 1); line.Children.Add(sidebarModelsDot);
        sidebarModels.Content = line; sidebarModels.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        top.Children.Add(sidebarModels);
        grid.Children.Add(top);

        var groups = new StackPanel { Spacing = 0 };
        var scroll = new ScrollViewer { Content = groups, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 0, -4, 0), Padding = new Thickness(0, 0, 4, 0) };
        Grid.SetRow(scroll, 1); grid.Children.Add(scroll);
        sidebarGroups = new(groups, scroll);

        var bottom = new StackPanel { Spacing = 2, Padding = new Thickness(0, 6, 0, 0) };
        bottom.Children.Add(UpdateCard());
        bottom.Children.Add(SidebarRow("Add project", "", () => _ = addCodeProject?.Invoke()));
        sidebarSettings = SidebarRow("Settings", "", () => Navigate("Settings"));
        var fold = new Button { Content = Glyph("", 14), Style = Token("MasonIconSquare") };
        fold.Click += (_, _) => ToggleSidebar();
        ToolTipService.SetToolTip(fold, "Fold the sidebar (Ctrl+B)"); AutomationProperties.SetName(fold, "Fold the sidebar");
        var settingsLine = new Grid();
        settingsLine.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); settingsLine.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        settingsLine.Children.Add(sidebarSettings); Grid.SetColumn(fold, 1); settingsLine.Children.Add(fold);
        bottom.Children.Add(settingsLine);
        Grid.SetRow(bottom, 2); grid.Children.Add(bottom);
        return grid;
    }

    /// <summary>One caps label per project, then its sessions, newest first. Eight show; the rest behind "Show N more".</summary>
    void FillSessionGroups(List<KeptRow> rows)
    {
        if (codeStore is not { } store) return;
        var current = currentRoute == "Code" ? currentCodeSession?.Invoke() : null;
        // Rows come from the session index; a session is read in full only when it is opened (harness-speed §9).
        var summaries = store.Summaries;
        var projects = store.Projects.Select(p => (Project: p, Sessions: summaries.Where(r => store.ProjectForWorkspace(r.ListedUnder) == p).ToArray()))
            .OrderByDescending(g => g.Sessions.FirstOrDefault()?.Updated ?? DateTimeOffset.MinValue).ToArray();
        foreach (var (project, sessions) in projects)
        {
            string label = ProjectLabel(project, store.Projects).ToUpperInvariant();
            rows.Add(new("project " + project.Id, label + "\n" + project.Workspace, () =>
            {
                var name = new TextBlock { Text = label, Style = Token("MasonGroupLabel") };
                ToolTipService.SetToolTip(name, project.Workspace);
                var add = new Button { Content = Glyph("", 12), Style = Token("MasonIconSquare"), Width = 22, Height = 22, Margin = new Thickness(0, 10, 4, 0), Opacity = 0 };
                add.Click += (_, _) => newCodeSession?.Invoke(project);
                ToolTipService.SetToolTip(add, "New session in " + project.Name); AutomationProperties.SetName(add, "New session in " + project.Name);
                var head = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
                head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                head.Children.Add(name); Grid.SetColumn(add, 1); head.Children.Add(add);
                head.PointerEntered += (_, _) => add.Opacity = 1; head.PointerExited += (_, _) => add.Opacity = 0;
                add.GotFocus += (_, _) => add.Opacity = 1; add.LostFocus += (_, _) => add.Opacity = 0;
                var menu = Fluent.Acrylic(new MenuFlyout());
                var newItem = new MenuFlyoutItem { Text = "New session", Icon = new FontIcon { Glyph = "" } }; newItem.Click += (_, _) => newCodeSession?.Invoke(project);
                var removeItem = new MenuFlyoutItem { Text = "Remove project from Mason…", Icon = new FontIcon { Glyph = "" } };
                removeItem.Click += async (_, _) => { if (removeCodeProject != null) await removeCodeProject(project); };
                menu.Items.Add(newItem); menu.Items.Add(removeItem);
                head.ContextFlyout = menu;
                return head;
            }));
            bool all = sidebarShowAll.Contains(project.Id);
            foreach (var session in all ? sessions : sessions.Take(8))
                rows.Add(SessionRow(store, session, session.Id == current?.Id));
            if (sessions.Length == 0)
                rows.Add(new("start " + project.Id, "", () => SidebarRow("Start a session", null, () => newCodeSession?.Invoke(project))));
            if (sessions.Length > 8)
                rows.Add(MoreRow("more " + project.Id, all ? "Show fewer" : "Show " + (sessions.Length - 8) + " more", () => { if (!sidebarShowAll.Remove(project.Id)) sidebarShowAll.Add(project.Id); RenderSidebar(); }));
        }
        // A file that can't be read is left out of the lists above and named under them (review-fixes.md §25).
        foreach (var line in store.Unreadable)
        {
            var file = store.UnreadableFiles.First(f => line.Contains(System.IO.Path.GetFileName(f)));
            rows.Add(new("unreadable " + line, file, () =>
            {
                var note = SidebarRow(line, null, () => { try { ShowInFolder(file); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { } }, name: line + ". Shows the file in its folder.");
                var words = (TextBlock)note.Content; words.Style = Token("MasonCaptionTertiary"); words.TextWrapping = TextWrapping.Wrap; words.TextTrimming = TextTrimming.None;
                note.Height = double.NaN; note.Padding = new Thickness(note.Padding.Left, 6, note.Padding.Right, 6);
                ToolTipService.SetToolTip(note, file);
                return note;
            }));
        }
    }

    /// <summary>A 30 px session row: the title, and a dot when its run left changes nobody has kept or undone yet.</summary>
    KeptRow SessionRow(CodeStore store, CodeSessionSummary session, bool selected)
    {
        bool running = session.Running, asks = codeAsks?.Invoke(session.Id) == true;
        // Keep automatically has no review step, so it never leaves a dot.
        bool review = !running && session.Review;
        return new("session " + session.Id, $"{session.Title}\n{running} {asks} {session.Ask} {review} {selected}", () =>
        {
            var title = new TextBlock { Text = session.Title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var line = new Grid { ColumnSpacing = 8 };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            line.Children.Add(title);
            string? meaning = null;
            if (running && !asks) { var ring = new ProgressRing { Width = 12, Height = 12, IsActive = true, VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(ring, 1); line.Children.Add(ring); meaning = "working"; }
            // asks.md §4: a session waiting on a question or on access shows an Asks pill instead of the review dot, and one whose
            // run waits for an answer shows it instead of the ring.
            else if (asks || session.Ask != null)
            {
                var pill = new Border { Style = Token("MasonAsksPill"), Child = new TextBlock { Text = "Needs you", Style = Token("MasonAsksPillText") } };
                Grid.SetColumn(pill, 1); line.Children.Add(pill); meaning = asks ? "waiting for your answer" : session.Ask == CodeAsk.AccessKind ? "asking for access" : "asking you a question";
            }
            else if (review)
            {
                var dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center, Style = Token(selected ? "MasonDotAccent" : "MasonDotNeutral") };
                dot.Width = dot.Height = 6; Grid.SetColumn(dot, 1); line.Children.Add(dot); meaning = "changes to review";
            }
            var row = new Button { Content = line, Style = Token(selected ? "MasonSidebarRowSelected" : "MasonSidebarRow") };
            row.Click += (_, _) => { if (store.Find(session.Id) is { } full) openCodeSession?.Invoke(full); else RefreshSidebar(); };
            AutomationProperties.SetName(row, session.Title + (meaning != null ? ", " + meaning : "") + (selected ? ", current" : ""));
            ToolTipService.SetToolTip(row, session.Title);
            var menu = Fluent.Acrylic(new MenuFlyout());
            var rename = new MenuFlyoutItem { Text = "Rename…", Icon = new FontIcon { Glyph = "" } }; rename.Click += async (_, _) => { if (renameCodeSession != null && store.Find(session.Id) is { } full) await renameCodeSession(full); };
            var delete = new MenuFlyoutItem { Text = "Delete session…", Icon = new FontIcon { Glyph = "" } }; delete.Click += async (_, _) => { if (deleteCodeSession != null && store.Find(session.Id) is { } full) await deleteCodeSession(full); };
            menu.Items.Add(rename); menu.Items.Add(delete);
            row.ContextFlyout = menu;
            return row;
        });
    }

    /// <summary>"Show 3 more" and "Show fewer" under a list.</summary>
    static KeptRow MoreRow(string key, string text, Action click) => new(key, text, () =>
    {
        var more = SidebarRow(text, null, click);
        ((TextBlock)more.Content).Style = Token("MasonCaptionTertiary");
        return more;
    });

    /// <summary>Chats live in the sidebar too: New chat, then the latest conversations.</summary>
    void FillChatGroup(List<KeptRow> rows)
    {
        rows.Add(new("chats", "", () => new TextBlock { Text = "CHATS", Style = Token("MasonGroupLabel") }));
        rows.Add(new("new chat", "", () => SidebarRow("New chat", "", () => { Navigate("Chat"); newNativeChat?.Invoke(); })));
        if (nativeChatLibrary is not { } chats) return;
        var current = currentRoute == "Chat" ? currentChat?.Invoke() : null;
        var all = chats.State.Conversations.OrderByDescending(c => c.Updated).ToArray();
        foreach (var chat in sidebarAllChats ? all : all.Take(6))
        {
            var chosen = chat;
            rows.Add(new("chat " + chat.Id, chat.Title + "\n" + (chat == current), () =>
            {
                var row = SidebarRow(chat.Title, null, () => openChatConversation?.Invoke(chosen), chat == current);
                var menu = Fluent.Acrylic(new MenuFlyout());
                var delete = new MenuFlyoutItem { Text = "Delete chat…", Icon = new FontIcon { Glyph = "" } }; delete.Click += async (_, _) => { if (deleteChatConversation != null) await deleteChatConversation(chosen); };
                menu.Items.Add(delete); row.ContextFlyout = menu;
                return row;
            }));
        }
        if (all.Length > 6)
            rows.Add(MoreRow("more chats", sidebarAllChats ? "Show fewer" : "Show " + (all.Length - 6) + " more", () => { sidebarAllChats = !sidebarAllChats; RenderSidebar(); }));
    }

    // ── Search palette (Ctrl+K) ───────────────────────────────────────────────────────────────────────

    /// <summary>A centred palette over a scrim, holding the search box; Esc or a click outside closes it.</summary>
    FrameworkElement BuildSearchPalette()
    {
        paletteLayer.Style = Token("MasonPaletteScrim");
        if (titleSearch.Parent is Panel p) p.Children.Remove(titleSearch);
        titleSearch.MaxWidth = double.PositiveInfinity; titleSearch.MinWidth = 0;
        titleSearch.PlaceholderText = "Search sessions, projects, files and commands";
        var card = new Border { Child = titleSearch, Style = Token("MasonResultCard"), Padding = new Thickness(10), Width = 600, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 72, 0, 0) };
        Fluent.Float(card, 32);
        card.Tapped += (_, e) => e.Handled = true;
        paletteLayer.Children.Add(card);
        paletteLayer.Tapped += (_, _) => CloseTitleSearch();
        titleSearch.KeyDown += (_, e) => { if (e.Key == VirtualKey.Escape) { e.Handled = true; CloseTitleSearch(); } };
        AutomationProperties.SetName(paletteLayer, "Search");
        return paletteLayer;
    }

    void OpenSearchPalette()
    {
        paletteLayer.Visibility = Visibility.Visible;
        titleSearchClosing = false;
        DispatcherQueue.TryEnqueue(() => titleSearch.Focus(FocusState.Keyboard));
    }

    // ── Settings, in the centre ───────────────────────────────────────────────────────────────────────

    /// <summary>Why Mason starts with its own look and not the saved one.</summary>
    string? appearanceLost;
    Action? refreshChanges;
    /// <summary>docs/design/review-fixes.md §26: stands where settings can't be shown, because their file can't be read.</summary>
    static StackPanel UnreadSettings(string problem)
    {
        var said = new TextBlock { Text = problem, Style = Token("MasonBody"), TextWrapping = TextWrapping.Wrap };
        var folder = Muted(Store.Root, 12); folder.TextWrapping = TextWrapping.Wrap; folder.IsTextSelectionEnabled = true;
        return new StackPanel { Spacing = 2, Children = { said, folder } };
    }
    /// <summary>Settings opens in the centre: Appearance and motion, Coding (when Mason changes files), Web search, Computer use, then General.</summary>
    FrameworkElement BuildSettingsPage()
    {
        var appearance = new StackPanel { Spacing = 8, MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left };
        appearance.Children.Add(new TextBlock { Text = "Appearance", Style = Token("MasonBodyStrong") });
        if (appearanceLost != null) { var lost = Muted(appearanceLost, 12); lost.TextWrapping = TextWrapping.Wrap; appearance.Children.Add(lost); }
        appearance.Children.Add(Muted("Theme", 12));
        appearance.Children.Add(BuildThemeFamilyPicker(appearance));
        appearance.Children.Add(Muted("Mode", 12));
        appearance.Children.Add(BuildThemeSwitch());
        var motion = new ToggleSwitch { Header = "Reduce motion", IsOn = preferences.ReducedMotion };
        motion.Toggled += async (_, _) =>
        {
            try { preferences = preferences with { ReducedMotion = motion.IsOn }; Store.Write("appearance.json", preferences); }
            catch (Exception error) { await Notice("Appearance could not be saved", error.Message); }
        };
        appearance.Children.Add(motion);
        appearancePanel = appearance;

        string settingsRoot = codeStore?.SettingsRoot ?? Store.Root;
        var coding = new StackPanel { Spacing = 6, MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 16, 0, 0) };
        // access.md: new sessions start at Ask before changes; these are the two switches they start with.
        coding.Children.Add(new TextBlock { Text = "When Mason changes files", Style = Token("MasonBodyStrong") });
        coding.Children.Add(Muted("New sessions start with these. Each session can change them from its access chip in the request box.", 12));
        var saved = CodeChangesSettings.Read(settingsRoot);
        var unread = new StackPanel();
        var review = new ToggleSwitch { Header = "Review changes when done" };
        var commit = new ToggleSwitch { Header = "Also commit after each run" };
        void ShowChanges()
        {
            var problem = CodeChangesSettings.Problem(settingsRoot); saved = CodeChangesSettings.Read(settingsRoot);
            unread.Children.Clear(); if (problem != null) unread.Children.Add(UnreadSettings(problem));
            review.Visibility = commit.Visibility = problem == null ? Visibility.Visible : Visibility.Collapsed;
            review.IsOn = saved.Mode != CodeChangesSettings.Keep; commit.IsOn = saved.CommitAfterRun;
        }
        async void SaveChanges(CodeChangesSettings next)
        {
            try { CodeChangesSettings.Write(settingsRoot, next); saved = next; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ShowChanges(); await Notice("The setting could not be saved", e.Message); }
        }
        // Only the user's own change differs from what is saved.
        review.Toggled += (_, _) => { if (review.IsOn != (saved.Mode != CodeChangesSettings.Keep)) SaveChanges(saved with { Mode = review.IsOn ? CodeChangesSettings.Review : CodeChangesSettings.Keep }); };
        commit.Toggled += (_, _) => { if (commit.IsOn != saved.CommitAfterRun) SaveChanges(saved with { CommitAfterRun = commit.IsOn }); };
        refreshChanges = ShowChanges; ShowChanges();
        coding.Children.Add(unread); coding.Children.Add(review); coding.Children.Add(commit);
        // agent-loop.md §8: a time limit per request (none by default).
        var loop = CodeLoopSettings.Read(settingsRoot);
        void SaveLoop(CodeLoopSettings next) { try { CodeLoopSettings.Write(settingsRoot, next); loop = next; } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { _ = Notice("The setting could not be saved", e.Message); } }
        var limitWords = Muted(CodeLoopSettings.Words(loop.TimeLimit), 12);
        var limited = new ToggleSwitch { Header = "Time limit per request", IsOn = loop.TimeLimitMinutes > 0 };
        var minutes = new NumberBox { Minimum = 1, Maximum = CodeLoopSettings.MaxMinutes, Value = loop.TimeLimitMinutes > 0 ? loop.TimeLimitMinutes : 30, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Header = "Minutes", Width = 160, HorizontalAlignment = HorizontalAlignment.Left, Visibility = limited.IsOn ? Visibility.Visible : Visibility.Collapsed };
        void ApplyLimit()
        {
            int value = limited.IsOn && !double.IsNaN(minutes.Value) ? (int)Math.Clamp(Math.Round(minutes.Value), 1, CodeLoopSettings.MaxMinutes) : 0;
            minutes.Visibility = limited.IsOn ? Visibility.Visible : Visibility.Collapsed;
            SaveLoop(loop with { TimeLimitMinutes = value });
            limitWords.Text = CodeLoopSettings.Words(loop.TimeLimit) + " · time waiting for you never counts";
        }
        limitWords.Text = CodeLoopSettings.Words(loop.TimeLimit) + " · time waiting for you never counts";
        limited.Toggled += (_, _) => ApplyLimit();
        minutes.ValueChanged += (_, _) => { if (limited.IsOn) ApplyLimit(); };
        coding.Children.Add(limited);
        coding.Children.Add(minutes);
        coding.Children.Add(limitWords);

        var webSearch = WebSearchSettings();
        // computer-use.md board B: Settings › Computer use, after web search.
        var computer = ComputerUseSettings();
        var general = GeneralSettings(); general.Margin = new Thickness(0, 16, 0, 0);
        var page = SettingsPage(PageHeader("Settings", "Appearance, how Mason changes files, web search, computer use, and updates"), appearance, coding, webSearch, computer, general);
        page.Margin = new Thickness(24, 16, 24, 12);
        return page;
    }
}
