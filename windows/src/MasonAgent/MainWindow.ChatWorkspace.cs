using System.Data;
using System.Text;
using System.Text.Json;
using Mason.Code;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using Windows.System;

namespace Mason;

public sealed partial class MainWindow
{
    Action? refreshNativeChatProfiles;
    ChatLibrary? nativeChatLibrary;
    [Microsoft.UI.Xaml.Data.Bindable]
    sealed record ChatHistoryItem(ChatConversation Conversation, string Section)
    {
        public string Title => Conversation.Title;
        public string Preview => Conversation.Turns.FirstOrDefault(t => t.Role == "user")?.Text ?? "Start a conversation";
        public Visibility SectionVisibility => Section.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        public override string ToString() => Title;
    }
    /// <summary>Opens Chat with its saved chats when they could not be read before; null once it has them.</summary>
    Action? openChatLibrary;
    /// <summary>The Chat page. While the saved chats can't be read it says so. It opens with them as soon as they can be read,
    /// without a restart (docs/design/review-fixes.md §26).</summary>
    FrameworkElement BuildChatPage()
    {
        var place = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, IsTabStop = false };
        void Open()
        {
            var page = BuildChatWorkspace();
            if (nativeChatLibrary != null) openChatLibrary = null;
            else
            {
                var again = Button("Try again", (_, _) => openChatLibrary?.Invoke()); again.HorizontalAlignment = HorizontalAlignment.Center;
                page = Stack(page, again); page.VerticalAlignment = VerticalAlignment.Center;
            }
            place.Content = page;
        }
        openChatLibrary = () => { Open(); RefreshSidebar(); };
        Open(); return place;
    }
    FrameworkElement BuildChatWorkspace()
    {
        try { nativeChatLibrary = new ChatLibrary(Store.Root); }
        catch (Exception error) { return TroubleNotice("Chat history is unavailable", error.Message, "Close any other Mason Agent window using this profile, or restore chat-library.json from a backup. The original history has not been replaced."); }
        var library = nativeChatLibrary; var saved = library.State;
        var conversation = saved.Conversations.FirstOrDefault(c => c.Id == saved.Selected) ?? saved.Conversations.OrderByDescending(c => c.Updated).FirstOrDefault() ?? library.New();
        var layout = new Grid { ColumnSpacing = 16 };
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(250) });
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star), MinWidth = 300 });
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(360) });
        var historySearch = new TextBox { PlaceholderText = "Search conversations…" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(historySearch, "Search conversations");
        var history = new ListView { SelectionMode = ListViewSelectionMode.Single, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        void UpdateHistorySelection()
        {
            foreach (var key in new[] { "ListViewItemBackgroundSelected", "ListViewItemBackgroundSelectedPointerOver", "ListViewItemBackgroundSelectedPressed" })
            {
                if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) history.Resources.Remove(key);
                else history.Resources[key] = new SolidColorBrush(history.ActualTheme == ElementTheme.Dark ? ThemePalette.AccentAlpha(true, 46) : ThemePalette.AccentAlpha(false, 30));
            }
        }
        history.Loaded += (_, _) => UpdateHistorySelection(); history.ActualThemeChanged += (_, _) => UpdateHistorySelection();
        history.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><StackPanel Spacing='4' Padding='8,7'><TextBlock Text='{Binding Section}' Visibility='{Binding SectionVisibility}' FontSize='12' Opacity='.65'/><TextBlock Text='{Binding Title}' FontSize='14' FontWeight='SemiBold' MaxLines='1' TextTrimming='CharacterEllipsis'/><TextBlock Text='{Binding Preview}' FontSize='12' Opacity='.7' MaxLines='1' TextTrimming='CharacterEllipsis'/></StackPanel></DataTemplate>");
        var title = new TextBlock { Text = conversation.Title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center }; title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.MaxLines = 1; title.TextTrimming = TextTrimming.CharacterEllipsis;
        var modelState = Text("Chat", 12); modelState.Opacity = .75;
        var message = new TextBox { PlaceholderText = "Ask anything", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 52, MaxHeight = 200, FontSize = 14, Padding = new Thickness(14, 12, 14, 0), MaxLength = LocalAiClient.ChatTextLimit, BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(message, "Chat message"); ComposerBox(message);
        var attachmentRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var attachmentHint = Text("", 12); attachmentHint.Opacity = .7;
        var cancelEdit = new HyperlinkButton { Content = "Cancel edit", FontSize = 11, Padding = new Thickness(4, 0, 4, 0), MinHeight = 0, Visibility = Visibility.Collapsed };
        var state = Text("Messages and conversation history stay on this computer.", 12); state.IsTextSelectionEnabled = true;
        var transcript = new StackPanel { Spacing = 18, MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(24, 20, 24, 18) };
        var transcriptScroll = new ScrollViewer { Content = transcript, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid? welcomeHost = null; // centred vertically while the conversation is empty
        // The answer streaming now (live-runs.md) and its rows; message actions to enable or retire without a rebuild.
        ChatTurn? chatStreaming = null; LiveTurnView? chatLiveView = null;
        var turnActions = new List<Control>(); var lastActions = new List<Button>();
        var welcomeArt = MasonryBackdrop(transcriptScroll); // behind the welcome only
        transcriptScroll.SizeChanged += (_, _) => { transcript.Width = Math.Max(200, Math.Min(720, transcriptScroll.ActualWidth - 48)); if (welcomeHost != null) FitWelcome(welcomeHost, transcriptScroll.ActualHeight - 40); };
        var previewHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        var artifacts = new ComboBox { PlaceholderText = "Choose a message or attachment", HorizontalAlignment = HorizontalAlignment.Stretch };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(artifacts, "What Preview shows");
        var previewMode = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(previewMode, "Preview view");
        var previewNote = Text("", 12); previewNote.Opacity = .7;
        IDisposable? previewResource = null; int previewGeneration = 0; bool loading = false, refreshingHistory = false, busy = false, followTail = true, configuringPreview = false;
        bool wrote = false; object? handed = null; // whether the box had the keyboard when the answer began, and what has it since
        string? forcedPanel = null; bool referenceOpen = false; CancellationTokenSource? previewCancel = null;
        // The reply block Preview draws now; a block says "Showing in Preview" only while the panel is open on it.
        string? previewDrawn = null;
        Button libraryToggle = null!, previewToggle = null!, newChat = null!, attach = null!, send = null!, stop = null!;
        // small-model-harness.md §7: "No model is running." above the message box, with Load and Open Models.
        var (chatModelLine, showChatGate) = ModelGateLine();
        var held = new HeldChatMessage<ChatTurn>(); Border holdLine = null!; // a message sent while a model loads (review-fixes.md §18)
        Grid libraryPanel = null!, previewPanel = null!;
        // Preview's width: 0 follows the window (27%, 300–420 px); dragging its left edge keeps the width chosen.
        double previewWidth = preferences.ChatPreviewWidth;
        PanelDivider previewSeam = null!;
        chatPreviewShowing = () => previewPanel?.Visibility == Visibility.Visible ? previewDrawn : null;
        var saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        // Saved chats that can't be read are named here for as long as they are in the file.
        var unreadChats = Muted("", 11); ToolTipService.SetToolTip(unreadChats, "Left as it is in " + System.IO.Path.Combine(Store.Root, "chat-library.json"));
        void ShowUnread() { unreadChats.Text = library.UnreadNotice; unreadChats.Visibility = unreadChats.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible; }
        ShowUnread();
        void Save()
        {
            try { library.Save(); ShowUnread(); }
            catch (Exception error) { state.Text = "History was not saved: " + error.Message + " · Export this conversation before closing."; }
            RefreshSidebar(); // the list marks the chat that is open, saved or not
        }
        void SaveSoon() { saveTimer.Stop(); saveTimer.Start(); }
        saveTimer.Tick += (_, _) => WindowWork.Run(() => { saveTimer.Stop(); Save(); });
        var system = new TextBox { Header = "System instructions", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxLength = 4000, MinHeight = 100 };
        ChatServerInfo? serverInfo = null; int serverGeneration = 0; bool serverUnreachable = false;
        var contextStatus = Text("Choose a model to inspect its loaded context and controls.", 12); contextStatus.IsTextSelectionEnabled = true;
        var budgetStatus = Text("Token usage is checked before sending. Reasoning and the answer share the output budget.", 11); budgetStatus.Opacity = .7;
        var contextUsage = Text("Context usage · choose a model", 12); contextUsage.IsTextSelectionEnabled = true; contextUsage.Opacity = .8;
        var contextMeter = BrandControl(new ProgressBar { Minimum = 0, Maximum = 100, Height = 4, HorizontalAlignment = HorizontalAlignment.Stretch });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(contextMeter, "Prompt context usage percent");
        var compactionNote = Text($"Automatic compaction at {ChatCompactor.TriggerPercent}% · originals stay in the library", 11); compactionNote.Opacity = .7;
        var reviewSummary = Button("View summary", (_, _) =>
        {
            if (ChatCompactionHistory.Active(conversation) is {} summary) ShowArtifact(new("Conversation summary", "markdown", summary.Markdown));
        });
        reviewSummary.Visibility = Visibility.Collapsed;
        var autoCompact = new ToggleSwitch { Header = "Automatic conversation compaction", OnContent = "Summarize older messages when context fills", OffContent = "Use full history without summaries" };
        var usageTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        CancellationTokenSource? usageCancellation = null; int usageGeneration = 0;
        // docs/design/review-fixes.md §9: a line over the message box says what the model does not get of the conversation. It is
        // about the last answer, so it goes while a message is answered, and the lines about the model come before it.
        var shortened = Muted("", 12); shortened.TextWrapping = TextWrapping.Wrap; shortened.Visibility = Visibility.Collapsed; AutomationProperties.SetLiveSetting(shortened, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        void ShowShortened()
        {
            var words = busy || held.In(conversation.Id) || chatModelLine.Visibility == Visibility.Visible ? "" : ChatCompactionHistory.Note(conversation);
            if (shortened.Text != words) shortened.Text = words;
            shortened.Visibility = words.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        void SummaryIndicator()
        {
            ShowShortened();
            var summary = ChatCompactionHistory.Active(conversation);
            reviewSummary.Visibility = summary == null ? Visibility.Collapsed : Visibility.Visible;
            compactionNote.Text = summary?.Description ?? (conversation.AutomaticCompaction ? $"Automatic compaction at {ChatCompactor.TriggerPercent}% · originals stay in the library" : "Automatic compaction off · full history is used");
            if (summary == null && conversation.Compactions.Count > 0 && conversation.AutomaticCompaction)
                compactionNote.Text += " · an earlier summary no longer matches these messages, so they are all used";
            if (conversation.CompactionStatus.Length > 0) compactionNote.Text += "\n" + conversation.CompactionStatus;
        }
        void QueueContextUsage()
        {
            usageTimer.Stop(); usageCancellation?.Cancel(); usageGeneration++; SummaryIndicator();
            if (busy) return;
            if (serverUnreachable) { contextMeter.Value = 0; contextUsage.Text = "Context usage unavailable · the selected model is not reachable; start it or choose another connection"; return; }
            if (serverInfo?.ExactContext != true) { contextMeter.Value = 0; contextUsage.Text = "Context usage unavailable · this connection does not report exact prompt tokens" + (serverInfo?.RestrictedTextAdapter == true ? ". Restart the managed model to enable it." : ""); return; }
            contextUsage.Text = "Counting context…"; usageTimer.Start();
        }
        usageTimer.Tick += async (_, _) => await WindowWork.Run(async () =>
        {
            usageTimer.Stop(); if (busy || CurrentModel() is not {} profile || serverInfo is not {} info) return;
            var selected = conversation; int generation = usageGeneration;
            using var cancellation = new CancellationTokenSource(); usageCancellation = cancellation;
            try
            {
                var input = ChatRequests.UserContent(Typed(message), selected.BoxAttachments);
                int? before = selected.Edit is { } edit ? selected.Turns.FindIndex(t => t.Id == edit.Turn) : null;
                var request = ChatRequests.BuildRaw(selected, input, before, thinking: ChatRequests.ThinkingFrom(selected, info));
                if (!ChatCompactor.Countable(request)) { contextMeter.Value = 100; contextUsage.Text = "History needs compaction before sending · exact full-history count unavailable"; return; }
                using var client = new LocalAiClient();
                var measured = await client.MeasureChat(profile, KeyOf(profile), request, selected.Generation, info, cancellation.Token, allowEmptyDraft: true);
                if (generation != usageGeneration || selected != conversation || measured == null) return;
                double percent = (double)measured.Prompt / measured.Context * 100;
                contextMeter.Value = Math.Min(100, percent);
                contextUsage.Text = $"Context{(message.Text.Length > 0 ? " with draft" : " before next message")} · {measured.Prompt:N0} / {measured.Context:N0} tokens ({percent:0.#}%)";
                if (info.DecoderContext is int decoder) contextUsage.Text += $" · separate output: {decoder:N0} tokens";
                if (percent >= ChatCompactor.TriggerPercent && selected.AutomaticCompaction) contextUsage.Text += " · compaction at Send";
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { if (generation == usageGeneration) { contextMeter.Value = 0; contextUsage.Text = "Context count unavailable · " + error.Message; } }
            finally { if (usageCancellation == cancellation) usageCancellation = null; }
        });
        var tokens = new NumberBox { Header = "Maximum output tokens · blank = Automatic", PlaceholderText = "Automatic · use available output", Minimum = 1, Maximum = int.MaxValue, SmallChange = 256 };
        var automaticOutput = Button("Use Automatic output", (_, _) => { tokens.Value = double.NaN; });
        var answerSpace = new NumberBox { Header = "Answer headroom · % of output", Minimum = 1, Maximum = 100, SmallChange = 1 };
        // Thinking belongs to the conversation; older ones hold "default" (auto) and "max" (high).
        var (thinking, showThinking) = ThinkingButton(() => conversation.Generation.Reasoning, choice => { conversation.Generation.Reasoning = CodeThinking.ForChat(choice); BudgetPreview(); QueueContextUsage(); SaveSoon(); }, code: false);
        void BudgetPreview()
        {
            if (busy) return;
            if (conversation.MaxTokens is int total)
            {
                var plan = ChatBudgetPlan.Resolve(total, conversation.Generation, serverInfo?.Reasoning == true);
                budgetStatus.Text = $"Custom output: {total:N0} tokens" + (plan.Reasoning is int reasoning ? $" · reasoning ≤ {reasoning:N0} · answer headroom {plan.AnswerReserve:N0}" : "") +
                    (plan.ReasoningAdjusted ? " · reasoning reduced to leave answer space" : "") + " · exact context fit checked at Send";
            }
            else budgetStatus.Text = (serverInfo?.DecoderContext is int decoder ? $"Automatic output · up to {decoder:N0} tokens in the separate decoder window" : "Automatic output · uses remaining context at Send") + (serverInfo?.Reasoning == true ? $" · {conversation.Generation.AnswerReservePercent}% answer headroom; unused reasoning space stays available" : "");
        }
        var numeric = new List<(NumberBox Box, Func<ChatGenerationOptions,double?> Read, Action<ChatGenerationOptions,double?> Write, bool Llama)>();
        var defaults = new List<(NumberBox Box, string Key)>();
        NumberBox Sampling(string label, double minimum, double maximum, double step, Func<ChatGenerationOptions,double?> read, Action<ChatGenerationOptions,double?> write, bool llama = false, string key = "")
        {
            var box = new NumberBox { Header = label, PlaceholderText = "Model default", Minimum = minimum, Maximum = maximum, SmallChange = step, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            numeric.Add((box, read, write, llama)); if (key.Length > 0) defaults.Add((box, key));
            box.ValueChanged += (_, _) => { if (!loading) { write(conversation.Generation, double.IsNaN(box.Value) ? null : box.Value); SaveSoon(); } };
            return box;
        }
        var sampling = Stack(Text("An empty field uses the value it shows.", 12),
            Sampling("Temperature",0,2,.1,g=>g.Temperature,(g,v)=>g.Temperature=v,key:"temperature"),
            Sampling("Top P",0,1,.05,g=>g.TopP,(g,v)=>g.TopP=v,key:"top_p"),
            Sampling("Top K",0,int.MaxValue,1,g=>g.TopK,(g,v)=>g.TopK=v.HasValue?(int)v:null,true,"top_k"),
            Sampling("Min P",0,1,.01,g=>g.MinP,(g,v)=>g.MinP=v,true,"min_p"),
            Sampling("Typical P",0,1,.05,g=>g.TypicalP,(g,v)=>g.TypicalP=v,true),
            Sampling("Repeat penalty",0,2,.05,g=>g.RepeatPenalty,(g,v)=>g.RepeatPenalty=v,true,"repeat_penalty"),
            Sampling("Presence penalty",-2,2,.1,g=>g.PresencePenalty,(g,v)=>g.PresencePenalty=v),
            Sampling("Frequency penalty",-2,2,.1,g=>g.FrequencyPenalty,(g,v)=>g.FrequencyPenalty=v),
            Sampling("Seed · -1 for random",-1,int.MaxValue,1,g=>g.Seed,(g,v)=>g.Seed=v.HasValue?(int)v:null));
        var timeoutChoice = new NumberBox { Header = "Stop waiting after silence · minutes", Minimum = 1, Maximum = 120, SmallChange = 1 };
        var stops = new TextBox { Header = "Stop sequences · one per line, up to eight", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70, MaxLength = 2056 };
        var stopsReason = ReasonLine();
        var jsonOutput = new ToggleSwitch { Header = "Output format", OffContent = "Text / Markdown", OnContent = "JSON object" };
        var parseReasoning = new ToggleSwitch { Header = "Separate reasoning from the answer", OffContent = "Raw model output", OnContent = "Reasoning in its own section" };
        void LoadSettings()
        {
            bool wasLoading = loading; loading = true;
            try { tokens.Value = conversation.MaxTokens ?? double.NaN; answerSpace.Value = conversation.Generation.AnswerReservePercent; foreach(var item in numeric)item.Box.Value=item.Read(conversation.Generation)??double.NaN; timeoutChoice.Value=conversation.Generation.TimeoutMinutes; stops.Text=string.Join("\n",conversation.Generation.Stop); jsonOutput.IsOn=conversation.Generation.JsonOutput; parseReasoning.IsOn=conversation.Generation.ParseReasoning; }
            finally { loading = wasLoading; }
            autoCompact.IsOn = conversation.AutomaticCompaction;
            BudgetPreview();
        }
        var resetSettings = Button("Reset generation and use Automatic output", (_, _) => { conversation.Generation = new(); conversation.MaxTokens = null; LoadSettings(); SaveSoon(); });
        var options = new Flyout { Content = new ScrollViewer { Content = Stack(Text("Conversation settings", 21), contextStatus, system, tokens, automaticOutput, autoCompact,
            Text($"When a conversation fills {ChatCompactor.TriggerPercent}% of the model's context, the older messages are summarized for the model, with your own words beside the summary. If that isn't enough, the oldest are left out. A line over the message box says so, and every message stays in the conversation.", 12),
            Text("Automatic uses the shared window left after the exact prompt, or the independent output window for encoder–decoder models, with no fixed app output ceiling. Servers without exact token discovery manage their own Automatic output. Reasoning caps leave answer headroom; unused thinking space is available for the answer.", 12),
            new Expander { Header="Sampling & penalties", Content=sampling, HorizontalAlignment=HorizontalAlignment.Stretch, HorizontalContentAlignment=HorizontalAlignment.Stretch },
            new Expander { Header="Output & advanced", Content=Stack(answerSpace,jsonOutput,Stack2(stops,stopsReason),parseReasoning,timeoutChoice), HorizontalAlignment=HorizontalAlignment.Stretch, HorizontalContentAlignment=HorizontalAlignment.Stretch },
            resetSettings, Text("Settings are saved with this conversation. PDF and images are preview only for this text connection.", 12)), Width = 410, MaxHeight = 620 } };
        var settingsButton = ChatIcon("Conversation settings", "\uE713", (_, _) => { }); settingsButton.Flyout = Fluent.Acrylic(options);
        settingsButton.Content = MotifIcon(Fluent.Motif.Settings, 16);
        // "What Mason can use" in this chat: the web, skills and MCP, saved with the conversation. Offered only to a model that can call tools.
        ToggleSwitch ChatToolSwitch(string name) { var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center }; AutomationProperties.SetName(toggle, "Use " + name); return toggle; }
        var webTools = ChatToolSwitch("Web search and pages");
        var skillTools = ChatToolSwitch("Skills");
        var mcpTools = ChatToolSwitch("Connectors · MCP");
        FrameworkElement ChatToolRow(string name, string detail, ToggleSwitch toggle)
        {
            var line = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 4, 0, 4) };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var words = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            words.Children.Add(new TextBlock { Text = name, Style = Token("MasonBody") });
            words.Children.Add(new TextBlock { Text = detail, Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap });
            line.Children.Add(words); Grid.SetColumn(toggle, 1); line.Children.Add(toggle);
            AutomationProperties.SetName(line, "Use " + name);
            return line;
        }
        var toolsNote = Text("", 12); toolsNote.Opacity = .75; toolsNote.TextWrapping = TextWrapping.Wrap; toolsNote.MaxWidth = 340;
        var toolsSubtitle = new TextBlock { Text = "This chat", Style = Token("MasonCaptionSecondary") };
        var toolsLabel = new TextBlock { Text = "Tools", VerticalAlignment = VerticalAlignment.Center };
        var toolsButton = new Button { Content = Row(Glyph("\uE90F", 14), toolsLabel), Padding = new Thickness(10, 6, 10, 6), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toolsButton, "What Mason can use");
        Flyout toolsFlyout = null!;
        var addChatTools = Button("Add tools…", async (_, _) => { toolsFlyout.Hide(); await ShowAddTools(null); ToolSwitches(); }, true);
        var toolsPanel = Stack(Stack2(new TextBlock { Text = "What Mason can use", Style = Token("MasonBodyStrong") }, toolsSubtitle),
            Stack2(ChatToolRow("Web search and pages", "Read pages and search; every new site asks", webTools), ChatToolRow("Skills", "Skills from extensions and this computer", skillTools), ChatToolRow("Connectors · MCP", "Your connectors' allowed tools; every call asks", mcpTools)),
            toolsNote, addChatTools);
        toolsPanel.Width = 360;
        toolsFlyout = Fluent.Acrylic(new Flyout { Content = toolsPanel });
        toolsButton.Flyout = toolsFlyout;
        void ToolSwitches()
        {
            bool was = loading; loading = true;
            try { webTools.IsOn = conversation.Tools.Web; skillTools.IsOn = conversation.Tools.Skills; mcpTools.IsOn = conversation.Tools.Mcp; }
            finally { loading = was; }
            bool supported = ChatTools.Supported(serverInfo);
            webTools.IsEnabled = skillTools.IsEnabled = mcpTools.IsEnabled = supported && !busy;
            toolsNote.Text = !supported ? ChatTools.Unsupported : ChatTools.InternetOn(Store.Root) ? "Saved with this conversation."
                : "Saved with this conversation. " + (CodeNetworkSettings.ComputerProblem(Store.Root) is { } unread ? unread + " It counts as off, so Web stays off." : "The internet is off on this computer, so Web stays off.");
            var on = new[] { conversation.Tools.Web ? "Web search and pages" : null, conversation.Tools.Skills ? "Skills" : null, conversation.Tools.Mcp ? "Connectors · MCP" : null }.OfType<string>().ToArray();
            toolsLabel.Text = "Tools " + on.Length;
            toolsSubtitle.Text = "This chat · " + on.Length + " on";
            ToolTipService.SetToolTip(toolsButton, supported ? "Tools: " + (on.Length == 0 ? "none" : string.Join(", ", on)) : ChatTools.Unsupported);
            toolsButton.Opacity = supported ? 1 : .55;
        }
        webTools.Toggled += (_, _) => { if (!loading) { conversation.Tools.Web = webTools.IsOn; SaveSoon(); ToolSwitches(); } };
        skillTools.Toggled += (_, _) => { if (!loading) { conversation.Tools.Skills = skillTools.IsOn; SaveSoon(); ToolSwitches(); } };
        mcpTools.Toggled += (_, _) => { if (!loading) { conversation.Tools.Mcp = mcpTools.IsOn; SaveSoon(); ToolSwitches(); } };
        system.TextChanged += (_, _) => { if (!loading) { conversation.SystemPrompt = Typed(system); QueueContextUsage(); SaveSoon(); } };
        autoCompact.Toggled += (_, _) => { if (!loading) { conversation.AutomaticCompaction = autoCompact.IsOn; RenderTranscript(); QueueContextUsage(); SaveSoon(); } };
        tokens.ValueChanged += (_, _) => { if (!loading && (double.IsNaN(tokens.Value) || double.IsFinite(tokens.Value) && tokens.Value is >= 1 and <= int.MaxValue && tokens.Value == Math.Truncate(tokens.Value))) { conversation.MaxTokens = double.IsNaN(tokens.Value) ? null : (int)tokens.Value; BudgetPreview(); SaveSoon(); } };
        answerSpace.ValueChanged += (_, _) => { if (!loading && double.IsFinite(answerSpace.Value) && answerSpace.Value is >= 1 and <= 100 && answerSpace.Value == Math.Truncate(answerSpace.Value)) { conversation.Generation.AnswerReservePercent = (int)answerSpace.Value; BudgetPreview(); SaveSoon(); } };
        timeoutChoice.ValueChanged += (_, _) => { if (!loading && double.IsFinite(timeoutChoice.Value)) { conversation.Generation.TimeoutMinutes=(int)timeoutChoice.Value; SaveSoon(); } };
        stops.TextChanged += (_, _) =>
        {
            var (typed, problem) = ChatStops.FromBox(stops.Text); ShowReason(stopsReason, problem);
            if (!loading) { conversation.Generation.Stop = typed; SaveSoon(); }
        };
        jsonOutput.Toggled += (_, _) => { if (!loading) { conversation.Generation.JsonOutput=jsonOutput.IsOn; SaveSoon(); } };
        parseReasoning.Toggled += (_, _) => { if (!loading) { conversation.Generation.ParseReasoning=parseReasoning.IsOn; SaveSoon(); } };
        void ServerControls()
        {
            thinking.IsEnabled=!busy; showThinking(serverInfo is {} known ? known.Llama&&known.Reasoning : ModelThinks());
            foreach(var item in numeric)item.Box.IsEnabled=serverInfo?.RestrictedTextAdapter==true?item.Box.Header as string=="Temperature":!item.Llama||serverInfo?.Llama==true;
            stops.IsEnabled=jsonOutput.IsEnabled=serverInfo?.RestrictedTextAdapter!=true;
            parseReasoning.IsEnabled=serverInfo?.Llama==true;
            answerSpace.IsEnabled=serverInfo?.Llama==true && serverInfo.Reasoning;
            ToolSwitches();
        }
        void ShowServerInfo(ChatServerInfo info)
        {
            contextStatus.Text=$"Model capacity: {(info.ModelCapacity is int max?$"{max:N0}":"not reported")} tokens · Loaded window: {(info.Context is int ctx?$"{ctx:N0}":"not reported")} tokens. "+(info.Reasoning?"Reasoning controls detected.":"Reasoning controls not detected for this model.");
            if(info.DecoderContext is int decoder) contextStatus.Text+=$" Separate output window: {decoder:N0} tokens (decoder start already reserved).";
            if(info.RestrictedTextAdapter)contextStatus.Text+=" "+info.Detail;
            modelState.Text="Chat";
        }
        async Task RefreshServer()
        {
            if(!layout.IsLoaded || layout.Visibility!=Visibility.Visible || busy || loadedPreview!=null)return;
            int generation=++serverGeneration; serverInfo=null; serverUnreachable=false; ServerControls();
            usageTimer.Stop(); usageCancellation?.Cancel(); usageGeneration++; contextMeter.Value=0;
            budgetStatus.Text="Token usage is checked before sending. Reasoning and the answer share the output budget.";
            if(CurrentModel() is not AiEndpointProfile profile){contextUsage.Text="Choose a model to inspect context usage.";contextStatus.Text="Choose a model to inspect its loaded context and controls.";return;}
            var author=await AuthorSampling(profile); if(generation!=serverGeneration)return;
            void Defaults(CodeSampling? used){foreach(var (box,key) in defaults)box.PlaceholderText=EmptySetting(key,used,author);}
            Defaults(null);
            contextUsage.Text="Inspecting model context…";
            contextStatus.Text="Inspecting the selected server…";
            try
            {
                using var client=new LocalAiClient(); var info=await client.ChatServer(profile,KeyOf(profile),default);
                if(generation!=serverGeneration)return; serverInfo=info; Defaults(info.Sampling);
                ShowServerInfo(info);
            }
            catch(Exception error){if(generation==serverGeneration){serverUnreachable=true;contextStatus.Text=error.Message;modelState.Text="Connection unavailable · check Models";}}
            finally { if(generation==serverGeneration){ServerControls(); BudgetPreview(); QueueContextUsage();} }
        }
        // mason chat shares this history: take in what it added or changed before listing or opening conversations.
        void Sync()
        {
            if (busy) return;
            var before = conversation.Updated;
            try { library.Refresh(); ShowUnread(); }
            catch (Exception error) when (Mason.Code.CodeSavedFile.Failed(error)) { state.Text = "History could not be refreshed: " + error.Message; return; }
            if (!saved.Conversations.Contains(conversation)) conversation = saved.Conversations.OrderByDescending(c => c.Updated).FirstOrDefault() ?? library.New();
            if (conversation.Updated != before) { title.Text = conversation.Title; RenderTranscript(); }
        }
        void History()
        {
            Sync();
            refreshingHistory = true;
            var query = historySearch.Text.Trim(); string lastGroup = "";
            var items = saved.Conversations.Where(c => query.Length == 0 || c.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || c.Turns.Any(t => t.Text.Contains(query, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(c => c.Updated).Select(c =>
                {
                    var date = c.Updated.LocalDateTime.Date; var group = date == DateTime.Today ? "Today" : date == DateTime.Today.AddDays(-1) ? "Yesterday" : date.ToString("MMM d");
                    var row = new ChatHistoryItem(c, group == lastGroup ? "" : group); lastGroup = group; return row;
                }).ToArray();
            history.ItemsSource = items; history.SelectedItem = items.FirstOrDefault(i => i.Conversation.Id == conversation.Id); refreshingHistory = false;
        }
        libraryToggle = ChatIcon("Toggle conversation library", "\uE8FD", (_, _) => { saved.LibraryOpen = layout.ColumnDefinitions[0].Width.Value == 0; forcedPanel = saved.LibraryOpen ? "library" : null; Arrange(); Save(); });
        previewToggle = ChatIcon("Show or hide Preview", "\uE8A5", (_, _) => { referenceOpen = saved.PreviewOpen = layout.ColumnDefinitions[2].Width.Value == 0; forcedPanel = saved.PreviewOpen ? "preview" : null; Arrange(); Save(); });
        var libraryClose = ChatIcon("Collapse conversation library", "\uE8FC", (_, _) => { saved.LibraryOpen = false; forcedPanel = null; Arrange(); Save(); });
        var previewClose = ChatIcon("Close Preview", "\uE711", (_, _) => { referenceOpen = saved.PreviewOpen = false; forcedPanel = null; Arrange(); Save(); });
        void ShowArtifact(ChatArtifact artifact)
        {
            var items = artifacts.ItemsSource as List<ChatArtifact> ?? [];
            if (!items.Contains(artifact)) { items.Add(artifact); artifacts.ItemsSource = null; artifacts.ItemsSource = items; }
            artifacts.Visibility = previewMode.Visibility = Visibility.Visible;
            referenceOpen = saved.PreviewOpen = true; forcedPanel = "preview"; artifacts.SelectedItem = artifact; Arrange(); SaveSoon();
        }
        // While a picture or PDF page is decoded, the reference panel shows its shape instead of standing empty.
        FrameworkElement PreviewSkeleton() => Scroller(Fluent.Skeleton(.45, .95, .9, .8, .6));
        FrameworkElement Scroller(FrameworkElement element) => new ScrollViewer { Content = element, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(6, 10, 6, 10) };
        void RefreshArtifacts()
        {
            var previous = artifacts.SelectedItem as ChatArtifact;
            var list = ChatContent.Artifacts(conversation); artifacts.ItemsSource = list;
            artifacts.SelectedItem = list.FirstOrDefault(a => a.Attachment?.Id == previous?.Attachment?.Id && a.Name == previous?.Name && a.Content == previous?.Content) ?? list.LastOrDefault();
            artifacts.Visibility = previewMode.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (list.Count == 0) { previewDrawn = null; SyncPreviewMark(); previewNote.Text = ""; previewHost.Content = Scroller(Stack(Text("Preview", 18), Muted("Open an attachment, a table, a chart, or a message to view it alongside your conversation.", 14))); previewMode.ItemsSource = null; }
        }
        void RenderDraft()
        {
            attachmentRow.Children.Clear();
            foreach (var file in conversation.BoxAttachments.ToArray())
            {
                var remove = ChatIcon("Remove " + file.Name, "\uE711", (_, _) => { conversation.BoxAttachments.Remove(file); RenderDraft(); RefreshArtifacts(); Save(); }); remove.IsEnabled = !busy && !message.IsReadOnly;
                attachmentRow.Children.Add(ChatSurface(Row(Button(file.Label, (_, _) => ShowArtifact(new(file.Name, file.Kind, file.Text, file))), remove), new Thickness(3)));
            }
            attachmentRow.Visibility = conversation.BoxAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            int sendable = conversation.BoxAttachments.Count(a => a.Sendable), previewOnly = conversation.BoxAttachments.Count - sendable;
            cancelEdit.Visibility = conversation.Edit != null && !busy ? Visibility.Visible : Visibility.Collapsed;
            attachmentHint.Text = conversation.Edit != null ? "Editing your last message · sending replaces its answer" + (conversation.Draft.Trim().Length > 0 || conversation.DraftAttachments.Count > 0 ? " · what you were writing comes back after it" : "") : sendable + previewOnly == 0 ? "" : $"{sendable} text attachment(s) included with your next message" + (previewOnly > 0 ? $" · {previewOnly} preview only" : "");
            QueueContextUsage();
        }
        // thread-first.md §1: a chat reads like a session thread. Your message is a right-aligned bubble; the reply is
        // plain text in the 720 px column. Message actions sit under each, small and quiet.
        // The reply reads in the order it happened (live-runs.md): "Thought for 8s", then text and tool rows interleaved.
        FrameworkElement ReplyBody(ChatTurn turn)
        {
            var body = new StackPanel { Spacing = 10 };
            if (turn.Reasoning.Length > 0) body.Children.Add(ThoughtRow(turn.ThoughtSeconds is double seconds ? "Thought for " + CodeLiveTurn.Elapsed(Math.Max(1, seconds)) : "Thought", turn.Reasoning));
            int from = 0;
            foreach (var step in turn.Steps)
            {
                if (step.At is int at && at > from && at <= turn.Text.Length)
                {
                    if (turn.Text[from..at].Trim().Length > 0) body.Children.Add(ChatMarkdown(turn.Text[from..at], ShowArtifact));
                    from = at;
                }
                body.Children.Add(ChatStepRow(step, OpenSearchSettings));
            }
            if (from < turn.Text.Length || from == 0) body.Children.Add(ChatMarkdown(turn.Text[from..], ShowArtifact));
            return body;
        }
        FrameworkElement RenderTurn(ChatTurn turn, Panel? host)
        {
            var block = Drawn(() => DrawTurn(turn), turn.Text);
            host?.Children.Add(block);
            return block;
        }
        FrameworkElement DrawTurn(ChatTurn turn)
        {
            bool mine = turn.Role == "user";
            var content = new StackPanel { Spacing = 10 };
            if (mine) content.Children.Add(ChatMarkdown(turn.Text, ShowArtifact));
            else content.Children.Add(ReplyBody(turn));
            foreach (var file in turn.Attachments) { var chip = Button(file.Label, (_, _) => ShowArtifact(new(file.Name, file.Kind, file.Text, file))); chip.Style = Token("MasonToolButton"); chip.HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left; content.Children.Add(chip); }
            var actions = Row(ChatIcon("Copy message", "", (_, _) => ChatCopy(turn.Text.ReplaceLineEndings("\n"))), ChatIcon("Open message in Preview", "", (_, _) => ShowArtifact(new("Message", "markdown", turn.Text))));
            if (turn.Role == "assistant" && turn == conversation.Turns.LastOrDefault()) { var retry = Button("Retry", async (_, _) => await Retry()); actions.Children.Add(retry); lastActions.Add(retry); }
            if (mine && turn == conversation.Turns.LastOrDefault(t => t.Role == "user"))
            {
                var edit = Button("Edit", (_, _) =>
                {
                    if (busy) return; if (conversation.Edit?.Turn != turn.Id) conversation.Edit = new(turn); ShowBox(); message.Focus(FocusState.Programmatic); message.SelectionStart = message.Text.Length;
                });
                actions.Children.Add(edit); lastActions.Add(edit);
            }
            foreach (var action in actions.Children.OfType<Control>()) { action.IsEnabled = !busy; turnActions.Add(action); }
            // Message actions are secondary to the message: 24 px, quiet, the time beside them.
            foreach (var action in actions.Children.OfType<Button>()) { action.Style = Token("MasonQuietButton"); action.MinWidth = 0; action.Height = 24; action.MinHeight = 0; action.Padding = new Thickness(6, 0, 6, 0); action.FontSize = 12; if (action.Content is FontIcon icon) icon.FontSize = 12; }
            var time = new TextBlock { Text = turn.At.ToLocalTime().ToString("t") + (mine || turn.Model.Length == 0 ? "" : " · " + turn.Model), Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
            actions.Children.Insert(0, time);
            actions.Spacing = 2; actions.HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            if (turn.State is not ("Complete" or "Streaming"))
                content.Children.Add(new TextBlock { Text = turn.State + " · incomplete answers are left out of later messages", Style = Token(turn.State is "Failed" or "No final answer" ? "MasonCaptionSecondary" : "MasonCaptionTertiary"), TextWrapping = TextWrapping.Wrap });
            if (turn.StatusDetail.Length > 0) content.Children.Add(new TextBlock { Text = turn.StatusDetail, Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap });
            // One quiet line of figures; the token budget behind them is in its tooltip, not in the default view.
            if (!string.IsNullOrWhiteSpace(turn.PerformanceSummary))
            {
                var figures = new TextBlock { Text = turn.PerformanceSummary, Style = Token("MasonCaptionTertiary"), FontSize = 11, TextWrapping = TextWrapping.Wrap };
                if (turn.BudgetSummary.Length > 0) ToolTipService.SetToolTip(figures, turn.BudgetSummary);
                content.Children.Add(figures);
            }
            var block = new StackPanel { Spacing = 4 };
            if (mine) { var bubble = new Border { Child = content, Style = Token("MasonBubble") }; AutomationProperties.SetName(bubble, "You: " + turn.Text); block.Children.Add(bubble); }
            else block.Children.Add(content);
            block.Children.Add(actions);
            return block;
        }
        void RenderTranscript()
        {
            // A rebuild (another conversation) appears at once; only the messages Send appends animate in (AppendMessages).
            transcript.ChildrenTransitions = null;
            if (LiveTrace.On) LiveTrace.Log("render", $"chat removed={transcript.Children.Count} rebuilt={transcript.Children.Count > 1}");
            transcript.Children.Clear(); welcomeHost = null; turnActions.Clear(); lastActions.Clear();
            if (conversation.Turns.Count == 0)
            {
                var welcome = ChatWelcome(message);
                FitWelcome(welcome, transcriptScroll.ActualHeight - 40); welcomeHost = welcome;
                transcript.Children.Add(welcome); welcomeArt.Visibility = Visibility.Collapsed; return;
            }
            welcomeArt.Visibility = Visibility.Collapsed;
            int firstRecent = 0;
            if (ChatCompactionHistory.Active(conversation) is {} compacted)
            {
                firstRecent = conversation.Turns.FindIndex(t => t.Id == compacted.ThroughTurnId) + 1;
                var originals = new StackPanel { Spacing = 18 }; int displayed = 0;
                Button moreOriginals = null!;
                void MoreOriginals()
                {
                    originals.Children.Remove(moreOriginals);
                    int end = Math.Min(firstRecent, displayed + 50);
                    for (; displayed < end; displayed++) RenderTurn(conversation.Turns[displayed], originals);
                    if (displayed < firstRecent) originals.Children.Add(moreOriginals);
                }
                moreOriginals = Button("Show 50 more original messages", (_, _) => MoreOriginals());
                var expander = new Expander { Header = $"Original messages · {firstRecent:N0} retained", Content = originals, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                expander.Expanding += (_, _) => { if (originals.Children.Count == 0) MoreOriginals(); };
                transcript.Children.Add(ChatSurface(Stack(Text("Older messages summarized", 17), Text(compacted.Description, 12),
                    Button("Review the summary used by this model", (_, _) => ShowArtifact(new("Conversation summary", "markdown", compacted.Markdown))), expander)));
            }
            foreach (var turn in conversation.Turns.Skip(firstRecent))
            {
                // The answer that is streaming is the live turn's rows; they move with the thread, never rebuilt.
                if (turn == chatStreaming && chatLiveView != null) { if (chatLiveView.Panel.Parent is Panel old) old.Children.Remove(chatLiveView.Panel); transcript.Children.Add(chatLiveView.Panel); }
                else RenderTurn(turn, transcript);
            }
        }
        void ProfileState()
        {
            var profile = CurrentModel();
            var (gate, gateModel) = ModelGateFor(profile);
            showChatGate(gate, gateModel); if (send != null) send.IsEnabled = CodeModelGates.CanSend(gate) && !message.IsReadOnly;
            ShowShortened();
        }
        void ShowHeld()
        {
            holdLine.Visibility = held.In(conversation.Id) ? Visibility.Visible : Visibility.Collapsed;
            message.IsReadOnly = held.InBox(conversation.Id); attach.IsEnabled = !busy && !message.IsReadOnly;
            RenderDraft(); ProfileState();
        }
        void GiveBack() { held.Stop(); ShowHeld(); }
        refreshNativeChatProfiles = () =>
        {
            if (busy) return;
            AdoptModel(conversation.ProfileId);
            ProfileState(); _ = RefreshServer();
        };
        void Select(ChatConversation selected)
        {
            Sync(); conversation = selected; saved.Selected = selected.Id; loading = true;
            state.Text = "Ready · draft context is counted by the selected local server; generation starts when you choose Send.";
            title.Text = conversation.Title; message.Text = conversation.Box; system.Text = conversation.SystemPrompt; LoadSettings(); loading = false;
            refreshNativeChatProfiles(); RenderTranscript(); ShowHeld(); RefreshArtifacts(); History(); Save();
            SendHeld();
        }
        void New()
        {
            if (busy) { state.Text = "Stop the current answer before opening another conversation."; return; }
            try { Select(library.New(CurrentModel()?.Id)); message.Focus(FocusState.Programmatic); }
            catch (Exception error) { state.Text = error.Message; }
        }
        // The title bar search opens conversations and starts new ones through these.
        openChatConversation = chosen => { if (busy) { status.Text = "Stop the current answer before opening another conversation."; return; } Navigate("Chat"); if (chosen != conversation) Select(chosen); };
        newNativeChat = () => New();
        currentChat = () => conversation;
        libraryToggle.Visibility = Visibility.Collapsed;
        history.SelectionChanged += (_, _) => { if (!refreshingHistory && !busy && history.SelectedItem is ChatHistoryItem item) Select(item.Conversation); };
        historySearch.TextChanged += (_, _) => History();
        // While a message is on its way the box is closed, and the chat keeps what was in it until the answer starts.
        message.TextChanged += (_, _) => { if (!loading && !busy) { conversation.Box = Typed(message); BudgetPreview(); QueueContextUsage(); SaveSoon(); } };
        newChat = Button("New chat", (_, _) => New(), true); newChat.HorizontalAlignment = HorizontalAlignment.Stretch;
        newChat.Content = Row(new FontIcon { Glyph = "\uE710", FontSize = 12 }, new TextBlock { Text = "New chat" });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(newChat, "New chat");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(history, "Conversations");
        var libraryHead = Toolbar(Text("Conversations", 18), libraryClose);
        libraryPanel = Vertical(Stack(libraryHead, newChat, historySearch), history); SurfaceBehind(libraryPanel, new Thickness(12, 12, 8, 8));
        layout.Children.Add(libraryPanel);
        var previewHead = Toolbar(Text("Preview", 18), previewClose);
        previewPanel = Vertical(Stack(previewHead, artifacts, previewMode, previewNote), previewHost); SurfaceBehind(previewPanel, new Thickness(14, 12, 14, 12));
        Grid.SetColumn(previewPanel, 2); // added after the conversation so Tab reaches it last
        double PreviewWidth(double width) => previewWidth > 0 ? Math.Clamp(previewWidth, 300, Math.Max(300, width - 300 - 32)) : Math.Clamp(width * .27, 300, 420);
        previewSeam = new PanelDivider { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-11, 0, 0, 0), Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(previewSeam, "Resize Preview");
        Grid.SetColumn(previewSeam, 2); layout.Children.Add(previewSeam);
        previewSeam.Moved += change => { previewWidth = PreviewWidth(layout.ActualWidth) - change; Arrange(); };
        previewSeam.Reset += () => { previewWidth = 0; Arrange(); SavePreviewWidth(); };
        previewSeam.Finished += SavePreviewWidth;
        void SavePreviewWidth()
        {
            if (previewWidth > 0) previewWidth = PreviewWidth(layout.ActualWidth);
            preferences = preferences with { ChatPreviewWidth = previewWidth };
            try { Store.Write("appearance.json", preferences); } catch (Exception e) when (Mason.Code.CodeSavedFile.Failed(e)) { }
        }
        void Arrange()
        {
            double width = layout.ActualWidth > 0 ? layout.ActualWidth : 1300;
            // The library is the way back to earlier conversations, so it stays at ordinary window sizes.
            // The reference panel needs a wide window unless it was opened on purpose.
            // Conversations are listed in the window sidebar (thread-first.md §1), so the page keeps no library column.
            bool showLibrary = false;
            bool showPreview = ChatReference.Visible(referenceOpen, width, forcedPanel == "preview");
            if (width < 1100 && showLibrary && showPreview) { if (forcedPanel == "preview") showLibrary = false; else showPreview = false; }
            libraryPanel.Visibility = showLibrary ? Visibility.Visible : Visibility.Collapsed; previewPanel.Visibility = showPreview ? Visibility.Visible : Visibility.Collapsed;
            layout.ColumnDefinitions[0].Width = new GridLength(showLibrary ? width < 1300 ? 236 : 264 : 0);
            layout.ColumnDefinitions[2].Width = new GridLength(showPreview ? PreviewWidth(width) : 0);
            previewSeam.Visibility = previewPanel.Visibility;
            ToolTipService.SetToolTip(libraryToggle, showLibrary ? "Collapse conversation library" : "Show conversation library");
            ToolTipService.SetToolTip(previewToggle, showPreview ? "Close Preview" : "Show Preview");
            SyncPreviewMark();
        }
        layout.SizeChanged += (_, _) => Arrange();
        artifacts.SelectionChanged += async (_, _) =>
        {
            if (artifacts.SelectedItem is not ChatArtifact artifact) return;
            configuringPreview = true;
            bool drawn = artifact.Kind == "html" || artifact.Attachment == null && artifact.Kind is "chart" or "diagram" or "table";
            previewMode.Visibility = drawn ? Visibility.Collapsed : Visibility.Visible;
            previewMode.ItemsSource = artifact.Kind is "table" or "csv" or "tsv" or "chart" ? new[] { "Preview", "Table", "Chart", "Source" } : artifact.Kind == "json" ? new[] { "Preview", "Table", "Chart", "Source" } : artifact.Kind is "code" or "text" or "html" ? new[] { "Source" } : new[] { "Preview", "Source" };
            previewMode.SelectedIndex = 0;
            configuringPreview = false;
            await Preview();
        };
        previewMode.SelectionChanged += async (_, _) => { if (!configuringPreview && previewMode.SelectedItem != null) await Preview(); };
        async Task Preview()
        {
            if (!layout.IsLoaded || layout.Visibility != Visibility.Visible) return;
            int generation = ++previewGeneration; previewResource?.Dispose(); previewResource = null;
            previewDrawn = null;
            if (artifacts.SelectedItem is not ChatArtifact artifact) { SyncPreviewMark(); return; }
            string mode = previewMode.SelectedItem as string ?? "Preview";
            previewNote.Text = artifact.Attachment is { Sendable: false } ? "Preview only · not sent to this text model" : "";
            try
            {
                // HTML is only ever shown as source, with the option to open it in the browser.
                // Charts, diagrams, tables and pages from replies draw the same way as in Code's Preview (rich-replies.md §6).
                if (artifact.Kind == "html" || artifact.Attachment == null && artifact.Kind is "chart" or "diagram" or "table") { previewNote.Text = ""; previewCancel?.Cancel(); previewCancel = new(); previewHost.Content = VisualPreview(artifact.Kind, PreviewTitle(artifact), artifact.Content, previewCancel.Token); previewDrawn = BlockKey(artifact.Kind, artifact.Content); SyncPreviewMark(); return; }
                SyncPreviewMark();
                if (mode == "Source" && artifact.Attachment?.Kind is not ("image" or "pdf")) { previewHost.Content = Scroller(ChatInline(artifact.Content, 14, true)); return; }
                if (artifact.Kind == "image" && artifact.Attachment != null)
                {
                    var image = new Image { Stretch = Stretch.Uniform }; previewHost.Content = PreviewSkeleton();
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(image, "Attached image " + artifact.Attachment.Name);
                    using var memory = new MemoryStream(await File.ReadAllBytesAsync(library.FilePath(artifact.Attachment)));
                    using var stream = memory.AsRandomAccessStream();
                    var bitmap = new BitmapImage(); await bitmap.SetSourceAsync(stream); if (generation == previewGeneration) { image.Source = bitmap; previewHost.Content = Scroller(image); FadeIn(image); } return;
                }
                if (artifact.Kind == "pdf" && artifact.Attachment != null)
                {
                    previewHost.Content = PreviewSkeleton();
                    var memory = new MemoryStream(await File.ReadAllBytesAsync(library.FilePath(artifact.Attachment)));
                    previewResource = memory;
                    var pdf = await Windows.Data.Pdf.PdfDocument.LoadFromStreamAsync(memory.AsRandomAccessStream());
                    if (generation != previewGeneration) return;
                    uint page = 0; var image = new Image { Stretch = Stretch.Uniform }; var pageLabel = Text("", 12);
                    Button? previous = null, next = null;
                    async Task Page()
                    {
                        using var item = pdf.GetPage(page); using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                        await item.RenderToStreamAsync(stream, new Windows.Data.Pdf.PdfPageRenderOptions { DestinationWidth = 1000 });
                        var bitmap = new BitmapImage(); await bitmap.SetSourceAsync(stream); if (generation != previewGeneration) return; image.Source = bitmap; pageLabel.Text = $"Page {page + 1} / {pdf.PageCount}";
                        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(image, $"{artifact.Attachment.Name}, page {page + 1} of {pdf.PageCount}");
                        previous!.IsEnabled = page > 0; next!.IsEnabled = page + 1 < pdf.PageCount;
                    }
                    previous = Button("Previous", async (_, _) => { if (page > 0) { page--; await Page(); } }); next = Button("Next", async (_, _) => { if (page + 1 < pdf.PageCount) { page++; await Page(); } });
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(previous, "Previous page"); Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(next, "Next page");
                    previewHost.Content = Vertical(ScrollTools(Row(previous, pageLabel, next)), Scroller(image)); await Page(); return;
                }
                if (mode is "Table" or "Chart" || artifact.Kind is "table" or "csv" or "tsv" or "chart")
                {
                    var data = ChatContent.Table(artifact.Content, artifact.Kind);
                    if (mode == "Chart" || artifact.Kind == "chart" && mode == "Preview")
                    {
                        var chart = new ChartView(ChatContent.Chart(artifact.Content, artifact.Kind, data)) { Compact = true, WindowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this) }; chart.Bind(data, false, data.Rows.Count);
                        chart.ShowRows += () => previewMode.SelectedItem = "Table"; previewHost.Content = chart;
                    }
                    else { var grid = new ResultGrid(); grid.Show(data); previewHost.Content = grid; }
                    return;
                }
                previewHost.Content = Scroller(artifact.Kind == "json" ? ChatInline(JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(artifact.Content), new JsonSerializerOptions { WriteIndented = true }), 14, true) : ChatMarkdown(artifact.Content));
            }
            catch (Exception error)
            {
                try { File.WriteAllText(Path.Combine(Store.Root, "chat-preview-error.txt"), error.ToString()); } catch (IOException) { }
                if (generation == previewGeneration) previewHost.Content = Scroller(TroubleNotice("Preview unavailable", error.Message, "Choose Source to inspect the original content."));
            }
        }
        attach = ChatIcon("Attach file", "\uE723", async (_, _) => await AttachFile());
        async Task AttachFile()
        {
            if (busy || message.IsReadOnly) return;
            var chat = conversation; // the file goes to the chat it was picked in, also when another one is open by then
            try
            {
                if (chat.BoxAttachments.Count >= 6) throw new ArgumentException("Attach up to six files per message.");
                var picker = new FileOpenPicker(AppWindow.Id); foreach (var ext in new[] { ".md", ".txt", ".csv", ".tsv", ".json", ".html", ".docx", ".pdf", ".png", ".jpg", ".jpeg", ".webp", ".cs", ".py", ".js", ".ts", ".sql", ".xml", ".log" }) picker.FileTypeFilter.Add(ext);
                var file = await picker.PickSingleFileAsync(); if (file == null) return;
                var attachment = await Task.Run(() => library.Import(file.Path)); chat.BoxAttachments.Add(attachment);
                if (chat == conversation) { RenderDraft(); RefreshArtifacts(); ShowArtifact(new(attachment.Name, attachment.Kind, attachment.Text, attachment)); }
                Save();
            }
            catch (Exception error) { state.Text = "Attachment: " + error.Message; }
        }
        send = ChatIcon("Send message", "\uE724", async (_, _) => await Send()); send.Style = (Style)Application.Current.Resources["AccentButtonStyle"]; BrandAccent(send);
        stop = ChatIcon("Stop generating", "\uE71A", (_, _) => aiOperation?.Cancel()); stop.Visibility = Visibility.Collapsed;
        // The box is off while an answer comes. Then it gets the keyboard back, unless you have put it somewhere else by then.
        object? Keyboard() => message.XamlRoot == null ? null : FocusManager.GetFocusedElement(message.XamlRoot);
        void Enabled(bool enabled)
        {
            if (!enabled) wrote = message.FocusState != FocusState.Unfocused || send.FocusState != FocusState.Unfocused;
            busy = !enabled; history.IsEnabled = historySearch.IsEnabled = newChat.IsEnabled = message.IsEnabled = attach.IsEnabled = settingsButton.IsEnabled = enabled;
            send.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed; stop.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            foreach (var action in turnActions) action.IsEnabled = enabled;
            ServerControls(); ShowShortened();
            if (!enabled) handed = Keyboard();
            else if (wrote && Keyboard() is var now && (now == null || now == handed)) message.Focus(FocusState.Programmatic);
        }
        // The box shows the message being edited, or the one being written.
        void ShowBox() { if (message.IsReadOnly) GiveBack(); if (Typed(message) != conversation.Box) message.Text = conversation.Box; RenderDraft(); RefreshArtifacts(); }
        cancelEdit.Click += (_, _) => CancelEdit();
        answeredChat = () => busy ? conversation.Title : null;
        void CancelEdit() { if (busy || conversation.Edit == null) return; conversation.Edit = null; ShowBox(); message.Focus(FocusState.Programmatic); message.SelectionStart = message.Text.Length; }
        // Sends what is in the box, or an earlier message again (Retry). What is being typed then stays in the box.
        async Task Send(ChatTurn? again = null)
        {
            if (busy || aiOperation != null) { state.Text = "Finish or cancel the active AI request first."; return; }
            if (!ModelReady) { if (again != null || message.Text.Trim().Length > 0) { held.Hold(conversation.Id, again); ShowHeld(); } return; }
            if (CurrentModel() is not AiEndpointProfile profile) { ProfileState(); return; }
            if (ModelGateFor(profile) is { Gate: CodeModelGate.Stopped } stopped) { showChatGate(stopped.Gate, stopped.Model); send.IsEnabled = false; return; }
            var input = (again?.Text ?? message.Text.Trim()).ReplaceLineEndings("\n"); if (string.IsNullOrWhiteSpace(input)) return;
            var attached = (again?.Attachments ?? conversation.BoxAttachments).ToList();
            var replaced = again?.Id ?? conversation.Edit?.Turn; int before = conversation.Turns.FindIndex(t => t.Id == replaced); if (before < 0) before = conversation.Turns.Count;
            string content, key;
            try
            {
                if (!double.IsNaN(tokens.Value) && (!double.IsFinite(tokens.Value) || tokens.Value != Math.Truncate(tokens.Value) || tokens.Value is < 1 or > int.MaxValue)) throw new ArgumentException("Use Automatic (blank) or a positive whole output-token limit in Conversation settings.");
                if (!double.IsFinite(answerSpace.Value) || answerSpace.Value != Math.Truncate(answerSpace.Value) || answerSpace.Value is < 1 or > 100) throw new ArgumentException("Answer headroom must be a whole percentage between 1 and 100.");
                if(numeric.Any(n=>n.Box.SmallChange==1&&double.IsFinite(n.Box.Value)&&n.Box.Value!=Math.Truncate(n.Box.Value))||!double.IsFinite(timeoutChoice.Value)||timeoutChoice.Value!=Math.Truncate(timeoutChoice.Value))throw new ArgumentException("Top K, seed and timeout must be whole numbers.");
                conversation.Generation.Validate();
                conversation.MaxTokens = double.IsNaN(tokens.Value) ? null : (int)tokens.Value;
                content = ChatRequests.UserContent(input, attached);
                key = KeyOf(profile); conversation.ProfileId = profile.Id;
            }
            catch (Exception error) { state.Text = error.Message; return; }
            usageTimer.Stop(); usageCancellation?.Cancel(); usageGeneration++;
            using var answering = modelServing.Hold(profile.Id); // the model stays loaded until this answer ends
            using var cancellation = new CancellationTokenSource(); aiOperation = cancellation; Enabled(false); serverGeneration++;
            using var client = new LocalAiClient(); ChatServerInfo verifiedServer; ChatPreparedRequest prepared; var usage = contextUsage.Text;
            var generationOptions=JsonSerializer.Deserialize<ChatGenerationOptions>(JsonSerializer.Serialize(conversation.Generation))!;
            // live-runs.md: your message shows at once, with a "Getting ready · 1s" row while the model is checked and the
            // conversation measured. The thread above is not rebuilt; the rows below it update in place.
            var live = new CodeLiveTurn();
            var liveView = new LiveTurnView(markdown => ChatMarkdown(markdown, ShowArtifact));
            var pendingUser = new ChatTurn { Text = input, RequestText = content, Attachments = attached };
            bool replacing = before < conversation.Turns.Count;
            var sent = RenderTurn(pendingUser, null);
            if (welcomeHost != null) { transcript.Children.Clear(); welcomeHost = null; }
            liveView.Update(live.Snapshot());
            AppendMessages(transcript, sent, liveView.Panel); followTail = true;
            if (again == null) message.Text = "";
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long shownVersion = -1, lastClock = 0, lastPhrase = 0;
            // About 30 frames a second: rows update in place when the turn moved, clocks four times a second, the one
            // activity line at most every 500 ms. Stream callbacks only append to the live turn, from any thread.
            var frame = DispatcherQueue.CreateTimer(); frame.Interval = TimeSpan.FromMilliseconds(33); frame.IsRepeating = true;
            frame.Tick += (_, _) => WindowWork.Run(() =>
            {
                long now = Environment.TickCount64;
                if (live.Version != shownVersion || now - lastClock >= 250)
                {
                    shownVersion = live.Version; lastClock = now;
                    liveView.Update(live.Snapshot());
                }
                if (now - lastPhrase >= 500) { lastPhrase = now; var phrase = live.Phrase() + " · " + CodeLiveTurn.Elapsed(clock.Elapsed.TotalSeconds); if (state.Text != phrase) state.Text = phrase; }
            });
            frame.Start();
            void Unsent(string reason)
            {
                frame.Stop(); transcript.Children.Remove(sent); transcript.Children.Remove(liveView.Panel);
                state.Text = reason; aiOperation = null; Enabled(true); ShowBox(); message.SelectionStart = message.Text.Length; QueueContextUsage();
            }
            // The conversation keeps a summary made for this message, and the box shows how it was sent and what it takes.
            void Take(ChatPreparedRequest next)
            {
                conversation.CompactionStatus=next.Notice;
                if(next.Summary is {} summary)
                {
                    conversation.Compactions.Add(summary);
                    try { library.Save(); }
                    catch { conversation.Compactions.Remove(summary); throw; }
                }
                SummaryIndicator();
                budgetStatus.Text=next.Plan.Summary;
                if(next.Plan is {Prompt: int prompt, Context: int context}) { contextMeter.Value=Math.Min(100,(double)prompt/context*100); contextUsage.Text=$"Context · {prompt:N0} / {context:N0} tokens ({(double)prompt/context*100:0.#}%)"; }
                else contextUsage.Text=usage;
            }
            try
            {
                verifiedServer=await client.ChatServer(profile,key,cancellation.Token); serverInfo=verifiedServer; ShowServerInfo(verifiedServer);
                // The choice belongs to the conversation; a model without thinking controls answers the way it always does.
                generationOptions.Reasoning=verifiedServer.Reasoning?CodeThinking.ForChat(generationOptions.Reasoning):"default";
                prepared=await ChatCompactor.Prepare(client,profile,key,conversation,content,before,generationOptions,verifiedServer,Store.Root,
                    note => OnUi(() => contextUsage.Text=note),cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                Take(prepared);
            }
            catch(Exception error){Unsent((error is OperationCanceledException?"Cancelled · ":"Request not sent · ")+error.Message); return;}
            if (replacing) conversation.Turns.RemoveRange(before, conversation.Turns.Count - before);
            var user = pendingUser;
            var answer = new ChatTurn { Role = "assistant", State = "Streaming", Model = NameOf(profile), BudgetSummary = prepared.Plan.Summary };
            conversation.Turns.Add(user); conversation.Turns.Add(answer); conversation.Updated = DateTimeOffset.UtcNow;
            if (conversation.Title == "New conversation") conversation.Title = ChatConversation.TitleFrom(input);
            title.Text = conversation.Title;
            // The answer starts: what was sent leaves the box, and what was being written meanwhile is back in it.
            if (again == null) { if (conversation.Edit != null) conversation.Edit = null; else { conversation.Draft = ""; conversation.DraftAttachments.Clear(); } }
            else if (conversation.Edit is { } edit && !conversation.Turns.Any(t => t.Id == edit.Turn)) edit.Turn = user.Id; // Retry sent its message again
            chatStreaming = answer; chatLiveView = liveView;
            // Editing or retrying an earlier message replaces the turns after it: the one rebuild happens before any token.
            if (replacing) { RenderTranscript(); sent = (FrameworkElement)transcript.Children[transcript.Children.IndexOf(liveView.Panel) - 1]; followTail = true; }
            ShowBox(); History(); Save();
            // Text from every round is kept: a preamble before a tool call stays in the answer, and each tool row sits where it ran.
            var text = new StringBuilder(); var reasoning = new StringBuilder(); var starts = new Queue<int>(); var steps = new List<ChatToolStep>();
            double? firstText = null; // seconds from Send to the first streamed answer text, measured here rather than by the server
            try
            {
                var tools = new ChatTools.Session(Store.Root, (ask, token) =>
                {
                    var shown = new TaskCompletionSource<Task<ChatApprovalAnswer>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    OnUi(() => shown.TrySetResult(ChatApproval(liveView.Panel, ask, token)));
                    return shown.Task.Unwrap();
                });
                // A prompt the server finds too long is prepared once more.
                async Task<ChatPreparedRequest> Shorter(CodePromptRefusal? refusal, IReadOnlyList<AiMessage> added)
                {
                    var next = await prepared.Shorter!(refusal, added, cancellation.Token); var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    OnUi(() => { try { Take(next); prepared = next; answer.BudgetSummary = next.Plan.Summary; taken.SetResult(); } catch (Exception error) { taken.SetException(error); } });
                    await taken.Task; return next;
                }
                var result = await ChatTools.Run(client, profile, key, prepared.Messages, prepared.Plan.Output, conversation.MaxTokens, generationOptions, verifiedServer, conversation.Tools, tools,
                    step => { lock (text) { step.At = starts.Count > 0 ? starts.Dequeue() : text.Length; steps.Add(step); } live.ToolFinished(step.Failed, step.Label); },
                    chunk => { lock (text) { if (chunk.Length > 0) firstText ??= clock.Elapsed.TotalSeconds; text.Append(chunk); } live.Text(chunk); }, chunk => { lock (reasoning) reasoning.Append(chunk); live.Reasoning(chunk); },
                    () => { }, cancellation.Token,
                    name => { lock (text) starts.Enqueue(text.Length); live.ToolCallStarted(name); }, Shorter);
                var feedback = ChatCompletionFeedback.From(result, prepared.Plan);
                answer.State = feedback.State; answer.StatusDetail = feedback.Detail; answer.PerformanceSummary = result.ChatFigures(firstText);
                // The figures sit under the reply only; the composer line speaks up only when something needs attention.
                state.Text = feedback.Detail.Length > 0 ? answer.State + " · See the message for details and recovery." : "";
            }
            catch (CodeReplyRepeatsException loop) { loop.Trim(text, reasoning); answer.State = CodeReplyRepeatsException.State; answer.StatusDetail = loop.Message; state.Text = answer.State + " · " + answer.StatusDetail; }
            catch (Exception error) { answer.State = error is OperationCanceledException ? "Cancelled" : error is ChatNoFinalAnswerException ? "No final answer" : "Failed"; answer.StatusDetail = error is OperationCanceledException && cancellation.IsCancellationRequested ? "Stopped before the answer finished." : error.Message; state.Text = answer.State + " · " + answer.StatusDetail; }
            finally
            {
                frame.Stop(); live.Finish();
                lock (text) { answer.Text = text.ToString(); answer.Steps.AddRange(steps); }
                lock (reasoning) answer.Reasoning = reasoning.ToString();
                if (live.Snapshot().FirstOrDefault(i => i.Kind == CodeLiveKind.Thinking) is { } thought) answer.ThoughtSeconds = Math.Round(thought.Seconds, 1);
                conversation.Updated = DateTimeOffset.UtcNow;
                chatStreaming = null; chatLiveView = null;
                aiOperation = null; Enabled(true);
                // Finished in place: the live rows become the reply, and the thread above is not rebuilt.
                // Retry and Edit belong to the newest messages only.
                foreach (var old in lastActions.ToList()) (old.Parent as Panel)?.Children.Remove(old);
                lastActions.Clear();
                int at = transcript.Children.IndexOf(liveView.Panel);
                if (at >= 0) { transcript.Children[at] = RenderTurn(answer, null); }
                else RenderTranscript();
                int sentAt = transcript.Children.IndexOf(sent);
                if (sentAt >= 0) transcript.Children[sentAt] = RenderTurn(user, null);
                RenderDraft(); RefreshArtifacts(); History(); Save(); QueueContextUsage();
                if (followTail) DispatcherQueue.Later(() => { if (followTail) transcriptScroll.ChangeView(null, transcriptScroll.ScrollableHeight, null, true); });
            }
        }
        liveDemoChat = async text => { Navigate("Chat"); await Task.Delay(1500); message.Text = text; await Send(); LiveTrace.Log("state", state.Text); };
        async Task Retry()
        {
            if (busy) return; int index = conversation.Turns.FindLastIndex(t => t.Role == "user"); if (index < 0) return;
            await Send(conversation.Turns[index]);
        }
        void SendHeld() => _ = WindowWork.Run(async () =>
        {
            if (busy || closing?.Begun == true) return;
            var step = held.Next(conversation.Id, !ModelReady, modelLoaded && ModelGateFor(CurrentModel()).Gate == CodeModelGate.Ready, aiOperation != null);
            if (step == HeldChatMessage<ChatTurn>.Step.Wait) return; // the end of the load or of the other work brings it here again
            var again = held.Again; GiveBack();
            if (step == HeldChatMessage<ChatTurn>.Step.Send) await Send(again);
        });
        ModelReadyChanged += () => DispatcherQueue.Later(SendHeld);
        AiIdle += () => DispatcherQueue.Later(SendHeld);
        OnEnter(message, (_, shift) => shift ? null : Send());
        message.KeyDown += (_, e) => { if (e.Key == VirtualKey.Escape && !busy && conversation.Edit != null) { e.Handled = true; CancelEdit(); } };
        // Growing content (streaming, final Markdown) moves the end away without the reader scrolling.
        // Only an upward scroll stops following; reaching the end resumes it.
        double lastOffset = 0;
        transcriptScroll.ViewChanged += (_, _) =>
        {
            double offset = transcriptScroll.VerticalOffset;
            if (transcriptScroll.ScrollableHeight - offset < 80) followTail = true;
            else if (offset < lastOffset - 1) followTail = false;
            lastOffset = offset;
        };
        // Final Markdown, the context strip and the reference panel settle after the answer is rendered;
        // keep a reader who is following the tail at the end while those size changes land.
        // The welcome reads from the top: in a short window its title stays in view and the prompts scroll beneath it.
        void KeepTail() { if (followTail) transcriptScroll.ChangeView(null, welcomeHost != null ? 0 : transcriptScroll.ScrollableHeight, null, true); }
        transcript.SizeChanged += (_, _) => KeepTail(); transcriptScroll.SizeChanged += (_, _) => KeepTail();
        // The request box matches the session's (thread-first.md §2): 720 px, 14 px radius, the message, then one row with
        // +, Thinking, a gap, the context count (11 px muted) and a 28 px Send square. Attach, Tools,
        // conversation settings and the reference panel live in the + menu; rename, export, summary and delete in ⋯.
        var plus = new Button { Content = Glyph("\uE710", 14), Style = Token("MasonIconSquare") };
        AutomationProperties.SetName(plus, "Add to the message"); ToolTipService.SetToolTip(plus, "Attach a file, Tools, conversation settings, Preview");
        var plusMenu = Fluent.Acrylic(new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedLeft });
        MenuFlyoutItem PlusItem(string text, string glyph, Action run) { var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } }; item.Click += (_, _) => run(); plusMenu.Items.Add(item); return item; }
        var attachItem = PlusItem("Attach a file…", "\uE723", () => _ = AttachFile());
        var toolsItem = PlusItem("Tools…", "\uE90F", () => toolsFlyout.ShowAt(plus));
        var settingsItem = PlusItem("Conversation settings…", "\uE713", () => settingsButton.Flyout.ShowAt(plus));
        plusMenu.Items.Add(new MenuFlyoutSeparator());
        var referenceItem = PlusItem("Preview", "\uE8A5", () => { referenceOpen = saved.PreviewOpen = layout.ColumnDefinitions[2].Width.Value == 0; forcedPanel = saved.PreviewOpen ? "preview" : null; Arrange(); Save(); });
        plusMenu.Opening += (_, _) => { toolsItem.Text = toolsLabel.Text + "…"; attachItem.IsEnabled = toolsItem.IsEnabled = settingsItem.IsEnabled = !busy; if (message.IsReadOnly) attachItem.IsEnabled = false; referenceItem.Text = layout.ColumnDefinitions[2].Width.Value == 0 ? "Show Preview" : "Hide Preview"; };
        plus.Flyout = plusMenu;
        // Context as "16k / 32k"; the full reading, the budget and the compaction note are in its tooltip.
        var contextShort = new TextBlock { Style = Token("MasonCaptionTertiary"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
        static string Kilo(string digits) { var n = long.Parse(new string(digits.Where(char.IsDigit).ToArray())); return n >= 1000 ? (n / 1000d).ToString(n >= 10000 ? "0" : "0.#") + "k" : n.ToString(); }
        void ShowContext()
        {
            var match = System.Text.RegularExpressions.Regex.Match(contextUsage.Text, @"(\d[\d.,\u00A0\u202F]*) / (\d[\d.,\u00A0\u202F]*) tokens");
            contextShort.Text = match.Success ? Kilo(match.Groups[1].Value) + " / " + Kilo(match.Groups[2].Value) : "";
            ToolTipService.SetToolTip(contextShort, string.Join("\n", new[] { contextUsage.Text, compactionNote.Text, budgetStatus.Text }.Where(t => t.Length > 0)));
            AutomationProperties.SetName(contextShort, contextUsage.Text);
        }
        foreach (var source in new[] { contextUsage, compactionNote, budgetStatus }) source.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => ShowContext());
        send.Style = Token("MasonSendButton"); send.Content = Glyph("\uE724", 14); send.Width = send.Height = 28; send.MinWidth = send.MinHeight = 0; send.Padding = new Thickness(0);
        ToolTipService.SetToolTip(send, "Send (Enter) · Shift+Enter for a new line");
        stop.Style = Token("MasonIconSquare"); stop.Content = Glyph("\uE71A", 14);
        var sendSlot = new Grid(); sendSlot.Children.Add(send); sendSlot.Children.Add(stop);
        var controls = new Grid { ColumnSpacing = 6, Padding = new Thickness(8, 6, 8, 8) };
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) controls.ColumnDefinitions.Add(new() { Width = width });
        void Place(FrameworkElement item, int column) { Grid.SetColumn(item, column); controls.Children.Add(item); }
        Place(plus, 0); Place(thinking, 1); Place(contextShort, 5); Place(sendSlot, 6);
        attachmentRow.Margin = new Thickness(12, 8, 12, 0);
        var composerBody = new StackPanel { Spacing = 0 };
        composerBody.Children.Add(attachmentRow); composerBody.Children.Add(message); composerBody.Children.Add(controls);
        var composer = Fluent.Float(new Border { Child = composerBody, Style = Token("MasonComposer") }, 8);
        var centerBody = new Grid { RowSpacing = 6 };
        centerBody.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); centerBody.RowDefinitions.Add(new() { Height = GridLength.Auto });
        // One quiet line under the box, only while something is happening or went wrong; the idle "Ready" stays hidden.
        state.MaxLines = 2; state.TextTrimming = TextTrimming.CharacterEllipsis; state.Style = Token("MasonCaptionTertiary"); state.FontSize = 11;
        void ShowState() { ToolTipService.SetToolTip(state, state.Text); state.Visibility = state.Text.StartsWith("Ready ·", StringComparison.Ordinal) || state.Text.StartsWith("Messages and conversation history", StringComparison.Ordinal) || state.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible; }
        state.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => ShowState()); ShowState();
        // Design review only (MASON_UI_CAPTURE, a throwaway MASON_DATA_HOME): a reply with a table of bold cells and long
        // sentences, so wrapping cells and inline Markdown in tables are captured. Not saved.
        if (Environment.GetEnvironmentVariable("MASON_UI_CAPTURE") is { Length: > 0 })
        {
            captureThinking += code => { if (!code) OpenThinking(thinking, () => conversation.Generation.Reasoning, _ => { }, false); };
            captureModelChat = () =>
            {
                if (saved.Conversations.FirstOrDefault(c => c.Title == "Pagination styles") is not { } sample)
                {
                    sample = library.New(null); sample.Title = "Pagination styles";
                    sample.Turns.Add(new ChatTurn { Text = "When is cursor pagination worth it over page numbers?" });
                    sample.Turns.Add(new ChatTurn { Role = "assistant", Text = "Use a cursor when the list changes while people read it, or when it is very long. Each page starts after the last item seen, so nothing is skipped or shown twice.\n\nPage numbers are better when people need to jump to a specific page." });
                }
                Select(sample); ServerControls();
            };
            extraCaptures.Add(("chat-table", () =>
            {
                Navigate("Chat");
                const string sample = "Here is how the site costs break down:\n\n| Item | What it covers | Cost |\n| --- | --- | ---: |\n| **Temporary structures** | Scaffolding, *shoring* and safety barriers that stay up while the frame is poured, then come down before finishing work starts. | **$12,400** |\n| Formwork | Reusable plywood forms for the slab edges and the two stair cores; `forms.md` lists the sizes. | $8,950 |\n| Site services | Water, power and the site office for the 14 weeks the crew is on site, including the weekly cleaning. | $3,200 |\n\nThe **temporary structures** line is the one to watch: it grows with every week the frame runs late.";
                if (!conversation.Turns.Any(t => t.Text == sample))
                {
                    conversation.Turns.Add(new ChatTurn { Text = "Break down the site costs for me" });
                    conversation.Turns.Add(new ChatTurn { Role = "assistant", Text = sample, Model = "capture" });
                }
                RenderTranscript();
            }));
        }
        attachmentHint.Style = Token("MasonCaptionTertiary"); attachmentHint.FontSize = 11;
        var hintRow = Row(attachmentHint, cancelEdit);
        attachmentHint.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => hintRow.Visibility = attachmentHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
        centerBody.Children.Add(welcomeArt); centerBody.Children.Add(transcriptScroll);
        var compose = new StackPanel { Spacing = 6, MaxWidth = 720, Margin = new Thickness(24, 0, 24, 16) }; compose.Children.Add(hintRow); compose.Children.Add(chatModelLine);
        holdLine = HoldLine(GiveBack); compose.Children.Add(holdLine); compose.Children.Add(shortened); compose.Children.Add(composer);
        // The model in use is shared: when it changes, this page follows.
        Guid? asked = null;
        ModelsChanged += () => { ProfileState(); var now = ModelInUseNow()?.Id ?? CurrentModel()?.Id; if (now != asked) { asked = now; _ = RefreshServer(); } else ServerControls(); }; compose.Children.Add(state); compose.Children.Add(unreadChats);
        Grid.SetRow(compose, 1); centerBody.Children.Add(compose);
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 14 }, Style = Token("MasonIconSquare") }; var menu = Fluent.Acrylic(new MenuFlyout()); more.Flyout = menu;
        void Menu(string text, RoutedEventHandler action) { var item = new MenuFlyoutItem { Text = text }; item.Click += action; menu.Items.Add(item); }
        Menu("Rename conversation", async (_, _) =>
        {
            if (busy || dialogOpen) return; var input = new TextBox { Text = conversation.Title, MaxLength = 100 }; Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(input, "Conversation title");
            await Form("Rename conversation", input, "Save", () => { conversation.Title = NameIn(input); title.Text = conversation.Title; History(); Save(); });
        });
        Menu("Export conversation as Markdown", async (_, _) =>
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = "conversation" }; picker.FileTypeChoices.Add("Markdown", new List<string> { ".md" }); WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                var file = await picker.PickSaveFileAsync(); if (file == null) return;
                await Windows.Storage.FileIO.WriteTextAsync(file, "# " + conversation.Title + "\n\n" + string.Join("\n\n", conversation.Turns.Select(t => "## " + (t.Role == "user" ? "You" : t.Model) + " · " + t.State + "\n\n" + t.Text.ReplaceLineEndings("\n") + (t.Attachments.Count > 0 ? "\n\nAttachments: " + string.Join(", ", t.Attachments.Select(a => a.Name)) : "")))); state.Text = "Conversation exported.";
            }
            catch (Exception error) { state.Text = "Export failed: " + error.Message; }
        });
        // One delete for the header menu and for a right-click on the chat's sidebar row.
        async Task Delete(ChatConversation target)
        {
            if (dialogOpen) return;
            if (busy && target == conversation) { status.Text = "Stop the answer before deleting this chat."; return; }
            if (await ShowDialog(new ContentDialog { XamlRoot = Content.XamlRoot, RequestedTheme = Content is FrameworkElement shell ? shell.ActualTheme : ElementTheme.Default, Title = "Delete this chat?", Content = "“" + target.Title + "” and its messages will be removed from this computer.", PrimaryButtonText = "Delete", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close }) != ContentDialogResult.Primary) return;
            if (!saved.Conversations.Remove(target)) return;
            if (target == conversation) Select(saved.Conversations.OrderByDescending(c => c.Updated).FirstOrDefault() ?? library.New());
            else Save();
        }
        deleteChatConversation = Delete;
        Menu("Delete chat…", async (_, _) => await Delete(conversation));
        // The compaction summary, when one is in use, is reached from here (it used to sit beside the context meter).
        var summaryItem = new MenuFlyoutItem { Text = "View the summary of older messages" }; summaryItem.Click += (_, _) => { if (ChatCompactionHistory.Active(conversation) is {} summary) ShowArtifact(new("Conversation summary", "markdown", summary.Markdown)); };
        menu.Items.Insert(0, summaryItem);
        menu.Opening += (_, _) => summaryItem.Visibility = ChatCompactionHistory.Active(conversation) == null ? Visibility.Collapsed : Visibility.Visible;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, "Conversation actions"); ToolTipService.SetToolTip(more, "Rename, export or delete this conversation");
        // The 48 px header, as on a session: the title (14 px semibold), the model's state muted, then the actions.
        modelState.Style = Token("MasonCaptionTertiary"); modelState.FontSize = 12; modelState.VerticalAlignment = VerticalAlignment.Center; modelState.MaxLines = 1; modelState.TextTrimming = TextTrimming.CharacterEllipsis; modelState.Opacity = 1;
        foreach (var button in new[] { previewToggle, settingsButton }) { button.Style = Token("MasonIconSquare"); button.MinWidth = 0; button.MinHeight = 0; button.Padding = new Thickness(0); }
        var headerGrid = new Grid { ColumnSpacing = 10, Height = 48, Padding = new Thickness(20, 0, 12, 0) };
        headerGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); headerGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); headerGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        headerGrid.Children.Add(title); Grid.SetColumn(modelState, 1); headerGrid.Children.Add(modelState);
        var headerActions = Row(previewToggle, settingsButton, more); headerActions.Spacing = 4; headerActions.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(headerActions, 2); headerGrid.Children.Add(headerActions);
        var header = ThemedBorder("BorderThickness='0,0,0,1' BorderBrush='{ThemeResource DividerStrokeColorDefaultBrush}'"); header.Child = headerGrid;
        var center = new Grid(); center.RowDefinitions.Add(new() { Height = GridLength.Auto }); center.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        center.Children.Add(header); Grid.SetRow(centerBody, 1); center.Children.Add(centerBody);
        center.SizeChanged += (_, _) => title.MaxWidth = Math.Max(120, center.ActualWidth * .5); Grid.SetColumn(center, 1); layout.Children.Add(center); layout.Children.Add(previewPanel);
        layout.Loaded += async (_, _) => { if (layout.Visibility == Visibility.Visible) { await Preview(); await RefreshServer(); } };
        layout.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, async (_, _) => { if (layout.IsLoaded && layout.Visibility == Visibility.Visible) { await Preview(); await RefreshServer(); } });
        Select(conversation); Arrange();
        Closed += (_, _) => { saveTimer.Stop(); usageTimer.Stop(); usageCancellation?.Cancel(); usageGeneration++; Save(); library.Dispose(); previewResource?.Dispose(); };
        return layout;
    }
}
