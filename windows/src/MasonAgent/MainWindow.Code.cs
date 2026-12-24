using System.IO;
using System.Text.Json;
using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.System;

namespace Mason;

public sealed partial class MainWindow
{
    CodeStore? codeStore;
    CancellationTokenSource? codeOperation;
    Func<IEnumerable<TitleHit>>? codeSearchHits;
    Func<Task>? compactCodeContext;

    /// <summary>5,445 → "5.4k", 32,768 → "32k".</summary>
    static string CompactTokens(int n) => n < 1000 ? n.ToString() : n < 10000 ? (n / 1000.0).ToString("0.#") + "k" : (n / 1000) + "k";
    static TextBlock CodeNote(string text, double size = 12)
    {
        var label = Text(text, size); label.Opacity = .68; label.IsTextSelectionEnabled = true; return label;
    }
    static string ContextCaption(CodeSession? session) => session?.PromptTokens is int prompt && session.ContextTokens is int window
        ? $"{prompt:N0} / {window:N0} context" + (session.Checkpoints.Count > 0 ? $" · {session.Checkpoints.Count} checkpoint" + (session.Checkpoints.Count == 1 ? "" : "s") : "")
        : "Context measured before each action";
    static ScrollViewer CodeScroll(UIElement child) => new() { Content = child, HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    static HyperlinkButton CodeLink(string label, RoutedEventHandler action)
    {
        var button = BrandLink(new HyperlinkButton { Content = label, Padding = new Thickness(0, 4, 12, 4) }); button.Click += action; return button;
    }
    FrameworkElement BuildCodeWorkspace()
    {
        // harness-speed §9: open from the session index; a session is read in full when it is opened.
        try { CodeTrust.FirstStart(Store.Root); codeStore = new CodeStore(Store.Root, lazy: true); }
        catch (Exception error) { return TroubleNotice("Code sessions are unavailable", error.Message, "Close another Mason Agent instance using this profile, or inspect the saved session files. Existing sessions have not been replaced."); }
        var store = codeStore!;
        var references = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var reviewButton = Button("Review comments", (_, _) => {});
        FrameworkElement stateRow = null!;
        CodeSession? session = store.SelectedSession;
        CodeEngine? liveEngine=null;
        CodeSession? liveOwner=null;
        // The session a run or a compaction works in. Another one can be open meanwhile (docs/design/review-fixes.md §5, §18).
        CodeSession? working=null; var moved=new CodeMovedSessions(); string runRow="", runsElsewhere="";
        // What a session had to say while another one was open; it says so when it is opened.
        var untold=new Dictionary<Guid,string>();
        StackPanel followUpButtons=null!;
        CodeProject? project = store.SelectedProject;
        const double projectPanelWidth=232;
        ReviewDesk? reviewDesk = null;
        HyperlinkButton contextLink = null!; int runPeakPrompt = 0; TextBlock liveStrip = null!;
        TextBox draft = null!; Grid draftHost = null!; TextBlock designHint = null!;
    /// <summary>The answers panel on the message box (asks.md) and the ask the user closed with ✕, so it stays closed.</summary>
    ContentControl askHost = null!; CodeAsk? askClosed = null; FrameworkElement composerBox = null!;
        // Where the open session's question shows, the line that says there is one, and what is typed in the answers' own field.
        var askPlace = new CodeAskPlace(); Border askLine = null!; TextBlock askText = null!; string askWords = ""; bool askSoon = false;
        Segmented agentMode = null!;
        // Approval cards line up with the message box under them: the same 720 px column, the same left edge. Each session that
        // asks has its own; only the open session's shows (review-fixes.md §5).
        var approvalHost = new Grid { MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Stretch };
        var questions = new CodeSessionQuestions(); var pendingApprovals = new Dictionary<Guid, TaskCompletionSource<bool>>();
        Grid transcriptBody = null!;
        ProgressRing spinner = null!;
        Button stop = null!, newSession = null!;
        var reviewHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        ComboBox viewPicker = null!;
        var viewModes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        // thread-first.md removes the Workbench / Review views: review happens in the side panel beside the thread.
        CodeWorkspaceView View() => CodeWorkspaceView.Workbench;
        // The side panel: "changes", "files" or "tab" (Preview and every other viewer page), or null when closed.
        string? panelMode = null;
        ChangesPanel changesPanel = null!;
        // Declared early: the page's local functions use them before their builders run.
        TextBlock changesLabel = null!, levelHint = null!, contextText = null!; FontIcon levelGlyph = null!; Border commandsPill = null!; Action? TintLevelChipNow = null; Button levelChip = null!, contextButton = null!, surfaceMore = null!, undoAll = null!, keepAll = null!;
        Button changesTab = null!, previewTab = null!, filesPanelTab = null!; StackPanel shelfRow = null!; ContentControl? homeSlot = null;
        // design-tools.md §4: the Design tab, the watcher on the shown project's design/ and the variants ask on the message box.
        Button designTab = null!; DesignPanel designPanel = null!; DesignWatcher? designWatcher = null; string? variantsAskFor = null; DesignStartPanel startPanel = null!;
        var designCards = new Dictionary<CodeTurn, (string Key, FrameworkElement View)>();
        var resultCards = new Dictionary<CodeTurn, (string Key, FrameworkElement View)>();
        var held = new CodeHeldMessages(); bool sendingHeld = false; // messages waiting for the model to finish loading (review-fixes.md §18)
        var onItsWay = new Dictionary<Guid, string>(); // by session, the text of its box that a run is about to get
        Border holdLine = null!;
        // small-model-harness.md §7: "No model is running." above the message box, with Load and Open Models.
        Border modelLine = null!; Action<CodeModelGate, LocalModel?> showModelGate = (_, _) => { };
        ScrollViewer referencesRow = null!; bool compactComposer = false; Grid compactRow = null!, sendSlot = null!; StackPanel composerBody = null!;
        ContentControl composerProject = new() { VerticalAlignment = VerticalAlignment.Center }; // the project chip, on the new session screen only
        Action? viewerChanged = null; // assigned once the page exists; refreshes counts outside the viewer
        bool updating = false, emptySidebarVisible = true; string[] allFiles = []; int fileGeneration = 0; string? forcedPanel = null; CodeGitStatus? gitStatus = null;
        Button send = null!, openFolder = null!, branch = null!, changeButton = null!, filesButton = null!, preview = null!, deliveryChip = null!, tasksChip = null!, runBackground = null!;
        TextBlock backgroundCaption = null!; ProgressBar contextBar = null!; StackPanel composerActions = null!;
        // B3: a background run's session is watched here while its worker runs; it takes messages once it has ended.
        bool BackgroundLive(CodeSession? s) => s is { BackgroundTask: not null, BackgroundSettled: false };
        ContentControl surfaceHome = null!; StackPanel surfaceShelf = null!;
        Button websiteShortcut=null!;
        FrameworkElement composer = null!, sessionHeader = null!;
        Grid toolbar = null!; TextBlock viewerLabel = null!; Image stateMood = null!; string shownMood = "";
        Grid? emptyHost = null; // onboarding or intro shown while there is no conversation
        Border projectSurface = null!;
        HyperlinkButton reference = null!;
        TextBlock rewindHint = null!;
        ToggleButton sideToggle = null!, viewerToggle = null!, pinned = null!;
        KeyboardAccelerator workspaceShortcut = null!, viewerShortcut = null!, notesShortcut = null!, filesShortcut = null!, findShortcut = null!;
        TabView tabs = null!;
        Grid sideBody = null!, viewer = null!, center = null!;
        StackPanel toolbarLeft=null!,toolbarRight=null!,outputPanel=null!; Grid composerTools=null!;
        Grid projectList=null!,fileArea=null!; ToggleButton projectsTab=null!,filesTab=null!,outputToggle=null!;
        TextBlock outputTitle=null!; ScrollViewer outputScroll=null!;
        PanelDivider splitter = null!;
        // The thread's width beside the side panel; 0 is the spec's 520 px (thread-first.md §3). Dragging the seam changes it.
        double threadBeside = preferences.ThreadBesidePanel;
        var draftSave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        var viewerEntries = new Dictionary<string, CodeViewerEntry>();
        // The session page is the thread and, when open, the review side panel (thread-first.md §2–3).
        var page = new Grid();
        // Project, branch and save state are shown on the right of the window's status strip.
        var footerText = pageContext; footerText.Text = "Sessions stay on this computer";
        var layout = new Grid { ColumnSpacing = 0 };
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star), MinWidth = 300 });
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(8) });
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        page.Children.Add(layout);
        var folderLabel = Text("Choose project", 14); folderLabel.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; folderLabel.MaxLines = 1; folderLabel.MaxWidth=155; folderLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        var folderPath = CodeNote(""); folderPath.MaxLines = 1; folderPath.TextTrimming = TextTrimming.CharacterEllipsis;
        var projectSwitcher=Button("Choose project",(_,_)=>{}); projectSwitcher.MaxWidth=225;
        var switcherGlyph=new FontIcon{Glyph="\uE8B7",FontSize=15};
        var switcherChevron=MotifIcon(Fluent.Motif.ChevronDown,12);switcherChevron.VerticalAlignment=VerticalAlignment.Center;
        projectSwitcher.Content=Row(switcherGlyph,folderLabel,switcherChevron);
        projectSwitcher.Padding=new Thickness(11,7,11,7);
        AutomationProperties.SetName(projectSwitcher,"Switch coding project");
        var projectMenu=Fluent.Acrylic(new MenuFlyout());projectSwitcher.Flyout=projectMenu;
        // The Access chip and popover, "What Mason can touch": the session permission (Changes), the session network
        // setting (Internet) and, under Advanced, the command shell. Words and order come from CodeAccess.
        var shellKinds = new[] { CodeShellKind.Recommended, CodeShellKind.CommandPrompt, CodeShellKind.PowerShell, CodeShellKind.GitBash, CodeShellKind.Direct };
        string ShellLabel(CodeShellKind kind) => kind switch { CodeShellKind.Recommended => "Automatic (no shell)", CodeShellKind.PowerShell => "PowerShell 7", CodeShellKind.Direct => "Executables only (advanced)", _ => CodeShells.Name(kind) };
        var shells = new ComboBox { ItemsSource = shellKinds.Select(ShellLabel).ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(shells, "Command shell");
        var shellPath = CodeNote("Direct executables · no implicit shell", 11); shellPath.TextWrapping = TextWrapping.Wrap;
        var advancedHeader = new TextBlock { Text = "Command shell", Style = Token("MasonBody") };
        shellPath.HorizontalAlignment=HorizontalAlignment.Left;
        var accessLabel = new TextBlock { Text = "Access", VerticalAlignment = VerticalAlignment.Center, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
        var accessChevron = MotifIcon(Fluent.Motif.ChevronDown, 12); accessChevron.VerticalAlignment = VerticalAlignment.Center;
        var accessChip = new Button { Content = Row(Glyph("", 14), accessLabel, accessChevron), Padding = new Thickness(11, 7, 11, 7), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(accessChip, "What Mason can touch");
        var accessTitle = new TextBlock { Text = "What Mason can touch", Style = Token("MasonBodyStrong") };
        var accessSubtitle = CodeNote("This session", 12);
        var changeChoices = new List<RadioButton>();
        var changeList = new StackPanel { Spacing = 0 };
        foreach (var choice in CodeAccess.Changes)
        {
            var words = new StackPanel { Spacing = 0 };
            words.Children.Add(new TextBlock { Text = choice.Name, Style = Token("MasonBody") });
            words.Children.Add(new TextBlock { Text = choice.Detail, Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap });
            var radio = new RadioButton { GroupName = "code-access-changes", Content = words, Tag = choice.Permission, Padding = new Thickness(8, 4, 0, 4) };
            AutomationProperties.SetName(radio, choice.Name);
            changeChoices.Add(radio); changeList.Children.Add(radio);
        }
        var internetModes = new Segmented("Internet", CodeAccess.Internet.Select(c => (c.Name, (string?)null)).ToArray(), 1, stretch: true);
        var internetDetail = CodeNote("", 12); internetDetail.TextWrapping = TextWrapping.Wrap;
        var advanced = new Expander { Header = advancedHeader, Content = Stack(shells, shellPath), IsExpanded = false, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(advanced, "Advanced");
        Flyout accessFlyout = null!;
        var accessSettings = CodeLink("Project settings", (_, _) => { });
        var accessContent = Stack(Stack2(accessTitle, accessSubtitle), Text("Changes", 12), changeList, Text("Internet", 12), internetModes.View, internetDetail, advanced, accessSettings);
        accessContent.Width = 360;
        accessFlyout = Fluent.Acrylic(new Flyout { Content = new ScrollViewer { Content = accessContent, MaxHeight = 640, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Placement = FlyoutPlacementMode.TopEdgeAlignedLeft });
        accessChip.Flyout = accessFlyout;
        // The Tools chip and popover, "What Mason can use": built-in tool groups, skills and connectors for this project.
        var toolsCount = new TextBlock { Text = "0", Style = Token("MasonPillTextAttention") };
        var toolsPill = new Border { Child = toolsCount, Style = Token("MasonPillAttention"), VerticalAlignment = VerticalAlignment.Center };
        var toolsChip = new Button { Content = Row(Glyph("", 14), new TextBlock { Text = "Tools", VerticalAlignment = VerticalAlignment.Center }, toolsPill), Padding = new Thickness(11, 7, 11, 7), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toolsChip, "What Mason can use");
        var toolsSubtitle = CodeNote("In this project", 12);
        var toolFilter = new TextBox { PlaceholderText = "Find a tool", Width = 150, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toolFilter, "Find a tool");
        var toolsHeader = new Grid { ColumnSpacing = 12 };
        toolsHeader.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); toolsHeader.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        toolsHeader.Children.Add(Stack2(new TextBlock { Text = "What Mason can use", Style = Token("MasonBodyStrong") }, toolsSubtitle));
        Grid.SetColumn(toolFilter, 1); toolsHeader.Children.Add(toolFilter);
        var toolsHost = new StackPanel { Spacing = 2 };
        Flyout toolsFlyout = null!;
        var addTools = Button("Add tools…", (_, _) => { }, true);
        var toolsSettings = CodeLink("Project settings", (_, _) => { });
        var toolsContent = Stack(toolsHeader, new ScrollViewer { Content = toolsHost, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0) }, Row(addTools, toolsSettings));
        toolsContent.Width = 420;
        toolsFlyout = Fluent.Acrylic(new Flyout { Content = toolsContent, Placement = FlyoutPlacementMode.TopEdgeAlignedLeft });
        toolsChip.Flyout = toolsFlyout;
        // Answers to the request box's commands (/access, /tools, /network…), shown above the message until dismissed.
        var commandText = new TextBlock { FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        // A background run waiting for an OK while another session is in view: named, with Review and Go to it.
        var backgroundAsk = new InfoBar { IsClosable = true, IsOpen = false, Severity = InfoBarSeverity.Warning };
        Guid? backgroundAskFor = null;
        var commandNotice = new InfoBar { IsClosable = true, IsOpen = false, Severity = InfoBarSeverity.Informational, Content = new ScrollViewer { Content = commandText, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 10) } };
        AutomationProperties.SetName(commandNotice, "Command result");
        // What a click has to say while a run works in this session.
        var clickNotice = new InfoBar { IsClosable = true, IsOpen = false, Severity = InfoBarSeverity.Informational }; bool noticeStays = false;
        CodeSession? fileRefreshOwner = null; int fileRefreshRevision = -1, fileRefreshSequence = 0;
        var models = Button("Models", (_, _) => Navigate("Models and connections"));
        var title = Heading("New coding session", 23); title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.MaxLines = 1; title.TextTrimming = TextTrimming.CharacterEllipsis;
        var sessions = BrandControl(CodeProjectNavigation());
        var noProjects=CodeNote("Add a project folder to keep its sessions together.");noProjects.Margin=new Thickness(4,12,4,0);
        var deleteSession = ChatIcon("Delete selected coding session", "\uE74D", (_, _) => { });
        ToolTipService.SetToolTip(deleteSession, "Delete the selected session history. Workspace files are preserved.");
        var files = BrandControl(CodeExplorer());
        var fileSearch = new TextBox { PlaceholderText = CodeFileMentions.FilterHint }; AutomationProperties.SetName(fileSearch, "Find workspace file");
        fileSearch.TextChanged += (_, _) => RenderFiles();
        var fileState = CodeNote("");
        var fileProject=CodeNote("",11);fileProject.MaxWidth=150;fileProject.MaxLines=1;fileProject.TextTrimming=TextTrimming.CharacterEllipsis;
        var transcript = new StackPanel { Spacing = 18, Margin = new Thickness(24, 28, 24, 20), MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Center };
        StackPanel? resultActions = null;
        // The "can't read images" card sits at the end of the thread, outside the rows a live run redraws.
        var imagesHost = new ContentControl { MaxWidth = 720, Margin = new Thickness(24, 0, 24, 20), HorizontalAlignment = HorizontalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false, Visibility = Visibility.Collapsed }; CodeSession? imagesFor = null;
        var thread = new StackPanel(); thread.Children.Add(transcript); thread.Children.Add(imagesHost);
        var transcriptScroll = CodeScroll(thread); bool followTail = true, pendingTranscriptTail = true;
        // The shape of a file list while the project's files are being listed (added to the Files area below).
        var fileSkeleton = Fluent.Skeleton(.5, .72, .62, .8, .44, .68, .56); fileSkeleton.Margin = new Thickness(6, 8, 6, 0); fileSkeleton.Visibility = Visibility.Collapsed;
        // Behind the onboarding and intro states only, across the whole conversation area rather than the reading column.
        var welcomeArt = MasonryBackdrop(transcriptScroll); Grid.SetRow(welcomeArt, 1);
        // What the transcript showed last time, so only messages new to this session's view animate in (RenderTranscript).
        CodeSession? shownSession = null; int shownTurns = 0; bool shownLive = false;
        var turnViews = new Dictionary<int, (string Key, UIElement View)>();
        // The live turn's rows (live-runs.md), and kept views for notes and "Worked …" lines so refreshes don't rebuild them.
        LiveTurnView? liveTurn = null; CodeLiveTurn? liveSource = null;
        var noteViews = new Dictionary<CodeTurn, (string Key, UIElement View)>();
        var compactionViews = new Dictionary<Guid, UIElement>();
        var reasoningViews = new Dictionary<CodeTurn, (string Key, UIElement View)>();
        var steerViews = new Dictionary<string, FrameworkElement>();
        var workedViews = new Dictionary<int, (string Key, FrameworkElement View)>(); var workedOpen = new HashSet<int>();
        string? editingFrame = null;
        string shownShape = ""; long shownLiveVersion = -1; long lastClock = 0, lastPhrase = 0; string shownPhrase = "";
        var runClock = System.Diagnostics.Stopwatch.StartNew(); CodeLiveTurn? clockFor = null;
        Microsoft.UI.Dispatching.DispatcherQueueTimer? frameTick = null;
        // Follows the end only within 40 px of the bottom; otherwise a "Jump to latest" pill offers the way back.
        var jumpLatest = new Button { Content = "Jump to latest", Style = Token("MasonQuietButton"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 12), Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 4, 14, 4) };
        AutomationProperties.SetName(jumpLatest, "Jump to latest");
        jumpLatest.Click += (_, _) => { followTail = true; jumpLatest.Visibility = Visibility.Collapsed; transcriptScroll.ChangeView(null, TranscriptTail(), null, false); };
        transcriptScroll.ViewChanged += (_, _) => { if (transcriptScroll.ScrollableHeight - transcriptScroll.VerticalOffset < 40) { followTail = true; jumpLatest.Visibility = Visibility.Collapsed; } };
        transcriptScroll.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => followTail = false), true);
        transcriptScroll.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => followTail = false), true);
        transcriptScroll.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) => { if (e.Key is VirtualKey.Up or VirtualKey.Down or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End or VirtualKey.Space) followTail = false; }), true);
        double TranscriptTail() => session?.Turns.Count > 0 ? transcriptScroll.ScrollableHeight : 0;
        transcript.SizeChanged += (_, _) => { if (followTail) DispatcherQueue.Later(() => { if (followTail) transcriptScroll.ChangeView(null, TranscriptTail(), null, true); }); else if (liveTurn != null && transcriptScroll.ScrollableHeight - transcriptScroll.VerticalOffset >= 40) jumpLatest.Visibility = Visibility.Visible; };
        void RestoreTranscriptTail()
        {
            if (!pendingTranscriptTail || !transcriptScroll.IsLoaded || page.Visibility != Visibility.Visible) return;
            pendingTranscriptTail = false; followTail = true; transcriptScroll.UpdateLayout(); transcriptScroll.ChangeView(null, TranscriptTail(), null, true);
        }
        transcriptScroll.Loaded += (_, _) => DispatcherQueue.Later(RestoreTranscriptTail);
        // Size the transcript from the scroller, as Chat does. Left to stretch, the scroller centres it by its natural width first and the stretched panel then overflows to the right by that margin.
        transcriptScroll.SizeChanged += (_, _) => { transcript.Width = imagesHost.Width = Math.Max(200, Math.Min(transcript.MaxWidth, transcriptScroll.ActualWidth - 56)); if (emptyHost != null) FitWelcome(emptyHost, transcriptScroll.ActualHeight - 60); };
        var state = CodeNote("");
        var context = CodeNote("Context measured before each action"); context.MaxLines = 2; context.TextTrimming = TextTrimming.CharacterEllipsis;
        contextLink = CodeLink("Context", (_, _) => OpenTab("context", "", true)); contextLink.FontSize = 12;
        AutomationProperties.SetName(contextLink, "Coding context and checkpoints");
        draft = new TextBox { PlaceholderText = "Ask for a change, or @ a file", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 76, MaxHeight = 170, MaxLength = 16000, BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        ToolTipService.SetToolTip(draft,"Build keeps the current task’s requirements across follow-ups. Type /new followed by a request to start a separate task.");
        AutomationProperties.SetName(draft, "Coding message"); ComposerBox(draft);
        // Thinking belongs to the session (docs/design/models-page.md); it shows when the model in use declares it.
        var (thinking, showThinking) = ThinkingButton(() => session?.Reasoning ?? CodeThinking.Auto, choice => { if (session != null) { session.Reasoning = choice; Save(); } }, code: true);
        agentMode = new Segmented("Coding mode", new (string Label, string? Glyph)[] { ("Build", ""), ("Ask", "") }, 0, stretch: true);
        ToolTipService.SetToolTip(agentMode.View, "Build performs workspace work. Ask explores without file writes or commands.");
        spinner = BrandControl(new ProgressRing { Width = 15, Height = 15, Visibility = Visibility.Collapsed });
        stop = Button("Stop", (_, _) => codeOperation?.Cancel()); stop.Visibility = Visibility.Collapsed;
        send = ChatIcon("Send coding message", "\uE724", async (_, _) => await Send()); send.Style = (Style)Application.Current.Resources["AccentButtonStyle"]; BrandAccent(send);
        send.Content = Row(new FontIcon { Glyph = "\uE724", FontSize = 14 }, new TextBlock { Text = "Send", FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        ToolTipService.SetToolTip(send, "Run here · Enter");
        // B1: the second action. The request runs in its own worktree in the background; the caption says so.
        runBackground = Button("Run in the background", async (_, _) => await SendBackground());
        runBackground.Content = Row(new FontIcon { Glyph = "\uE8F1", FontSize = 14 }, new TextBlock { Text = "Background", FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        AutomationProperties.SetName(runBackground, "Run in the background");
        // The worktree caption lives here now, instead of a line of its own under the request box.
        ToolTipService.SetToolTip(runBackground, "Run in the background · Ctrl+Shift+Enter\n" + CodeBackground.Caption + "\nRight-click to run in the project folder instead.");
        // B2: a same-folder run stays possible, as an option.
        var sameFolderItem = new MenuFlyoutItem { Text = "Run in the background in the project folder", Icon = new FontIcon { Glyph = "\uE8B7" } };
        sameFolderItem.Click += async (_, _) => await SendBackground(sameFolder: true);
        runBackground.ContextFlyout = new MenuFlyout { Items = { sameFolderItem } };
        backgroundCaption = CodeNote(CodeBackground.Caption, 11); backgroundCaption.HorizontalAlignment = HorizontalAlignment.Right; backgroundCaption.TextAlignment = TextAlignment.Right;
        backgroundCaption.TextWrapping = TextWrapping.Wrap; backgroundCaption.IsTextSelectionEnabled = false;
        tabs = InterfaceTabs.Apply(new TabView { IsAddTabButtonVisible = false, TabWidthMode = TabViewWidthMode.SizeToContent, CanDragTabs = false, CanReorderTabs = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch }, TabPresentation.Document);
        pinned = ChipToggle(new ToggleButton { Content = new FontIcon { Glyph = "\uE718", FontSize = 15 }, Padding = new Thickness(8) }); AutomationProperties.SetName(pinned, "Pin current viewer tab"); ToolTipService.SetToolTip(pinned, "Keep the agent from switching the selected viewer tab");
        pinned.Click += (_, _) => { if (session != null) { session.ViewerPinned = pinned.IsChecked == true; Save(); } };
        sideToggle = ChipToggle(new ToggleButton { Content = new FontIcon { Glyph = "\uE8FD", FontSize = 15 }, Padding = new Thickness(9), MinWidth = 36, MinHeight = 36 });
        viewerLabel = new TextBlock { Text = "Viewer" };
        viewerToggle = ChipToggle(new ToggleButton { Content = Row(new FontIcon { Glyph = "\uE8A5", FontSize = 14 }, viewerLabel), Padding = new Thickness(10, 7, 10, 7), MinHeight = 36 });
        AutomationProperties.SetName(sideToggle, "Toggle projects panel"); ToolTipService.SetToolTip(sideToggle, "Show or hide projects and files · Ctrl+B");
        AutomationProperties.SetName(viewerToggle, "Toggle artifact viewer");
        sideToggle.Click += (_, _) => ToggleWorkspace(); viewerToggle.Click += (_, _) => ToggleViewer();
        var closeViewer = ChatIcon("Close artifact viewer", "\uE711", (_, _) => { if (session != null) CodePanels.Hide(session); Arrange(); Save(); });
        changeButton = Button("Changes", (_, _) => OpenTab("changes", "", true));
        filesButton = Button("Files", (_, _) => ToggleFiles());
        async Task OpenWebsite()
        {
            if (session == null || dialogOpen) return;
            var owner=session;
            var address = new TextBox { PlaceholderText = "HTML file or local server URL" }; AutomationProperties.SetName(address, "Website address");
            try
            {
                var site=new CodeWebsite(new CodeWorkspace(owner.Workspace));
                if (site.PreviewTarget(owner) is {} target) { OpenTab(target.Kind, target.Target, true); return; }
                (string Kind,string Target)? chosen=null;
                await Form("Open website",address,"Open",()=>
                {
                    var value=address.Text.Trim();
                    if(CodeWebsite.IsPage(value) && !Uri.TryCreate(value,UriKind.Absolute,out _)){site.Page(value);chosen=("site",value);}
                    else chosen=("web",CodeProtocol.PreviewUri(value).AbsoluteUri);
                });
                if(chosen is var (kind,address1) && owner==session)OpenTab(kind,address1,true);
            }
            catch (Exception error) { state.Text = error.Message; }
        }
        preview=Button("Website",async (_,_)=>await OpenWebsite());
        websiteShortcut=ChatIcon("Open project website","\uE774",async (_,_)=>await OpenWebsite());
        ToolTipService.SetToolTip(websiteShortcut,"Open project website");
        openFolder = Button("Add project", async (_, _) => await OpenWorkspace());
        openFolder.Content=Row(new FontIcon{Glyph="\uE710",FontSize=12},new TextBlock{Text="Add project",FontSize=12});
        openFolder.Padding=new Thickness(8,7,8,7);openFolder.HorizontalAlignment=HorizontalAlignment.Stretch;AutomationProperties.SetName(openFolder,"Add coding project");
        ToolTipService.SetToolTip(openFolder,"Open an existing folder, or use New folder in the picker. Existing projects restore their sessions.");
        reference = CodeLink("Reference selected file", (_, _) =>
        {
            if (session == null || CodeExplorerSelection(files) is not { Directory: false } chosen || WorksHere()) return;
            string path = chosen.Path;
            try { _ = new CodeWorkspace(session.Workspace).Read(path); if (!session.References.Contains(path)) { if (session.References.Count >= 6) throw new ArgumentException("Reference up to six files."); session.References.Add(path); RenderReferences(); Save(); } }
            catch (Exception error) { state.Text = error.Message; }
        });
        sideBody = new Grid { RowSpacing = 8, Padding = new Thickness(12, 16, 12, 0) };
        sideBody.RowDefinitions.Add(new() { Height = GridLength.Auto }); sideBody.RowDefinitions.Add(new() { Height = new GridLength(1,GridUnitType.Star) });
        var workspaceHeading = Text("Projects", 14); workspaceHeading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var closeWorkspace = ChatIcon("Close projects panel", "\uE711", (_, _) => ToggleWorkspace());closeWorkspace.Padding=new Thickness(5);closeWorkspace.MinWidth=28;
        projectsTab=SegmentToggle(new ToggleButton{Content="Projects",IsChecked=true});filesTab=SegmentToggle(new ToggleButton{Content="Files"});
        AutomationProperties.SetName(projectsTab,"Show project sessions");AutomationProperties.SetName(filesTab,"Show project files");
        var sideTabs=Row(projectsTab,filesTab);sideTabs.Spacing=2;sideBody.Children.Add(Toolbar(new Border{Child=sideTabs,Style=Token("MasonSegmentTrack")},closeWorkspace));
        newSession = Button("New session", (_, _) => { if (project != null) NewProjectSession(project); });
        AutomationProperties.SetName(newSession, "New session in selected project");
        projectList=Vertical(Row(openFolder,newSession),sessions);projectList.Children.Add(noProjects);Grid.SetRow(noProjects,1);Grid.SetRow(projectList,1);sideBody.Children.Add(projectList);
        reference.Content = new FontIcon { Glyph = "\uE710", FontSize = 15 }; reference.Padding = new Thickness(5); reference.MinWidth = reference.MinHeight = 28; AutomationProperties.SetName(reference, "Reference selected file"); ToolTipService.SetToolTip(reference, "Reference selected file");
        var refreshFiles = ChatIcon("Refresh workspace files", "\uE72C", async (_, _) => { if (session != null) await RefreshWorkspaceFiles(session, true); });
        refreshFiles.MinWidth = refreshFiles.MinHeight = 28; refreshFiles.Padding = new Thickness(5);
        // The tab already says Files: the filter leads, then the count and the actions (option C, files-access).
        var fileHeader = Toolbar(fileState, refreshFiles, reference);
        fileArea = Vertical(Stack(fileSearch, fileHeader), files); fileArea.RowSpacing = 6; fileArea.Padding = new Thickness(0, 12, 0, 0); Grid.SetRow(fileArea, 1); sideBody.Children.Add(fileArea); Grid.SetRow(fileSkeleton, 1); fileArea.Children.Add(fileSkeleton);
        projectSurface=SurfaceCard(sideBody);projectSurface.Padding=new Thickness(0);projectSurface.CornerRadius=new CornerRadius(8);
        // Projects and their sessions are in the window sidebar now; the file list moves to the side panel's Files tab.
        sideBody.Children.Remove(fileArea); fileArea.Padding = new Thickness(12, 8, 12, 8);
        // The Files list opens from the side panel now (OpenPanel("files")); this only remembers the old choice.
        void SidebarTab(bool showFiles){if(session!=null)session.SidebarFiles=showFiles;projectsTab.IsChecked=!showFiles;filesTab.IsChecked=showFiles;}
        projectsTab.Click+=(_,_)=>{SidebarTab(false);Save();};filesTab.Click+=(_,_)=>{SidebarTab(true);Save();};
// Composer: the message, then how the agent will work (mode, model, the Access chip and the Tools chip),
        // then a quiet footer with the keyboard hint, context use and Send.
        // The four choices sit on one line when there is room and fold into a 2 x 2 grid when there is not.
        // docs/design/run-screen.md §3: every control in this row is 32 px high, with the same font size and padding.
        // thread-first.md §2: the request box is 720 px wide with a 14 px radius: the message, then one row with +, Build / Ask,
        // the "When Mason changes files" chip, a gap, the context count and a 28 px Send square.
        composerTools = new Grid { ColumnSpacing = 6, Padding = new Thickness(8, 6, 8, 8) };
        agentMode.Fit(28, 12);
        followUpButtons=Row(Button("Steer",(_,_)=>{if(!OnItsWay())SubmitFollowUp(true);}),Button("Queue",(_,_)=>{if(!OnItsWay())SubmitFollowUp(false);}));
        followUpButtons.Spacing = 6; followUpButtons.Visibility=Visibility.Collapsed;
        foreach (var control in followUpButtons.Children.OfType<Button>()) control.Style = Token("MasonToolButton");
        foreach (var control in new Control[] { accessChip, toolsChip, runBackground })
        {
            control.Height = 32; control.MinHeight = 0; control.FontSize = 13; control.VerticalAlignment = VerticalAlignment.Center;
            if (control is Button) control.Padding = new Thickness(12, 0, 12, 0);
        }
        // + : attach a file, Notes, Tools and the background runs.
        var plus = new Button { Content = Glyph("", 14), Style = Token("MasonIconSquare") };
        AutomationProperties.SetName(plus, "Add to the request"); ToolTipService.SetToolTip(plus, "Attach a file, Notes, Tools");
        var plusMenu = Fluent.Acrylic(new MenuFlyout { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft });
        MenuFlyoutItem PlusItem(string text, string glyph, Action run) { var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } }; item.Click += (_, _) => run(); plusMenu.Items.Add(item); return item; }
        PlusItem("Attach a file…", "", () => OpenPanel("files"));
        PlusItem("Notes", "", () => notesTray.Open());
        var toolsItem = PlusItem("Tools…", "", () => toolsFlyout.ShowAt(plus));
        plusMenu.Items.Add(new MenuFlyoutSeparator());
        var backgroundItem = PlusItem("Run in the background", "", () => _ = SendBackground());
        var backgroundFolderItem = PlusItem("Run in the background in the project folder", "", () => _ = SendBackground(sameFolder: true));
        plusMenu.Opening += (_, _) =>
        {
            toolsItem.Text = "Tools · " + toolsCount.Text + " on";
            backgroundItem.IsEnabled = backgroundFolderItem.IsEnabled = runBackground.IsEnabled && draft.Text.Trim().Length > 0;
            ToolTipService.SetToolTip(backgroundItem, CodeBackground.Caption);
        };
        plus.Flyout = plusMenu;
        // docs/design/access.md: one access chip, "What Mason may do", replaces Build / Ask, "When Mason changes files" and
        // Access in the + menu. Four levels, then Internet, "Review changes when done" and "Also commit after each run".
        changesLabel = new TextBlock { Text = "Ask before changes", VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
        levelGlyph = Glyph("\uEA18", 12);
        levelChip = new Button { Content = Row(levelGlyph, changesLabel, Glyph("", 9)), Height = 28, MinHeight = 0, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
        ((StackPanel)levelChip.Content).Spacing = 6;
        AutomationProperties.SetName(levelChip, "What Mason may do");
        // Tinted with the theme accent; high contrast keeps the system button colours.
        void TintLevelChip()
        {
            if (BrandHighContrast) { levelChip.ClearValue(Control.BackgroundProperty); levelChip.ClearValue(Control.BorderBrushProperty); levelChip.ClearValue(Control.ForegroundProperty); return; }
            bool dark = levelChip.ActualTheme == ElementTheme.Dark;
            // access.md board A: amber with a shield while Full access is on, so it is never on by surprise.
            bool full = session != null && CodeAccess.IsFull(session);
            levelGlyph.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
            if (full)
            {
                var caution = ThemePalette.Caution(dark);
                levelChip.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(dark ? (byte)40 : (byte)28, caution.R, caution.G, caution.B));
                levelChip.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(dark ? (byte)150 : (byte)120, caution.R, caution.G, caution.B));
                levelChip.Foreground = new SolidColorBrush(caution);
                return;
            }
            levelChip.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); levelChip.ClearValue(Control.BorderBrushProperty);
            levelChip.Foreground = new SolidColorBrush(ThemePalette.Accent(dark));
        }
        // The chip moves between the new-session screen and the thread, so it is tinted again whenever it is placed.
        TintLevelChipNow = TintLevelChip;
        TintLevelChip(); levelChip.ActualThemeChanged += (_, _) => TintLevelChip(); levelChip.Loaded += (_, _) => TintLevelChip();
        var levelMenu = new StackPanel { Spacing = 2, Width = 338 };
        var levelFlyout = Fluent.Acrylic(new Flyout { Content = levelMenu, Placement = FlyoutPlacementMode.TopEdgeAlignedLeft });
        levelChip.Flyout = levelFlyout;
        // Sets a level on the session and shows it everywhere it appears.
        async void ChooseLevel(CodeSession owner, CodePermission level)
        {
            if (owner != session || WorksHere()) return;
            if (level == CodePermission.FullAccess && !await ConfirmFullAccess(store.SettingsRoot)) return;
            if (owner != session || WorksHere()) return;
            CodeAccess.Apply(owner, level);
            updating = true; agentMode.SelectedIndex = owner.Mode == "ask" ? 1 : 0; updating = false;
            if (level >= CodePermission.Auto && CodeShells.Unavailable(owner) is { } reason) state.Text = reason;
            ShowShell(); ShowAccess(); Enable(); Save(); RenderTranscript();
        }
        Grid SwitchLine(string text, bool on, Action<bool> changed)
        {
            var toggle = new ToggleSwitch { IsOn = on, OnContent = "", OffContent = "", MinWidth = 0, IsEnabled = !WorksHere() };
            AutomationProperties.SetName(toggle, text);
            toggle.Toggled += (_, _) => changed(toggle.IsOn);
            var line = new Grid { Padding = new Thickness(10, 0, 4, 0), MinHeight = 36 };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            line.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(toggle, 1); line.Children.Add(toggle);
            return line;
        }
        void RenderLevelMenu()
        {
            levelMenu.Children.Clear();
            if (session == null) return;
            var owner = session;
            var current = CodeAccess.EffectivePermission(owner);
            if (WorksHere()) { var wait = CodeNote(CodeRunInTheWay.Access, 12); wait.Margin = new Thickness(10, 4, 10, 6); levelMenu.Children.Add(wait); }
            foreach (var choice in CodeAccess.Changes)
            {
                bool chosen = choice.Permission == current;
                var check = Sign("\uE73E", 12, Ink.Accent); check.Opacity = chosen ? 1 : 0;
                var words = new StackPanel { Spacing = 1 };
                words.Children.Add(new TextBlock { Text = choice.Name, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                words.Children.Add(new TextBlock { Text = choice.Detail, Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap });
                var option = new Button { Content = Columns("* auto", 10, words, check), Style = Token("SubtleButtonStyle"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(10, 6, 10, 7), CornerRadius = new CornerRadius(7) };
                AutomationProperties.SetName(option, choice.Name + (chosen ? ", selected" : ""));
                if (chosen) option.Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
                // Board A: the chosen Full access row is amber, like its chip.
                if (chosen && choice.Permission == CodePermission.FullAccess && !BrandHighContrast)
                {
                    bool dark = levelChip.ActualTheme == ElementTheme.Dark; var caution = ThemePalette.Caution(dark);
                    option.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(dark ? (byte)36 : (byte)26, caution.R, caution.G, caution.B));
                    check.Foreground = ((TextBlock)words.Children[0]).Foreground = new SolidColorBrush(caution);
                }
                option.IsEnabled = !WorksHere();
                option.Click += (_, _) => { levelFlyout.Hide(); ChooseLevel(owner, choice.Permission); };
                levelMenu.Children.Add(option);
            }
            levelMenu.Children.Add(Divider());
            // Internet: today's Access choices, at the right of the line.
            var internet = new ComboBox { ItemsSource = CodeAccess.Internet.Select(c => c.Name).ToList(), SelectedIndex = Math.Max(0, Array.FindIndex(CodeAccess.Internet, c => c.Mode == CodeAccess.EffectiveInternet(owner))), MinWidth = 120, IsEnabled = !WorksHere(), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(internet, "Internet");
            internet.SelectionChanged += (_, _) => { if (owner == session && internet.SelectedIndex >= 0) { owner.Network = CodeAccess.Internet[internet.SelectedIndex].Mode; ShowAccess(); Enable(); Save(); } };
            var internetLine = new Grid { Padding = new Thickness(10, 2, 4, 2), MinHeight = 36 };
            internetLine.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); internetLine.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            internetLine.Children.Add(new TextBlock { Text = "Internet", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            FrameworkElement internetValue = internet;
            if (CodeAccess.IsFull(owner))
                internetValue = new TextBlock { Text = CodeAccess.FullInternet, Style = Token("MasonCaptionSecondary"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            Grid.SetColumn(internetValue, 1); internetLine.Children.Add(internetValue);
            levelMenu.Children.Add(internetLine);
            levelMenu.Children.Add(SwitchLine("Review changes when done", CodeChangesSettings.ReviewOf(owner, store.SettingsRoot), on => { if (owner == session) { CodeChangesSettings.SetReview(owner, on); Save(); RenderTranscript(); } }));
            levelMenu.Children.Add(SwitchLine("Also commit after each run", CodeChangesSettings.CommitOf(owner, store.SettingsRoot), on => { if (owner == session) { owner.CommitAfterRun = on; Save(); } }));
            var more = CodeLink("More access settings…", (_, _) => { levelFlyout.Hide(); accessFlyout.ShowAt(levelChip); });
            more.Margin = new Thickness(10, 2, 10, 4);
            levelMenu.Children.Add(more);
        }
        levelFlyout.Opening += (_, _) => RenderLevelMenu();
        // Shift+Tab in the message box: the next level, wrapping from Auto back to Plan.
        void NextLevel()
        {
            if (session == null) return;
            if (WorksHere()) Tell(CodeRunInTheWay.Access); else ChooseLevel(session, CodeAccess.Next(session));
        }
        // Context use, 11 px and muted; it opens the context page.
        contextText = new TextBlock { Text = "", Style = Token("MasonCaptionTertiary"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        contextButton = new Button { Content = contextText, Style = Token("MasonQuietButton"), Padding = new Thickness(6, 0, 6, 0) };
        contextButton.Click += (_, _) => OpenTab("context", "", true);
        AutomationProperties.SetName(contextButton, "Context use");
        send.Style = Token("MasonSendButton"); send.Content = Glyph("", 14); send.Height = send.Width = 28;
        stop.Style = Token("MasonIconSquare"); stop.Content = Glyph("", 14); AutomationProperties.SetName(stop, "Stop"); ToolTipService.SetToolTip(stop, "Stop (Esc)");
        if (stop.Parent is Panel stopParent) stopParent.Children.Remove(stop);
        sendSlot = new Grid(); sendSlot.Children.Add(send); sendSlot.Children.Add(stop);
        // In a narrow box the parts at the left give way, so the buttons at the right, Send last, always stay in it.
        var composerLeft = new Grid { ColumnSpacing = 6 };
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star) }) composerLeft.ColumnDefinitions.Add(new() { Width = width });
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto }) composerTools.ColumnDefinitions.Add(new() { Width = width });
        composerTools.Children.Add(composerLeft);
        var composerLead = Row(composerProject, plus); composerLead.Spacing = 6;
        composerProject.Visibility = Visibility.Collapsed;
        composerLeft.Children.Add(composerLead);
        Grid.SetColumn(levelChip, 1); composerLeft.Children.Add(levelChip);
        // access.md board B: "Commands allowed ✕" after the chip while "Allow all commands this session" is on.
        var pillOff = new Button { Content = Glyph("\uE711", 9), Style = Token("MasonQuietButton"), Padding = new Thickness(5), MinWidth = 0, MinHeight = 0, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(pillOff, CodeSessionAllows.PillOff); ToolTipService.SetToolTip(pillOff, CodeSessionAllows.PillOff);
        pillOff.Click += (_, _) => { if (session != null) CodeSessionAllows.Clear(session.Id); ShowAccess(); };
        var pillRow = Row(new TextBlock { Text = CodeSessionAllows.Pill, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }, pillOff); pillRow.Spacing = 2;
        commandsPill = new Border { Child = pillRow, Height = 28, CornerRadius = new CornerRadius(14), Padding = new Thickness(10, 0, 4, 0), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Background = (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"], Visibility = Visibility.Collapsed };
        var afterLevel = Row(thinking, commandsPill); afterLevel.Spacing = 0; afterLevel.Margin = new Thickness(4, 0, 0, 0);
        Grid.SetColumn(afterLevel, 2); composerLeft.Children.Add(afterLevel);
        // The project's name takes what the parts after it leave, and goes when that is too little to read; its tip has the folder.
        void FitProject()
        {
            if (composerProject.Content is not Button { Content: StackPanel parts } || parts.Children.OfType<TextBlock>().FirstOrDefault() is not { } name) return;
            // The room inside the row, less its other parts, the space between them, and the chip's own two icons and edges.
            double room = composerTools.ActualWidth - 16 - new FrameworkElement[] { plus, levelChip, afterLevel, followUpButtons, contextButton, sendSlot }.Sum(p => p.DesiredSize.Width) - 7 * 6 - 52;
            name.MaxWidth = Math.Max(0, room); name.Visibility = room < 24 ? Visibility.Collapsed : Visibility.Visible;
        }
        composerProject.RegisterPropertyChangedCallback(ContentControl.ContentProperty, (_, _) => { composerProject.Visibility = composerProject.Content == null ? Visibility.Collapsed : Visibility.Visible; if (composerTools.ActualWidth > 0) FitProject(); });
        composerTools.SizeChanged += (_, _) => FitProject(); levelChip.SizeChanged += (_, _) => FitProject(); afterLevel.SizeChanged += (_, _) => FitProject();
        CodeSessionAllows.Changed += _ => DispatcherQueue.Later(ShowAccess);
        Grid.SetColumn(followUpButtons, 1); composerTools.Children.Add(followUpButtons);
        Grid.SetColumn(contextButton, 2); composerTools.Children.Add(contextButton);
        Grid.SetColumn(sendSlot, 3); composerTools.Children.Add(sendSlot);
        // The composer's hint (steps-and-rewind.md §4): Esc Esc in an empty box opens Rewind to here.
        rewindHint = new TextBlock { Text = "Esc Esc to rewind", FontSize = 11, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 6, 0), Visibility = Visibility.Collapsed };
        Grid.SetColumn(rewindHint, 3); composerLeft.Children.Add(rewindHint);
        levelHint = new TextBlock { Text = "Shift+Tab to switch", FontSize = 11, TextWrapping = TextWrapping.NoWrap, Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 6, 0), Visibility = Visibility.Collapsed };
        Grid.SetColumn(levelHint, 3); composerLeft.Children.Add(levelHint);
        void ShowRewindHint() { rewindHint.Visibility = draft.Text.Length == 0 && codeOperation == null && session?.Turns.Any(t => t.Role == "user") == true ? Visibility.Visible : Visibility.Collapsed; ShowLevelHint(); }
        // access.md: "Shift+Tab to switch" sits in the same place, hidden when the box is narrow or Esc Esc to rewind shows.
        void ShowLevelHint() => levelHint.Visibility = session != null && codeOperation == null && rewindHint.Visibility != Visibility.Visible && composer.ActualWidth >= 560 ? Visibility.Visible : Visibility.Collapsed;
        draft.TextChanged += (_, _) => ShowRewindHint();
        composerActions = followUpButtons;
        void ArrangeComposer()
        {
            // Narrow: the access chip keeps its words; the Shift+Tab hint goes first.
            ShowLevelHint();
        }
        // C2: the live strip (problems Mason caught, checks passing, speed) sits on the working line above the box.
        liveStrip = new TextBlock { Style = Token("MasonCaptionSecondary"), VerticalAlignment = VerticalAlignment.Center, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
        contextBar = new ProgressBar { Width = 70, Height = 4, MinHeight = 4, Minimum = 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center };
        // Unsent review comments ride with the next message: "1 comment attached".
        reviewButton.Style = Token("MasonQuietFilled"); reviewButton.FontSize = 11; reviewButton.Height = 22; reviewButton.Padding = new Thickness(7, 0, 7, 0);
        reviewButton.Visibility = Visibility.Collapsed;
        references.Children.Insert(0, reviewButton);
        referencesRow = new ScrollViewer { Content = references, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled, Margin = new Thickness(12, 8, 12, 0) };
        references.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => { });
        draft.MinHeight = 52; draft.MaxHeight = 200; draft.FontSize = 14; draft.Padding = new Thickness(14, 12, 14, 0);
        draft.PlaceholderText = "Ask for a change, or @ a file";
        // The model is still loading: the message waits, and says so in the session it was sent in.
        holdLine = HoldLine(() => GiveBack(session?.Id));
        (modelLine, showModelGate) = ModelGateLine();
        modelServing.StateChanged += () => DispatcherQueue.Later(Enable);
        ModelsChanged += Enable;
        ModelReadyChanged += () => DispatcherQueue.Later(SendHeld);
        AiIdle += () => DispatcherQueue.Later(SendHeld);
        composerBody = new StackPanel { Spacing = 0 };
        // A closed InfoBar keeps its margin, so each one leaves the layout while it is closed.
        foreach (var part in new InfoBar[] { backgroundAsk, commandNotice, clickNotice })
        {
            part.Margin = new Thickness(8, 8, 8, 0); composerBody.Children.Add(part);
            part.Visibility = part.IsOpen ? Visibility.Visible : Visibility.Collapsed;
            part.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (bar, _) => ((InfoBar)bar).Visibility = ((InfoBar)bar).IsOpen ? Visibility.Visible : Visibility.Collapsed);
        }
        // run-fixes.md §6: after "Design " (Start a design) the box shows "a page, a screen, an app or a logo" as its
        // placeholder, after the cursor, until something else is typed.
        designHint = new TextBlock { Text = CodeDesign.Words.StartPlaceholder, IsHitTestVisible = false, Visibility = Visibility.Collapsed, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Top };
        designHint.Foreground = (Brush)Application.Current.Resources["TextControlPlaceholderForeground"];
        draftHost = new Grid(); draftHost.Children.Add(draft); draftHost.Children.Add(designHint);
        double Width(string text) { var probe = new TextBlock { Text = text, FontSize = draft.FontSize, FontFamily = draft.FontFamily }; probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity)); return probe.DesiredSize.Width; }
        void ShowDesignHint()
        {
            bool on = draft.Text == CodeDesign.Words.StartText;
            designHint.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (!on) return;
            designHint.FontSize = draft.FontSize; designHint.FontFamily = draft.FontFamily;
            designHint.Margin = new Thickness(draft.Padding.Left + Width(CodeDesign.Words.StartText.TrimEnd() + " x") - Width("x"), draft.Padding.Top, draft.Padding.Right, 0);
        }
        draft.TextChanged += (_, _) => ShowDesignHint();
        composerBody.Children.Add(referencesRow); composerBody.Children.Add(draftHost); composerBody.Children.Add(composerTools);
        var composerSurface = Fluent.Float(new Border { Child = composerBody, Style = Token("MasonComposer") }, 8);
        askHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        askText = new TextBlock { Style = Token("MasonCaptionSecondary"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        askLine = ThemedBorder("Padding='12,10,12,10' CornerRadius='12' BorderThickness='1' Visibility='Collapsed' Background='{ThemeResource CardBackgroundFillColorDefaultBrush}' BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}'");
        askLine.Child = Columns("* auto", 8, askText, Button(CodeAskPlace.ShowIt, (_, _) => ShowAsk(CodeAskCause.Opened)));
        composerBox = composerSurface;
        composerBox.LostFocus += (_, _) => AskSoon(); root.GotFocus += (_, _) => AskSoon();
        draft.TextChanged += (_, _) => { if (askHost.Visibility == Visibility.Visible && draft.Text.Trim().Length > 0) { askPlace.TextCame(); ShowAsk(); } };
        var composerStack = new StackPanel { Spacing = 8 }; composerStack.Children.Add(holdLine); composerStack.Children.Add(modelLine); composerStack.Children.Add(askLine); composerStack.Children.Add(askHost); composerStack.Children.Add(composerSurface);
        composer = composerStack;
        composer.MaxWidth = 720; composer.HorizontalAlignment = HorizontalAlignment.Stretch;
        composer.SizeChanged += (_, _) => ArrangeComposer();
        // thread-first.md §3 (Review board): while the review panel is open the request box is one line: the message,
        // the "N comments attached" pill and Send. Closing the panel puts the full box back.
        compactRow = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 0, 10, 0) };
        compactRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); compactRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); compactRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        void CompactComposer(bool on)
        {
            if (on == compactComposer) return;
            compactComposer = on;
            // Each part is taken out of every box it can live in. FrameworkElement.Parent is not reliable for this (it can
            // be null while the part is still a child), and adding a part that still has a parent crashes the window.
            foreach (var part in new UIElement[] { draftHost, reviewButton, sendSlot })
                foreach (var host in new Panel[] { references, composerBody, composerTools, compactRow })
                    if (host.Children.IndexOf(part) is var at and >= 0) host.Children.RemoveAt(at);
            if (on)
            {
                Grid.SetColumn(draftHost, 0); compactRow.Children.Add(draftHost);
                Grid.SetColumn(reviewButton, 1); reviewButton.VerticalAlignment = VerticalAlignment.Center; compactRow.Children.Add(reviewButton);
                Grid.SetColumn(sendSlot, 2); sendSlot.VerticalAlignment = VerticalAlignment.Center; compactRow.Children.Add(sendSlot);
                draft.MinHeight = 0; draft.Padding = new Thickness(14, 10, 4, 10); draft.PlaceholderText = "Ask for a change…";
                composerBody.Children.Insert(composerBody.Children.IndexOf(composerTools), compactRow);
                composerTools.Visibility = Visibility.Collapsed;
            }
            else
            {
                composerBody.Children.Remove(compactRow);
                Grid.SetColumn(draftHost, 0); composerBody.Children.Insert(composerBody.Children.IndexOf(composerTools), draftHost);
                Grid.SetColumn(sendSlot, 3); composerTools.Children.Add(sendSlot);
                draft.MinHeight = 52; draft.Padding = new Thickness(14, 12, 14, 0); draft.PlaceholderText = "Ask for a change, or @ a file";
                composerTools.Visibility = Visibility.Visible;
            }
            RenderReferences(); ShowDesignHint();
        }
        transcriptBody = new Grid { RowSpacing = 8, Padding = new Thickness(24, 0, 24, 18) };
        transcriptBody.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); transcriptBody.RowDefinitions.Add(new() { Height = GridLength.Auto }); transcriptBody.RowDefinitions.Add(new() { Height = GridLength.Auto }); transcriptBody.RowDefinitions.Add(new() { Height = GridLength.Auto });
        transcriptBody.Children.Add(transcriptScroll); transcriptBody.Children.Add(jumpLatest); Grid.SetRow(approvalHost, 1); transcriptBody.Children.Add(approvalHost);
        // The pose mirrors the session's recorded state. While it runs, the latest tool call says whether it is
        // reading, editing or running checks, and planning between calls. Hidden for states without a pose
        // and while the intro already shows one.
        stateMood = new Image { Height = 28, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        void ShowMood()
        {
            bool restored = (DateTimeOffset.Now - restoredAt).TotalSeconds < 30;
            var (mood, meaning) = session == null || session.Turns.Count == 0 ? ("", "") : session.State switch
            {
                // No pose while a run works (live-runs.md): the spinner and one phase phrase carry it.
                "Running" => ("", ""),
                _ when restored => (PoseRestored, "files restored"),
                "Awaiting review" => (PoseApproval, "waiting for your decision"),
                "Waiting for input" => (PoseListening, "waiting for your answer"),
                // Ready to review when the session left reviewable changes; connected and calm when it only answered.
                "Completed" => session.Changes.Any(c => !c.Restored) ? (PoseReview, "ready to review") : (PoseConnected, "finished"),
                _ when CodeRunEnding.Look(session.Ending?.Code) is { } look => look.Tone switch
                {
                    CodeEndingTone.Danger => (PoseFailed, look.Headline.ToLowerInvariant()),
                    _ when session.Ending!.Code == CodeRunEnding.Question => (PoseListening, "waiting for your answer"),
                    _ => session.Changes.Any(c => !c.Restored) ? (PoseReview, look.Headline.ToLowerInvariant() + ", changes kept") : (PoseConnected, look.Headline.ToLowerInvariant())
                },
                "Failed" or "Blocked" => (PoseFailed, "a check failed"),
                _ => ("", "")
            };
            endingHost.Child = session?.State is "Running" or "Awaiting review" ? null : EndingPill(session?.Ending);
            stateMood.Visibility = mood.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (mood == shownMood) return;
            shownMood = mood;
            if (mood.Length == 0) return;
            stateMood.Source = PoseSource(mood, 28);
            AutomationProperties.SetName(stateMood, "Mason Agent: " + meaning);
            FadeIn(stateMood);
        }
        refreshStatusPose = ShowMood;
        state.VerticalAlignment = VerticalAlignment.Center;
        // One line on the status strip; the full reason is in its tooltip and in the checks card.
        state.TextWrapping = TextWrapping.NoWrap; state.MaxLines = 1; state.TextTrimming = TextTrimming.CharacterEllipsis;
        var progressRow = new Grid { ColumnSpacing = 8 };
        progressRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        progressRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        progressRow.Children.Add(Row(stateMood, spinner, endingHost));
        Grid.SetColumn(state, 1);
        progressRow.Children.Add(state);
        stateRow = Toolbar(progressRow, liveStrip); stateRow.MaxWidth = 720; stateRow.MinHeight = 32; Grid.SetRow(stateRow, 2); transcriptBody.Children.Add(stateRow);
        notesTray = new NotesTray(
            () => session == null ? null : new NotesPlace(store.SettingsRoot, new CodeWorkspace(session.Workspace), store.ProjectFor(session)?.Notes ?? []),
            () => codeOperation != null,
            () => session?.Tabs.FirstOrDefault(t => t.Key == session.SelectedTab && t.Kind == "file")?.Target);
        // Both span the conversation and the request box, anchored to the bottom: the tray tucks 14 px behind the
        // request box and the tab sits on its top edge. Drawing order puts the tray behind, the tab in front.
        foreach (var layer in new FrameworkElement[] { notesTray.Tray, notesTray.Tab }) { Grid.SetRowSpan(layer, 4); layer.VerticalAlignment = VerticalAlignment.Bottom; }
        // On the right, so it never covers the status pose that sits at the left above the request box.
        notesTray.Tab.HorizontalAlignment = HorizontalAlignment.Right;
        void PlaceNotes()
        {
            notesTray.Tray.Margin = new Thickness(10, 0, 10, Math.Max(0, composer.ActualHeight - 14));
            notesTray.Tray.MaxHeight = Math.Max(160, transcriptBody.ActualHeight - composer.ActualHeight - 24);
            notesTray.Tab.Margin = new Thickness(0, 0, 26, Math.Max(0, composer.ActualHeight - 1));
            // The status line ends before the Notes tab, so its text never runs underneath it.
            stateRow.Margin = new Thickness(0, 0, notesTray.Tab.Visibility == Visibility.Visible ? notesTray.Tab.ActualWidth + 34 : 0, 0);
        }
        composer.SizeChanged += (_, _) => PlaceNotes(); transcriptBody.SizeChanged += (_, _) => PlaceNotes(); notesTray.Tab.SizeChanged += (_, _) => PlaceNotes();
        transcriptBody.Children.Add(notesTray.Tray);
        Grid.SetRow(composer, 3); transcriptBody.Children.Add(composer);
        transcriptBody.Children.Add(notesTray.Tab);
        // thread-first.md: Notes opens from the + menu and the ... menu (Ctrl+Shift+N); there is no floating tab.
        notesTray.Tab.Visibility = Visibility.Collapsed;
        // The working line: the 28 px pose and the live counts while a run works; afterwards only a message the result card
        // does not already say (an error, a saved export). The result card carries the outcome.
        void UpdateStatusRow() => stateRow.Visibility = session != null && (session.State is "Running" or "Awaiting review" ||
            state.Text.Length > 0 && state.Text != session.Detail && !state.Text.StartsWith("Ready", StringComparison.Ordinal)) ? Visibility.Visible : Visibility.Collapsed;
        state.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => { UpdateStatusRow(); ToolTipService.SetToolTip(state, string.IsNullOrEmpty(state.Text) ? null : state.Text); });
        var sessionTools=ChatIcon("Session settings","\uE713",(_,_)=>{});
        // G3: undo or redo everything a request changed, including files changed by commands (workspace snapshots).
        async Task UndoRequest(bool redo)
        {
            if(session==null||dialogOpen)return;
            sessionTools.Flyout.Hide();if(RunInTheWay())return;
            var turn=redo?CodeRewind.LatestRedoable(session):CodeRewind.LatestUndoable(session);
            if(turn==null){state.Text=redo?"Nothing to redo.":"No request with recorded snapshots to undo yet. Requests record them from this version on.";return;}
            SnapshotChange[] plan;
            try{plan=redo?CodeSnapshots.Plan(store.SettingsRoot,session.Workspace,turn.SnapshotBefore!.Value,turn.SnapshotAfter!.Value):CodeRewind.PreviewUndo(store,session,turn);}
            catch(Exception e){state.Text=e.Message;return;}
            if(plan.Length==0){state.Text="That request did not change any files.";}
            var rows=new StackPanel{Spacing=6};
            foreach(var change in plan.Take(40)){
                var (glyph,verb)=change.Lost?("\uE7BA","Can't be read from Git · kept"):change.Conflict?("\uE7BA","Changed since · kept"):change.To==null?("\uE74D","Remove"):change.From==null?("\uE710","Recreate"):("\uE777","Restore");
                var line=Row(Glyph(glyph,14),new TextBlock{Text=change.Path,Style=Token("MasonMono"),VerticalAlignment=VerticalAlignment.Center},new TextBlock{Text=verb,Style=Token("MasonCaptionSecondary"),VerticalAlignment=VerticalAlignment.Center});
                rows.Children.Add(line);
            }
            if(plan.Length>40)rows.Children.Add(Muted($"…and {plan.Length-40} more files",12));
            var content=Stack(Muted((redo?"Redo puts back what “":"Undo returns the workspace to before “")+(turn.Text.Length>70?turn.Text[..70]+"…":turn.Text)+"”. Files you changed since are left as they are.",14),new ScrollViewer{Content=rows,MaxHeight=280});
            try{
                if(await ShowDialog(new ContentDialog{XamlRoot=root.XamlRoot,RequestedTheme=root.ActualTheme,Title=redo?"Redo this request?":"Undo this request?",Content=content,PrimaryButtonText=redo?"Redo":"Undo",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Primary})!=ContentDialogResult.Primary)return;
                var result=redo?CodeRewind.Redo(store,session,turn.Id):CodeRewind.Undo(store,session,turn.Id);
                restoredAt=DateTimeOffset.Now;
                state.Text=session.Detail;RenderTranscript();RenderTabs();_=RefreshWorkspaceFiles(session);
            }catch(Exception e){state.Text=e.Message;}
        }
        // G8: fork from an earlier request; export and import a session file.
        async Task ForkSession()
        {
            if(session==null||dialogOpen)return;
            sessionTools.Flyout.Hide();if(RunInTheWay())return;
            var requests=session.Turns.Where(CodeSessionTransfer.CanFork).Reverse().ToArray();
            if(requests.Length==0){state.Text="Forking works for requests sent from this version on.";return;}
            var picker=new ComboBox{Header="Fork before",ItemsSource=requests.Select(t=>t.Text.Length>80?t.Text[..80]+"…":t.Text).ToArray(),SelectedIndex=0,HorizontalAlignment=HorizontalAlignment.Stretch};
            var restore=new ToggleSwitch{Header="Also return the files to how they were before it",IsOn=false};
            try{
                if(await ShowDialog(new ContentDialog{XamlRoot=root.XamlRoot,RequestedTheme=root.ActualTheme,Title="Fork this session",Content=Stack(Muted("A new session keeps the conversation up to the chosen request and puts that request in the composer, so you can change it and send it again.",14),picker,restore),PrimaryButtonText="Fork",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Primary})!=ContentDialogResult.Primary)return;
                TrySaveCurrent();
                var (fork,_)=CodeSessionTransfer.Fork(store,session,requests[picker.SelectedIndex].Id,restore.IsOn);
                Select(fork,store.ProjectFor(fork));state.Text=fork.Detail;
            }catch(Exception e){state.Text=e.Message;}
        }
        async Task ExportSession()
        {
            if(session==null||dialogOpen)return;
            sessionTools.Flyout.Hide();
            var sanitize=new ToggleSwitch{Header="Export a sanitized copy",IsOn=true};
            var promise=Muted(CodeSanitizedCopy.Sanitized,14);
            sanitize.Toggled+=(_,_)=>promise.Text=sanitize.IsOn?CodeSanitizedCopy.Sanitized:CodeSanitizedCopy.Whole;
            try{
                if(await ShowDialog(new ContentDialog{XamlRoot=root.XamlRoot,RequestedTheme=root.ActualTheme,Title="Export session",Content=Stack(Muted("Saves the conversation and activity as a JSON file you can import on another computer. Undo history stays here.",14),sanitize,promise),PrimaryButtonText="Choose file…",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Primary})!=ContentDialogResult.Primary)return;
                var picker=new Windows.Storage.Pickers.FileSavePicker{SuggestedFileName=string.Join("_",session.Title.Split(Path.GetInvalidFileNameChars()))+(sanitize.IsOn?" (sanitized)":"")};
                picker.FileTypeChoices.Add("Mason session",new List<string>{".mason-session.json"});
                WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
                var file=await picker.PickSaveFileAsync();if(file==null)return;
                await File.WriteAllTextAsync(file.Path,CodeSessionTransfer.Export(session,sanitize.IsOn));
                Tell("Exported to "+file.Path,stays:true);
            }catch(Exception e){Tell(e.Message,stays:true);}
        }
        Button MenuItem(string glyph,string label,Func<Task> action){var b=SubtleButton(label,async(_,_)=>await action(),glyph);b.HorizontalAlignment=HorizontalAlignment.Stretch;b.HorizontalContentAlignment=HorizontalAlignment.Left;return b;}
        var undoButton=MenuItem("\uE7A7","Undo last request",()=>UndoRequest(false));
        var sessionMenu=new StackPanel{Spacing=2,Width=320};
        // The ⋯ menu (thread-first.md §2, steps-and-rewind.md §2): rename, Notes and step details, settings and delete, and under More the model,
        // agent, the undo, fork and transfer actions, then delete.
        var sessionFlyout=Fluent.Acrylic(new Flyout{Placement=FlyoutPlacementMode.BottomEdgeAlignedRight});
        Button OpenItem(string glyph,string label,Action run)=>MenuItem(glyph,label,()=>{sessionFlyout.Hide();run();return Task.CompletedTask;});
        var deliveryItem=OpenItem("","Commit & pull request",()=>OpenTab("delivery","",true));
        // The board's items first (steps-and-rewind.md §2): Rename · Notes · — · Show full step details · — · Session
        // settings · Delete session. The session's other pages and actions stay reachable under a folded "More".
        sessionMenu.Children.Add(OpenItem("","Rename…",()=>{if(session!=null)_=RenameSession(session);}));
        sessionMenu.Children.Add(OpenItem("","Notes",()=>notesTray.Open()));
        sessionMenu.Children.Add(Divider());
        var fullSteps=new CheckBox{IsChecked=preferences.FullStepDetails,MinWidth=0,Padding=new Thickness(0),VerticalAlignment=VerticalAlignment.Center};
        AutomationProperties.SetName(fullSteps,"Show full step details");
        var fullStepsRow=new Grid{Padding=new Thickness(11,4,0,0)};fullStepsRow.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});fullStepsRow.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        fullStepsRow.Children.Add(new TextBlock{Text="Show full step details",FontSize=14,VerticalAlignment=VerticalAlignment.Center});Grid.SetColumn(fullSteps,1);fullStepsRow.Children.Add(fullSteps);
        var fullStepsNote=CodeNote("Opens every step with its full output, as it happens. Off: one line each.",11.5);fullStepsNote.Margin=new Thickness(11,0,8,6);fullStepsNote.TextWrapping=TextWrapping.Wrap;
        fullSteps.Click+=(_,_)=>
        {
            preferences=preferences with{FullStepDetails=fullSteps.IsChecked==true};
            try{Store.Write("appearance.json",preferences);}catch(Exception e)when(CodeSavedFile.Failed(e)){Tell("The setting could not be saved. "+e.Message);}
            workedViews.Clear();workedOpen.Clear();liveTurn=null;liveSource=null;RenderTranscript();
        };
        sessionMenu.Children.Add(fullStepsRow);sessionMenu.Children.Add(fullStepsNote);
        sessionMenu.Children.Add(Divider());
        sessionMenu.Children.Add(OpenItem("","Session settings",()=>OpenTab("harness","",true)));
        deleteSession.Style=Token("SubtleButtonStyle");deleteSession.HorizontalAlignment=HorizontalAlignment.Stretch;deleteSession.HorizontalContentAlignment=HorizontalAlignment.Left;deleteSession.Width=double.NaN;
        var deleteWords=new TextBlock{Text="Delete session",Foreground=(Brush)Application.Current.Resources["SystemFillColorCriticalBrush"]};deleteSession.Content=Row(Glyph(""),deleteWords);
        sessionMenu.Children.Add(deleteSession);
        // Under More, only what Codex and Claude Code also offer for a session (follow-codex-claude): background tasks,
        // commit and pull request, undo, fork and export. Mason's other pages stay reachable
        // from the command palette and the slash commands.
        var moreMenu=new StackPanel{Spacing=2};
        foreach(var item in new FrameworkElement[]{
            OpenItem("","Background tasks",()=>OpenTab("tasks","",true)),
            deliveryItem})moreMenu.Children.Add(item);
        moreMenu.Children.Add(Divider());
        foreach(var item in new FrameworkElement[]{undoButton,MenuItem("","Fork from a request…",ForkSession),MenuItem("","Fork into a worktree…",()=>{sessionFlyout.Hide();return ForkIntoWorktree();}),MenuItem("","Export session…",ExportSession)})moreMenu.Children.Add(item);
        sessionMenu.Children.Add(new Expander{Header="More",Content=moreMenu,IsExpanded=false,HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch,Margin=new Thickness(0,4,0,0)});
        sessionFlyout.Content=new ScrollViewer{Content=sessionMenu,MaxHeight=640,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Padding=new Thickness(0,0,8,0)};
        sessionFlyout.Opening+=(_,_)=>{undoButton.IsEnabled=session!=null&&CodeRewind.LatestUndoable(session)!=null;
            ((TextBlock)((StackPanel)deliveryItem.Content).Children[1]).Text=session?.Delivery?.Url!=null?"Pull request & CI":"Commit & pull request";};
        sessionTools.Flyout=sessionFlyout;
        sessionTools.Style=Token("MasonIconSquare");sessionTools.Content=Glyph("",16);
        ToolTipService.SetToolTip(sessionTools,"More: rename, notes, step details, settings, delete");AutomationProperties.SetName(sessionTools,"More session actions");
        // The 48 px session header: title, "<project> · <branch>", a gap, Changes +N, Preview and ⋯.
        title.FontSize=14;title.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;title.VerticalAlignment=VerticalAlignment.Center;
        folderPath.Style=Token("MasonCaptionTertiary");folderPath.Opacity=1;folderPath.VerticalAlignment=VerticalAlignment.Center;folderPath.IsTextSelectionEnabled=false;
        changeButton.Style=Token("MasonToolButton");filesButton.Style=Token("MasonToolButton");preview.Style=Token("MasonToolButton");
        var headerGrid=new Grid{ColumnSpacing=10,Padding=new Thickness(20,0,12,0)};
        headerGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});headerGrid.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        headerGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});headerGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});headerGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});headerGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        headerGrid.Children.Add(title);Grid.SetColumn(folderPath,1);headerGrid.Children.Add(folderPath);
        Grid.SetColumn(changeButton,2);headerGrid.Children.Add(changeButton);Grid.SetColumn(filesButton,3);headerGrid.Children.Add(filesButton);Grid.SetColumn(preview,4);headerGrid.Children.Add(preview);Grid.SetColumn(sessionTools,5);headerGrid.Children.Add(sessionTools);
        sessionHeader=new Border{Child=headerGrid,Style=Token("MasonHeaderBar")};
        center = Vertical(sessionHeader, transcriptBody); center.RowSpacing = 0; center.Children.Insert(0, welcomeArt); layout.Children.Add(center);
        preview.Content = "Preview";
        AutomationProperties.SetName(changeButton, "Review session file changes"); ToolTipService.SetToolTip(changeButton, "Review the files Mason changed in this session");
        AutomationProperties.SetName(filesButton, "Browse project files"); ToolTipService.SetToolTip(filesButton, CodeFileMentions.ButtonTip);
        AutomationProperties.SetName(preview, "Open local website preview"); ToolTipService.SetToolTip(preview, "Open the project's website in the side panel");

        outputTitle=CodeNote("Command output",12);var outputText=ChatInline("",12,true);
        outputToggle=ChipToggle(new ToggleButton{Content="Output",IsChecked=true});AutomationProperties.SetName(outputToggle,"Toggle command output");
       outputScroll=CodeScroll(outputText);outputScroll.MaxHeight=180;
        outputPanel=Stack(outputTitle,outputScroll);outputPanel.Margin=new Thickness(12,6,12,8);outputPanel.Spacing=6;
        // The review side panel (thread-first.md §3): tabs Changes N / Preview / Files, the panel's actions, then its content.
        var workBody=new Grid{RowSpacing=0};workBody.RowDefinitions.Add(new(){Height=GridLength.Auto});workBody.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});workBody.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var surfaceHeader=new Grid{ColumnSpacing=8,Padding=new Thickness(12,0,8,0),Height=48,BorderThickness=new Thickness(0,0,0,1)};
        surfaceHeader.SetValue(Border.BorderBrushProperty,null);
        surfaceHeader.ColumnDefinitions.Add(new(){Width=GridLength.Auto});surfaceHeader.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});surfaceHeader.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var headerFrame=new Border{Child=surfaceHeader,Style=Token("MasonHeaderBar")};
        workBody.Children.Add(headerFrame);
        var panelBody=new Grid();Grid.SetRow(panelBody,1);workBody.Children.Add(panelBody);
        panelBody.Children.Add(tabs);panelBody.Children.Add(fileArea);
        changesPanel=BuildChangesPanel(store,()=>session,()=>{RenderSurfaceHeader();RenderTranscript();RefreshSidebar();Arrange();Save();},path=>OpenTab("file",path,true),SendReview,message=>Tell(message));
        panelBody.Children.Add(changesPanel.View);
        // What the tab said about one click goes when the next one has worked.
        string designSaid="";
        designPanel=BuildDesignPanel(new DesignHost(()=>session,store,message=>{designSaid=message;Tell(message);},
            ()=>{if(designSaid.Length>0&&state.Text==designSaid)state.Text=session?.Detail??"";designSaid="";RenderReferences();RenderSurfaceHeader();changesPanel.Refresh();RenderTranscript();RefreshSidebar();Save();},
            SendRequest,
            frame=>{variantsAskFor=frame;ShowAsk(CodeAskCause.Opened);},
            (owner,text)=>{CodeDesign.NoteEdit(owner,text);try{store.Save(owner);}catch(Exception e)when(CodeSavedFile.Failed(e)){owner.SaveWarning="Session save failed · "+e.Message;}if(owner==session)RenderTranscript();},
            WorksHere){StartDesign=()=>OpenStartDesign(),Ask=AskInTurn,AddToMessage=text=>{if(session==null)return;draft.Text=draft.Text.Trim().Length==0?text:draft.Text.TrimEnd()+"\n"+text;draft.Focus(FocusState.Programmatic);draft.SelectionStart=draft.Text.Length;}});
        panelBody.Children.Add(designPanel.View);
        // design-live.md §3 and §6: the adjustment bar and Start a design sit above the message box, as the asks do.
        startPanel=BuildStartPanel(()=>{draft.PlaceholderText=compactComposer?"Ask for a change…":"Ask for a change, or @ a file";ShowStarters(transcript,true);},message=>Tell(message),
            ()=>{if(session==null||RunInTheWay())return;startPanel.Close();SendRequest(CodeDesign.SystemRequest);});
        var stackAbove=(StackPanel)composer;stackAbove.Children.Insert(stackAbove.Children.IndexOf(askHost),designPanel.AdjustBar);stackAbove.Children.Insert(stackAbove.Children.IndexOf(askHost),startPanel.View);
        void OpenStartDesign()
        {
            if(session==null)return;
            startPanel.Open(session);ShowStarters(transcript,false);
            draft.PlaceholderText=CodeDesign.Words.DescribePlaceholder;
            if(draft.Text.Trim()==CodeDesign.Words.StartText.Trim())draft.Text="";
            draft.Focus(FocusState.Programmatic);
        }
        WatchDesign(session); designPanel.Show(session);
        // design-tools.md §4.1: Open in Design on a reply's ```html block writes it to design/ as a new frame and focuses it.
        openHtmlInDesign=html=>
        {
            if(session==null)return;
            if(WorksHere()){Tell(CodeDesign.Words.WaitForRun);return;}
            try
            {
                var replies=session.Turns.Where(t=>t.Role=="assistant").ToList();
                int n=replies.FindIndex(t=>t.Text.Contains(html,StringComparison.Ordinal))+1;if(n<=0)n=Math.Max(1,replies.Count);
                var path=CodeDesign.SaveBlock(store,session,html,n);
                designPanel.Reload([path]);OpenPanel("design");designPanel.Focus(path);
                changesPanel.Refresh();RenderSurfaceHeader();RenderTranscript();
            }
            catch(Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException){state.Text=e.Message;}
        };
        designHandoff=async(file,frame)=>
        {
            try
            {
                var handed=File.ReadAllText(file);
                if(CodeDesignHandoff.Folder(handed) is {Length:>0} folder&&!await TrustFolder(folder))return;
                var imported=CodeDesignHandoff.Import(store,handed);
                if(session!=imported)Select(imported);else designPanel.Show(imported);
                OpenPanel("design");
                if(frame is {Length:>0})designPanel.Focus(CodeDesign.Normalize(frame).StartsWith("design",StringComparison.OrdinalIgnoreCase)?frame:CodeDesign.Find(designPanel.State!,frame)?.Path??frame);
            }
            catch(Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException or InvalidOperationException or ArgumentException){await TellAnywhere("Open the design",e.Message);}
        };
        Grid.SetRow(outputPanel,2);workBody.Children.Add(outputPanel);
        tabs.Loaded+=(_,_)=>HideTabStrip(tabs);tabs.LayoutUpdated+=(_,_)=>HideTabStrip(tabs);
        outputToggle.Click+=(_,_)=>{if(session!=null){session.OutputVisible=outputToggle.IsChecked==true;RefreshOutput();Save();}};
        void RefreshOutput()
        {
            var last=session?.Activities.LastOrDefault(a=>a.Tool is "run_shell" or "run_command");
            // Command output belongs beside a page or a file, not under a chart or table in Preview.
            var shownTab=session==null?null:(tabs.SelectedItem as TabViewItem)?.Tag as CodeTab??session.Tabs.FirstOrDefault(t=>t.Key==session.SelectedTab);
            bool inTab=panelMode=="tab"&&shownTab?.Kind!="visual";
            outputToggle.Visibility=last==null||!inTab?Visibility.Collapsed:Visibility.Visible;outputToggle.IsChecked=session?.OutputVisible==true;
            outputPanel.Visibility=inTab&&last!=null&&session?.OutputVisible==true?Visibility.Visible:Visibility.Collapsed;
            if(last!=null){outputTitle.Text="Command output · "+last.State+"\n"+CodeActivityText.Command(last);var text=CodeActivityText.Result(last);outputScroll.Content=ChatInline(text.Length>12000?text[^12000..]:text,12,true);}
        }
        // The selected tab has the quiet fill; the others are plain (accent stays for the main button, links and Send).
        void SetTab(Button tab,bool on){tab.Style=Token(on?"MasonQuietFilled":"MasonQuietButton");}
        Button PanelTab(string label,string mode)
        {
            var tab=new Button{Content=label,Style=Token("MasonQuietButton"),Tag=mode,FontSize=13};
            AutomationProperties.SetName(tab,label+" in the side panel");
            return tab;
        }
        changesTab=PanelTab("Changes","changes");previewTab=PanelTab("Preview","preview");filesPanelTab=PanelTab("Files","files");
        changesTab.Click+=(_,_)=>OpenPanel("changes");
        previewTab.Click+=async(_,_)=>{if(session!=null&&(session.Tabs.Any(t=>t.Kind=="visual")||PreviewItems(session.Turns.Where(t=>t.Role=="assistant").Select(t=>t.Text)).Count>0))OpenPreview(null);else await OpenWebsite();};
        replyWorkspace=()=>session?.Workspace;openReplyFile=OpenReplyFile;
        filesPanelTab.Click+=(_,_)=>OpenPanel("files");
        designTab=PanelTab(CodeDesign.Words.Tab,"design");designTab.Visibility=Visibility.Collapsed;
        designTab.Click+=(_,_)=>OpenPanel("design");
        var panelTabs=Row(changesTab,previewTab,filesPanelTab,designTab);panelTabs.Spacing=4;panelTabs.VerticalAlignment=VerticalAlignment.Center;
        surfaceHeader.Children.Add(panelTabs);
        surfaceMore=ChatIcon("More viewer pages","",(_,_)=>{});surfaceMore.Style=Token("MasonIconSquare");
        var morePages=Fluent.Acrylic(new MenuFlyout());
        foreach(var (label,kind) in new[]{("Plan & repository map","plan"),("Background tasks","tasks"),("Context checkpoints","context")})
        {var item=new MenuFlyoutItem{Text=label};item.Click+=(_,_)=>OpenTab(kind,"",true);morePages.Items.Add(item);}
        surfaceMore.Flyout=morePages;
        undoAll=new Button{Content="Undo all",Style=Token("MasonToolButton")};AutomationProperties.SetName(undoAll,"Undo every change still to review");
        keepAll=new Button{Content="Keep all",Style=Token("MasonPrimaryButton")};AutomationProperties.SetName(keepAll,"Keep every change");
        undoAll.Click+=async(_,_)=>await UndoAllChanges(listed:true);
        keepAll.Click+=(_,_)=>KeepAllChanges(listed:true);
       closeViewer.Style=Token("MasonIconSquare");closeViewer.Content=Glyph("",12);
        AutomationProperties.SetName(closeViewer,"Close the side panel");ToolTipService.SetToolTip(closeViewer,"Close the side panel");
        var surfaceRight=Row(designPanel.Play,designPanel.Export,designPanel.Build,undoAll,keepAll,outputToggle,pinned,surfaceMore,closeViewer);surfaceRight.Spacing=6;surfaceRight.VerticalAlignment=VerticalAlignment.Center;
        Grid.SetColumn(surfaceRight,2);surfaceHeader.Children.Add(surfaceRight);
        surfaceHome=new ContentControl{VerticalAlignment=VerticalAlignment.Center};
        surfaceShelf=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};
        var shelfScroll=new ScrollViewer{Content=surfaceShelf,HorizontalScrollBarVisibility=ScrollBarVisibility.Hidden,HorizontalScrollMode=ScrollMode.Enabled,VerticalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollMode=ScrollMode.Disabled,VerticalAlignment=VerticalAlignment.Center};
        AutomationProperties.SetName(shelfScroll,"Pages open in this session");
        shelfRow=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,VerticalAlignment=VerticalAlignment.Center};shelfRow.Children.Add(surfaceHome);shelfRow.Children.Add(shelfScroll);
        Grid.SetColumn(shelfRow,1);surfaceHeader.Children.Add(shelfRow);
        void CloseViewerTab(CodeTab tab)
        {
            if(session==null)return;
            if(viewerEntries.Remove(tab.Key,out var entry))entry.Dispose();CodePanels.Close(session,tab.Key);
            if(session.Tabs.Count==0&&panelMode=="tab")panelMode=null;
            RenderTabs();Arrange();Save();
        }
        // In page mode the header shows the open pages as chips.
        void RenderSurfaceHeader()
        {
            surfaceShelf.Children.Clear();
            int toGo=session==null?0:CodeChangeDecisions.ToGo(session);
            changesTab.Content=toGo>0?"Changes "+toGo:"Changes";
            SetTab(changesTab,panelMode=="changes");SetTab(filesPanelTab,panelMode=="files");
            // Design N appears once the project has design/ (or a run writes one); Export and Build it ride in its tab row.
            var design=designPanel.State;int designFrames=(design?.Frames.Count??0)+(design?.Drawing.Keys.Count(p=>design.Frame(p)==null)??0);
            // design-live.md §0: a pulsing dot while Mason draws, "Design ● 3".
            bool drawingNow=design?.Drawing.Count>0;
            if(drawingNow!=(designTab.Content is StackPanel))designTab.Content=drawingNow?DesignTabDrawing(designFrames):CodeDesign.Words.TabTitle(designFrames);
            else if(drawingNow&&designTab.Content is StackPanel live&&live.Children[^1] is TextBlock n)n.Text=designFrames.ToString();
            else if(!drawingNow)designTab.Content=CodeDesign.Words.TabTitle(designFrames);
            AutomationProperties.SetName(designTab,CodeDesign.Words.TabTitle(designFrames)+(drawingNow?", Mason is drawing":"")+" in the side panel");
            designTab.Visibility=session!=null&&(design?.Exists==true||designFrames>0||panelMode=="design")?Visibility.Visible:Visibility.Collapsed;
            SetTab(designTab,panelMode=="design");
            designPanel.Export.Visibility=designPanel.Build.Visibility=designPanel.Play.Visibility=panelMode=="design"?Visibility.Visible:Visibility.Collapsed;
            var selectedTab=session==null?null:(tabs.SelectedItem as TabViewItem)?.Tag as CodeTab??session.Tabs.FirstOrDefault(t=>t.Key==session.SelectedTab)??session.Tabs.FirstOrDefault();
            bool onPreview=panelMode=="tab"&&selectedTab?.Kind is "site" or "web" or "visual";SetTab(previewTab,onPreview);
            // "Showing in Preview" follows the panel: none once it closes, switches tab or another session shows.
            codePreviewShowing=()=>panelMode=="tab"&&viewer.Visibility==Visibility.Visible&&selectedTab?.Kind=="visual"&&viewerEntries.TryGetValue("visual:preview",out var shown)?shown.ShowingKey:null;
            SyncPreviewMark();
            bool these=changesPanel.Scope==CodeChangeScope.ThisRun;undoAll.Content=these?"Undo these":"Undo all";keepAll.Content=these?"Keep these":"Keep all";
            int listedToGo=changesPanel.Listed.Count(c=>c.Decision==null&&!c.Restored);
            undoAll.Visibility=keepAll.Visibility=panelMode=="changes"&&toGo>0&&changesPanel.Scope!=CodeChangeScope.NotCommitted&&listedToGo>0?Visibility.Visible:Visibility.Collapsed;
            pinned.Visibility=surfaceMore.Visibility=shelfRow.Visibility=panelMode=="tab"?Visibility.Visible:Visibility.Collapsed;
            if(session==null||panelMode!="tab"){surfaceHome.Content=null;return;}
            var owner=session;
            surfaceHome.Content=null;
            foreach(var tab in owner.Tabs.ToArray())
            {
                if(tab.Kind is "site" or "web" or "visual" && onPreview && owner.Tabs.Count==1)continue;
                bool selected=tab.Key==selectedTab?.Key;
                surfaceShelf.Children.Add(ShelfChip(tab.Title,selected,()=>{owner.SelectedTab=tab.Key;RenderTabs();Save();},()=>CloseViewerTab(tab)));
            }
        }
        liveSurfaceChanged=RenderSurfaceHeader;
        viewer = workBody;
        var panelFrame=new Border{Child=workBody,Style=Token("MasonPanelSurface")};
        Grid.SetColumn(panelFrame, 2); layout.Children.Add(panelFrame);
        viewer.RegisterPropertyChangedCallback(UIElement.VisibilityProperty,(_,_)=>panelFrame.Visibility=viewer.Visibility);
        splitter = new PanelDivider { Visibility = Visibility.Collapsed };
        Grid.SetColumn(splitter, 1); layout.Children.Add(splitter);
        splitter.Moved += change => { threadBeside = ThreadBeside(page.ActualWidth) + change; Arrange(); };
        splitter.Reset += () => { threadBeside = 0; Arrange(); SaveThreadBeside(); };
        splitter.Finished += SaveThreadBeside;
        void SaveThreadBeside()
        {
            threadBeside = threadBeside == 0 ? 0 : ThreadBeside(page.ActualWidth);
            preferences = preferences with { ThreadBesidePanel = threadBeside };
            try { Store.Write("appearance.json", preferences); } catch (Exception e) when (CodeSavedFile.Failed(e)) { }
        }
        // At least 420 px of thread and 360 px of panel, whatever was dragged or saved.
        double ThreadBeside(double width) => Math.Clamp(threadBeside > 0 ? threadBeside : 520, 420, Math.Max(420, width - 6 - 360));
        void OpenPanel(string mode)
        {
            if(session==null)return;
            if(mode=="changes"&&pendingApprovals.ContainsKey(session.Id)){Tell("Respond to the pending approval first.");return;}
            panelMode=mode;forcedPanel="viewer";
            if(mode=="changes")changesPanel.Refresh();
            if(mode=="design")designPanel.Reload(null);
            if(mode=="files"&&allFiles.Length==0)_=RefreshWorkspaceFiles(session,false);
            RenderSurfaceHeader();RefreshOutput();Arrange();
        }
        void ClosePanel()
        {
            panelMode=null;forcedPanel=null;
            if(session!=null)CodePanels.Hide(session);
            RenderSurfaceHeader();RefreshOutput();Arrange();Save();
        }
        closeViewer.Click+=(_,_)=>ClosePanel();
        // The header's Undo / Keep act on what the Changes filter lists: "these" in This run, "all" in Whole session.
        async Task UndoAllChanges(bool listed=false)
        {
            if(session==null||RunInTheWay())return;
            var open=(listed?changesPanel.Listed:CodeChangeDecisions.Listed(session)).Where(c=>c.Decision==null&&!c.Restored).ToArray();
            int toGo=open.Length;if(toGo==0)return;
            bool these=listed&&changesPanel.Scope==CodeChangeScope.ThisRun;
            if(!await Confirm((these?"Undo these ":"Undo all ")+(toGo==1?"1 change":toGo+" changes")+"?","The files go back to how they were before Mason changed them. Changes you kept stay.",these?"Undo these":"Undo all"))return;
            if(CodeChangeDecisions.UndoAll(store,session,open) is {Length:>0} said)state.Text=said;
            AfterDecision();
        }
        void KeepAllChanges(bool listed=false)
        {
            if(session==null||RunInTheWay())return;
            try{if(listed)foreach(var change in changesPanel.Listed.Where(c=>c.Decision==null&&!c.Restored).ToArray())CodeChangeDecisions.Keep(store,session,change.Path);else CodeChangeDecisions.KeepAll(store,session);}catch(Exception error){state.Text=error.Message;}
            AfterDecision();
        }
        void AfterDecision(){changesPanel.Refresh();RenderSurfaceHeader();RenderTranscript();RefreshSidebar();Arrange();Save();}
        async Task<bool> Confirm(string heading,string body,string yes)=>
            await ShowDialog(new ContentDialog{XamlRoot=root.XamlRoot,RequestedTheme=root.ActualTheme,Title=heading,Content=new TextBlock{Text=body,TextWrapping=TextWrapping.Wrap},PrimaryButtonText=yes,CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close})==ContentDialogResult.Primary;
        // Rewind to here (steps-and-rewind.md §4): files and conversation, files only, or conversation only, back to
        // before one of your messages. Your message goes back in the box; files you edited since are left alone.
        async Task RewindTo(CodeTurn turn)
        {
            if(session==null||dialogOpen)return;
            var owner=session;
            if(RunInTheWay())return;
            if(owner.State is "Running" or "Awaiting review"){state.Text=CodeRunInTheWay.Here;return;}
            RewindPlan plan;
            // Over many requests in a large folder this takes a moment, which the window doesn't wait for.
            try{plan=await Task.Run(()=>CodeTurnRewind.Plan(store,owner,turn.Id));}
            catch(InvalidOperationException error){state.Text=error.Message;return;}
            if(owner!=session||dialogOpen||RunInTheWay())return;
            var content=new StackPanel{Spacing=12,Width=424};
            content.Children.Add(new TextBlock{Text="“"+CodeTurnRewind.Clip(turn.Text,40)+"” and everything after it.",Style=Token("MasonBodySecondary"),TextWrapping=TextWrapping.Wrap});
            var chosen=plan.CanFiles&&plan.CanConversation?RewindScope.Both:plan.CanFiles?RewindScope.Files:RewindScope.Conversation;
            var options=new StackPanel{Spacing=6};
            AutomationProperties.SetName(options,"What to rewind");
            var frames=new List<(Border Frame,RewindScope Scope)>();
            void Mark(){foreach(var (frame,scope) in frames){bool on=scope==chosen;frame.BorderBrush=(Brush)Application.Current.Resources[on?"AccentFillColorDefaultBrush":"CardStrokeColorDefaultBrush"];frame.Background=on?(Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"]:null;}}
            foreach(var scope in new[]{RewindScope.Both,RewindScope.Files,RewindScope.Conversation})
            {
                bool can=scope switch{RewindScope.Both=>plan.CanFiles&&plan.CanConversation,RewindScope.Files=>plan.CanFiles,_=>plan.CanConversation};
                var words=new StackPanel{Spacing=1};
                words.Children.Add(new TextBlock{Text=CodeTurnRewind.Name(scope),FontWeight=Microsoft.UI.Text.FontWeights.Medium});
                words.Children.Add(new TextBlock{Text=can?CodeTurnRewind.Detail(scope,plan):scope==RewindScope.Conversation?"Not available for this message":"Mason kept no undo point for this message",FontSize=12,Style=Token("MasonBodySecondary"),TextWrapping=TextWrapping.Wrap});
                var radio=new RadioButton{GroupName="rewind-"+turn.Id,Content=words,IsChecked=scope==chosen,IsEnabled=can,MinWidth=0};
                AutomationProperties.SetName(radio,CodeTurnRewind.Name(scope));
                var frame=new Border{Child=radio,Padding=new Thickness(10,2,10,2),CornerRadius=new CornerRadius(8),BorderThickness=new Thickness(1)};
                var mine=scope;radio.Checked+=(_,_)=>{chosen=mine;Mark();};
                frames.Add((frame,scope));options.Children.Add(frame);
            }
            Mark();content.Children.Add(options);
            if(plan.Files.Length>0)
            {
                // The files as chips with their − and + counts, wrapped by hand into rows that fit the dialog.
                var rows=new StackPanel{Spacing=6};StackPanel? line=null;double used=0;
                foreach(var file in plan.Files.Take(24))
                {
                    var chip=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5};
                    chip.Children.Add(new TextBlock{Text=System.IO.Path.GetFileName(file.Path),FontFamily=new FontFamily("Cascadia Mono, Consolas"),FontSize=11.5});
                    if(file.Conflict)chip.Children.Add(new TextBlock{Text=file.Left,FontSize=11.5,Style=Token("MasonCaptionTertiary")});
                    else{if(file.Removed>0)chip.Children.Add(new TextBlock{Text="−"+file.Removed,Style=Token("MasonRemovedText")});if(file.Added>0)chip.Children.Add(new TextBlock{Text="+"+file.Added,Style=Token("MasonAddedText")});}
                    var pill=new Border{Child=chip,Padding=new Thickness(7,2,7,2),CornerRadius=new CornerRadius(5),Background=(Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"]};
                    ToolTipService.SetToolTip(pill,file.Path);
                    double width=System.IO.Path.GetFileName(file.Path).Length*7+(file.Conflict?file.Left.Length*6:60);
                    if(line==null||used+width>420){line=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};rows.Children.Add(line);used=0;}
                    line.Children.Add(pill);used+=width+6;
                }
                if(plan.Files.Length>24)rows.Children.Add(Muted("and "+(plan.Files.Length-24)+" more",12));
                content.Children.Add(rows);
            }
            content.Children.Add(new TextBlock{Text="Your message goes back in the box so you can change it and send again. Files you edited yourself since then are left alone.",FontSize=12,Style=Token("MasonCaptionTertiary"),TextWrapping=TextWrapping.Wrap});
            var answer=await ShowDialog(new ContentDialog{XamlRoot=root.XamlRoot,RequestedTheme=root.ActualTheme,Title="Rewind to before this message?",Content=content,PrimaryButtonText="Rewind",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Primary});
            if(answer!=ContentDialogResult.Primary||owner!=session)return;
            try
            {
                var done=CodeTurnRewind.Apply(store,owner,turn.Id,chosen);
                state.Text=done.Summary;
                PutInBox(draft,done.Draft);
            }
            catch(Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or InvalidDataException){state.Text=error.Message;}
            turnViews.Clear();resultCards.Clear();workedViews.Clear();workedOpen.Clear();
            AfterDecision();
        }
        // Esc Esc in an empty request box: your messages, newest first; picking one opens Rewind to here for it.
        var lastEscape=new System.Diagnostics.Stopwatch();
        void ShowRewindPicker()
        {
            if(session==null)return;
            var mine=session.Turns.Where(t=>t.Role=="user").Reverse().Take(20).ToList();
            if(mine.Count==0){state.Text="Nothing to rewind yet.";return;}
            var menu=new MenuFlyout{Placement=FlyoutPlacementMode.TopEdgeAlignedLeft};
            menu.Items.Add(new MenuFlyoutItem{Text="Rewind to before…",IsEnabled=false});
            foreach(var turn in mine){var item=new MenuFlyoutItem{Text=CodeTurnRewind.Clip(turn.Text,70)};var target=turn;item.Click+=async(_,_)=>await RewindTo(target);menu.Items.Add(item);}
            menu.ShowAt(draft);
        }
        async Task RenameSession(CodeSession target)
        {
            if(dialogOpen)return;
            var name=new TextBox{Text=target.Title??"",PlaceholderText="Session name"};AutomationProperties.SetName(name,"Session name");
            await Form("Rename session",name,"Rename",()=>
            {
                var (value,before)=(NameIn(name),target.Title??"");
                target.Title=value;try{store.Save(target);}catch{target.Title=before;throw;}
                if(target==session)title.Text=value;
                RefreshSidebar();
            });
        }
        branch = Button("Repository", (_, _) => { }); branch.MaxWidth = 200;
        ToolTipService.SetToolTip(branch, "Repository information for the selected project; this does not switch folders.");
        // The branch chip holds repository and delivery; the pull request and background task chips appear only when there is something to show.
        var branchMenu = Fluent.Acrylic(new MenuFlyout()); branch.Flyout = branchMenu;
        branchMenu.Opening += (_, _) =>
        {
            branchMenu.Items.Clear();
            MenuFlyoutItem Item(string text, string glyph, string kind) { var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } }; item.Click += (_, _) => OpenTab(kind, "", true); return item; }
            branchMenu.Items.Add(Item("Repository status", "", "git"));
            branchMenu.Items.Add(Item(session?.Delivery?.Url != null ? "Pull request & CI" : "Commit & open pull request…", "", "delivery"));
            if (session?.Experiment != null) branchMenu.Items.Add(Item("Review experiment patch", "", "experiment"));
        };
        deliveryChip = Button("Pull request", (_, _) => OpenTab("delivery", "", true)); deliveryChip.Visibility = Visibility.Collapsed;
        deliveryChip.Content = Row(new FontIcon { Glyph = "", FontSize = 13 }, new TextBlock { Text = "Pull request" });
        AutomationProperties.SetName(deliveryChip, "Pull request and CI feedback");
        tasksChip = Button("Background", (_, _) => OpenTab("tasks", "", true)); tasksChip.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(tasksChip, "Background tasks");
        models.Visibility = Visibility.Collapsed;
        // One toolbar row at every width: where you are on the left, preview and viewer on the right.
        // Labels shrink to icons in Arrange instead of wrapping onto a second row.
        toolbarLeft = Row(sideToggle, projectSwitcher, branch, deliveryChip, tasksChip);
        viewPicker = new ComboBox { ItemsSource = CodeViews, MinWidth = 115 };
        AutomationProperties.SetName(viewPicker, "Session view");
        viewPicker.SelectionChanged += (_, _) => { if (!updating && viewPicker.SelectedItem is CodeWorkspaceView view) SelectView(view); };
        foreach (var view in CodeViews)
        {
            var choice = SegmentToggle(new ToggleButton { Content = view.ToString(), Tag = view });
            AutomationProperties.SetName(choice, view + " view");
            choice.Click += (_, _) => { SelectView(view); choice.IsChecked = View() == view; };
            viewModes.Children.Add(choice);
        }
        toolbarRight = Row(new Border { Child = viewModes, Style = Token("MasonSegmentTrack") }, viewPicker, websiteShortcut,viewerToggle);
        toolbar = new Grid { ColumnSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(toolbarRight, 1);
        toolbar.Children.Add(toolbarLeft); toolbar.Children.Add(toolbarRight);
        Grid.SetColumnSpan(toolbar, 2);
        codeSearchHits = WorkspaceSearch;
        // The title bar search opens projects and sessions, and adds projects, through these.
        // A run goes on in its own session while another one is open.
        openCodeSession = chosen => { Navigate("Code"); if (chosen != session) Select(chosen); };
        // Review captures: open a sample project so the session, settings and harness pages can be rendered.
        void CaptureProject()
        {
            if (session != null || Environment.GetEnvironmentVariable("MASON_UI_CAPTURE_PROJECT") is not { Length: > 0 } folder || !Directory.Exists(folder)) return;
            CodeTrust.Trust(Store.Root, folder);
            var owner = store.AddProject(folder); Select(store.LastSession(owner.Id) ?? NewSession(owner.Workspace), owner);
        }
        extraCaptures.Add(("trust-folder", () => CaptureTrust(@"C:\Users\Sam\Downloads\storefront-main")));
        void CaptureViewer(string? kind)
        {
            Navigate("Code"); CaptureProject(); notesTray.Close(); ShowHold(); if (session == null) return;
            // The empty-state capture adds a session with no moments; the others show the fixture session that has them.
            if (session.Activities.Count == 0 && store.Sessions.FirstOrDefault(s => s.Workspace == session.Workspace && s.Activities.Count > 0) is { } worked) Select(worked, project);
            if (kind != null) OpenTab(kind, "", true);
            else if (panelMode != null) ClosePanel();
        }
        // The session as the README and site show it: the conversation with the Changes panel beside it.
        extraCaptures.Add(("code-session", () => CaptureViewer("changes")));
        extraCaptures.Add(("code-changes", () => CaptureViewer("changes")));
        // The Files panel with a filter typed, and the @ picker open in the message box.
        extraCaptures.Add(("code-files", () => { CaptureViewer(null); OpenPanel("files"); fileSearch.Text = "xaml"; draft.Focus(FocusState.Programmatic); draft.Text = "Make the home page match @Home"; draft.SelectionStart = draft.Text.Length; }));
        // The latest checks card at the top of the transcript, to compare with docs/design/run-screen.md.
        // The latest result card (thread-first.md §2, §4), scrolled to the top of the thread.
        void ShowLatestCard()
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (session?.Turns.LastOrDefault(t => t.Role == "user") is not { } latest || !resultCards.TryGetValue(latest, out var shown)) return;
                followTail = false; transcriptScroll.UpdateLayout();
                var top = shown.View.TransformToVisual(transcript).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                transcriptScroll.ChangeView(null, Math.Max(0, top - 140), null, true);
            });
        }
        extraCaptures.Add(("code-checks", () => { CaptureViewer(null); ShowLatestCard(); }));
        // design-tools.md boards A–D: a session that made the design system and drew two frames, in a capture project
        // that has design/ (MASON_UI_CAPTURE_PROJECT).
        captureWebView = designPanel.Picture; captureFloating = () => designPanel.Floating();
        void CaptureDesign(Action then)
        {
            Navigate("Code"); CaptureProject(); notesTray.Close(); if (session == null || CodeDesign.FolderOf(session.Workspace) == null) return;
            var owner = store.Sessions.FirstOrDefault(s => s.Workspace == session.Workspace && s.Title == "Home page design" && s.Turns.Any(t => t.Text == "Sketch a small logo mark for Weekly."));
            if (owner == null)
            {
                owner = NewSession(session.Workspace); owner.Title = "Home page design";
                owner.Turns.Add(new CodeTurn { Text = CodeDesign.SystemRequest, Edits = [new("design/DESIGN.md", null, false, ""), new("design/tokens.css", null, false, "")] });
                owner.Turns.Add(new CodeTurn { Role = "assistant", Text = "I read the project's styles and wrote the design system: colours, type, spacing and radius in tokens.css, and how to use them in DESIGN.md." });
                owner.Turns.Add(new CodeTurn { Text = "Design the home page and a phone sign-in screen with the design system.", Edits = [new("design/home.html", null, false, ""), new("design/signin.html", null, false, "")] });
                owner.Turns.Add(new CodeTurn { Role = "assistant", Text = "I drew the home page at desktop size and the sign-in screen at phone size. Both use the tokens, so a change to tokens.css redraws them." });
                owner.Turns.Add(new CodeTurn { Text = "Sketch a small logo mark for Weekly." });
                owner.Turns.Add(new CodeTurn { Role = "assistant", Text = "Here is a first mark: a calendar week with one day ticked.\n\n```svg\n<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 240 120\" width=\"240\" height=\"120\"><rect x=\"8\" y=\"14\" width=\"104\" height=\"92\" rx=\"16\" fill=\"#3b5bdb\"/><rect x=\"8\" y=\"14\" width=\"104\" height=\"26\" rx=\"12\" fill=\"#1d2433\"/><g fill=\"#ffffff\"><rect x=\"22\" y=\"52\" width=\"16\" height=\"16\" rx=\"4\"/><rect x=\"52\" y=\"52\" width=\"16\" height=\"16\" rx=\"4\"/><rect x=\"82\" y=\"52\" width=\"16\" height=\"16\" rx=\"4\"/><rect x=\"22\" y=\"78\" width=\"16\" height=\"16\" rx=\"4\"/></g><path d=\"M54 86 l8 8 l14 -18\" stroke=\"#2f9e66\" stroke-width=\"6\" fill=\"none\" stroke-linecap=\"round\"/><text x=\"126\" y=\"74\" font-family=\"Segoe UI\" font-size=\"30\" font-weight=\"700\" fill=\"#1d2433\">Weekly</text></svg>\n```\n\nSay the word and I'll draw it as a frame in design/." });
                owner.State = "Completed";
                store.Save(owner);
            }
            {
                // Each picture starts from the session as it was drawn: no pending adjustments or marks from the last one.
                var live = CodeDesign.Live(owner.Id); live.ClearAdjustments(); live.ClearMarks();
            }
            if (session != owner) Select(owner, project);
            startPanel.Close(); draft.Text = "";
            variantsAskFor = null; ShowAsk(); owner.DesignComments.Clear(); RenderReferences(); designPanel.OpenKnobs(false); designPanel.Mode("");
            designPanel.Focus(null); OpenPanel("design");
            then();
        }
        extraCaptures.Add(("design-tab", () => CaptureDesign(() => designPanel.Arrange("size"))));
        extraCaptures.Add(("design-pages", () => CaptureDesign(() => designPanel.Arrange("page"))));
        extraCaptures.Add(("design-flow", () => CaptureDesign(() => designPanel.Flow(true))));
        // design-canvas.md §6 to §8, once the pages have loaded and been measured.
        extraCaptures.Add(("design-look", () => CaptureDesign(async () => { designPanel.Arrange("size"); await Task.Delay(1500); designPanel.LookOpen(true); })));
        extraCaptures.Add(("design-match", () => CaptureDesign(async () => { designPanel.LookOpen(false); designPanel.Arrange("size"); await Task.Delay(1500); if (designPanel.MatchOpen() is { } list) captureFlyout = list; })));
        extraCaptures.Add(("design-stretch", () => CaptureDesign(async () => { designPanel.Focus("design/home.html"); await Task.Delay(1000); designPanel.Stretch(390); })));
        extraCaptures.Add(("design-card", () => CaptureDesign(() => { ClosePanel(); })));
        extraCaptures.Add(("design-system-card", () => CaptureDesign(() =>
        {
            ClosePanel();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { followTail = false; transcriptScroll.UpdateLayout(); transcriptScroll.ChangeView(null, 0, null, true); });
        })));
        extraCaptures.Add(("design-comments", () => CaptureDesign(() =>
        {
            designPanel.Focus("design/home.html");
            session!.DesignComments.Add(new(Guid.NewGuid(), "design/home.html", "header > h1", "Plan your week in minutes", "the heading “Plan your week in minutes”", 360, 150, "Make this shorter"));
            session.DesignComments.Add(new(Guid.NewGuid(), "design/home.html", "a.cta", "Start free", "the link “Start free”", 300, 330, "Use the accent"));
            designPanel.Reload(null); RenderReferences(); designPanel.Mode("comment");
        })));
        extraCaptures.Add(("design-popover", () => CaptureDesign(() =>
        {
            designPanel.Focus("design/home.html");
            if (designPanel.CommentPopover("the heading “Plan your week in minutes”") is { } pop) captureFlyout = pop;
        })));
        extraCaptures.Add(("design-knobs", () => CaptureDesign(() => { designPanel.Focus("design/home.html"); designPanel.OpenKnobs(true); })));
        extraCaptures.Add(("design-variants-ask", () => CaptureDesign(() => { designPanel.Focus("design/home.html"); variantsAskFor = "design/home.html"; ShowAsk(CodeAskCause.Opened); })));
        extraCaptures.Add(("design-variants", () => CaptureDesign(() => designPanel.Focus("design/pricing.html"))));
        extraCaptures.Add(("design-export", () => CaptureDesign(() =>
        {
            designPanel.Focus("design/home.html");
            if (designPanel.Export.Flyout is Flyout menu && menu.Content is FrameworkElement body) { menu.ShowAt(designPanel.Export); captureFlyout = (body, menu); }
        })));
        // design-live.md boards F–N: each in its own "Home page design" session of the capture project, made once and
        // kept for the dark pass. The base turns are the same as boards A–D's.
        var liveBoards = new Dictionary<string, CodeSession>();
        FrameworkElement? liveBoardPanel = null;
        CodeSession? LiveBoard(string key, Action<CodeSession> fill)
        {
            Navigate("Code"); CaptureProject(); notesTray.Close(); if (session == null || CodeDesign.FolderOf(session.Workspace) == null) return null;
            if (!liveBoards.TryGetValue(key, out var made))
            {
                made = NewSession(session.Workspace); made.Title = "Home page design";
                made.Turns.Add(new CodeTurn { Text = CodeDesign.SystemRequest, Edits = [new("design/DESIGN.md", null, false, ""), new("design/tokens.css", null, false, "")] });
                made.Turns.Add(new CodeTurn { Role = "assistant", Text = "I read the project's styles and wrote the design system: colours, type, spacing and radius in tokens.css, and how to use them in DESIGN.md." });
                fill(made);
                made.State = "Completed"; store.Save(made); liveBoards[key] = made;
            }
            if (session != made) Select(made, project);
            startPanel.Close(); draft.PlaceholderText = "Ask for a change, or @ a file"; draft.Text = "";
            variantsAskFor = null; ShowAsk(); made.DesignComments.Clear(); RenderReferences(); designPanel.OpenKnobs(false); designPanel.Mode("");
            designPanel.Focus(null); OpenPanel("design");
            return made;
        }
        void DrewTwo(CodeSession s)
        {
            s.Turns.Add(new CodeTurn { Text = "Design the home page and a phone sign-in screen with the design system.", Edits = [new("design/home.html", null, false, ""), new("design/signin.html", null, false, "")] });
            s.Turns.Add(new CodeTurn { Role = "assistant", Text = "I drew the home page at desktop size and the sign-in screen at phone size. Both use the tokens, so a change to tokens.css redraws them." });
        }
        CodeActivity Looked(string frame, DateTimeOffset at) => new() { Tool = "view_design", At = at, State = "Completed", Arguments = JsonSerializer.Serialize(new { path = frame }), Result = "Looked at " + frame };
        void ScrollThreadEnd() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { followTail = false; transcriptScroll.UpdateLayout(); transcriptScroll.ChangeView(null, transcriptScroll.ScrollableHeight, null, true); });
        // F: a run drawing home.html, the frame growing on the canvas and the live row with its thumbnail in the thread.
        extraCaptures.Add(("design-live", () =>
        {
            var s = LiveBoard("live", b => { DrewTwo(b); b.Turns.Add(new CodeTurn { Text = "Make the hero bigger and add a pricing teaser.", FirstActivity = b.Activities.Count }); }); if (s == null) return;
            RenderTranscript();
            var home = File.ReadAllText(Path.Combine(s.Workspace, "design", "home.html"));
            var partial = home[..home.IndexOf("<section class=\"features\">", StringComparison.Ordinal)];
            var live = CodeDesign.Live(s.Id); live.Draw("design/home.html", partial);
            var turn = new CodeLiveTurn();
            turn.Reasoning("A larger hero and a three-plan teaser under it.");
            turn.Backdate(3);
            turn.Text("I'll redraw home.html with a larger hero, then add a three-plan teaser under it.");
            turn.ToolCallStarted("write_file"); turn.ToolArgs("design/home.html", partial.Length, CodeDesign.Words.LinesOf(partial)); turn.Backdate(6);
            var view = new LiveTurnView(markdown => CodeMarkdown(markdown, a => OpenTextArtifact(a)), LiveDetail, () => preferences.FullStepDetails,
                frame => designThumbs?.Invoke(frame) ?? new Border(), frame => { OpenPanel("design"); designPanel.Focus(frame); });
            view.Update(turn.Snapshot());
            CodeDesign.Raise(s.Workspace, ["design/home.html"]);
            // After the design event has redrawn the thread, the run's live view goes at its end (as a run shows it).
            _ = Task.Delay(500).ContinueWith(_ => DispatcherQueue.TryEnqueue(() =>
            {
                if (session != s) return;
                if (liveBoardPanel != null) transcript.Children.Remove(liveBoardPanel);
                liveBoardPanel = view.Panel; endingHost.Child = null; stateMood.Visibility = Visibility.Collapsed; spinner.Visibility = Visibility.Visible; spinner.IsActive = true;
                transcript.Children.Add(view.Panel);
                state.Text = "Working · " + CodeLiveTurn.Elapsed(14);
                ScrollThreadEnd();
            }));
        }));
        // G: Drew 3 frames with what Mason checked, the captions, and the issues list of pricing.html.
        extraCaptures.Add(("design-checked", () =>
        {
            var s = LiveBoard("checked", b =>
            {
                var at = DateTimeOffset.UtcNow.AddMinutes(-4);
                b.Turns.Add(new CodeTurn { Text = "Design the home page, a pricing page and a phone sign-in screen with the design system.", FirstActivity = b.Activities.Count,
                    Edits = [new("design/home.html", null, false, ""), new("design/pricing.html", null, false, ""), new("design/signin.html", null, false, "")] });
                b.Activities.Add(Looked("design/home.html", at)); b.Activities.Add(Looked("design/pricing.html", at.AddSeconds(20)));
                b.Turns.Add(new CodeTurn { Role = "assistant", Text = "I drew the home page, the pricing page and the sign-in screen, then looked at them. The pricing page still has two issues, and I have not looked at the sign-in screen yet." });
            });
            if (s == null) return;
            var live = CodeDesign.Live(s.Id);
            foreach (var f in new[] { "design/home.html", "design/pricing.html", "design/signin.html" }) live.Wrote(f);
            live.Viewed("design/home.html", new DesignView("", "", [], [], [], 1440, 900), "ok", true);
            live.Viewed("design/pricing.html", new DesignView("", "", [], ["span.badge is 5px past the frame"], [], 1440, 900) { OffSystem = "Off-system: #ff4d9d (2 elements)" }, null, true);
            CodeDesign.RaiseLive(s.Workspace); RenderTranscript();        }));
        // H: Compare home.html with the built page (the project's index.html), after a Build it run.
        extraCaptures.Add(("design-compare", () =>
        {
            var s = LiveBoard("compare", b => { DrewTwo(b); b.Turns.Add(new CodeTurn { Text = CodeDesign.Words.BuildIt, Edits = [new("index.html", null, false, "")] }); b.Turns.Add(new CodeTurn { Role = "assistant", Text = "I built home.html into index.html and opened Compare. Four places differ from the frame." }); });
            if (s == null) return;
            designPanel.Compare("design/home.html", "index.html");
        }));
        // I: Select on home.html: the Start free link picked, three pending adjustments and the properties.
        extraCaptures.Add(("design-select", () =>
        {
            CaptureDesign(() => { }); if (session == null) return;
            var live = CodeDesign.Live(session.Id); live.ClearAdjustments(); live.ShowAdjustments = true;
            live.Adjust(new("design/home.html", "a.cta", "Start free", "a", 3, "font-size", "16px", "18px"));
            live.Adjust(new("design/home.html", "a.cta", "Start free", "a", 3, "height", "48px", "56px"));
            live.Adjust(new("design/home.html", "a.cta", "Start free", "a", 3, "border-radius", "8px", "14px"));
            designPanel.Focus("design/home.html"); designPanel.Mode("select"); CodeDesign.RaiseLive(session.Workspace);
            var pickFor = session;
            _ = Task.Delay(900).ContinueWith(_ => DispatcherQueue.TryEnqueue(() => { if (session == pickFor) designPanel.Pick("a", 3); }));
        }));
        // J: the system read from the project, waiting for review (.mason/design-proposal/), one item dropped.
        extraCaptures.Add(("design-system-review", () =>
        {
            var s = LiveBoard("review", b =>
            {
                b.Turns.Add(new CodeTurn { Text = CodeDesign.Words.ReadRequest });
                b.Turns.Add(new CodeTurn { Role = "assistant", Text = "I read the styles, theme, components, fonts and logo, and looked at the running preview. I found 15 items. Keep the ones you want in the Design tab; only kept items go into DESIGN.md and tokens.css." });
            });
            if (s == null) return;
            if (DesignProposal.Load(s.Workspace) is { } p && p.Items.FirstOrDefault(i => i.Token == "--color-pink") is { Kept: true } pink) { pink.Kept = false; p.Save(s.Workspace); }
            RenderTranscript(); designPanel.OpenReview();
        }));
        // K: History of home.html, a Mason version shown, the strip of versions newest first.
        extraCaptures.Add(("design-history", () =>
        {
            CaptureDesign(() => { }); if (session == null) return;
            var home = File.ReadAllText(Path.Combine(session.Workspace, "design", "home.html"));
            if (DesignVersions.List(session.Workspace, "design/home.html").Count < 6)
            {
                var t = DateTimeOffset.UtcNow.AddMinutes(-60);
                string V(string h1, string accent) => home.Replace("Plan your week in minutes", h1).Replace("var(--color-accent); color: #fff", accent + "; color: #fff");
                DesignVersions.Save(session.Workspace, "design/home.html", V("Your week, planned", "var(--color-accent)"), "mason", "Design the home page", t);
                DesignVersions.Save(session.Workspace, "design/home.html", V("Your week, planned in minutes", "var(--color-accent)"), "mason", "Make the hero bigger", t.AddMinutes(13));
                DesignVersions.Save(session.Workspace, "design/home.html", V("Your week, planned in minutes", "#2f9e66"), "you", "Knobs: accent colour", t.AddMinutes(20));
                var named = DesignVersions.Save(session.Workspace, "design/home.html", V("Your week, planned in minutes", "var(--color-accent)"), "mason", "Make the pricing teaser", t.AddMinutes(32));
                if (named != null) DesignVersions.Name(session.Workspace, "design/home.html", named.File, "Before pricing change");
                DesignVersions.Save(session.Workspace, "design/home.html", V("Your week, planned in minutes ", "var(--color-accent)"), "mason", "Design the home page", t.AddMinutes(44));
                DesignVersions.Save(session.Workspace, "design/home.html", home, "you", "Edit text on the hero", t.AddMinutes(53));
            }
            CodeDesign.Live(session.Id).ClearAdjustments(); CodeDesign.RaiseLive(session.Workspace);
            designPanel.Focus("design/home.html"); designPanel.History(true);
        }));
        // L: the start panel on a new session's empty page, with a captured reference.
        extraCaptures.Add(("design-start", () =>
        {
            CaptureViewer(null); if (session == null) return;
            EmptySession(); draft.Text = ""; ClosePanel(); OpenStartDesign();
            var assets = Path.Combine(session.Workspace, "design", "assets"); Directory.CreateDirectory(assets);
            var capture = Path.Combine(assets, "pricing-capture.png");
            if (!File.Exists(capture)) File.WriteAllBytes(capture, DesignPng.Encode(new(160, 100, Enumerable.Range(0, 160 * 100).SelectMany(i => (i / 160) is > 40 and < 46 && (i % 160) is > 10 and < 50 or > 60 and < 100 or > 110 and < 150 ? new byte[] { 59, 91, 219, 255 } : new byte[] { 255, 255, 255, 255 }).ToArray())));
            startPanel.Reference("design/assets/pricing-capture.png", "http://localhost:5173/pricing");
        }));
        // M: Draw on home.html: a circle around the heading and an arrow to the button, the chip in the message box.
        extraCaptures.Add(("design-draw", () =>
        {
            CaptureDesign(() => { }); if (session == null) return;
            var circle = Enumerable.Range(0, 41).Select(i => new[] { 300 + 270 * Math.Cos(i * Math.PI / 20 + 3.3), 148 + 92 * Math.Sin(i * Math.PI / 20 + 3.3) }).ToList();
            var arrow = new List<double[]> { new[] { 560.0, 120 }, new[] { 640.0, 200 }, new[] { 600.0, 300 }, new[] { 420.0, 330 }, new[] { 190.0, 330 } };
            var live = CodeDesign.Live(session.Id);
            live.SetMarks("design/home.html", [new DesignMark("design/home.html", "pen", circle, "h1", null, null), new DesignMark("design/home.html", "arrow", arrow, null, "header p", "a.cta")]);
            designPanel.Focus("design/home.html"); designPanel.Mode("draw"); CodeDesign.RaiseLive(session.Workspace); RenderReferences();
            draft.Text = "Make this smaller and move it here"; draft.Focus(FocusState.Programmatic); draft.SelectionStart = draft.Text.Length;
        }));
        // N: links between frames as arrows, the missing checkout.html, and Play on home.html.
        void PlayBoard(bool play)
        {
            var s = LiveBoard("play", b =>
            {
                DrewTwo(b);
                var at = DateTimeOffset.UtcNow.AddMinutes(-2);
                b.Turns.Add(new CodeTurn { Text = "Add a shop page. Link home to shop, then shop to checkout.", FirstActivity = b.Activities.Count, Edits = [new("design/shop.html", null, false, ""), new("design/home.html", null, false, "")] });
                b.Activities.Add(Looked("design/shop.html", at));
                b.Turns.Add(new CodeTurn { Role = "assistant", Text = "I drew the shop and linked it from the home page. The Checkout button points to checkout.html, which is not drawn yet. Press Play to click through the flow." });
            });
            if (s == null) return;
            var live = CodeDesign.Live(s.Id); live.Wrote("design/shop.html");
            live.Viewed("design/shop.html", new DesignView("", "", [], [], [], 1440, 900) { MissingLinks = [CodeDesign.Words.MissingLink("design/checkout.html")] }, "ok", true);
            CodeDesign.RaiseLive(s.Workspace); RenderTranscript();
            if (play) _ = Task.Delay(700).ContinueWith(_ => DispatcherQueue.TryEnqueue(() => { if (session == s) designPanel.PlayFrom(null); }));
        }
        extraCaptures.Add(("design-links", () => { PlayBoard(false); designPanel.Flow(true); }));
        extraCaptures.Add(("design-play", () => PlayBoard(true)));
        // computer-use.md boards A and C: the ask card for Paint, for Windows Terminal (Click only and its warning), and
        // the thread's "Used Paint · 4 steps" opened to its lines.
        // The ordinary approval card in the same host, to compare its alignment with the message box.
        extraCaptures.Add(("approval-card", () =>
        {
            CaptureViewer(null);
            // The real card (Approve builds it); the capture never answers it.
            _ = Approve(new CodeApproval("edit_file", "Edit catalog.py", "Adds a cursor parameter to catalog() and keeps the offset API.") { Subject = "catalog.py", Offer = "catalog.py" }, CancellationToken.None);
        }));
        extraCaptures.Add(("computer-ask-paint", () =>
        {
            CaptureViewer(null);
            CaptureCard(ComputerAskCard(new CodeApproval(CodeComputer.AccessTool, CodeComputerText.AskTitle("Paint"), "To draw the toolbar icon and save it into the project.")
                { Title = CodeComputerText.AskTitle("Paint"), Choices = CodeComputerText.Choices, Subject = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Microsoft\WindowsApps\mspaint.exe").ToLowerInvariant() }, _ => { }));
        }));
        extraCaptures.Add(("computer-ask-terminal", () =>
        {
            CaptureViewer(null);
            CaptureCard(ComputerAskCard(new CodeApproval(CodeComputer.AccessTool, CodeComputerText.AskTitle("Windows Terminal"), "To read the build output in the open tab.")
                { Title = CodeComputerText.AskTitle("Windows Terminal"), Choices = CodeComputerText.Choices, Limit = CodeComputer.LimitLine(CodeComputerTier.ClickOnly, "Windows Terminal"), Warning = CodeComputerText.WarnCommands, Subject = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Microsoft\WindowsApps\wt.exe").ToLowerInvariant() }, _ => { }));
        }));
        extraCaptures.Add(("computer-thread", () =>
        {
            CaptureCard(null);
            CaptureViewer(null); if (session == null) return;
            var used = store.Sessions.FirstOrDefault(s => s.Workspace == session.Workspace && s.Title == "Toolbar icon in Paint") ?? ComputerCaptureSession(session.Workspace);
            preferences = preferences with { FullStepDetails = true }; workedOpen.Add(0); Select(used, project);
        }));
        extraCaptures.Add(("computer-strip", () =>
        {
            CaptureViewer(null); CaptureCard(null);
            var strip = new StackPanel { Padding = new Thickness(24), RequestedTheme = root.ActualTheme }; strip.Children.Add(ComputerStripContent("Paint", () => { }, out _));
            var flyout = new Flyout { Content = strip }; flyout.ShowAt(draft); captureFlyout = (strip, flyout);
        }));
        // A session that used Paint: asked, then four actions in two computer calls, then the reply.
        CodeSession ComputerCaptureSession(string workspace)
        {
            var made = NewSession(workspace); made.Title = "Toolbar icon in Paint";
            var at = DateTimeOffset.UtcNow.AddMinutes(-3);
            string Steps(params (string Action, string Words)[] steps) => new CodeComputerResult("Paint", steps.Select(s => new CodeComputerStep(s.Action, s.Action + ": " + s.Words, s.Words, CodeComputerStep.Done, "Paint")).ToArray()).Json();
            made.Turns.Add(new CodeTurn { Role = "user", Text = "Draw a rounded square toolbar icon in Paint and save it as toolbar-icon.png in the project.", FirstActivity = 0 });
            made.Activities.Add(new CodeActivity { Tool = CodeComputer.AccessTool, At = at, State = "Completed", Arguments = "{\"app\":\"Paint\",\"reason\":\"To draw the toolbar icon.\"}",
                Result = new CodeComputerResult("Paint", [new(CodeComputer.AccessTool, "request_app_access Paint: allowed for this session (Full)", "Allowed Paint for this session", CodeComputerStep.Done, "Paint")]).Json() });
            made.Activities.Add(new CodeActivity { Tool = CodeComputer.Tool, At = at.AddSeconds(4), State = "Completed", Arguments = "{\"actions\":[]}",
                Result = Steps(("screenshot", "Took a screenshot"), ("left_click", "Clicked Rectangle"), ("left_click_drag", "Dragged on the canvas")) });
            made.Activities.Add(new CodeActivity { Tool = CodeComputer.Tool, At = at.AddSeconds(11), State = "Completed", Arguments = "{\"actions\":[]}",
                Result = Steps(("key", "Pressed Ctrl+S"), ("type", "Typed toolbar-icon.png")) });
            made.Turns.Add(new CodeTurn { Role = "assistant", Text = "Drew the icon in Paint and saved it as toolbar-icon.png.", FirstActivity = 3 });
            made.State = "Completed"; Save();
            return made;
        }
        extraCaptures.Add(("code-result", () => { CaptureViewer(null); ShowLatestCard(); }));
        // The review side panel on the Changes tab, the first file selected.
        extraCaptures.Add(("code-review-panel", () => { CaptureViewer(null); OpenPanel("changes"); }));
        // The new session screen: a session with nothing in it yet.
        extraCaptures.Add(("code-new-session", () =>
        {
            CaptureViewer(null); if (session == null) return;
            var empty = store.Sessions.FirstOrDefault(s => s.Workspace == session.Workspace && s.Activities.Count == 0 && s.Turns.Count == 0) ?? NewSession(session.Workspace);
            Select(empty, project);
        }));
        // access.md: the access chip's menu, drawn alone (a popup is not part of the window's render).
        extraCaptures.Add(("code-access-menu", () =>
        {
            if (session == null) return;
            levelChip.Flyout.ShowAt(levelChip); captureFlyout = (levelMenu, levelFlyout);
        }));
        // access.md boards A and B: Full access in the menu and on the chip, and the command ask with its session button.
        extraCaptures.Add(("code-command-ask", () =>
        {
            CaptureViewer(null); if (session == null) return;
            CodeAccess.Apply(session, CodePermission.Auto); ShowAccess();
            _ = Approve(new CodeApproval("run_command", "gcc -O2 -Wall -Wextra -o bubbles bubbles.c -lm", "In " + Path.GetFileName(session.Workspace) + " · runs as you, with your files and internet") { Offer = "gcc" }, CancellationToken.None);
        }));
        extraCaptures.Add(("code-commands-allowed", () =>
        {
            DeclineAll();
            if (session == null) return;
            CodeSessionAllows.AllowCommands(session.Id); ShowAccess();
        }));
        extraCaptures.Add(("code-full-access", () =>
        {
            CaptureViewer(null); if (session == null) return;
            CodeSessionAllows.Clear(session.Id); CodeAccess.Apply(session, CodePermission.FullAccess); ShowAccess();
        }));
        extraCaptures.Add(("code-full-access-menu", () =>
        {
            if (session == null) return;
            CodeAccess.Apply(session, CodePermission.FullAccess); ShowAccess();
            levelChip.Flyout.ShowAt(levelChip); captureFlyout = (levelMenu, levelFlyout);
        }));
        extraCaptures.Add(("code-harness", () => CaptureViewer("harness")));
        // review-fixes.md §1: a question that no saved rule could answer, and a project's saved rules with the row that adds one.
        extraCaptures.Add(("code-command-ask-once", () =>
        {
            CaptureViewer(null); if (session == null) return;
            CodeAccess.Apply(session, CodePermission.Auto); ShowAccess();
            _ = Approve(new CodeApproval("run_command", "git log --oneline > history.txt\nprintf 'done\u001b[2K\r' | tee -a \"$HOME/\u202egol.txt\"", "In " + Path.GetFileName(session.Workspace) + " · runs as you, with your files and internet"), CancellationToken.None);
        }));
        extraCaptures.Add(("code-saved-rules", () =>
        {
            DeclineAll();
            CaptureViewer(null); if (session == null) return;
            var at = DateTimeOffset.UtcNow;
            CodeApprovalRules.Save(store.SettingsRoot, session.Workspace, [new("run_command", "dotnet test", true, at), new("run_command", "git push", false, at), new(CodeEditRules.Tool, "src/", true, at), new(CodeEditRules.Tool, "secrets/", false, at)]);
            CaptureViewer("harness");
        }));
        // Steps open in place (steps-and-rewind.md §2): the latest run's Worked card open, scrolled into view.
        extraCaptures.Add(("code-steps", () =>
        {
            CaptureViewer(null); if (session == null) return;
            var latest = session.Turns.LastOrDefault(t => t.Role == "user" && t.Edits.Count > 0) ?? session.Turns.LastOrDefault(t => t.Role == "user");
            if (latest == null) return;
            workedOpen.Add(latest.FirstActivity); workedViews.Remove(latest.FirstActivity); RenderTranscript();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!workedViews.TryGetValue(latest.FirstActivity, out var worked)) return;
                followTail = false; transcriptScroll.UpdateLayout();
                var top = worked.Item2.TransformToVisual(transcript).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                transcriptScroll.ChangeView(null, Math.Max(0, top - 120), null, true);
            });
        }));
        extraCaptures.Add(("code-notes", () => { CaptureViewer(null); notesTray.Open(); }));
        // Rich replies (rich-replies.md, boards V1–V3): a reply with a table, a chart, a diagram and code, then Preview open on the chart.
        const string RichSample = "Most revenue is from mugs and prints:\n\n| Product | Orders | Revenue |\n| --- | ---: | ---: |\n| Mugs | 412 | $8,240 |\n| Prints | 236 | $7,080 |\n| Totes | 151 | $2,265 |\n| Stickers | 980 | $1,960 |\n\n```chart\n{\"kind\":\"bar\",\"title\":\"Revenue by month\",\"unit\":\"$\",\"x\":[\"Jan\",\"Feb\",\"Mar\",\"Apr\",\"May\",\"Jun\",\"Jul\",\"Aug\",\"Sep\",\"Oct\"],\"series\":[{\"name\":\"Revenue\",\"values\":[3100,2800,3500,4200,3900,4600,5100,4800,5600,6100]}]}\n```\n\nHow an order flows:\n\n```mermaid\nflowchart LR\n  A[Cart] --> B{Paid?}\n  B -->|yes| C[Ship]\n  B -->|no| D[Remind]\n```\n\nPages come from `catalog`:\n\n```python path=catalog.py:1-6\ndef catalog(items, limit=12, offset=0, cursor=None):\n    if cursor is not None:\n        if cursor not in items:\n            raise ValueError(\"Invalid cursor\")\n        offset = items.index(cursor) + 1\n    return items[offset:offset + limit]\n```";
        void RichCapture()
        {
            CaptureViewer(null); if (session == null) return;
            if (!session.Turns.Any(t => t.Text == RichSample))
            {
                session.Turns.Add(new CodeTurn { Role = "user", Text = "Where does the shop's revenue come from?", FirstActivity = session.Activities.Count });
                session.Turns.Add(new CodeTurn { Role = "assistant", Text = RichSample, FirstActivity = session.Activities.Count });
            }
            RenderTranscript();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { transcriptScroll.UpdateLayout(); transcriptScroll.ChangeView(null, transcriptScroll.ScrollableHeight, null, true); });
        }
        extraCaptures.Add(("code-rich", RichCapture));
        extraCaptures.Add(("code-preview", () =>
        {
            RichCapture();
            if (session != null && PreviewItems([RichSample]).FirstOrDefault(i => i.Kind == "chart") is { } chart) { OpenPreview(chart.Key); ShowingInPreview(chart.Key); }
        }));
        // live-runs.md: a run mid-stream, drawn by the same live views a run uses (thinking; text streaming; a tool row working).
        StackPanel? livePreviewPanel = null;
        void LivePreview(int stage)
        {
            CaptureViewer(null); if (session == null) return;
            var turn = new CodeLiveTurn();
            turn.Reasoning("The request is a chores page. A heading, the list of chores and a small table of who does what, all in index.html.");
            turn.Backdate(4);
            if (stage >= 1)
            {
                turn.Text("I'll write the page with a heading, the chore list and a small table of who does what.");
                if (stage == 1) turn.Text("\n\nThe table so far:\n\n| Chore | Who |\n| --- | --- |\n| Dishes | Sam |\n| Laundry | Ana");
                turn.Backdate(2);
            }
            if (stage == 2) { turn.ToolCallStarted("create_file"); turn.ToolArgs("index.html", 12_400, 412); turn.Backdate(3); }
            // run-fixes.md §1, §2: the thought folded once it ended, and a message sent during the run with its caption.
            if (stage == 3) { turn.ToolCallStarted("create_file"); turn.ToolArgs("index.html", 12_400, 412); turn.Backdate(3); turn.Steer("Make the table sortable too."); }
            var view = new LiveTurnView(markdown => CodeMarkdown(markdown, a => OpenTextArtifact(a)));
            view.Update(turn.Snapshot());
            if (livePreviewPanel != null) transcript.Children.Remove(livePreviewPanel);
            livePreviewPanel = view.Panel; endingHost.Child = null; stateMood.Visibility = Visibility.Collapsed; spinner.Visibility = Visibility.Visible; spinner.IsActive = true;
            transcript.Children.Add(view.Panel); followTail = true;
            state.Text = turn.Phrase() + " · " + CodeLiveTurn.Elapsed(stage == 0 ? 4 : stage == 1 ? 6 : 9);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { transcriptScroll.UpdateLayout(); transcriptScroll.ChangeView(null, transcriptScroll.ScrollableHeight, null, true); });
        }
        extraCaptures.Add(("live-thinking", () => LivePreview(0)));
        extraCaptures.Add(("live-text", () => LivePreview(1)));
        extraCaptures.Add(("live-tool", () => LivePreview(2)));
        extraCaptures.Add(("live-steer", () => LivePreview(3)));
        // run-fixes.md §6: Start a design filled in the message box, and the empty Design tab's two ways in.
        CodeSession EmptySession() { var empty = store.Sessions.FirstOrDefault(s => s.Workspace == session!.Workspace && s.Activities.Count == 0 && s.Turns.Count == 0) ?? NewSession(session!.Workspace); Select(empty, project); return empty; }
        extraCaptures.Add(("code-start-design", () =>
        {
            CaptureViewer(null); if (session == null) return;
            EmptySession(); draft.Text = CodeDesign.Words.StartText; draft.Focus(FocusState.Programmatic); draft.SelectionStart = draft.Text.Length;
        }));
        extraCaptures.Add(("design-empty", () =>
        {
            CaptureViewer(null); if (session == null) return;
            EmptySession(); draft.Text = ""; OpenPanel("design");
        }));
        // models-page.md: a thread whose page Mason changed and opened, then the "can't read images" card.
        captureModelThread = asking =>
        {
            CaptureViewer(null); if (session == null) return;
            var sample = store.Sessions.FirstOrDefault(s => s.Workspace == session.Workspace && s.Title == "Add catalog pagination");
            if (sample == null)
            {
                sample = NewSession(session.Workspace); sample.Title = "Add catalog pagination"; var at = DateTimeOffset.UtcNow.AddMinutes(-2);
                sample.Turns.Add(new CodeTurn { Role = "user", Text = "The product grid looks off at phone width. Check the page and fix it.", FirstActivity = 0 });
                sample.Activities.Add(new CodeActivity { Tool = "edit_file", At = at, State = "Completed", Arguments = "{\"path\":\"styles.css\"}", Result = "Edited styles.css" });
                sample.Activities.Add(new CodeActivity { Tool = "browse_page", At = at.AddSeconds(14), State = "Completed", Arguments = "{\"url\":\"index.html\"}", Result = "Opened index.html" });
                sample.Turns.Add(new CodeTurn { Role = "assistant", Text = "I changed the grid to two columns under 600 px. Next I’ll look at the page to check it.", FirstActivity = 2 });
                sample.State = "Completed"; CodeAccess.Apply(sample, CodePermission.WorkspaceEdits); Save();
            }
            Select(sample, project);
            imagesFor = asking ? session : null; imagesHost.Content = asking && CurrentModel() is { } shown ? ImagesCard(shown, () => { }) : null; Enable();
        };
        captureThinking += code => { if (code) OpenThinking(thinking, () => session?.Reasoning ?? "", _ => { }, true); };
        // updates-models.md D: a model still loading, with a message held in the request box.
        extraCaptures.Add(("code-model-loading", () =>
        {
            CaptureViewer(null);
            chipPreview = (ChipState.Loading, "Loading Qwen3-Coder-30B · 62%"); titleModelShown = ""; UpdateTitleModel();
            holdLine.Visibility = Visibility.Visible;
        }));
        openCodeProject = owner => { Navigate("Code"); if (owner != project) SelectProject(owner); };
        addCodeProject = OpenWorkspace;
        compactCodeContext = CompactContext;
        center.SizeChanged += (_, _) => {title.MaxWidth = folderPath.MaxWidth = Math.Max(100, center.ActualWidth - 190);ArrangeComposer();};
        workspaceShortcut = Shortcut(VirtualKey.B, VirtualKeyModifiers.Control, ToggleWorkspace);
        viewerShortcut = Shortcut(VirtualKey.V, VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu, ToggleViewer);
        notesShortcut = Shortcut(VirtualKey.N, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => notesTray.Toggle());
        filesShortcut = Shortcut(VirtualKey.E, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, ToggleFiles);
        findShortcut = Shortcut(VirtualKey.P, VirtualKeyModifiers.Control, FindFile);
        root.KeyboardAccelerators.Add(filesShortcut); root.KeyboardAccelerators.Add(findShortcut);
        root.KeyboardAccelerators.Add(viewerShortcut); root.KeyboardAccelerators.Add(notesShortcut); // Ctrl+B folds the window sidebar (MainWindow.Sidebar.cs)
        void Shortcuts() { workspaceShortcut.IsEnabled = page.Visibility == Visibility.Visible; viewerShortcut.IsEnabled = page.Visibility == Visibility.Visible && session?.Tabs.Count > 0; notesShortcut.IsEnabled = filesShortcut.IsEnabled = findShortcut.IsEnabled = page.Visibility == Visibility.Visible && session != null; }
        deleteSession.Click += async (_, _) => await DeleteSession();
        projectMenu.Opening+=(_,_)=>RefreshProjectMenu();
        sessions.ContextRequested += (_, e) =>
        {
            bool pointer = e.TryGetPosition(sessions, out var point);
            var source = e.OriginalSource as DependencyObject;
            while (source != null && source != sessions && source is not TreeViewItem)
                source = VisualTreeHelper.GetParent(source);
            var node = source is TreeViewItem row ? sessions.NodeFromContainer(row) : pointer ? null : sessions.SelectedNode;
            if (node?.Content is not CodeProjectItem { Session: null } item) return;
            var menu = Fluent.Acrylic(new MenuFlyout());
            menu.Items.Add(RemoveProjectItem(item.Project));
            if (pointer) menu.ShowAt(sessions, point);
            else menu.ShowAt(source as FrameworkElement ?? sessions);
            e.Handled = true;
        };
        sessions.ItemInvoked+=(_,e)=>
        {
            if(updating||(e.InvokedItem as TreeViewNode)?.Content is not CodeProjectItem item)return;
            if(item.Session!=null){if(store.Find(item.Session.Id) is {} picked)Select(picked);}
            else SelectProject(item.Project);
        };
        sessions.Expanding+=(_,e)=>{if(!updating&&e.Node.Content is CodeProjectItem{Session:null} item)PersistExpansion(item.Project,true);};
        sessions.Collapsed+=(_,e)=>{if(!updating&&e.Node.Content is CodeProjectItem{Session:null} item)PersistExpansion(item.Project,false);};
        files.ItemInvoked += (_, e) => { if ((e.InvokedItem as TreeViewNode)?.Content is CodeExplorerItem { Directory: false } item) OpenTab("file", item.Path, true); };
        files.SelectionChanged += (_, _) => reference.IsEnabled = !WorksHere() && CodeExplorerSelection(files) is { Directory: false };
        accessFlyout.Opening += (_, _) => ShowAccess();
        toolsFlyout.Opening += (_, _) => RenderTools();
        toolFilter.TextChanged += (_, _) => RenderTools();
        accessSettings.Click += (_, _) => { accessFlyout.Hide(); if (session != null) OpenTab("harness", "", true); };
        toolsSettings.Click += (_, _) => { toolsFlyout.Hide(); if (session != null) OpenTab("harness", "", true); };
        addTools.Click += async (_, _) => { toolsFlyout.Hide(); await OpenAddTools(MainWindow.AddToolsSection.Skills); };
        foreach (var radio in changeChoices)
            radio.Checked += async (_, _) =>
            {
                if (updating || session == null || WorksHere()) return;
                var owner = session;
                if ((CodePermission)radio.Tag == CodePermission.FullAccess && !await ConfirmFullAccess(store.SettingsRoot)) { ShowAccess(); return; }
                if (owner != session) return;
                owner.Permission = (CodePermission)radio.Tag; ShowShell(); ShowAccess(); Enable(); Save();
            };
        internetModes.Changed += index => { if (!updating && session != null && !WorksHere()) { session.Network = CodeAccess.Internet[index].Mode; ShowAccess(); Enable(); Save(); } };
        shells.SelectionChanged += (_, _) =>
        {
            if (updating || session == null || WorksHere()) return;
            var kind = shellKinds[Math.Max(0, shells.SelectedIndex)]; var executable = CodeShells.Find(kind, session.Workspace);
            if (kind != CodeShellKind.Direct && executable == null)
            {
                state.Text = CodeShells.Name(kind) + " was not found. Install it or choose another shell; the previous selection is retained.";
                updating = true; shells.SelectedIndex = Array.IndexOf(shellKinds, session.Shell); updating = false; return;
            }
            var candidate=new CodeSession{Shell=kind,ShellExecutable=executable,Permission=session.Permission};
            if(CodeShells.Unavailable(candidate) is {} reason){state.Text=reason;updating=true;shells.SelectedIndex = Array.IndexOf(shellKinds, session.Shell);updating=false;return;}
            try{if(project!=null)store.SetProjectShell(project.Id,kind);session.Shell = kind; session.ShellExecutable = executable; ShowShell(); ShowAccess(); Enable(); Save();}catch(Exception error){state.Text=error.Message;updating=true;shells.SelectedIndex = Array.IndexOf(shellKinds, session.Shell);updating=false;}
        };
        agentMode.Changed += _ => { if (!updating && session != null) { session.Mode = agentMode.SelectedIndex == 1 ? "ask" : "build"; ShowAccess(); Enable(); Save(); } };
        draft.TextChanged += (_, _) => { if (session != null && !updating) { session.Draft = held.Draft(session.Id, Typed(draft)); draftSave.Stop(); draftSave.Start(); } };
        draftSave.Tick += (_, _) => WindowWork.Run(() => { draftSave.Stop(); Save(); });
        // access.md: Shift+Tab in the message box moves to the next access level (Tab alone still moves focus).
        draft.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Tab || !Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
            e.Handled = true; NextLevel();
        };
        draft.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape && draft.Text.Length == 0 && !WorksHere())
            {
                if (lastEscape.IsRunning && lastEscape.ElapsedMilliseconds < 700) { lastEscape.Reset(); e.Handled = true; ShowRewindPicker(); }
                else lastEscape.Restart();
            }
        };
        // The @ picker: files matching what follows an @ in the message box (CodeFileMentions).
        var mentionList = new ListView { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, MaxHeight = 264, Margin = new Thickness(6, 6, 6, 0), Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(mentionList, "Files matching what follows @");
        composerBody.Children.Insert(composerBody.Children.IndexOf(referencesRow), mentionList);
        bool mentionLoading = false; string? mentionShown = null;
        void RefreshMentions()
        {
            var typed = session == null || updating ? null : CodeFileMentions.Typing(draft.Text, draft.SelectionStart);
            if (typed == null) { mentionList.Visibility = Visibility.Collapsed; mentionShown = null; return; }
            if (allFiles.Length == 0) { LoadMentionFiles(); return; }
            if (typed == mentionShown) return;
            mentionShown = typed;
            var found = CodeFileMentions.Suggest(typed, allFiles);
            mentionList.Items.Clear();
            foreach (var path in found)
            {
                int slash = path.LastIndexOf('/');
                var row = Row(Text(path[(slash + 1)..], 13), Muted(slash < 0 ? "" : path[..slash], 12)); row.Spacing = 8; row.Tag = path;
                AutomationProperties.SetName(row, path); mentionList.Items.Add(row);
            }
            mentionList.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            mentionList.SelectedIndex = found.Count > 0 ? 0 : -1;
        }
        async void LoadMentionFiles()
        {
            if (session == null || mentionLoading) return;
            mentionLoading = true;
            try { await RefreshWorkspaceFiles(session, true); } finally { mentionLoading = false; }
            if (allFiles.Length > 0) RefreshMentions();
        }
        void PickMention(string path)
        {
            var (text, caret) = CodeFileMentions.Insert(draft.Text, draft.SelectionStart, path);
            mentionList.Visibility = Visibility.Collapsed; mentionShown = null;
            draft.Text = text; draft.SelectionStart = caret; draft.Focus(FocusState.Programmatic);
        }
        draft.TextChanged += (_, _) => RefreshMentions();
        // The caret can move after the text changes (a paste, a click), so the picker follows the caret too.
        draft.SelectionChanged += (_, _) => RefreshMentions();
        mentionList.ItemClick += (_, e) => { if (e.ClickedItem is FrameworkElement { Tag: string path }) PickMention(path); };
        draft.PreviewKeyDown += (_, e) =>
        {
            if (mentionList.Visibility != Visibility.Visible || mentionList.Items.Count == 0) return;
            int count = mentionList.Items.Count, at = Math.Max(0, mentionList.SelectedIndex);
            if (e.Key is VirtualKey.Down or VirtualKey.Up) { mentionList.SelectedIndex = (at + (e.Key == VirtualKey.Down ? 1 : count - 1)) % count; mentionList.ScrollIntoView(mentionList.SelectedItem); e.Handled = true; }
            else if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.Tab && !Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            { if (mentionList.SelectedItem is FrameworkElement { Tag: string path }) { e.Handled = true; PickMention(path); } }
            else if (e.Key == VirtualKey.Escape) { mentionList.Visibility = Visibility.Collapsed; e.Handled = true; }
        };
        // After the picker, which takes Enter while it is open.
        OnEnter(draft, (control, shift) => control && shift ? SendBackground() : shift ? null : Send());
        tabs.SelectionChanged += (_, _) => { if (!updating && session != null && tabs.SelectedItem is TabViewItem selected && selected.Tag is CodeTab tab) { session.SelectedTab = tab.Key; Save(); } RenderSurfaceHeader(); RefreshOutput(); };
        tabs.TabCloseRequested += (_, e) =>
        {
            if (session == null || e.Tab.Tag is not CodeTab tab) return;
            CloseViewerTab(tab);
        };
        page.SizeChanged += (_, _) => Arrange();
        // Leaving the session page gives the window sidebar back; coming back folds it again if the panel is open.
        page.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => { if (page.Visibility == Visibility.Visible) Arrange(); else FoldSidebarForPanel(false); });
        page.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => { Shortcuts(); if (page.Visibility == Visibility.Visible) { Enable(); DispatcherQueue.Later(RestoreTranscriptTail); } });
        var args = Environment.GetCommandLineArgs(); int workspaceArg = Array.IndexOf(args, "--code-workspace");
        if (workspaceArg >= 0 && workspaceArg + 1 < args.Length)
        {
            try
            {
                var given=new CodeWorkspace(args[workspaceArg+1]).Root;
                if(CodeTrust.Trusted(Store.Root,given)){project=store.AddProject(given);session=store.LastSession(project.Id)??NewSession(project.Workspace);}
                else _=OpenFolder(given);
            }
            catch (Exception error) { state.Text = error.Message; }
        }
        viewerChanged = () => { Arrange(); RenderTranscript(); };
        // B3/B5: background runs join the session list and are watched live; a notification opens the Background panel.
        var mirroredStates = new Dictionary<Guid, string>();
        WatchBackground(store, changed =>
        {
            bool list = false;
            foreach (var mirrored in changed)
            {
                if (!mirroredStates.TryGetValue(mirrored.Id, out var before) || before != mirrored.State || mirrored.BackgroundSettled) list = true;
                mirroredStates[mirrored.Id] = mirrored.State;
            }
            if (list) RenderProjects();
            if (session != null && changed.Contains(session)) RefreshRun(session);
            if (session != null) RefreshSessionChips(session);
            ShowBackgroundAsk();
            Enable();
        });
        // The run asking is named, so an OK is never given to the wrong request; Go to it opens that run.
        void ShowBackgroundAsk()
        {
            try
            {
                var tasks = new LocalTasks(Store.Root);
                var asking = tasks.Everything().Where(tasks.Readable).Select(id => (Id: id, Status: tasks.Status(id))).Where(r => CodeBackground.State(r.Status) == CodeBackground.NeedsOk && r.Status.Decision != null)
                    .Where(r => session == null || session.Id != r.Status.Session).OrderBy(r => r.Status.Started).FirstOrDefault();
                if (asking.Status == null) { backgroundAsk.IsOpen = false; backgroundAskFor = null; return; }
                if (backgroundAskFor == asking.Status.Decision!.Id && backgroundAsk.IsOpen) return;
                backgroundAskFor = asking.Status.Decision.Id;
                var spec = tasks.Spec(asking.Id); var id = asking.Id; var pending = asking.Status.Decision;
                backgroundAsk.Title = "Approval for " + spec.Name;
                backgroundAsk.Message = CodeVisible.Line(pending.Approval.Description);
                var message = CodeNote("");
                backgroundAsk.ActionButton = null;
                backgroundAsk.Content = Row(
                    Button("Review", async (_, _) => await ReviewBackground(tasks, id, pending, message, () => { backgroundAsk.IsOpen = false; }), true),
                    Button("Go to it", (_, _) => { backgroundAsk.IsOpen = false; openBackgroundRun?.Invoke(id); }),
                    message);
                backgroundAsk.IsOpen = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { }
        }
        openBackgroundList = () => OpenTab("tasks", "", true);
        openBackgroundRun = id =>
        {
            Navigate("Code");
            backgroundFocus = id;
            try
            {
                var tasks = new LocalTasks(Store.Root); var home = tasks.Spec(id).Home;
                if (session == null || !CodeStore.Home(session).Equals(home, StringComparison.OrdinalIgnoreCase))
                    if (store.ProjectForWorkspace(home) is { } owner) SelectProject(owner);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException) { }
            if (session == null) return;
            OpenTab("tasks", "", true);
            if (viewerEntries.TryGetValue("tasks:", out var shown)) shown.Refresh?.Invoke();
        };
        // The window sidebar lists projects and sessions and acts on them through these.
        currentCodeSession = () => session;
        codeBusy = () => codeOperation != null;
        codeRunOnScreen = () => working == session && page.Visibility == Visibility.Visible;
        runningSession = () => working?.Title;
        // The session list marks the sessions that wait for an answer.
        codeAsks = questions.Waits; questions.Changed += RefreshSidebar;
        newCodeSession = owner =>
        {
            Navigate("Code");
            if ((owner ?? project) is { } target) NewProjectSession(target); else _ = OpenWorkspace();
        };
        renameCodeSession = RenameSession;
        deleteCodeSession = async target =>
        {
            if (CodeRunInTheWay.Delete(target.State) is { } why) { await Notice(DeleteSessionTitle, why); return; }
            if (target != session) { Navigate("Code"); Select(target); }
            if (target == session) await DeleteSession();
        };
        removeCodeProject = RemoveProject;
        ListenToDesign();
        Select(session);
        // Each part by itself: a session that can't be saved never keeps a chat from being saved or an update from being installed.
        Closed += (_, _) =>
        {
            WindowWork.Run(() => { draftSave.Stop(); DeclineAll(); });
            foreach (var entry in viewerEntries.Values) WindowWork.Run(entry.Dispose);
            WindowWork.Run(() => reviewDesk?.Dispose());
            WindowWork.Run(() => { KeepAskWords(); Save(); });
            WindowWork.Run(store.Dispose);
            WindowWork.Run(CodeLanguageHelper.StopAll);
        };
        // MASON_LIVE_DEMO: the sample project in Ask mode, the message typed and sent as the Send button would.
        liveDemoCode = text => { Navigate("Code"); CaptureProject(); if (session == null) return Task.CompletedTask;
            // MASON_LIVE_DEMO_ACCESS=edits: the run may write files without asking (to see a written frame stay); else Plan.
            if (Environment.GetEnvironmentVariable("MASON_LIVE_DEMO_ACCESS") is "edits") { session.Mode = "build"; session.Permission = CodePermission.WorkspaceEdits; } else session.Mode = "ask"; if (text.Length == 0) return Task.CompletedTask; draft.Text = text; return Send().ContinueWith(_ => LiveTrace.Log("state", state.Text), TaskScheduler.FromCurrentSynchronizationContext()); };
        return page;

        void RenderProjects()
        {
            bool previous=updating;updating=true;
            try{PopulateCodeProjects(sessions,store,session);noProjects.Visibility=store.Projects.Count==0?Visibility.Visible:Visibility.Collapsed;}
            finally{updating=previous;}
            RefreshSidebar();
        }
        void PersistExpansion(CodeProject owner,bool expanded)
        {
            try{store.SetProjectExpanded(owner.Id,expanded);}catch(Exception error){state.Text="Project list save failed · "+error.Message;}
        }
        // Review is the side panel now: "Review" opens the Changes tab beside the thread, "Workbench" closes it.
        void SelectView(CodeWorkspaceView view)
        {
            if (session == null) return;
            if (view == CodeWorkspaceView.Review) OpenPanel("changes");
            else if (panelMode == "changes") ClosePanel();
        }
        async Task SendReview()
        {
            if (session == null || session.ReviewComments.Count == 0) return;
            await Send();
        }
        void RefreshReviewDesk()
        {
            if (session == null) return;
            changesPanel.Refresh(); RenderSurfaceHeader(); RefreshSidebar();
        }
        // The project menu picks projects. Viewer pages open from the session bar, the Live Viewer or the command search;
        // settings sit under Project settings; forking into a worktree is a session action.
        void RefreshProjectMenu()
        {
            projectMenu.Items.Clear();
            foreach(var owner in store.Projects)
            {
                bool worktree=store.SessionsFor(owner.Id).Any(s=>s.Experiment!=null);
                var item=new MenuFlyoutItem{Text=ProjectLabel(owner,store.Projects)+(worktree?"  · worktree":""),Icon=new FontIcon{Glyph=owner==project?"":""}};
                ToolTipService.SetToolTip(item,owner.Workspace);item.Click+=(_,_)=>SelectProject(owner);projectMenu.Items.Add(item);
            }
            if(projectMenu.Items.Count>0)projectMenu.Items.Add(new MenuFlyoutSeparator());
            var add=new MenuFlyoutItem{Text="Add project…",Icon=new FontIcon{Glyph=""}};add.Click+=async(_,_)=>await OpenWorkspace();projectMenu.Items.Add(add);
            if(session!=null){var settingsItem=new MenuFlyoutItem{Text="Project settings…",Icon=new FontIcon{Glyph=""}};settingsItem.Click+=(_,_)=>OpenTab("harness","",true);projectMenu.Items.Add(settingsItem);}
            if (project != null) projectMenu.Items.Add(RemoveProjectItem(project));
        }
        async Task ForkIntoWorktree()
        {
            if(session==null||dialogOpen||RunInTheWay())return;
            var owner=session;var name=new TextBox{PlaceholderText="Task name"};AutomationProperties.SetName(name,"Task name");
            await Form("Create a Git worktree",Stack(CodeNote("Fork the current checkout, including pending file edits, and continue in a sibling worktree."),name),"Create",async()=>
            {
                var slug=name.Text.Trim();
                if(!System.Text.RegularExpressions.Regex.IsMatch(slug,@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,48}\z"))throw new ArgumentException("Use a short task name with letters, digits, hyphens or underscores.");
                var dest=owner.Workspace+"-"+slug;
                var settings=CodeCopySettings.Of(Store.Root,CodeApprovalRules.Home(owner));
                var origin=await CodeExperiment.Fork(owner,dest,"mason/"+slug,CancellationToken.None);
                settings(dest);
                Select(CodeExperiment.Continue(store,owner,dest,origin,slug),store.ProjectForWorkspace(dest));
            });
        }
        MenuFlyoutItem RemoveProjectItem(CodeProject target)
        {
            var item = new MenuFlyoutItem { Text = "Remove project from Mason…" };
            item.Click += async (_, _) => await RemoveProject(target);
            return item;
        }
        async Task RemoveProject(CodeProject target)
        {
            if (dialogOpen) return;
            try
            {
                if (CodeRunInTheWay.Remove(store.SummariesFor(target.Id).Select(s => s.State)) is { } why) { await Notice(RemoveProjectTitle, why); return; }
                var dialog = new ContentDialog
                {
                    XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme,
                    Title = $"Remove {target.Name} from Mason?",
                    Content = Stack(CodeNote(target.Workspace),
                        Text("Your files stay on disk. Add this folder again to restore its sessions and project notes.", 14)),
                    PrimaryButtonText = "Remove from Mason", CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await ShowDialog(dialog) != ContentDialogResult.Primary) return;
                bool current = project?.Id == target.Id;
                if (current) TrySaveCurrent();
                store.RemoveProject(target.Id);
                if (current) Select(store.SelectedSession, store.SelectedProject, selectionSaved: true);
                else RenderProjects();
            }
            catch (Exception error) { await TellAnywhere(RemoveProjectTitle, "Could not remove the project from Mason · " + error.Message); }
            finally { Enable(); }
        }
        void SelectProject(CodeProject owner)=>Select(store.LastSession(owner.Id),owner);
        async void NewProjectSession(CodeProject owner)
        {
            try{if(await TrustFolder(owner.Workspace))Select(NewSession(owner.Workspace),owner);}
            catch(Exception error){await TellAnywhere("New session","Could not start a session · "+error.Message);}
        }
        async Task OpenWorkspace()
        {
            try
            {
                if(await new FolderPicker(AppWindow.Id).PickSingleFolderAsync() is {} folder)await OpenFolder(folder.Path);
            }
            catch (Exception error) { await TellAnywhere("Add project", error.Message); }
        }
        // The question comes first: on Cancel the project isn't added and the session on screen stays.
        async Task OpenFolder(string path)
        {
            try
            {
                if(!await TrustFolder(path))return;
                var owner=store.AddProject(path);
                Select(store.LastSession(owner.Id)??NewSession(owner.Workspace),owner);
            }
            catch (Exception error) { await TellAnywhere("Add project", error.Message); }
        }
        async Task DeleteSession()
        {
            if (session == null || dialogOpen) return;
            var selected = session; sessionTools.Flyout.Hide();
            if (CodeRunInTheWay.Delete(selected.State) is { } why) { Tell(why); return; }
            try
            {
                var content = Stack(Text(selected.Title, 17), CodeNote(selected.Workspace), Text("Deletes this session's conversation, activity, checkpoints and saved change history. Workspace files stay on disk; deleting a session does not undo its edits.", 14));
                var dialog = new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = "Delete coding session?", Content = content, PrimaryButtonText = "Delete session", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
                if (await ShowDialog(dialog) != ContentDialogResult.Primary) return;
                if (session == selected) draftSave.Stop();
                var owner=store.ProjectFor(selected);
                if (!store.Delete(selected.Id)) return;
                if (session != selected) { RenderProjects(); return; } // another one was opened while this was asked
                session = null; // Select normally saves the previous session; never resurrect a deleted journal.
                Select(owner==null?null:store.LastSession(owner.Id),owner);
            }
            catch (Exception error) { state.Text = "Session deletion failed · " + error.Message; }
            finally { Enable(); }
        }
        void RenderFiles() => CodeExplorerPopulate(files, allFiles, fileSearch.Text, session, gitStatus);
        void ShowShell()
        {
            advancedHeader.Text = "Command shell: " + (session == null ? ShellLabel(CodeShellKind.Recommended) : ShellLabel(session.Shell));
            shellPath.Text = session?.Shell == CodeShellKind.Direct || session == null ? "Shell disabled · direct executable routing only" : (session.Shell==CodeShellKind.Recommended?CodeShells.Find(CodeShells.Effective(session)):session.ShellExecutable) ?? "Selected shell is unavailable";
            ToolTipService.SetToolTip(shells, session == null ? "Open a workspace to choose its shell." : CodeShells.Describe(session));
        }
        // Shows the session's effective access on the chip and in the popover, and the Tools count.
        void ShowAccess()
        {
            bool was = updating; updating = true;
            try
            {
                var permission = session == null ? CodePermission.ReadOnly : CodeAccess.EffectivePermission(session);
                var internet = session == null ? CodeNetworkMode.Default : CodeAccess.EffectiveInternet(session);
                foreach (var radio in changeChoices) radio.IsChecked = (CodePermission)radio.Tag == permission;
                internetModes.Select(Math.Max(0, Array.FindIndex(CodeAccess.Internet, c => c.Mode == internet)), false);
                internetDetail.Text = CodeAccess.InternetChoice(internet).Detail;
                accessLabel.Text = session == null ? "Access" : CodeAccess.Label(session);
                changesLabel.Text = session == null ? "Ask before changes" : CodeAccess.Level(session).Name;
                TintLevelChipNow?.Invoke();
                commandsPill.Visibility = session != null && CodeSessionAllows.Commands(session.Id) ? Visibility.Visible : Visibility.Collapsed;
                ToolTipService.SetToolTip(levelChip, session == null ? "What Mason may do" : CodeAccess.Level(session).Detail + " Shift+Tab to switch.");
                accessSubtitle.Text = WorksHere() ? CodeRunInTheWay.Access : "This session · " + (project?.Name ?? (session == null ? "no project" : Path.GetFileName(session.Workspace)));
                ToolTipService.SetToolTip(accessChip, session == null ? "What Mason can touch" : CodeAccess.Change(permission).Detail + " " + CodeAccess.InternetChoice(internet).Detail);
            }
            finally { updating = was; }
            CountTools();
        }
        void CountTools()
        {
            if (session == null) { toolsCount.Text = "0"; return; }
            try { toolsCount.Text = CodeToolRows.CountOn(CodeToolRows.Groups(Store.Root, session)).ToString(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { toolsCount.Text = "?"; }
            AutomationProperties.SetName(toolsChip, "What Mason can use · Tools " + toolsCount.Text);
        }
        // The Tools popover's rows, read again each time it opens so they match the files.
        void RenderTools()
        {
            toolsHost.Children.Clear();
            if (session == null) { toolsSubtitle.Text = "In this project"; return; }
            var owner = session;
            IReadOnlyList<CodeToolGroup> groups;
            try { groups = CodeToolRows.Groups(Store.Root, owner); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { toolsHost.Children.Add(CodeNote(error.Message)); return; }
            int on = CodeToolRows.CountOn(groups);
            toolsSubtitle.Text = WorksHere() ? CodeRunInTheWay.Tools : "In this project · " + on + " on"; toolsCount.Text = on.ToString();
            var filter = toolFilter.Text.Trim();
            foreach (var group in groups)
            {
                var heading = new TextBlock { Text = group.Title, Style = Token("MasonBodyStrong"), Margin = new Thickness(0, toolsHost.Children.Count == 0 ? 0 : 10, 0, 2) };
                toolsHost.Children.Add(heading);
                if (group.Problem != null) toolsHost.Children.Add(CodeNote(group.Problem));
                else if (group.Rows.Count == 0) toolsHost.Children.Add(CodeNote("None yet"));
                foreach (var row in group.Rows.Where(r => filter.Length == 0 || r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || r.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                {
                    var line = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 4, 0, 4) };
                    line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    var words = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
                    words.Children.Add(new TextBlock { Text = row.Name, Style = Token("MasonBody"), TextTrimming = TextTrimming.CharacterEllipsis });
                    if (row.Detail.Length > 0) words.Children.Add(new TextBlock { Text = row.Detail, Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap });
                    line.Children.Add(words);
                    FrameworkElement control;
                    if (row.AlwaysOn) control = Pill("Always on", Tone.Neutral);
                    else
                    {
                        var name = row.Kind switch { CodeToolRowKind.Skill => "Use " + row.Name + " in this project", CodeToolRowKind.Connector => "Enable " + row.Name, _ => "Use " + row.Name };
                        var toggle = new ToggleSwitch { IsOn = row.On && !row.Locked, IsEnabled = !row.Locked && !WorksHere(), OnContent = "", OffContent = "", MinWidth = 0 };
                        AutomationProperties.SetName(toggle, name);
                        toggle.Toggled += (_, _) =>
                        {
                            if (owner != session || toggle.IsOn == row.On) return;
                            try { CodeToolRows.Switch(Store.Root, owner.Workspace, row, toggle.IsOn); }
                            catch (Exception error) { state.Text = error.Message; }
                            DispatcherQueue.Later(RenderTools);
                        };
                        control = toggle;
                    }
                    control.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(control, 1); line.Children.Add(control);
                    AutomationProperties.SetName(line, "Use " + row.Name);
                    toolsHost.Children.Add(line);
                }
            }
            AutomationProperties.SetName(toolsChip, "What Mason can use · Tools " + toolsCount.Text);
        }
        async Task OpenAddTools(MainWindow.AddToolsSection section)
        {
            if (session == null) return;
            await ShowAddTools(session.Workspace, section);
            CountTools();
        }
        // Commands typed in the request box, answered here as a notice: the same core functions as the CLI.
        async Task<bool> BoxCommand(string input)
        {
            if (session == null || !input.StartsWith('/')) return false;
            int space = input.IndexOf(' ');
            string name = (space < 0 ? input : input[..space]).ToLowerInvariant(), rest = space < 0 ? "" : input[(space + 1)..].Trim();
            if (name is not ("/access" or "/tools" or "/network" or "/policy" or "/skills" or "/mcp" or "/bundle" or "/bundles" or "/languages" or "/language" or "/update")) return false;
            void Show(string text, InfoBarSeverity severity = InfoBarSeverity.Informational)
            {
                commandText.Text = text; commandNotice.Severity = severity; commandNotice.Title = input.Length > 60 ? input[..60] + "…" : input; commandNotice.IsOpen = true;
            }
            void Clear() => LeaveBox(draft.Text);
            var owner = session;
            try
            {
                switch (name)
                {
                    case "/access":
                        if (WorksHere() && rest.Length > 0) throw new InvalidOperationException(CodeRunInTheWay.Access);
                        Show(CodeAccess.Command(rest, owner));
                        updating = true; agentMode.SelectedIndex = owner.Mode == "ask" ? 1 : 0; updating = false;
                        ShowShell(); ShowAccess(); Enable(); Save();
                        break;
                    case "/tools":
                    {
                        var request = CodeToolRows.Parse(rest);
                        switch (request.Verb)
                        {
                            case "list": Show(CodeToolRows.Render(CodeToolRows.Groups(Store.Root, owner))); break;
                            case "on" or "off":
                                Show(CodeToolRows.SwitchCommand(Store.Root, owner, request.Target!, request.Verb == "on")); CountTools();
                                break;
                            default:
                                if (request.Target == null) { Show(CodeToolRows.AddList()); break; }
                                Clear();
                                await OpenAddTools(request.Target switch { "connector" => MainWindow.AddToolsSection.Connectors, "extension" => MainWindow.AddToolsSection.Extensions, "language" => MainWindow.AddToolsSection.Languages, _ => MainWindow.AddToolsSection.Skills });
                                return true;
                        }
                        break;
                    }
                    case "/network":
                        if (WorksHere() && rest.Length > 0) throw new InvalidOperationException(CodeRunInTheWay.Internet);
                        Show(CodeNetworkSettings.SessionCommand(rest, owner, Store.Root)); ShowAccess(); Enable(); Save();
                        break;
                    case "/policy": Show(CodeProjectPolicy.Command(rest, Store.Root, owner.Workspace)); CountTools(); break;
                    case "/bundle" or "/bundles": Show(CodeBundles.Command(rest, Store.Root)); CountTools(); break;
                    case "/languages" or "/language":
                        if (rest.StartsWith("install", StringComparison.OrdinalIgnoreCase)) Show("Installing. This can take a few minutes.");
                        Clear();
                        Show(await CodeLanguageServers.Command(rest, new CodeWorkspace(owner.Workspace), Store.Root, CancellationToken.None));
                        return true;
                    case "/update": Clear(); Show(await CodeUpdates.Command(rest, Store.Root, CodeUpdates.CurrentVersion(), zipFolder: ZipCopy ? AppContext.BaseDirectory : null)); ShowUpdateNotice(); return true;
                    case "/skills":
                    {
                        var words = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        var verb = words.FirstOrDefault()?.ToLowerInvariant() ?? "";
                        if (verb == "new") { Clear(); await OpenAddTools(MainWindow.AddToolsSection.Skills); return true; }
                        if (verb is "on" or "off")
                        {
                            if (words.Length < 2) throw new ArgumentException("Use /skills " + verb + " NAME.");
                            CodeSkills.Switch(Store.Root, owner.Workspace, words[1], verb == "on"); Show(words[1] + " is " + verb + " for this project."); CountTools(); break;
                        }
                        if (verb.Length > 0) throw new ArgumentException("Use /skills, /skills new, /skills on NAME or /skills off NAME.");
                        var all = CodeSkills.List(Store.Root, owner.Workspace);
                        Show(all.Count == 0 ? "No skills yet. /skills new makes one in .mason/skills." : string.Join("\n", all.Select(s => s.Name + "  " + s.State + "  " + s.Source + "  " + (s.Hidden ? "Hidden by " + s.ShadowedBy : s.Summary))));
                        break;
                    }
                    case "/mcp":
                    {
                        var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        var verb = words.FirstOrDefault()?.ToLowerInvariant() ?? "";
                        var servers = CodeMcpRegistry.ReadAll(Store.Root);
                        int Index() { int at = words.Length < 2 ? -1 : servers.FindIndex(s => s.Name.Equals(words[1], StringComparison.OrdinalIgnoreCase)); return at >= 0 ? at : throw new ArgumentException("No MCP server named " + words.ElementAtOrDefault(1) + ". /mcp lists them."); }
                        switch (verb)
                        {
                            case "import":
                                Show(CodeMcpNative.ImportProject(owner.Workspace, Store.Root)); CountTools(); break;
                            case "" or "list":
                            {
                                // A project's .mcp.json is offered for import (docs/design/harness-parity.md §11).
                                var importable = CodeMcpNative.Importable(owner.Workspace, Store.Root);
                                var hint = importable.Count == 0 ? "" : "This project's .mcp.json lists " + string.Join(", ", importable) + ". Type /mcp import to register them.";
                                Show((servers.Count == 0 ? "No MCP servers. /mcp add opens Add tools on Connectors." : string.Join("\n", servers.Select(s => s.Name + "  " + s.Transport + (s.Enabled ? "" : "  off") + "\n  " + (s.Tools.Length == 0 ? "no tools allowed yet" : "may call: " + string.Join(", ", s.Tools)) + (s.Env is { Count: > 0 } ? "\n  environment: " + string.Join(", ", s.Env.Keys) : "")))) + (hint.Length == 0 ? "" : "\n" + hint));
                                break;
                            }
                            case "on" or "off":
                            {
                                int at = Index(); servers[at] = servers[at] with { Enabled = verb == "on" }; CodeMcpRegistry.Save(Store.Root, servers);
                                Show(servers[at].Name + " is " + verb + "."); CountTools(); break;
                            }
                            case "remove":
                            {
                                int at = Index(); var removed = servers[at]; servers.RemoveAt(at); CodeMcpRegistry.Save(Store.Root, servers);
                                Show("Removed " + removed.Name + "."); CountTools(); break;
                            }
                            default:
                                // add, tools and allow need choices: the Connectors form finds a server's tools and sets its allow-list.
                                Clear(); await OpenAddTools(MainWindow.AddToolsSection.Connectors);
                                return true;
                        }
                        break;
                    }
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                Show(error.Message, InfoBarSeverity.Error);
                return true;
            }
            Clear();
            return true;
        }
        async Task RefreshWorkspaceFiles(CodeSession owner, bool force = false)
        {
            int revision = owner.Activities.Count(a => a.State == "Completed" && a.Tool is "write_file" or "create_file" or "create_directory" or "edit_file" or "replace_file" or "apply_edits" or "run_command" or "run_shell");
            if (!force && fileRefreshOwner == owner && fileRefreshRevision == revision) return;
            fileRefreshOwner = owner; fileRefreshRevision = revision;
            int sequence = ++fileRefreshSequence, generation = fileGeneration;
            try
            {
                var listing = await Task.Run(() => new CodeWorkspace(owner.Workspace).Files(".", 1000));
                if (owner != session || sequence != fileRefreshSequence || generation != fileGeneration) return;
                allFiles = listing.Files; RenderFiles();
                fileState.Text = $"{allFiles.Length} files" + (listing.Truncated ? " · bounded listing" : "");
            }
            catch (Exception error) { if (owner == session && sequence == fileRefreshSequence) { fileRefreshRevision = -1; fileState.Text = "Refresh failed · " + error.Message; } }
        }
        async Task RefreshGit(CodeSession owner)
        {
            var observed = await CodeGit.Inspect(owner.Workspace, CancellationToken.None);
            if (owner != session) return;
            gitStatus = observed; branch.Content = observed.Branch=="Folder workspace"?"Repository":observed.Branch; ToolTipService.SetToolTip(branch, observed.Detail); folderPath.Text = project == null ? "" : observed.Branch == "Folder workspace" ? project.Name : project.Name + " · " + observed.Branch;
            RefreshSessionChips(owner);
            footerText.Text = (project?.Name??Path.GetFileName(owner.Workspace))+" · "+observed.Branch + (owner.SaveWarning == null ? " · Session saved locally" : " · Session not saved"); RenderFiles();
        }
        void RefreshSessionChips(CodeSession owner)
        {
            bool wide = page.ActualWidth >= 900;
            deliveryChip.Visibility = owner.Delivery?.Url != null && wide ? Visibility.Visible : Visibility.Collapsed;
            // B4: the chip opens the Background panel; it shows while the project has background runs.
            int running = 0, waiting = 0, all = 0;
            try
            {
                var tasks = new LocalTasks(Store.Root); var runs = CodeBackground.List(tasks, CodeStore.Home(owner)); all = runs.Length;
                foreach (var id in runs) { var word = CodeBackground.State(tasks.Status(id)); if (word == CodeBackground.NeedsOk) waiting++; else if (word is CodeBackground.Running or CodeBackground.WaitingForGpu) running++; }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { }
            tasksChip.Content = waiting > 0 ? waiting + " needs your OK" : running > 0 ? running + " background" : "Background";
            tasksChip.Visibility = all > 0 && wide ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(tasksChip, (running == 1 ? "1 background run running" : running + " background runs running") + (waiting > 0 ? " · " + waiting + " need your OK" : ""));
        }
        IEnumerable<TitleHit> WorkspaceSearch()
        {
            TitleHit Command(string name, Action run) => new("\uE756", name, "Command", () => { Navigate("Code"); run(); });
            yield return Command("Toggle projects panel", ToggleWorkspace);
            if (project is {} owner)
            {
                yield return Command("New session in " + ProjectLabel(owner, store.Projects), () => NewProjectSession(owner));
                yield return Command("Remove project from Mason · " + ProjectLabel(owner, store.Projects), async () => await RemoveProject(owner));
            }
            if (session == null) yield break;
            IReadOnlyList<CodeDefinition> custom = [];
            try { custom = CodeCustomization.Commands(store.SettingsRoot, session.Workspace); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (var command in custom)
                yield return new TitleHit("\uE756", "/" + command.Name + (command.Description.Length > 0 ? " · " + command.Description : ""), "Custom command", () => { Navigate("Code"); PutInBox(draft, "/" + command.Name + " ", custom.Select(c => "/" + c.Name + " ")); });
            foreach (var view in CodeViews)
                yield return Command(view + " view", () => SelectView(view));
            yield return Command("Notes", () => notesTray.Open());
            yield return Command("Review session changes", () => OpenTab("changes", "", true));
            yield return Command("View context checkpoints", () => OpenTab("context", "", true));
            yield return Command("Plan & repository map", () => OpenTab("plan", "", true));
            yield return Command("Repository status", () => OpenTab("git", "", true));
            yield return Command("Commit & open pull request", () => OpenTab("delivery", "", true));
            yield return Command("Background tasks", () => OpenTab("tasks", "", true));
            yield return Command("Project settings", () => OpenTab("harness", "", true));
            yield return Command("Fork session into a worktree", () => _ = ForkIntoWorktree());
            yield return Command("Open website", async () => await OpenWebsite());
            if (session.Tabs.Count > 0) yield return Command("Toggle task viewer", ToggleViewer);
            yield return Command("Delete selected session", async () => await DeleteSession());
            if (session.Messages.Count > 0) yield return Command("Compact context now", async () => await CompactContext());
            foreach (var path in allFiles)
                yield return new TitleHit("\uE8A5", path, "File", () => { Navigate("Code"); OpenTab("file", path, true); });
        }
        bool TrySaveCurrent()
        {
            if (session == null) return true;
            try { store.Save(session); return true; }
            catch (Exception error)
            {
                session.SaveWarning = "Session save failed · " + error.Message;
                state.Text = session.SaveWarning;
                footerText.Text = "Session not saved";
                return false;
            }
        }
        void Save()=>TrySaveCurrent();
        // A session the app starts can change files after asking, as on macOS and Linux; "Look only" is a choice under Access, never the default.
        CodeSession NewSession(string workspace) { var created = store.New(workspace); created.Permission = CodePermission.ReviewEdits; store.Save(created); return created; }
        async void Select(CodeSession? selected,CodeProject? selectedProject=null,bool selectionSaved=false)
        {
            // Nothing depends on saving the session that is left: it stays as it is while Mason runs, with its warning, and
            // its next save tries again (docs/design/review-fixes.md §25).
            draftSave.Stop();KeepAskWords();if(!selectionSaved)TrySaveCurrent();
            var owner=selected==null?selectedProject??store.SelectedProject:store.ProjectFor(selected);
            // Each part is drawn by itself: what one of them can't read never keeps the session that was clicked from showing,
            // and neither does a project list that can't be saved.
            string? unread = selectionSaved || owner == null ? null : store.Remember(owner.Id, selected?.Id); void Draw(params Action[] parts) { var said = WindowWork.Draw(parts); unread ??= said; }
            Draw(() => { foreach (var entry in viewerEntries.Values) entry.Dispose(); }, () => reviewDesk?.Dispose());
            viewerEntries.Clear(); reviewDesk = null; reviewHost.Content = null;
            session = selected;project=owner; updating = true; pendingTranscriptTail = true; followTail = true;
            try
            {
                Draw(notesTray.Close, notesTray.RefreshCount, RenderProjects);
                title.Text = selected?.Title ?? project?.Name??"A project for your code"; draft.Text = selected == null ? "" : held.Box(selected.Id, selected.Draft); ShowHold();
                folderLabel.Text=project?.Name??"Choose project";folderPath.Text=project?.Name??"";ToolTipService.SetToolTip(folderPath,project?.Workspace);ToolTipService.SetToolTip(projectSwitcher,project?.Workspace??"Add or switch a coding project");
                fileProject.Text=project?.Name??"No project selected";ToolTipService.SetToolTip(fileProject,project?.Workspace??"");fileState.Text="";
                shells.SelectedIndex = Array.IndexOf(shellKinds, selected?.Shell ?? CodeShellKind.Recommended); Draw(ShowShell, ShowAccess); commandNotice.IsOpen = clickNotice.IsOpen = false; SidebarTab(selected?.SidebarFiles==true);
                agentMode.SelectedIndex = selected?.Mode == "ask" ? 1 : 0;
                forcedPanel = null; panelMode = null;
                pinned.IsChecked = selected?.ViewerPinned == true; state.Text = selected == null ? "" : untold.Remove(selected.Id, out var told) ? told : selected.Detail is { Length: > 0 } detail ? detail : "Ready · describe the work";
                footerText.Text=project==null?"Sessions stay on this computer":project.Name+" · Sessions stay on this computer";
                allFiles = []; gitStatus = null; variantsAskFor = null; Draw(() => context.Text = ContextCaption(selected), ContextLabel, RenderFiles);
            }
            finally { updating = false; }
            Draw(() => WatchDesign(selected), () => designPanel.Show(selected), () => AdoptModel(selected?.Model), RenderReferences, ShowQuestion, () => ShowAsk(CodeAskCause.Arrived), RenderTranscript, RenderTabs, Arrange, Enable, RefreshReviewDesk);
            if (unread != null) state.Text = unread;
            if (selected?.Live != null) StartFrameTick(); // it is working: its live rows and clock go on
            DispatcherQueue.Later(RestoreTranscriptTail);
            int generation = ++fileGeneration;
            if (selected != null)
            {
                fileSkeleton.Visibility = Visibility.Visible;
                try
                {
                    var listing = await Task.Run(() => new CodeWorkspace(selected.Workspace).Files(".", 1000));
                    if (generation != fileGeneration || selected != session) return;
                    fileSkeleton.Visibility = Visibility.Collapsed;
                    allFiles = listing.Files; RenderFiles();
                    fileState.Text = $"{allFiles.Length} files" + (listing.Truncated ? " · bounded listing" : "");
                    await RefreshGit(selected);
                }
                catch (Exception error) { if (selected == session) state.Text = error.Message; }
                finally { if (generation == fileGeneration) fileSkeleton.Visibility = Visibility.Collapsed; }
            }
            else fileSkeleton.Visibility = Visibility.Collapsed;
        }
        // design-tools.md §4.7: one watcher on the shown session's project; its event and the engine's are the same one.
        void WatchDesign(CodeSession? next)
        {
            var workspace = next?.Workspace;
            if (designWatcher != null && workspace != null && string.Equals(designWatcher.Workspace, Path.GetFullPath(workspace), StringComparison.OrdinalIgnoreCase)) return;
            designWatcher?.Dispose(); designWatcher = null;
            if (workspace == null || !Directory.Exists(workspace)) return;
            try { designWatcher = new DesignWatcher(workspace); }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        }
        // Every view of the design state follows the one event: the tab redraws, the cards and the tab count update, and a
        // run that writes a frame opens the Design tab on it (as Changes opens for edits).
        // Subscribed from ListenToDesign() before the page is returned: a statement here, after `return page;`, never ran,
        // so nothing in the app followed the design event (the tab did not open or redraw while Mason wrote).
        void ListenToDesign() => CodeDesign.Changed += (workspace, paths) => DispatcherQueue.Later(() =>
        {
            if (session == null || !string.Equals(Path.GetFullPath(session.Workspace), workspace, StringComparison.OrdinalIgnoreCase)) return;            bool hadTab = designTab.Visibility == Visibility.Visible;
            designPanel.Reload(paths);
            bool running = session.State is "Running" or "Awaiting review";
            var folder = CodeDesign.FolderOf(session.Workspace) ?? CodeDesign.Folder;
            var written = paths.Select(CodeDesign.Normalize).Where(p => CodeDesign.IsFrame(p, folder)).ToArray();
            // design-live.md §0: the first streamed bytes of a frame open the Design tab beside the thread, even if the
            // panel was closed earlier, but once per request: closed again, it stays closed until the next request.
            if (running && written.Length > 0 && !pendingApprovals.ContainsKey(session.Id) && (designPanel.State?.Drawing.Count > 0 || written.Any(p => designPanel.State?.Frame(p) != null)))
            {
                var frame = written.FirstOrDefault(p => designPanel.State?.Drawing.ContainsKey(p) == true) ?? written[0];
                var owner = session.HelperParent ?? session;
                int request = owner.Turns.Count(t => t.Role == "user");
                // A review comment being typed is not covered: the tab opens once it is done.
                if (!(panelMode == "changes" && changesPanel.Commenting()) && CodeDesign.Live(owner.Id).OpenForDrawing(request) && panelMode != "design") OpenPanel("design");
                // Parity: one frame written alone is focused; while a run draws several, the canvas shows all of them.
                var requestFrames = (owner.Turns.LastOrDefault(t => t.Role == "user")?.Edits.Select(e => CodeDesign.Normalize(e.Path)) ?? [])
                    .Concat(designPanel.State?.Drawing.Keys ?? []).Where(p => CodeDesign.IsFrame(p, folder)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (panelMode == "design" && designPanel.State?.Variants.Count is null or 0)
                {
                    if (requestFrames.Length == 1 && designPanel.Focused() != frame && designPanel.State?.Drawing.ContainsKey(frame) == true) designPanel.Focus(frame);
                    else if (requestFrames.Length > 1 && designPanel.Focused() is { } focused && requestFrames.Contains(focused, StringComparer.OrdinalIgnoreCase)) designPanel.Focus(null);
                }
            }
            if (paths.Contains(CodeDesign.LivePath)) RenderReferences();
            if (!running) RenderTranscript();
            RenderSurfaceHeader();
            if (!hadTab && designTab.Visibility == Visibility.Visible) Arrange();
        });
        void AttachEvidence(CodeSession owner, DeveloperEvidence item)
        {
            if (owner != session || WorksHere()) throw new InvalidOperationException("Return to the idle session before attaching evidence.");
            if (owner.Evidence.Count >= 4) throw new InvalidOperationException("Send or remove an attachment first.");
            owner.Evidence.Add(item);
            try { store.Save(owner); } catch { owner.Evidence.Remove(item); throw; }
            RenderReferences();
        }
        void RenderReferences()
        {
            SetReviewMenu(reviewButton, session, RenderReferences);
            reviewDesk?.Refresh();
            // The "N comments attached" pill stays first; the row hides when it holds nothing.
            // In the one-line box the pill rides beside the message instead, and the row stays hidden.
            references.Children.Clear(); if (!compactComposer) references.Children.Add(reviewButton);
            void ShowRow() => referencesRow.Visibility = !compactComposer && references.Children.Any(c => c.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
            if (session == null) { ShowRow(); return; }
            foreach (var item in session.Evidence.ToArray())
            {
                var chip = Button(item.Label + " ×", (_, _) => {
                    if (WorksHere() && RunInTheWay()) return;
                    session.Evidence.Remove(item); RenderReferences(); Save();
                });
                ToolTipService.SetToolTip(chip, item.Kind + "\n" + item.Details);
                references.Children.Add(chip);
            }
            foreach (var path in session.References.ToArray())
            {
                var button = Button("@" + Path.GetFileName(path) + " ×", (_, _) => { if (WorksHere() && RunInTheWay()) return; session.References.Remove(path); RenderReferences(); Save(); });
                button.FontSize = 12; button.Padding = new Thickness(6, 3, 6, 3); ToolTipService.SetToolTip(button, path + " · Remove reference"); references.Children.Add(button);
            }
            // design-tools.md §4.2: the comments on frames are one chip; removing it removes the pins.
            if (session.DesignComments.Count > 0)
            {
                var owner = session;
                var chip = Button(CodeDesign.Words.Chip(owner.DesignComments), (_, _) =>
                {
                    if (WorksHere() && RunInTheWay()) return;
                    owner.DesignComments.Clear(); Save(); designPanel.Reload(null); RenderReferences();
                });
                chip.FontSize = 12; chip.Padding = new Thickness(6, 3, 6, 3);
                ToolTipService.SetToolTip(chip, string.Join("\n", owner.DesignComments.Select(c => c.Line)) + "\nRemove the comments");
                AutomationProperties.SetName(chip, CodeDesign.Words.Chip(owner.DesignComments).TrimEnd('×', ' ') + ". Remove the comments");
                references.Children.Add(chip);
                draft.PlaceholderText = CodeDesign.Words.ChipPlaceholder;
            }
            else if (draft.PlaceholderText == CodeDesign.Words.ChipPlaceholder) draft.PlaceholderText = compactComposer ? "Ask for a change…" : "Ask for a change, or @ a file";
            // design-live.md §7: the marks drawn on a frame go with the next message; the chip removes them.
            foreach (var frame in CodeDesign.Live(session.Id).Marks().Keys)
            {
                var owner = session; var marked = frame;
                var chip = Button(CodeDesign.Words.DrawingChip(frame), (_, _) =>
                {
                    if (WorksHere() && RunInTheWay()) return;
                    var live = CodeDesign.Live(owner.Id); live.SetMarks(marked, []); CodeDesign.RaiseLive(owner.Workspace);
                });
                chip.FontSize = 12; chip.Padding = new Thickness(6, 3, 6, 3);
                ToolTipService.SetToolTip(chip, CodeDesign.Words.MarkCount(CodeDesign.Live(session.Id).Marks()[frame].Count) + " · Remove the drawing");
                AutomationProperties.SetName(chip, CodeDesign.Words.DrawingChip(frame).TrimEnd('×', ' ') + ". Remove the drawing");
                references.Children.Add(chip);
            }
            ShowRow();
        }
        // The request box sits in the thread's foot, or in the middle of the new session screen while a session is empty.
        void PlaceComposer(ContentControl? slot)
        {
            if (slot == null)
            {
                if (transcriptBody.Children.Contains(composer)) return;
                if (homeSlot != null) homeSlot.Content = null;
                homeSlot = null; Grid.SetRow(composer, 3); transcriptBody.Children.Insert(Math.Max(0, transcriptBody.Children.IndexOf(notesTray.Tab)), composer);
                return;
            }
            if (transcriptBody.Children.Contains(composer)) transcriptBody.Children.Remove(composer);
            else if (homeSlot != null && homeSlot != slot) homeSlot.Content = null;
            homeSlot = slot; slot.Content = composer;
        }
        FrameworkElement ProjectChip(CodeProject owner)
        {
            var chevron = MotifIcon(Fluent.Motif.ChevronDown, 10); chevron.VerticalAlignment = VerticalAlignment.Center;
            var chip = new Button { Content = Row(Glyph("", 13), new TextBlock { Text = owner.Name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }, chevron), Style = Token("MasonQuietButton"), Flyout = projectMenu, Height = 28, Padding = new Thickness(8, 0, 8, 0) };
            ((StackPanel)chip.Content).Spacing = 6;
            AutomationProperties.SetName(chip, "Project: " + owner.Name + ". Choose another project");
            ToolTipService.SetToolTip(chip, owner.Workspace);
            return chip;
        }
        // asks.md §1–§2: while the session waits on a question with answers, or on access, the answers take the message box's
        // place, unless it is in use: then a line over it says so (CodeAskPlace). Picking sends the answer as the next
        // message; access answers set the level first.
        void ShowAsk(CodeAskCause cause = CodeAskCause.Redraw)
        {
            if (askHost == null || composerBox == null) return;
            var ask = session?.Ask;
            // An answer that waits for the model has been given: the box is back, with the line that says it waits. While a
            // run works, here or in another session, no answer could be sent.
            bool waits = CodeAsks.HasPanel(ask) && !ReferenceEquals(ask, askClosed) && session!.State is not ("Running" or "Awaiting review") && !held.In(session.Id);
            // The variants ask (design-tools.md §4.5) uses the same place on the message box.
            object? asked = session == null || codeOperation != null ? null : (object?)variantsAskFor ?? (waits ? ask : null);
            var (look, keyboard) = askPlace.Show(asked, draft.Text.Trim().Length > 0, KeyboardAt(), cause);
            if (look == CodeAskLook.Line) askText.Text = asked is string shown ? CodeDesign.Words.HowMany(Path.GetFileName(shown)) : CodeAskPlace.Waiting(session!.Title);
            askLine.Visibility = look == CodeAskLook.Line ? Visibility.Visible : Visibility.Collapsed;
            if (look != CodeAskLook.Answers)
            {
                bool had = askHost.Content != null && root.XamlRoot != null && FocusManager.GetFocusedElement(root.XamlRoot) is DependencyObject at && Inside(at, askHost);
                askHost.Content = null; askHost.Tag = null; askHost.Visibility = Visibility.Collapsed; composerBox.Visibility = Visibility.Visible;
                KeepAskWords();
                if (had) { draft.Focus(FocusState.Programmatic); draft.SelectionStart = draft.Text.Length; }
                return;
            }
            if (!Equals(askHost.Tag, asked))
            {
                var owner = session!; askHost.Tag = asked; askWords = "";
                void Close() { if (asked is string) variantsAskFor = null; else askClosed = ask; ShowAsk(); draft.Focus(FocusState.Programmatic); }
                // What is typed stays in the field when the message could not go.
                async Task Answer(string text) { var words = askWords; askWords = ""; await Send(new(owner.Id, text)); if (Equals(askHost.Tag, asked)) askWords = words; }
                askHost.Content = asked is string frame
                    ? VariantsAskPanel(frame, keyboard, (count, direction) =>
                    {
                        variantsAskFor = null; ShowAsk();
                        if (owner != session || codeOperation != null) return;
                        _ = Send(new(owner.Id, "", Work: (engine, active, token) => engine.Variants(active, frame, count, direction, token)));
                    }, Close)
                    : AskPanel(ask!, keyboard, words => askWords = words,
                        answer =>
                        {
                            if (owner != session || codeOperation != null) return;
                            if (answer.Level is { } level) ChooseLevel(owner, level);
                            _ = Answer(answer.Message);
                        },
                        text => { if (owner == session && codeOperation == null) _ = Answer(text); },
                        Close);
            }
            askHost.Visibility = Visibility.Visible; composerBox.Visibility = Visibility.Collapsed;
        }
        // What was typed in the answers' own field and not sent is in the message box when they go.
        void KeepAskWords()
        {
            var words = askWords.Trim(); askWords = "";
            if (words.Length == 0 || session == null) return;
            string typed = Typed(draft).TrimEnd();
            updating = true; draft.Text = typed.Length == 0 ? words : typed + "\n" + words; updating = false;
            session.Draft = held.Draft(session.Id, Typed(draft));
        }
        // The box is left, or a menu closed: the question that waits may take its place. A moment later, so that nothing moves
        // away under the click that left it.
        async void AskSoon()
        {
            if (askSoon || askLine.Visibility != Visibility.Visible) return;
            askSoon = true;
            try { await Task.Delay(250); if (askLine.Visibility == Visibility.Visible) ShowAsk(); }
            finally { askSoon = false; }
        }
        // Where the keyboard is. The line over the box belongs to it.
        CodeKeyboard KeyboardAt()
        {
            if (root.XamlRoot == null || FocusManager.GetFocusedElement(root.XamlRoot) is not DependencyObject at) return CodeKeyboard.Elsewhere;
            if (!Inside(at, root)) return CodeKeyboard.Menu;
            if (Inside(at, composerBox) || Inside(at, askLine)) return CodeKeyboard.MessageBox;
            return at is TextBox or RichEditBox or PasswordBox or WebView2 ? CodeKeyboard.OtherField : CodeKeyboard.Elsewhere;
        }
        void RenderTranscript()
        {
            // The composer cannot be used until a session exists. Give the empty
            // project state the space instead of showing a disabled input panel.
            composer.Visibility = session == null ? Visibility.Collapsed : Visibility.Visible;
            ShowAsk();
            sessionHeader.Visibility = session == null || session.Turns.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            ShowMood(); UpdateStatusRow();
            // Another session's thread is not to be seen under this one's name, whatever happens below.
            if (shownSession != session) transcript.Children.Clear();
            // The thread is reconciled, never cleared (live-runs.md): kept views stay, only what changed is replaced.
            var desired = new List<UIElement>(); emptyHost = null; resultActions = null;
            if (session == null || session.Turns.Count == 0)
            {
                if (session != null)
                {
                    // The new session screen (thread-first.md §2): the pose, the question, the request box and three suggestions.
                    var slot = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
                    var screen = NewSessionScreen(project?.Name ?? "this project", session.Workspace, slot,
                        prompt => PutInBox(draft, prompt, CodeStarters.For(session.Workspace).Append(CodeDesign.Words.StartText)));
                    // Board 3: the project picker chip sits at the left of the request box's control row.
                    composerProject.Content = project != null ? ProjectChip(project) : null;
                    PlaceComposer(slot);
                    emptyHost = screen;
                    welcomeArt.Visibility = Visibility.Collapsed;
                }
                else
                {
                    PlaceComposer(null); composerProject.Content = null;
                    emptyHost = project != null ? CodeProjectIntro(project, () => NewProjectSession(project), OpenWorkspace) : CodeOnboarding(OpenWorkspace);
                    welcomeArt.Visibility = Visibility.Visible;
                }
                // Centre the intro in the space the transcript would otherwise fill.
                FitWelcome(emptyHost, transcriptScroll.ActualHeight - 60);
                desired.Add(emptyHost); SyncChildren(transcript, desired); liveTurn = null; liveSource = null;
                shownSession = session; shownTurns = 0; shownLive = false; turnViews.Clear();
                return;
            }
            PlaceComposer(null); composerProject.Content = null;
            welcomeArt.Visibility = Visibility.Collapsed;
            // The engine refreshes this transcript many times a second while it works. Message containers are kept
            // between refreshes, so a message only animates in when it is new to this session's view, and streaming
            // only replaces the text inside the live message (its container, and its entrance, stay put).
            bool animateNew = shownSession == session;
            if (!animateNew) { turnViews.Clear(); resultCards.Clear(); designCards.Clear(); noteViews.Clear(); reasoningViews.Clear(); steerViews.Clear(); workedViews.Clear(); workedOpen.Clear(); liveTurn = null; liveSource = null; }
            var keptViews = new Dictionary<int, (string Key, UIElement View)>();
            string previousRole = ""; bool activityShown = false; int segmentStart = 0, segmentEnd = session.Activities.Count;
            CodeTurn? requestTurn = null;
            var latestRequest = session.Turns.LastOrDefault(t => t.Role == "user");
            string changesMode = CodeChangesSettings.ModeOf(session, store.SettingsRoot);
            // One result card per run (thread-first.md §2, §4), after the run's reply. The latest run's card carries actions.
            void AddResultCard()
            {
                if (requestTurn == null) return;
                var request = requestTurn; var owner = session;
                bool latest = request == latestRequest;
                bool running = latest && owner.State is "Running" or "Awaiting review";
                if (running) return;
                if (request.CommandSummary.Length > 0)
                    desired.Add(new TextBlock { Text = request.CommandSummary, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
                var paths = request.Edits.Select(e => e.Path.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var runChanges = owner.Changes.Where(c => !c.Restored && paths.Contains(c.Path.Replace('\\', '/'))).ToList();
                // design-tools.md §9.3: a run that drew frames ends with "Drew N frames"; one that made the design system with
                // its card. Ready to review follows only when the run also changed files outside design/.
                if (designPanel.State is { } design && design.Workspace == owner.Workspace)
                {
                    var drawn = CodeDesign.Drawn(design, request);
                    bool system = CodeDesign.MadeSystem(request) && design.System != null;
                    // design-live.md §4: a system read from the project waits for review: "Design system to review".
                    var proposal = latest && request.Text.TrimStart().StartsWith(CodeDesign.Words.ReadRequest, StringComparison.OrdinalIgnoreCase) ? design.Proposal : null;
                    if (drawn.Count > 0 || system || proposal != null)
                    {
                        string designKey = string.Join(",", drawn.Select(f => f.Path + f.Size + design.CheckOf(f.Path)?.Caption)) + "|" + (system ? design.System!.Name + string.Join(",", design.Tokens.Select(t => t.Value)) : "") + (latest ? "|latest" : "")
                            + (proposal != null ? "|review" + proposal.Items.Count + "/" + proposal.Items.Count(i => i.Kept) : "");
                        if (!designCards.TryGetValue(request, out var designCard) || designCard.Key != designKey)
                        {
                            var stack = new StackPanel { Spacing = 8 };
                            if (system) stack.Children.Add(DesignSystemCard(design.System!, design.Tokens, () => { if (owner == session) OpenTab("file", design.System!.DesignMd ?? "design/DESIGN.md", true); }));
                            if (proposal != null) stack.Children.Add(DesignReviewCard(proposal, () => { if (owner != session) return; OpenPanel("design"); designPanel.OpenReview(); }));
                            if (drawn.Count > 0) stack.Children.Add(DesignFramesCard(drawn, design.System, frame => { if (owner != session) return; OpenPanel("design"); designPanel.Focus(frame); }, design.Checks));
                            designCards[request] = designCard = (designKey, stack);
                        }
                        desired.Add(designCard.View);
                        runChanges = runChanges.Where(c => !CodeDesign.InDesign(c.Path)).ToList();
                    }
                }
                var size = CodeChangeDecisions.Size(owner, runChanges);
                bool keep = changesMode == CodeChangesSettings.Keep || (runChanges.Count > 0 && runChanges.All(c => c.Decision == CodeChangeDecisions.Kept));
                // asks.md §3: a run that changed no files ends with its reply alone.
                if (size.Files == 0) return;
                int requestEnd = owner.Turns.SkipWhile(t => t != request).Skip(1).FirstOrDefault(t => t.Role == "user")?.FirstActivity ?? owner.Activities.Count;
                var result = CodeRunResult.ResultFor(false, keep, size, CodeRunResult.Page(owner, request.FirstActivity, requestEnd));
                string key = (latest ? "latest|" : "") + result.Outcome + "|" + CodeRunResult.Text(result) + "|" + result.Page + "|" + CodeChangeDecisions.ToGo(owner) + "|" + string.Join(",", runChanges.Select(c => c.Path + c.AfterHash));
                if (!resultCards.TryGetValue(request, out var cached) || cached.Key != key)
                {
                    Func<string, Task>? act = latest ? name => CardAction(owner, request, name) : null;
                    var card = ResultCard(result, act,
                        runChanges.Select(c => { var s = CodeChangeDecisions.Size(owner, [c]); return (c.Path.Replace('\\', '/'), s.Added, s.Removed); }).ToList(),
                        // rich-replies.md §7: a page opens in Preview, any other file in the file viewer.
                        path => { if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)) OpenPreview("site:" + path); else OpenTab("file", path, true); },
                        () => OpenPanel("changes"));
                    resultCards[request] = cached = (key, card);
                }
                desired.Add(cached.View);
            }
            // While a run works, its replies, tools and checks are the live turn's rows; the thread above it is not touched.
            bool running = session.State is "Running" or "Awaiting review";
            var liveNow = running ? session.Live : null;
            if (liveNow != null && (liveTurn == null || liveSource != liveNow))
            {
                liveTurn = new LiveTurnView(markdown => CodeMarkdown(markdown, a => OpenTextArtifact(a)), LiveDetail, () => preferences.FullStepDetails,
                    frame => designThumbs?.Invoke(frame) ?? new Border(), frame => { OpenPanel("design"); designPanel.Focus(frame); });
                liveSource = liveNow;
            }
            int liveFrom = liveNow?.FirstTurn ?? int.MaxValue;
            int compactionScan = 0, steerShownFrom = 0;
            for (int index = 0; index < session.Turns.Count; index++)
            {
                var turn = session.Turns[index];
                if (index >= liveFrom && turn.Role == "assistant") continue;
                // small-model-harness.md §6: a compaction happens just before the step it made room for, as one muted line.
                if (turn.Role == "assistant")
                {
                    for (int a = compactionScan; a < Math.Min(turn.FirstActivity, session.Activities.Count); a++)
                        if (CodeCompactionLine.For(session.Activities[a]) is { } compacted)
                        {
                            var activityId = session.Activities[a].Id;
                            if (!compactionViews.TryGetValue(activityId, out var compactedView)) compactionViews[activityId] = compactedView = CodeNote(compacted, 11);
                            desired.Add(compactedView);
                        }
                    compactionScan = Math.Max(compactionScan, turn.FirstActivity);
                }
                // run-fixes.md §2: a message the user sent during the run shows where the model was given it.
                if (turn.Role == "assistant" && requestTurn?.Steering is { Count: > 0 } steering && !(liveNow != null && index >= liveFrom))
                    for (int s = 0; s < steering.Count; s++)
                    {
                        int at = requestTurn.SteeringAt is { } given && s < given.Count ? given[s] : int.MaxValue;
                        if (at > index || at < steerShownFrom) continue;
                        string steerKey = requestTurn.Id + "|" + s;
                        if (!steerViews.TryGetValue(steerKey, out var steerView)) steerViews[steerKey] = steerView = GivenSteer(steering[s]);
                        desired.Add(steerView);
                    }
                if (turn.Role == "assistant") steerShownFrom = index + 1;
                // The thinking stays in the conversation, folded, above the reply it led to (even a reply with no words).
                if (turn.Role == "assistant" && turn.Reasoning.Length > 0)
                {
                    if (!reasoningViews.TryGetValue(turn, out var thought) || thought.Key != turn.Reasoning)
                    {
                        var (thinking, show) = ReasoningView(); show(CodeReasoning.Header(false, turn.ThoughtSeconds), turn.Reasoning);
                        reasoningViews[turn] = thought = (turn.Reasoning, thinking);
                    }
                    desired.Add(thought.View);
                }
                if (turn.Role == "user") { AddResultCard(); requestTurn = turn; activityShown = false; segmentStart = turn.FirstActivity; segmentEnd = session.Turns.Skip(index + 1).FirstOrDefault(t => t.Role == "user")?.FirstActivity ?? session.Activities.Count; }
                // The card says what the engine's closing status line used to say, so that line is not repeated as a reply.
                if (turn.Text.Length == 0 || (turn.Role == "assistant" &&
                    System.Text.RegularExpressions.Regex.IsMatch(turn.Text, @"^(Checking the requested features\.|Completed · \d+ feature checks? passed · \d+ files? changed|\d+ feature checks? passed\. .*|\d+ tests? fails?\.|(Ready to review|Kept \d+ files?|Couldn't check this one|\d+ checks? failed|Nothing changed)(\s*·.*)?)$", System.Text.RegularExpressions.RegexOptions.Singleline))) continue;
                // Keep the opening intent; repeated file-read narration remains in activity/history.
                if (turn.Role == "assistant" && activityShown && turn.ActivityCount == 1 && turn.FirstActivity < session.Activities.Count && session.Activities[turn.FirstActivity].Tool is "read_file" or "read_lines" or "list_files" or "search_files" or "search_text") continue;
                string viewKey = turn.Role + "|" + turn.Text;
                if (!turnViews.TryGetValue(index, out var view) || view.Key != viewKey)
                {
                    // The request is a right-aligned bubble; the reply is plain text in the column.
                    FrameworkElement container;
                    if (turn.Role == "user")
                    {
                        var request = turn;
                        container = RequestWithActions(turn.Text,
                            copy: () => Copied.Text(request.Text.ReplaceLineEndings("\n"), () => state.Text = "Copied your message."),
                            edit: () => PutInBox(draft, request.Text),
                            rewind: () => _ = RewindTo(request),
                            running: () => codeOperation != null || session?.State is "Running" or "Awaiting review");
                        container.HorizontalAlignment = HorizontalAlignment.Right;
                    }
                    // A reply that streamed in the live turn keeps its view: the finished thread does not re-render it.
                    else container = liveNow == null && liveTurn?.TextFor(index) is { } streamed ? streamed : Drawn(() => CodeMarkdown(turn.Text, a => OpenTextArtifact(a)), turn.Text);
                    if (turn.Evidence.Length > 0)
                    {
                        var captured = Stack(container);
                        foreach (var item in turn.Evidence)
                        {
                            var panel = Stack(CodeNote(item.Details));
                            if(item.HasScreenshot) panel.Children.Add(new Image{Source=new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(DeveloperEvidence.ImageFile(Store.Root,session.Id,item.Id))),MaxHeight=200});
                            captured.Children.Add(new Expander{Header=item.Kind+" · "+item.Label,Content=panel,HorizontalAlignment=turn.Role=="user"?HorizontalAlignment.Right:HorizontalAlignment.Stretch});
                        }
                        container=captured;
                    }
                    // A finished answer takes over from its live view in place, so it does not enter a second time.
                    if (animateNew && index >= shownTurns && !(turn.Role == "assistant" && shownLive)) FadeIn(container);
                    view = (viewKey, container);
                }
                keptViews[index] = view; desired.Add(view.View);
                if (turn.PerformanceSummary.Length > 0)
                {
                    if (!noteViews.TryGetValue(turn, out var note) || note.Key != turn.PerformanceSummary) noteViews[turn] = note = (turn.PerformanceSummary, CodeNote(turn.PerformanceSummary, 11));
                    desired.Add(note.View);
                }
                previousRole = turn.Role;
                // The run's steps fold into one "Worked …" card under the reply; each step opens in place.
                if (turn.Role == "assistant" && !activityShown && segmentEnd > segmentStart)
                {
                    int start = segmentStart;
                    var items = session.Activities.Skip(segmentStart).Take(segmentEnd - segmentStart).ToList();
                    if (CodeRunResult.Worked(items) is { Length: > 0 } worked)
                    {
                        // Kept between refreshes, so an opened "Worked …" line stays open.
                        string workedKey = (preferences.FullStepDetails ? "full|" : "") + start + "|" + items.Count + "|" + worked + "|" + string.Join(",", items.Select(a => a.State));
                        if (!workedViews.TryGetValue(start, out var line) || line.Key != workedKey)
                            workedViews[start] = line = (workedKey, Drawn(() => WorkedCard(session, start, segmentEnd, workedOpen.Contains(start), preferences.FullStepDetails, open => { if (open) workedOpen.Add(start); else workedOpen.Remove(start); }, OpenInChanges, (kind, target) => OpenTab(kind, target, true)), worked));
                        desired.Add(line.View);
                    }
                    activityShown = true;
                }
            }
            AddResultCard();
            if (session.State is not ("Running" or "Awaiting review"))
            {
                if (session.RunStatus.Length > 0)
                    desired.Add(new TextBlock { Text = session.RunStatus, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
                if (session.SaveWarning != null)
                {
                    var retry = new Button { Content = "Retry saving session" };
                    retry.Click += (_, _) =>
                    {
                        if (!TrySaveCurrent()) return;
                        footerText.Text = "Session saved locally";
                        state.Text = "Session saved";
                        RenderTranscript();
                    };
                    desired.Add(retry);
                }
                if (session.Ending is { } ending && CodeRunEnding.Explains(ending.Code)) desired.Add(EndingCard(session, ending, CodeContinue.Offered(session) ? () => _ = ContinueRun() : null));
                if (session.SuggestedNote is { Length: > 0 } suggested)
                {
                    var owner = session;
                    void Decided() { owner.SuggestedNote = null; TrySaveCurrent(); RenderTranscript(); }
                    desired.Add(NoteSuggestionCard(suggested, notesTray.Full,
                        remember: () => { try { state.Text = notesTray.Add(suggested); Decided(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException || CodeSavedFile.Failed(e)) { state.Text = e.Message; } },
                        edit: () => { Decided(); notesTray.Open(suggested); },
                        dismiss: () => { try { CodeNotes.Dismiss(store.SettingsRoot, owner.Workspace, suggested); } catch (Exception e) when (CodeSavedFile.Failed(e)) { } Decided(); }));
                }
            }
            if (liveNow != null && liveTurn != null)
            {
                desired.Add(liveTurn.Panel);
                if (liveTurn.Version != liveNow.Version) { liveTurn.Update(liveNow.Snapshot()); liveTurn.Version = liveNow.Version; }
            }
            else if (!running) { liveTurn = null; liveSource = null; }
            turnViews = keptViews; shownSession = session; shownTurns = session.Turns.Count; shownLive = liveNow != null;
            SyncChildren(transcript, desired); ShowRewindHint();
            // No synchronous layout pass: the scroller follows the end only when the reader is there.
            if (followTail) DispatcherQueue.Later(() => { if (followTail) transcriptScroll.ChangeView(null, TranscriptTail(), null, true); });
        }
        // The result card's footer actions (thread-first.md §4).
        async Task CardAction(CodeSession owner, CodeTurn request, string name)
        {
            if (owner != session) return;
            switch (name)
            {
                case "See changes": case "Review changes": OpenPanel("changes"); break;
                case "Keep all": KeepAllChanges(); break;
                case "Undo all": await UndoAllChanges(); break;
                case "Commit…": OpenTab("delivery", "", true); break;
                case "Open preview": await OpenWebsite(); break;
                case "Undo run":
                    if (RunInTheWay()) return;
                    if (!await Confirm("Undo this run?", "The files this run changed go back to how they were before it. Files you changed since are left alone.", "Undo run")) return;
                    try
                    {
                        var went = CodeChangeDecisions.UndoRun(store, owner, request.Id);
                        state.Text = string.Join(" ", new[] { "Undid the run.", went.SavedWords, went.LeftWords }.Where(w => w.Length > 0));
                    }
                    catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException) { state.Text = error.Message; }
                    AfterDecision();
                    break;
            }
        }
        void OpenTextArtifact(ChatArtifact artifact)
        {
            if (session == null) return;
            // Every Open in a reply goes to Preview (rich-replies.md §6), which then shows that block.
            if (artifact.Kind is "chart" or "table" or "diagram" or "html") { OpenPreview(BlockKey(artifact.Kind, artifact.Content)); return; }
            var entry = new CodeTab { Kind = "answer", Target = artifact.Content };
            OpenTab(entry.Kind, entry.Target, true);
        }
        // The side panel's Preview tab, on one block of a reply (or what it showed last).
        void OpenPreview(string? key)
        {
            if (session == null) return;
            var tab = session.Tabs.FirstOrDefault(t => t.Kind == "visual");
            if (tab != null && key != null) tab.Location = key;
            OpenTab("visual", "preview", true);
            tab ??= session.Tabs.FirstOrDefault(t => t.Kind == "visual");
            if (tab != null && key != null && tab.Location != key) tab.Location = key;
            if (viewerEntries.TryGetValue("visual:preview", out var shown)) shown.Refresh?.Invoke();
            RenderSurfaceHeader(); Save();
        }
        // A file a reply names: its viewer tab (the line is not scrolled to yet).
        void OpenReplyFile(string path, int? line)
        {
            if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)) OpenPreview("site:" + path);
            else OpenTab("file", path, true);
        }
        // "Open in Changes" under an edit step: the Changes panel on that file, in a scope that lists it.
        void OpenInChanges(string path)
        {
            if (session == null) return;
            var wanted = CodeScenes.Normalize(path);
            var change = session.Changes.LastOrDefault(c => CodeScenes.Normalize(c.Path).Equals(wanted, StringComparison.OrdinalIgnoreCase));
            OpenPanel("changes");
            if (!changesPanel.Listed.Any(c => CodeScenes.Normalize(c.Path).Equals(wanted, StringComparison.OrdinalIgnoreCase))) { changesPanel.Scope = CodeChangeScope.WholeSession; changesPanel.ScopeChosen = true; }
            changesPanel.Selected = change?.Path ?? path; changesPanel.Refresh(); RenderSurfaceHeader();
        }
        (string Key, Func<FrameworkElement> Build)? LiveDetail(Guid id) => session == null ? null : LiveStepDetail(session, id, OpenInChanges, (kind, target) => OpenTab(kind, target, true));
        void OpenTab(string kind, string target, bool user)
        {
            if (session == null) return;
            // Changes is the side panel's own tab; Files too. Everything else is a page in the panel's page mode.
            if (kind == "changes") { if (user) OpenPanel("changes"); else RefreshReviewDesk(); return; }
            if (kind == "settings") { OpenSearchSettings(); return; }
            // Clicking a transcript link is pointer input, not a request to stop following
            // the latest result. Preserve the bottom anchor while the viewer changes width.
            if (user && transcriptScroll.ScrollableHeight - transcriptScroll.VerticalOffset < 90) followTail = true;
            var tab = new CodeTab { Kind = kind, Target = target };
            int previousCount = session.Tabs.Count;
            if (!CodePanels.Open(session, tab, user)) { Tell("Close a viewer tab before opening more than 12."); return; }
            if (user) { forcedPanel = "viewer"; panelMode = "tab"; } RenderTabs();
            Arrange(); Save();
        }
        void RenderTabs()
        {
            RefreshOutput();
            updating = true;
            try
            {
                var desired = new List<TabViewItem>();
                foreach (var tab in session?.Tabs ?? [])
                {
                    if (!viewerEntries.TryGetValue(tab.Key, out var entry))
                    {
                        entry = BuildCodeViewer(session!, tab, Save, () => { RenderTabs(); viewerChanged?.Invoke(); Save(); }, (kind, target) => OpenTab(kind, target, true), RenderReferences, attach: AttachEvidence); viewerEntries[tab.Key] = entry;
                    }
                    entry.Refresh?.Invoke(); desired.Add(entry.Tab);
                }
                // Keep mounted content alive. Clearing/readding all native items can leave the
                // selected content presenter on the previous tab and resets embedded browser state.
                for (int index = tabs.TabItems.Count - 1; index >= 0; index--)
                    if (tabs.TabItems[index] is not TabViewItem existing || !desired.Contains(existing)) tabs.TabItems.RemoveAt(index);
                foreach (var tab in desired) if (!tabs.TabItems.Contains(tab)) tabs.TabItems.Add(tab);
                var selected = desired.FirstOrDefault(t => t.Tag is CodeTab model && model.Key == session?.SelectedTab) ?? desired.FirstOrDefault();
                tabs.SelectedItem = selected;
            }
            finally { updating = false; }
            RenderSurfaceHeader(); RefreshOutput();
        }
        // The thread fills the page; with the side panel open the thread keeps 520 px and the window sidebar folds
        // to its rail (thread-first.md §3). Below about 900 px the panel takes the page on its own.
        void Arrange()
        {
            double width = page.ActualWidth;
            ArrangeComposer();
            bool showPanel = session != null && panelMode != null && (panelMode != "tab" || session.Tabs.Count > 0);
            if (!showPanel && panelMode == "tab") panelMode = null;
            // design-live.md §0: Design stays side by side with the thread; narrower than 1200 px it takes half the window.
            bool half = showPanel && panelMode == "design" && width > 0 && width < 1200;
            bool panelOnly = showPanel && !half && width > 0 && width < 900;
            if (page.Visibility == Visibility.Visible) FoldSidebarForPanel(showPanel);
            CompactComposer(showPanel && !panelOnly && panelMode == "changes");
            center.MaxWidth = double.PositiveInfinity; center.Padding = new Thickness(0);
            center.Visibility = panelOnly ? Visibility.Collapsed : Visibility.Visible;
            layout.ColumnDefinitions[0].MinWidth = panelOnly || half ? 0 : showPanel ? 420 : 300;
            layout.ColumnDefinitions[0].Width = panelOnly ? new GridLength(0) : half ? new GridLength(Math.Max(0, (width - 6) / 2)) : showPanel ? new GridLength(ThreadBeside(width)) : new GridLength(1, GridUnitType.Star);
            layout.ColumnDefinitions[1].Width = new GridLength(showPanel && !panelOnly ? 6 : 0);
            layout.ColumnDefinitions[2].Width = showPanel ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            viewer.Visibility = showPanel ? Visibility.Visible : Visibility.Collapsed;
            splitter.Visibility = showPanel && !panelOnly ? Visibility.Visible : Visibility.Collapsed;
            changesPanel.View.Visibility = panelMode == "changes" ? Visibility.Visible : Visibility.Collapsed;
            fileArea.Visibility = panelMode == "files" ? Visibility.Visible : Visibility.Collapsed;
            designPanel.View.Visibility = panelMode == "design" ? Visibility.Visible : Visibility.Collapsed;
            tabs.Visibility = panelMode == "tab" ? Visibility.Visible : Visibility.Collapsed;
            int listed = session == null ? 0 : CodeChangeDecisions.Listed(session).Count;
            if (session != null && listed > 0)
            {
                var size = CodeChangeDecisions.Size(session);
                var label = Row(new TextBlock { Text = "Changes", VerticalAlignment = VerticalAlignment.Center }, ChangeSize(size.Files, size.Added, size.Removed, withFiles: false)); label.Spacing = 6;
                changeButton.Content = label;
                AutomationProperties.SetName(changeButton, $"Changes: {size.Files} files, {size.Added} lines added, {size.Removed} removed");
            }
            else changeButton.Content = "Changes";
            changeButton.Visibility = listed > 0 ? Visibility.Visible : Visibility.Collapsed;
            pinned.IsEnabled = session?.Tabs.Count > 0;
            RenderSurfaceHeader(); RefreshOutput();
            Shortcuts();
        }
        void ToggleWorkspace() => ToggleSidebar();
        // The header's Files button and Ctrl+Shift+E: the side panel on Files, or closed when it already shows Files.
        void ToggleFiles() { if (session == null) return; if (panelMode == "files") ClosePanel(); else OpenPanel("files"); }
        // Ctrl+P: Files with the filter focused, ready to type a name.
        void FindFile()
        {
            if (session == null) return;
            if (panelMode != "files") OpenPanel("files");
            DispatcherQueue.Later(() => { fileSearch.Focus(FocusState.Keyboard); fileSearch.SelectAll(); });
        }
        void ToggleViewer()
        {
            if (session == null) return;
            if (panelMode != null) ClosePanel();
            else if (session.Tabs.Count > 0) { CodePanels.Show(session); panelMode = "tab"; Arrange(); Save(); }
            else OpenPanel(CodeChangeDecisions.Listed(session).Count > 0 ? "changes" : "files");
        }
        void Enable()
        {
            bool ready = codeOperation == null;
            // Another session is working: this one's box is free to type in, and Send says what it waits for.
            bool elsewhere = !ready && working != session;
            bool workspaceReady = session != null;
            // Only a run in this session is in the way of its settings, and none is in the way of another session or project.
            bool own = ready || elsewhere;
            if (own && !noticeStays) clickNotice.IsOpen = false;
            if (ready && runsElsewhere.Length > 0 && state.Text == runsElsewhere) state.Text = session?.Detail ?? "";
            newSession.IsEnabled = project != null;
            shells.IsEnabled = internetModes.IsEnabled = own && workspaceReady;
            accessChip.IsEnabled = toolsChip.IsEnabled = levelChip.IsEnabled = workspaceReady; ShowRewindHint();
            deleteSession.IsEnabled = workspaceReady;
            thinking.IsEnabled = own && workspaceReady; showThinking(workspaceReady && ModelThinks()); imagesHost.Visibility = session == imagesFor && session != null ? Visibility.Visible : Visibility.Collapsed;
            reference.IsEnabled = own && CodeExplorerSelection(files) is { Directory: false };
            agentMode.IsEnabled = own && workspaceReady; foreach (var radio in changeChoices) radio.IsEnabled = own && workspaceReady && session?.Mode != "ask";
            contextLink.IsEnabled = branch.IsEnabled = changeButton.IsEnabled = preview.IsEnabled = workspaceReady;
            // Until the session has done something there is no activity to view.
            ToolTipService.SetToolTip(contextLink, workspaceReady ? ContextCaption(session) : "Open a workspace folder to start a session.");
            bool canGuide=liveEngine!=null && session==liveOwner;
            bool watching = BackgroundLive(session);
            // §7: with no model to answer, typing still works but Send waits for one; the line above says how to get one.
            var (gate, gateModel) = session != null && ready && !canGuide && !watching ? ModelGateFor(CurrentModel()) : (CodeModelGate.Ready, null);
            showModelGate(session != null && held.In(session.Id) ? CodeModelGate.Loading : gate, gateModel);
            draft.IsEnabled = session != null && (ready||canGuide||elsewhere) && !watching; send.IsEnabled = session != null && (ready||elsewhere) && !watching && CodeModelGates.CanSend(gate);
            runBackground.IsEnabled = session != null && !canGuide && !watching && session.Mode == "build";
            runBackground.Visibility = backgroundCaption.Visibility = session != null && !canGuide && !watching && session.Mode == "build" ? Visibility.Visible : Visibility.Collapsed;
            followUpButtons.Visibility=canGuide?Visibility.Visible:Visibility.Collapsed;
            draft.PlaceholderText=watching?"This run is working in the background. Watch it here; continue it once it is done.":canGuide?"Steer this run or queue a follow-up…":session?.PendingInput.Count>0?"Type /queue to resume pending messages…":"Ask for a change, or @ a file";
            // Stop would answer the question of the session that works, so it is on that session's page only.
            bool worksHere = !ready && !elsewhere;
            send.Visibility = worksHere ? Visibility.Collapsed : Visibility.Visible; stop.Visibility = worksHere ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(stop, "Stop (Esc)");
            spinner.Visibility = worksHere ? Visibility.Visible : Visibility.Collapsed; spinner.IsActive = worksHere;
            ShowAsk(); // a question can be answered only while nothing runs
        }
        void ContextLabel()
        {
            contextLink.Content = session?.PromptTokens is int used && session.ContextTokens is int limit ? $"{CompactTokens(used)} / {CompactTokens(limit)}" : "none yet";
            contextText.Text = session?.PromptTokens is int shownUsed && session.ContextTokens is int shownLimit ? $"{CompactTokens(shownUsed)} / {CompactTokens(shownLimit)}" : "";
            contextButton.Visibility = contextText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            contextBar.Value = session?.PromptTokens is int u && session.ContextTokens is int l && l > 0 ? Math.Min(100, 100.0 * u / l) : 0;
            try
            {
                var strip = session == null ? [] : CodeRunStrip.Parts(session, CodeCaught.LatestRequest(session).Count, context: false);
                // While a run works the status line carries its live counts; afterwards the checks card says the same, in full.
                liveStrip.Text = string.Join(" · ", strip); liveStrip.Visibility = strip.Length > 0 && session?.State is "Running" or "Awaiting review" ? Visibility.Visible : Visibility.Collapsed;
                AutomationProperties.SetName(liveStrip, liveStrip.Text);
                if (session != null && CodeCaught.LatestRequest(session) is { Count: > 0 } caught)
                    ToolTipService.SetToolTip(liveStrip, string.Join(Environment.NewLine, CodeCaught.Breakdown(caught).Select(b => CodeRunStrip.Phrase(b.Kind, b.Count))));
                else ToolTipService.SetToolTip(liveStrip, null);
            }
            catch (InvalidOperationException) { /* the engine changed a list while the strip read it; the next refresh redraws it */ }
            ToolTipService.SetToolTip(contextLink, ContextCaption(session) + " · inspect retained checkpoints or compact manually");
        }

        void ReflectRunState(CodeSession current)
        {
            var window = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var endingLook = current.State is "Running" or "Awaiting review" ? null : CodeRunEnding.Look(current.Ending?.Code);
            var kind = current.State switch
            {
                "Running" => TaskbarStatus.Kind.Working, "Awaiting review" or "Waiting for input" => TaskbarStatus.Kind.NeedsYou,
                _ when endingLook != null => endingLook.Tone switch { CodeEndingTone.Danger => TaskbarStatus.Kind.Failed, CodeEndingTone.Warning or CodeEndingTone.Accent => TaskbarStatus.Kind.NeedsYou, _ => TaskbarStatus.Kind.None },
                "Failed" or "Blocked" => TaskbarStatus.Kind.Failed, _ => TaskbarStatus.Kind.None
            };
            TaskbarStatus.Show(window, kind);
            // A background run says it is done through its own notification (B5), not this one.
            if (current.BackgroundTask != null) { codeReflectedState = current.State; return; }
            if (codeReflectedState == "Running" && endingLook != null && current.Ending!.Code != CodeRunEnding.Stopped)
                Notifications.Show(current.Ending.Code == CodeRunEnding.Done ? "Mason finished" : "Mason · " + endingLook.Headline,
                    current.Title + " · " + (current.Ending.KeptText is { } kept ? kept + " · " : "") + current.Detail, window,
                    endingLook.Tone == CodeEndingTone.Danger ? PoseFailed : current.Changes.Any(c => !c.Restored) ? PoseReview : PoseConnected, NotifiedSession(current));
            else if (codeReflectedState == "Running" && endingLook == null && current.State is "Completed" or "Failed" or "Blocked")
                Notifications.Show(current.State == "Completed" ? "Mason finished" : "Mason stopped: " + current.State, current.Title + " · " + current.Detail, window,
                    current.State != "Completed" ? PoseFailed : current.Changes.Any(c => !c.Restored) ? PoseReview : PoseConnected, NotifiedSession(current));
            codeReflectedState = current.State;
        }
        // Refreshes are split by what changed (live-runs.md): streamed text and clocks only move the live turn's rows on the
        // frame tick; the thread, tabs and files are rebuilt only when the session's shape changed.
        string Shape(CodeSession s)
        {
            var shape = new System.Text.StringBuilder();
            shape.Append(s.State).Append('|').Append(s.Turns.Count).Append('|').Append(s.Changes.Count).Append('|').Append(s.Tabs.Count).Append('|')
                .Append(s.SelectedTab).Append('|').Append(s.Ending?.Code).Append('|').Append(s.SuggestedNote?.Length).Append('|').Append(s.PendingInput.Count).Append('|')
                .Append(s.Title).Append('|').Append(s.Live?.GetHashCode()).Append('|');
            foreach (var activity in s.Activities) shape.Append(activity.State.Length > 0 ? activity.State[0] : '-');
            return shape.ToString();
        }
        // About 30 frames a second while a run streams: the live turn's rows update in place when its version moved, and the
        // one activity line changes its phrase at most every 500 ms. Nothing here touches the rest of the thread.
        void FrameTick()
        {
            if (session?.Live is not { } live || session.State is not ("Running" or "Awaiting review")) { frameTick?.Stop(); return; }
            if (page.Visibility != Visibility.Visible) return;
            long now = Environment.TickCount64;
            if (liveTurn != null && liveSource == live && (live.Version != shownLiveVersion || now - lastClock >= 250))
            {
                shownLiveVersion = live.Version; lastClock = now;
                liveTurn.Update(live.Snapshot()); liveTurn.Version = shownLiveVersion;
                var editing = live.EditingFrame;
                if (editingFrame != editing)
                {
                    editingFrame = editing;
                    designPanel.Reload(null);
                }
            }
            if (clockFor != live) { clockFor = live; runClock.Restart(); }
            if (now - lastPhrase >= 500)
            {
                lastPhrase = now;
                string phrase = live.Phrase() + " · " + CodeLiveTurn.Elapsed(runClock.Elapsed.TotalSeconds);
                if (phrase != shownPhrase) { shownPhrase = phrase; state.Text = phrase; }
            }
        }
        void StartFrameTick()
        {
            if (frameTick == null)
            {
                frameTick = DispatcherQueue.CreateTimer(); frameTick.Interval = TimeSpan.FromMilliseconds(33); frameTick.IsRepeating = true;
                frameTick.Tick += (_, _) => WindowWork.Run(FrameTick);
            }
            if (!frameTick.IsRunning) frameTick.Start();
        }
        void RefreshRun(CodeSession of)
        {
            if (moved.Add(of)) DispatcherQueue.Later(() => { foreach (var run in moved.Take()) WindowWork.Run(() => Refresh(run)); });
            void Refresh(CodeSession run)
            {
                // The taskbar, the notifications and the session list follow the run; the page follows the session that is open.
                if (CodeMovedSessions.Leads(run, working)) ReflectRunState(run);
                if (run == liveOwner && run.PromptTokens is int seen) runPeakPrompt = Math.Max(runPeakPrompt, seen);
                if (run != session)
                {
                    if (runRow != run.State + "|" + run.Title) { runRow = run.State + "|" + run.Title; RefreshSidebar(); }
                    return;
                }
                bool live = session.Live != null && session.State is "Running" or "Awaiting review";
                if (live) StartFrameTick();
                // A first run renames "New session"; the project tree binds a snapshot, so rebuild it when the title changes.
                if (title.Text != session.Title) { title.Text = session.Title; RenderProjects(); }
                // While a run works the frame tick owns the one activity line.
                if (!live) state.Text = session.Detail;
                context.Text = ContextCaption(session); ContextLabel();
                string shape = Shape(session);
                if (shape == shownShape) return;
                bool files = shownShape.Length == 0 || !shape.StartsWith(shownShape.Split('|')[0], StringComparison.Ordinal) || session.Changes.Count.ToString() != shownShape.Split('|').ElementAtOrDefault(2);
                shownShape = shape;
                var spent = System.Diagnostics.Stopwatch.StartNew(); var parts = new List<string>();
                void Part(string name, Action work) { long at = spent.ElapsedTicks; WindowWork.Run(work); if (LiveTrace.On) parts.Add(name + "=" + ((spent.ElapsedTicks - at) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0.0")); }
                Part("transcript", RenderTranscript); Part("tabs", RenderTabs); Part("arrange", Arrange); Part("review", RefreshReviewDesk);
                if (files || !live) { Part("files", RenderFiles); _ = RefreshWorkspaceFiles(session); }
                if (LiveTrace.On) LiveTrace.Log("refresh", string.Join(" ", parts));
            }
        }
        Task<bool> Approve(CodeApproval request, CancellationToken cancellation) => AskInTurn(working ?? session, request, cancellation);
        // review-fixes.md §5 and §16: a question belongs to the session that asks, whatever is open, and waits there for its turn.
        Task<bool> AskInTurn(CodeSession? owner, CodeApproval request, CancellationToken cancellation) =>
            questions.Ask(owner?.Id ?? Guid.Empty, () => AskOnCard(owner, request, cancellation), cancellation);
        // The open session's question shows. The card of another one stays in the page out of sight, so it comes back as it was.
        void ShowQuestion()
        {
            var here = session?.Id ?? Guid.Empty; questions.Open(here);
            foreach (var card in approvalHost.Children.OfType<FrameworkElement>()) card.Visibility = card.Tag is not Guid asker || asker == here ? Visibility.Visible : Visibility.Collapsed;
        }
        void DeclineAll() { foreach (var pending in pendingApprovals.Values.ToArray()) pending.TrySetResult(false); }
        void CaptureCard(FrameworkElement? card) { approvalHost.Children.Clear(); if (card != null) approvalHost.Children.Add(card); }
        async Task<bool> AskOnCard(CodeSession? owner, CodeApproval request, CancellationToken cancellation)
        {
            if (View() == CodeWorkspaceView.Review) SelectView(CodeWorkspaceView.Workbench);
            var asker = owner?.Id ?? Guid.Empty;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); pendingApprovals[asker] = completion;
            using var registration = cancellation.Register(() => completion.TrySetCanceled(cancellation));
            // An answer counts only while its card is on screen; what it saves is saved with it.
            void Answer(Func<bool> answer) { if (questions.Counts(asker)) completion.TrySetResult(answer()); }
            async Task<bool> Asked(FrameworkElement card, string heading, string about)
            {
                card.Tag = asker; approvalHost.Children.Add(card); ShowQuestion();
                if (card.Visibility == Visibility.Visible) FadeIn(card);
                var window = WinRT.Interop.WindowNative.GetWindowHandle(this);
                TaskbarStatus.Show(window, TaskbarStatus.Kind.NeedsYou);
                Notifications.Show(heading, (owner?.Title ?? "Coding session") + " · " + about, window, PoseApproval, owner == null ? null : NotifiedSession(owner));
                try { return await completion.Task; }
                finally { approvalHost.Children.Remove(card); pendingApprovals.Remove(asker); TaskbarStatus.Show(window, codeOperation != null ? TaskbarStatus.Kind.Working : TaskbarStatus.Kind.None); }
            }
            // computer-use.md board A: one app per card, Allow for this session · Always allow · Deny.
            if (request.Tool == CodeComputer.AccessTool && CodeApprovalChoices.Of(request).Length == 3)
                return await Asked(ComputerAskCard(request, index => Answer(() => CodeApprovalChoices.Choose(request, index, 3))), "Mason needs your OK", CodeApprovalChoices.Title(request) ?? request.Description);
            // small-model-harness.md §4: a command shows as the model wrote it, in a monospace box that wraps and scrolls
            // past about eight lines, with where it runs on one small line under it.
            bool isCommand = request.Tool is "run_command" or "run_shell";
            FrameworkElement detail;
            if (isCommand)
            {
                var commandLine = new TextBlock { Text = CodeVisible.Text(request.Description), FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                var commandBox = new Border { Child = new ScrollViewer { Content = commandLine, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
                    Background = (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"], CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8) };
                var where = CodeNote(CodeVisible.Text(request.Detail), 12); where.TextWrapping = TextWrapping.Wrap;
                detail = Stack(commandBox, where);
            }
            else
            {
                var described = new TextBlock { Text = CodeVisible.Text(request.Description), Style = Token("MasonBodyStrong"), TextWrapping = TextWrapping.Wrap };
                var scroll = CodeScroll(Stack(described, CodeNote(CodeVisible.Text(request.Detail)))); scroll.MaxHeight = 190; detail = scroll;
            }
            var toolName = request.Tool.Replace('_', ' ');
            var allow = IconButton("\uE73E", "Allow once", (_, _) => Answer(() => true), true);
            var decline = IconButton("\uE711", "Decline", (_, _) => Answer(() => false));
            // "Always allow…" saves a project rule for the start of the command, the folder or the server.
            void Unsaved(string words) => Tell(words, stays: true);
            var always = AlwaysAllow(store.SettingsRoot, request, owner, () => completion.TrySetResult(true), Unsaved);
            // A host is kept exactly, not as a prefix: one list per project for commands and the web tools.
            if (request.Tool == "network" && always != null)
            {
                always.Flyout = null;
                always.Content = new TextBlock { Text = "Always for this project" };
                always.Click += (_, _) => Answer(() =>
                {
                    if (owner != null && CodeApprovalRules.Keep(() => CodeNetworkSettings.Allow(store.SettingsRoot, CodeApprovalRules.Home(owner), request.RuleSubject)) is { } why) Unsaved(why);
                    return true;
                });
                allow.Content = Row(Glyph(""), new TextBlock { Text = "Once" });
                decline.Content = Row(Glyph(""), new TextBlock { Text = "No" });
            }
            AutomationProperties.SetName(allow, "Allow " + toolName + " once"); AutomationProperties.SetName(decline, "Decline " + toolName);
            var icon = MascotImage(PoseApproval, 28, "waiting for your decision");
            var heading = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            heading.Children.Add(new TextBlock { Text = isCommand ? "Run this command?" : "Review " + toolName, Style = Token("MasonBodyLargeStrong"), TextWrapping = TextWrapping.Wrap });
            heading.Children.Add(new TextBlock { Text = "Mason is waiting for your decision", Style = Token("MasonCaptionSecondary") });
            var approvalHead = Row(icon, heading); approvalHead.Spacing = 14; var approvalBody = Stack(approvalHead, detail);
            if (request.Jpeg != null)
            {
                using var bytes = new MemoryStream(Convert.FromBase64String(request.Jpeg));
                using var stream = bytes.AsRandomAccessStream();
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                await bitmap.SetSourceAsync(stream);
                approvalBody.Children.Add(new Image { Source = bitmap, MaxHeight = 200, Stretch = Stretch.Uniform });
            }
            // A question with named choices (the sandbox question): one button per choice, in order, the first accented.
            var choices = CodeApprovalChoices.Of(request);
            if (choices.Length >= 2)
            {
                if (CodeApprovalChoices.Title(request) is { } choiceTitle) ((TextBlock)heading.Children[0]).Text = choiceTitle;
                var choiceRow = Row();
                for (int i = 0; i < choices.Length; i++)
                {
                    int index = i;
                    var choice = Button(choices[i], (_, _) => Answer(() => CodeApprovalChoices.Choose(request, index, choices.Length)), i == 0);
                    AutomationProperties.SetName(choice, choices[i]);
                    choiceRow.Children.Add(choice);
                }
                approvalBody.Children.Add(choiceRow);
            }
            else if (isCommand && owner != null)
            {
                // access.md board B: once, this session, always, decline.
                var allowSession = Button(CodeSessionAllows.Button, (_, _) => Answer(() => { CodeSessionAllows.AllowCommands(owner.Id); return true; }));
                AutomationProperties.SetName(allowSession, CodeSessionAllows.Button);
                // Beside an open side panel the four don't fit on one line.
                var answers = new WrapRow { Spacing = 8, LineSpacing = 8 };
                foreach (var answer in always == null ? new[] { allow, allowSession, decline } : [allow, allowSession, always, decline]) answers.Children.Add(answer);
                approvalBody.Children.Add(answers);
            }
            else approvalBody.Children.Add(always == null ? Row(allow, decline) : Row(allow, always, decline));
            var approvalCard = ChatSurface(approvalBody, new Thickness(16, 14, 16, 14));
            // No wider than the message box under it.
            approvalCard.MaxWidth = 720; approvalCard.HorizontalAlignment = HorizontalAlignment.Stretch;
            return await Asked(approvalCard, "Mason needs your review", CodeVisible.Line(request.Description));
        }
        // The "can't read images" card, in the thread under what Mason has done so far. It ends when the user keeps going,
        // or when a model that reads images is in use: switched here, in the title bar or on the Models page.
        async Task AskForImages(CodeSession owner, AiEndpointProfile asked, CancellationToken token)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancelled = token.Register(() => { modelLoad?.Cancel(); done.TrySetCanceled(token); });
            void Show()
            {
                if (modelLoad == null && CurrentModel() is { } now && now.Id != asked.Id && ModelSees(now)) { done.TrySetResult(); return; }
                imagesHost.Content = ImagesCard(asked, () => { if (questions.Counts(owner.Id)) done.TrySetResult(); });
            }
            imagesFor = owner; Show(); Enable(); ModelsChanged += Show;
            var window = WinRT.Interop.WindowNative.GetWindowHandle(this);
            TaskbarStatus.Show(window, TaskbarStatus.Kind.NeedsYou);
            if (owner == session && imagesHost.Content is FrameworkElement card) { FadeIn(card); card.StartBringIntoView(); }
            try { await done.Task; }
            finally { ModelsChanged -= Show; imagesFor = null; imagesHost.Content = null; Enable(); TaskbarStatus.Show(window, codeOperation != null ? TaskbarStatus.Kind.Working : TaskbarStatus.Kind.None); }
        }
        async Task CompactContext()
        {
            if (session == null || RunInTheWay()) return;
            if (aiOperation != null) { state.Text = "Finish or stop the active AI operation first."; return; }
            if (CurrentModel() is not { } profile) { Enable(); return; }
            var owner = session;
            using var answering = modelServing.Hold(profile.Id);
            using var cancellation = new CancellationTokenSource(); codeOperation = aiOperation = cancellation; working = owner; Enable();
            try
            {
                var model = new CodeLocalModel(profile, KeyOf(profile), CodeThinking.ForCode(owner), value => OnUi(() => { if (owner == session) context.Text = value; }));
                await new CodeEngine(store, model, Approve, () => RefreshRun(owner)).Compact(owner, cancellation.Token);
                if (owner == session) { context.Text = ContextCaption(owner); state.Text = owner.Detail; RenderTabs(); }
            }
            catch (Exception error) { Say(owner, error.Message); }
            finally { working = null; codeOperation = aiOperation = null; Enable(); RenderTabs(); }
        }
        void SubmitFollowUp(bool steer,string? text=null)
        {
            if(liveEngine==null || session!=liveOwner || session==null)return;
            try{
                liveEngine.SendWhileRunning(session,text??Typed(draft),steer,includeReview: true);if(text==null)draft.Text="";RenderReferences();state.Text=steer?"Steering the current run":"Follow-up queued";
            }catch(Exception error){Tell(error.Message);}
        }
        // The text a run is about to get stays in the box of its session until the run has it: Mason looks at the project first.
        // Pressing Enter once more meanwhile sends it only once.
        bool OnItsWay() => session != null && onItsWay.TryGetValue(session.Id, out var text) && draft.Text == text;
        async Task SendOnce(Func<Task> work)
        {
            if (OnItsWay()) return;
            Guid? from = session is { } owner && onItsWay.TryAdd(owner.Id, draft.Text) ? owner.Id : null;
            try { await work(); } finally { if (from is { } done) onItsWay.Remove(done); }
        }
        Task SendBackground(bool sameFolder = false) => SendOnce(() => StartBackground(sameFolder));
        // B1: the request runs in the background, in its own worktree, through the task worker. A folder without Git asks once.
        async Task StartBackground(bool sameFolder)
        {
            if (session == null) { state.Text = "Open a workspace folder first."; return; }
            if (BackgroundLive(session) || dialogOpen) return;
            if (CurrentModel() is not { } profile) { Enable(); return; }
            // §7: a model Mason runs is stopped: say so above the message box rather than send into a closed port.
            if (ModelGateFor(profile) is { Gate: CodeModelGate.Stopped } stopped) { showModelGate(stopped.Gate, stopped.Model); send.IsEnabled = false; return; }
            string boxed = draft.Text, input = Typed(draft).Trim(); if (input.Length == 0) return;
            var owner = session; var home = CodeStore.Home(owner);
            if (!await TrustFolder(home) || owner != session) return;
            try
            {
                var permission = owner.Mode == "ask" ? CodePermission.ReadOnly : owner.Permission;
                sameFolder |= permission == CodePermission.ReadOnly || CodeBackground.RunsInFolder(Store.Root, home);
                if (!sameFolder && !await Task.Run(() => CodeBackground.IsRepository(home, CancellationToken.None)))
                {
                    var answer = await ShowDialog(new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = "Run in the background", Content = CodeNote(CodeBackground.NoGitQuestion, 14),
                        PrimaryButtonText = "Initialise Git", SecondaryButtonText = "Run in the project folder", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary });
                    if (answer == ContentDialogResult.Primary) { state.Text = "Initialising Git…"; await Task.Run(() => CodeBackground.InitRepository(home, CancellationToken.None)); }
                    else if (answer == ContentDialogResult.Secondary) { CodeBackground.RememberRunsInFolder(Store.Root, home); sameFolder = true; }
                    else return;
                }
                state.Text = sameFolder ? "Starting in the background…" : "Copying the project into a worktree…";
                runBackground.IsEnabled = false;
                var place = await Task.Run(() => CodeBackground.Prepare(home, Store.Root, input, sameFolder, CancellationToken.None));
                owner.Model = profile.Id; var models = BackgroundModels(owner, profile.Id);
                new LocalTasks(Store.Root).Start(Path.Combine(AppContext.BaseDirectory, "mason.exe"), place.Workspace, input, models.Main.Endpoint, models.Main.Model, permission, models.Main.Lifetime,
                    models: models, place: place, connection: profile.Id);
                if (owner == session) { LeaveBox(boxed); Save(); }
                else
                {
                    owner.Draft = held.Sent(owner.Id, owner.Draft, input);
                    try { store.Save(owner); } catch (Exception error) { owner.SaveWarning = "Session save failed · " + error.Message; }
                }
                Say(owner, CodeBackground.Title(input) + (place.Branch != null ? " · in worktree " + place.Branch : " · " + (place.Warning ?? "in the project folder")));
                RefreshSessionChips(owner);
                if (owner == session) OpenTab("tasks", "", true);
            }
            catch (Exception error) { Say(owner, error.Message); }
            finally { Enable(); }
        }
        // A step never closes a comment that is being typed (§25): Compare opens once it is done, unless something else was
        // sent or opened by then.
        async Task CompareBuilt(CodeSession built, string frame, string? page)
        {
            int turns = built.Turns.Count;
            while (panelMode == "changes" && changesPanel.Commenting() || panelMode == "design" && designPanel.Commenting())
            {
                await Task.Delay(500);
                if (session != built || built.Turns.Count != turns) return;
            }
            OpenPanel("design");
            designPanel.Compare(frame, page);
        }
        // Continue on the step-limit card (harness-speed §8): the same request resumes with a fresh step budget. It goes
        // through the one send path, so held models, follow-ups and records behave exactly as for a typed message.
        async Task ContinueRun()
        {
            if (!CodeContinue.Offered(session)) return;
            await Send(new(session!.Id, CodeContinue.Request, Resume: true));
        }
        bool WorksHere() => codeOperation != null && (working == null || working == session);
        // What a click has to say. While a run works in this session the line over the box belongs to the run, so the words
        // stand beneath it, until the run ends or, when they stay true, until they are closed.
        void Tell(string words, bool stays = false)
        {
            if (!WorksHere()) { state.Text = words; return; }
            clickNotice.Message = words; noticeStays = stays; clickNotice.IsOpen = true;
        }
        // The same for what the sidebar offers on every page: on another one, and with no session open, there is no such line.
        Task TellAnywhere(string heading, string words)
        {
            if (session == null || page.Visibility != Visibility.Visible) return Notice(heading, words);
            Tell(words); return Task.CompletedTask;
        }
        // A run is in the way of what was clicked, and the page says where it works.
        bool RunInTheWay()
        {
            if (codeOperation == null) return false;
            if (WorksHere()) Tell(CodeRunInTheWay.Here); else state.Text = runsElsewhere = CodeRunInTheWay.Elsewhere(working!.Title);
            return true;
        }
        // What a session has to say shows on its own page. While another one is open, that page says it with the session's name,
        // and its own says it when it is opened.
        void Say(CodeSession owner, string words)
        {
            if (owner == session) { state.Text = words; return; }
            untold[owner.Id] = words; state.Text = owner.Title + " · " + words;
        }
        // The files an @ can name in a session: the open project's list, or its own when another project is open.
        async Task<string[]> FilesOf(CodeSession owner)
        {
            if (session?.Workspace == owner.Workspace) { if (allFiles.Length == 0) await RefreshWorkspaceFiles(session, true); return allFiles; }
            try { return await Task.Run(() => new CodeWorkspace(owner.Workspace).Files(".", 1000).Files); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { return []; }
        }
        // The box lets go of what was sent from it; what is typed besides, and what waits for a model, stay in the draft.
        void LeaveBox(string? sent)
        {
            if (session == null) return;
            if (CodeHeldMessages.Rest(draft.Text, sent ?? "") is var rest && rest.Length < draft.Text.Length)
            {
                int caret = Math.Max(0, draft.SelectionStart - (draft.Text.Length - rest.Length));
                updating = true; draft.Text = rest; updating = false; draft.SelectionStart = caret;
            }
            session.Draft = held.Draft(session.Id, Typed(draft));
        }
        // The box says what the session's draft says, without what waits for a model. The caret stays at its place in the text.
        void ShowDraft()
        {
            string typed = Typed(draft), shown = session == null ? "" : held.Box(session.Id, session.Draft);
            if (typed == shown) return;
            int caret = shown.EndsWith(typed, StringComparison.Ordinal) ? shown.Length - typed.Length + draft.SelectionStart : shown.Length;
            updating = true; draft.Text = shown; updating = false; draft.SelectionStart = caret;
        }
        void ShowHold() => holdLine.Visibility = session != null && held.In(session.Id) ? Visibility.Visible : Visibility.Collapsed;
        void GiveBack(Guid? from = null)
        {
            bool here = session != null && held.In(session.Id) && (from == null || from == session.Id);
            held.GiveBack(from);
            if (here)
            {
                ShowDraft();
                // The answers sit where the box is: it takes its place back, with the text to send again.
                if (draft.Text.Length > 0) askClosed = session!.Ask;
            }
            ShowHold(); Enable();
        }
        // §18: what waited for the model goes to the session it was sent in, one at a time, and what is open stays open. When the
        // model did not load, or is gone again, the text goes back to the box of its session.
        async void SendHeld()
        {
            if (sendingHeld) return; sendingHeld = true;
            try
            {
                // Once Mason closes nothing starts any more: what waits is in the draft of its session.
                while (closing?.Begun != true && ModelReady && held.Next is { } next)
                {
                    if (store.Find(next.Session) == null) { held.Remove(next); continue; }
                    if (!modelLoaded || ModelGateFor(CurrentModel()).Gate != CodeModelGate.Ready) { GiveBack(); return; }
                    if (codeOperation != null || aiOperation != null) return; // AiIdle brings it here again
                    await Send(next);
                    // The run has had it, or something else went first. If it could not be sent, its session says why.
                    if (held.Next == next && ModelReady && codeOperation == null && aiOperation == null) GiveBack(next.Session);
                    else if (held.Next == next) return;
                }
            }
            catch (Exception error) { state.Text = error.Message; }
            finally { sendingHeld = false; }
        }
        // A request the app writes goes through the box when nothing is typed there, so it is still there if no model can answer.
        void SendRequest(string request)
        {
            if (session == null || RunInTheWay()) return;
            if (draft.Text.Trim().Length > 0) { _ = Send(new(session.Id, request)); return; }
            draft.Text = request; _ = Send();
        }
        // Sends what is in the box, or a message that did not come from it: an answer, Continue, work the host starts in this
        // session (design variants, design-tools.md §4.5), one that waited for the model. What is typed in the box then stays.
        // A message goes to its own session, which need not be the open one (§18): the page, the box and the panels are the
        // open session's.
        Task Send(CodeOutgoing? message = null) => message == null ? SendOnce(() => SendNow(null)) : SendNow(message);
        async Task SendNow(CodeOutgoing? message)
        {
            bool resume = message?.Resume == true, boxed = message == null; var custom = message?.Work;
            var owner = message == null || message.Session == session?.Id ? session : store.Find(message.Session);
            if (BackgroundLive(owner)) { Say(owner!, "This run is working in the background. Watch it here; continue it once it is done."); return; }
            if(liveEngine!=null && owner==liveOwner){SubmitFollowUp(false,message?.Text);return;}
            if (codeOperation != null && working != null && working != owner) { state.Text = runsElsewhere = CodeRunInTheWay.Elsewhere(working.Title); return; }
            if (codeOperation != null || aiOperation != null) { state.Text = "Finish or stop the active AI operation first."; return; }
            if (owner == null) { state.Text = "Open a workspace folder first."; return; }
            if (boxed && await BoxCommand(Typed(draft).Trim())) return;
            // The first model of all is in use only once it has loaded. A message sent before that waits for it as for any other.
            if (CurrentModel() == null && ModelReady) { Enable(); return; }
            // §7: a model Mason runs is stopped: say so above the message box rather than send into a closed port.
            if (ModelGateFor(CurrentModel()) is { Gate: CodeModelGate.Stopped } stopped) { showModelGate(stopped.Gate, stopped.Model); send.IsEnabled = false; return; }
            string sent = draft.Text, input = message?.Text ?? Typed(draft).Trim(); if (custom == null && input.Length == 0 && owner.ReviewComments.Count == 0 && owner.DesignComments.Count == 0 && CodeDesign.Live(owner.Id).Marks().Count == 0) return;
            // A folder that isn't trusted yet is asked about before anything is read; on Cancel the message stays in the box.
            if (!await TrustFolder(owner.Workspace)) { if (owner != session) Say(owner, "Not sent, because this folder isn't trusted. Send it again to trust it."); return; }
            if (boxed && owner != session) return;
            if (codeOperation != null) { if (boxed) RunInTheWay(); return; }
            if (boxed && input is "/note" or "/notes") { LeaveBox(sent); notesTray.Open(); return; }
            if (boxed && (input.StartsWith("/note ", StringComparison.OrdinalIgnoreCase) || input.StartsWith("/notes add ", StringComparison.OrdinalIgnoreCase)))
            {
                var words = input[(input.StartsWith("/notes add ", StringComparison.OrdinalIgnoreCase) ? 11 : 6)..];
                try { state.Text = notesTray.Add(words); LeaveBox(sent); }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException) { state.Text = e.Message; }
                return;
            }
            if (owner == session) notesTray.Close();
            // design-live.md §6: Start a design's choices go with the request; the message box is Describe it.
            if (boxed && startPanel.IsOpen && input.Length > 0) { input = startPanel.Request(input); startPanel.Close(); draft.PlaceholderText = compactComposer ? "Ask for a change…" : "Ask for a change, or @ a file"; }
            // §18: the model is still loading. The message waits in this session with the text it has, and the box is free.
            if (!ModelReady)
            {
                held.Add((message ?? new(owner.Id, "")) with { Text = input });
                if (owner == session) LeaveBox(boxed ? sent : null);
                ShowHold(); Enable(); Save();
                return;
            }
            if (CurrentModel() is not { } profile) { Enable(); return; }
            // §7: the marks go with the message as a picture of the frame with them, and in words by element.
            var drawnMarks = custom == null ? CodeDesign.Live(owner.Id).Marks() : new Dictionary<string, IReadOnlyList<DesignMark>>();
            if (drawnMarks.Count > 0)
            {
                var pictures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var colour = "#" + ThemePalette.Tokens(page.ActualTheme == ElementTheme.Dark).Accent.ToString("X6");
                foreach (var (frame, marks) in drawnMarks)
                {
                    try { pictures[frame] = await CodeDesignRender.MarkedPicture(owner.Workspace, frame, marks, colour, CancellationToken.None); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Microsoft.Playwright.PlaywrightException or TimeoutException) { }
                }
                input = (input.Length > 0 ? input + "\n\n" : "") + DesignMarks.Text(drawnMarks, pictures);
                CodeDesign.Live(owner.Id).MarksSent = true;
            }
            // Files named with @ go to the model with the request, like "Reference selected file".
            if (input.Contains('@') && CodeFileMentions.Attach(owner, input, await FilesOf(owner)).Count > 0) RenderReferences();
            if (codeOperation != null || aiOperation != null || closing?.Begun == true) { if (boxed) RunInTheWay(); return; } // something else started meanwhile
            var active = owner; using var cancellation = new CancellationTokenSource(); codeOperation = cancellation; aiOperation = cancellation; working = active; untold.Remove(active.Id);
            if (active == session) { followTail = true; pendingTranscriptTail = true; draftSave.Stop(); }
            // Enable comes with the engine below. Before that it would switch the box off for a moment, and the keyboard would leave it.
            if (active == session) designPanel.Reload(null);
            // The model stays loaded until this request ends; the session remembers which one answered.
            var answering = modelServing.Hold(profile.Id); active.Model = profile.Id;
            // The model's record (model-records.json) gets this run when it ends, however it ends.
            int firstActivity = active.Activities.Count; var runStarted = DateTimeOffset.UtcNow; string? runFailure = null; runPeakPrompt = 0;
            try
            {
                // Model progress can arrive from the stream reader off the UI thread; the activity line itself belongs to the frame tick.
                var model = ModelFor(active, profile, value => OnUi(() => { if (active == session) context.Text = value; }), value => OnUi(() => active.Detail = value));
                CodeEngine engine = null!;
                int turns = active.Turns.Count; bool taken = false;
                // The engine has the message once its turn is there. What was sent leaves the box then; anything else typed stays.
                void Taken()
                {
                    if (message != null) active.Draft = held.Taken(message, active.Draft); else onItsWay.Remove(active.Id);
                    if (active == session) LeaveBox(boxed ? sent : null);
                    ShowHold(); RenderReferences();
                }
                engine = new CodeEngine(store, model, (request, token) => AskInTurn(active, request, token), () => { if (!taken && active.Turns.Count > turns) { taken = true; OnUi(Taken); } RefreshRun(active); })
                {
                    ModelName = NameOf(profile),
                    // models-page.md "When the model can't read images": the request lets go of its model while the card
                    // waits, so another can take its place, and carries on with the one in use afterwards.
                    OfferImages = (_, token) => OnUiAsync(async () =>
                    {
                        answering.Dispose();
                        try { await questions.Ask(active.Id, async () => { await AskForImages(active, profile, token); return true; }, token); }
                        finally
                        {
                            var next = CurrentModel() ?? profile; answering = modelServing.Hold(next.Id);
                            if (next.Id != profile.Id) { profile = next; model.SwitchTo(next, KeyOf(next)); active.Model = next.Id; engine.ModelName = NameOf(next); }
                        }
                    })
                };
                liveEngine=engine;liveOwner=active;Enable();
                active.ActionLimit = CodeStepLimit.ForRun(Store.Root); // Settings › General › Step limit, shared with /steps; none by default
                // Continue (harness-speed §8) resumes through the engine; anything else is a new request.
                var task = custom != null ? custom(engine, active, cancellation.Token) : resume && CodeEngine.CanContinue(active) ? engine.Continue(active, cancellation.Token) : engine.Run(active, input, cancellation.Token, includeReview: true);
                await task;
                // Resolve deferred link findings before the completed turn builds its frame card.
                if (active == session) { designPanel.Reload(null); RenderTranscript(); RenderTabs(); Arrange(); state.Text = active.Detail; title.Text = active.Title; }
                // design-live.md §2: Build it that changed files ends with Compare: the approved frame and the built page.
                if (custom == null && CodeDesign.IsBuildRequest(input) && active == session && active.Turns.LastOrDefault(t => t.Role == "user") is { } built
                    && built.Edits.Any(e => !CodeDesign.InDesign(e.Path)) && CodeDesign.BuiltFrame(input) is { } builtFrame)
                {
                    var builtPage = built.Edits.Select(e => CodeDesign.Normalize(e.Path)).FirstOrDefault(p => !CodeDesign.InDesign(p) && CodeWebsite.IsPage(p));
                    _ = WindowWork.Run(() => CompareBuilt(active, builtFrame, builtPage));
                }
                // Another session of the same project that is open has the changed files too.
                try
                {
                    if (session is { } shown && shown.Workspace == active.Workspace)
                    {
                        var listing = await Task.Run(() => new CodeWorkspace(active.Workspace).Files(".", 1000));
                        if (shown == session)
                        {
                            allFiles = listing.Files; RenderFiles();
                            fileState.Text = $"{allFiles.Length} files" + (listing.Truncated ? " · bounded listing" : "");
                            await RefreshGit(shown);
                        }
                    }
                }
                catch (Exception error) { fileState.Text = "File listing refresh failed · " + error.Message; }
            }
            catch (Exception error) { Say(active, error.Message); runFailure = error.Message; }
            finally { answering.Dispose(); var recordPeak = runPeakPrompt; _ = Task.Run(() => ModelAbilities.RecordRun(active, profile, firstActivity, runStarted, recordPeak, runFailure));
                // design-live.md §7: drawings clear when the run that answered them ends, as comment pins do.
                if (CodeDesign.Live(active.Id) is { MarksSent: true } sentMarks) { sentMarks.ClearMarks(); sentMarks.MarksSent = false; CodeDesign.RaiseLive(active.Workspace); }liveEngine=null;liveOwner=null;working=null;RenderReferences();codeOperation = null; if (active == session) designPanel.Reload(null); if (aiOperation == cancellation) aiOperation = null; if (active == session) { ShowDraft(); ShowAsk(CodeAskCause.Arrived); } Enable(); updating = true; RenderProjects(); updating = false; ShowMood();
                bool saved = active == session && TrySaveCurrent() && active.SaveWarning == null;
                if (active == session)
                {
                    footerText.Text = (project?.Name ?? Path.GetFileName(active.Workspace)) +
                        (saved ? " · Session saved locally" : " · Session not saved");
                    if (!saved || runFailure != null) RenderTranscript();
                }
                else if (state.Text == runsElsewhere) state.Text = session?.Detail ?? ""; // it runs no more
            }
        }
    }
}
