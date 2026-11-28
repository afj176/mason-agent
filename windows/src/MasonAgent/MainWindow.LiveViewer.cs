using System.IO;
using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Mason;

// Moments: the Activity tab as a feed of what the run did, newest first. A step that made something (a file, a change, a
// check, a page) is a card with Open; reading and other steps are quiet one-line moments, and each request starts with a
// "You asked" line. Open shows the artifact: a new file or a page in its own viewer tab; a change, a test report or a set of
// reads here, with ← Moments to go back. Every fact the old list showed (authorization, arguments, results, skipped repeats)
// is still under Step details or Raw there.
public sealed partial class MainWindow
{
    const string OpenPrefix = "open:", OpenEnd = "open:end";
    /// <summary>Redraws the viewer's header (Moments or the way back, and the shelf) when Moments opens or closes something.</summary>
    Action? liveSurfaceChanged;

    /// <summary>One item on the viewer's shelf: a view that is open, or something the run made. Selected is outlined; open views can close.</summary>
    static FrameworkElement ShelfChip(string label, bool selected, Action show, Action? close)
    {
        var name = new Button { Content = new TextBlock { Text = label, FontSize = 12.5, MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis }, Padding = new Thickness(10, 5, close == null ? 10 : 4, 5), MinHeight = 32, Style = Token("SubtleButtonStyle"), VerticalAlignment = VerticalAlignment.Center };
        name.Click += (_, _) => show();
        AutomationProperties.SetName(name, (selected ? "Showing " : "Show ") + label);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        row.Children.Add(name);
        if (close != null)
        {
            var x = new Button { Content = new TextBlock { Text = "✕", FontSize = 10 }, Padding = new Thickness(6, 4, 8, 4), MinHeight = 32, MinWidth = 24, Style = Token("SubtleButtonStyle"), VerticalAlignment = VerticalAlignment.Center };
            x.Click += (_, _) => close();
            AutomationProperties.SetName(x, "Close " + label); ToolTipService.SetToolTip(x, "Close " + label);
            row.Children.Add(x);
        }
        var chip = ThemedBorder(selected
            ? "BorderBrush='{ThemeResource AccentFillColorDefaultBrush}' BorderThickness='1.5' CornerRadius='8' Background='{ThemeResource CardBackgroundFillColorDefaultBrush}'"
            : "BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}' BorderThickness='1' CornerRadius='8' Background='{ThemeResource CardBackgroundFillColorSecondaryBrush}'");
        chip.Child = row;
        return chip;
    }

    /// <summary>The TabView still hosts every view; the viewer's own header replaces its strip.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TabView, FrameworkElement> hiddenStrips = new();
    static void HideTabStrip(TabView tabs)
    {
        if (hiddenStrips.TryGetValue(tabs, out var known)) { if (known.Visibility != Visibility.Collapsed) known.Visibility = Visibility.Collapsed; return; }
        static FrameworkElement? Find(DependencyObject node, string name)
        {
            if (node is FrameworkElement element && element.Name == name) return element;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (Find(VisualTreeHelper.GetChild(node, i), name) is { } found) return found;
            return null;
        }
        if (Find(tabs, "TabContainerGrid") is { } strip) { strip.Visibility = Visibility.Collapsed; hiddenStrips.AddOrUpdate(tabs, strip); }
    }

    void BuildLiveViewer(CodeSession session, CodeTab model, CodeViewerEntry entry, ContentControl host, Action save, Action<string, string> open)
    {
        string revision = "", shown = "";
        bool themeHooked = false;
        entry.Refresh = () =>
        {
            var activities = session.Activities;
            bool running = session.State is "Running" or "Awaiting review";
            var next = string.Join('|', activities.Select(a => a.Id.ToString("N")[..8] + a.State + a.Result.Length)) + "#" + session.State + session.Ending?.Code + session.Turns.Count +
                model.Location + model.ViewMode + session.Milestones.Length + "#" + string.Join(',', session.Changes.Select(c => (c.AfterHash.Length > 6 ? c.AfterHash[..6] : c.AfterHash) + c.Restored)) +
                "#" + string.Join(',', session.Helpers.Select(h => h.Activities.Count + h.State + h.Step + (h.Report != null)));
            if (revision == next && host.Content != null) return;
            revision = next;
            if (!themeHooked) { themeHooked = true; host.ActualThemeChanged += (_, _) => { revision = ""; entry.Refresh?.Invoke(); }; }
            bool dark = host.ActualTheme == ElementTheme.Dark;
            if (activities.Count == 0) { host.Content = LiveViewerEmpty(running, dark); shown = ""; return; }

            var scenes = CodeScenes.Group(activities);
            void Go(string? location) { model.Location = location; model.Scroll = 0; revision = ""; save(); entry.Refresh?.Invoke(); }
            string Opener(CodeActivity call, string? path = null) => OpenPrefix + call.Id + (path == null ? "" : "|" + path);

            // Which artifact is open, if any: "open:end", "open:<call id>" or "open:<call id>|<path>" for one file of an edit.
            CodeScene? opened = null; string? openedPath = null; bool openedEnd = false;
            if (model.Location == OpenEnd && !running && session.Ending != null) openedEnd = true;
            else if (model.Location is { } location && location.StartsWith(OpenPrefix, StringComparison.Ordinal))
            {
                var parts = location[OpenPrefix.Length..].Split('|', 2);
                if (Guid.TryParse(parts[0], out var id) && activities.FindIndex(a => a.Id == id) is >= 0 and var at) { opened = scenes.First(s => s.Contains(at)); openedPath = parts.Length > 1 ? parts[1] : null; }
            }
            if (opened == null && !openedEnd) model.Location = null;
            string view = model.Location ?? "";

            var body = new StackPanel { Spacing = 10, Margin = new Thickness(16, 4, 16, 16) };
            FrameworkElement header;
            try
            {
                if (opened != null || openedEnd)
                {
                    // An opened artifact, with the way back and how much has happened since.
                    int newer = openedEnd ? 0 : scenes.Count(s => s.First > opened!.Last);
                    string titleText = openedEnd ? CodeRunEnding.Look(session.Ending?.Code)?.Headline ?? "Run ended"
                        : openedPath != null ? Path.GetFileName(openedPath) : CodeScenes.Label(opened!, activities);
                    var title = Text(titleText, 14); title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.MaxLines = 1; title.TextTrimming = TextTrimming.CharacterEllipsis; title.VerticalAlignment = VerticalAlignment.Center;
                    var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                    if (newer > 0) { var fresh = Button(newer == 1 ? "1 new moment" : newer + " new moments", (_, _) => Go(null)); right.Children.Add(fresh); }
                    else if (running) right.Children.Add(Pill("● Live", Tone.Accent));
                    if (!openedEnd)
                    {
                        var raw = ChipToggle(new ToggleButton { Content = "Raw", IsChecked = model.ViewMode == "raw", Padding = new Thickness(10, 4, 10, 4) });
                        AutomationProperties.SetName(raw, "Show raw tool arguments and results"); ToolTipService.SetToolTip(raw, "Show the exact arguments and results the model sent and received");
                        raw.Click += (_, _) => { model.ViewMode = raw.IsChecked == true ? "raw" : ""; revision = ""; save(); entry.Refresh?.Invoke(); };
                        right.Children.Add(raw);
                    }
                    header = HeaderRow(title, new Border(), right);
                    if (openedEnd) ReceiptLens(session, body, open);
                    else if (model.ViewMode == "raw") foreach (int i in Indices(opened!)) body.Children.Add(ActivityCard(session, i, true));
                    else
                    {
                        var scene = opened!;
                        if (Why(session, scene) is { Length: > 0 } why) body.Children.Add(WhyLine(why));
                        switch (scene.Kind)
                        {
                            case CodeSceneKind.Edit: EditLens(session, scene, body, open, dark, openedPath); break;
                            case CodeSceneKind.Command: CommandLens(session, scene, body); break;
                            case CodeSceneKind.Read: ReadLens(session, scene, body); break;
                            case CodeSceneKind.Page: PageLens(session, scene, body, open); break;
                            case CodeSceneKind.Helper: foreach (int i in Indices(scene)) if (HelperFor(session, session.Activities[i]) is { } helper) body.Children.Add(HelperRows(helper, dark)); break;
                            default: foreach (int i in Indices(scene)) body.Children.Add(ActivityCard(session, i, false)); break;
                        }
                        if (scene.Kind != CodeSceneKind.Other)
                        {
                            var details = Stack(Indices(scene).Select(i => (UIElement)ActivityCard(session, i, false)).ToArray());
                            body.Children.Add(new Expander { Header = scene.Count == 1 ? "Step details" : $"Step details ({scene.Count})", Content = details, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
                        }
                    }
                }
                else
                {
                    // The feed. The viewer's header carries "Moments", whether it is live, and the shelf.
                    header = new Border();
                    if (!running && session.Ending != null) body.Children.Add(EndMoment(session, open, () => Go(OpenEnd)));
                    foreach (var moment in FeedMoments(session, scenes, running, dark, open, call => Go(Opener(call)), (call, path) => Go(Opener(call, path))).Take(120))
                        body.Children.Add(moment);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
            {
                body.Children.Add(TroubleNotice("This can't be shown", error.Message));
                header = HeaderRow(Button("← Moments", (_, _) => Go(null)), new Border(), new Border());
            }
            var scroll = CodeScroll(body);
            double restore = view == shown ? model.Scroll : 0;
            scroll.Loaded += (_, _) => scroll.ChangeView(null, restore, null, true);
            scroll.ViewChanged += (_, _) => model.Scroll = scroll.VerticalOffset;
            shown = view;
            var layout = new Grid();
            layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            layout.Children.Add(header); Grid.SetRow(scroll, 1); layout.Children.Add(scroll);
            host.Content = layout;
            liveSurfaceChanged?.Invoke();
        };
        entry.Refresh();
    }

    static FrameworkElement HeaderRow(FrameworkElement left, FrameworkElement middle, FrameworkElement right)
    {
        var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 10, 10, 10) };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        left.VerticalAlignment = VerticalAlignment.Center; middle.VerticalAlignment = VerticalAlignment.Center; right.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(left); Grid.SetColumn(middle, 1); grid.Children.Add(middle); Grid.SetColumn(right, 2); grid.Children.Add(right);
        return grid;
    }

    static string Ago(DateTimeOffset at)
    {
        var span = DateTimeOffset.UtcNow - at;
        return span.TotalSeconds < 45 ? "just now" : span.TotalMinutes < 60 ? $"{Math.Max(1, (int)span.TotalMinutes)} m" : span.TotalHours < 24 ? $"{(int)span.TotalHours} h" : at.ToLocalTime().ToString("MMM d");
    }

    static CodeChange? ChangeFor(CodeSession session, string path) =>
        session.Changes.LastOrDefault(c => !c.Restored && string.Equals(CodeScenes.Normalize(c.Path), path, StringComparison.OrdinalIgnoreCase));

    /// <summary>The files and pages the session has made, newest first, each with what opening it does.</summary>
    static IEnumerable<(string Label, Action Open)> MadeSoFar(CodeSession session, Action<CodeActivity, string> openChange, Action<string, string> open)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = session.Activities.Count - 1; i >= 0; i--)
        {
            var call = session.Activities[i];
            var kind = CodeScenes.KindOf(call.Tool);
            if (kind == CodeSceneKind.Edit && CodeScenes.PathOf(call) is { } path && ChangeFor(session, path) is { } change && seen.Add(path))
            {
                var target = change.Path;
                yield return (Path.GetFileName(path), change.Before == null ? () => open("file", target) : () => openChange(call, path));
            }
            else if (kind == CodeSceneKind.Page && CodeScenes.Argument(call, "url") is { Length: > 0 } url && seen.Add(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
                yield return (uri.AbsolutePath.Length > 1 ? uri.AbsolutePath + " page" : uri.Authority, () => { try { open("web", CodeProtocol.PreviewUri(url).AbsoluteUri); } catch (ArgumentException) { } });
        }
    }

    /// <summary>The feed, newest first: one card per thing made, a quiet line per other step, and a line where each request began.</summary>
    IEnumerable<FrameworkElement> FeedMoments(CodeSession session, IReadOnlyList<CodeScene> scenes, bool running, bool dark, Action<string, string> open, Action<CodeActivity> openScene, Action<CodeActivity, string> openFile)
    {
        var activities = session.Activities;
        // Where each request starts in the call list, so its "You asked" line sits just before its first moment.
        var requests = new List<(int Position, string Text)>();
        for (int t = 0; t < session.Turns.Count; t++)
        {
            if (session.Turns[t].Role != "user") continue;
            int position = activities.Count;
            for (int u = t + 1; u < session.Turns.Count && session.Turns[u].Role != "user"; u++)
                if (session.Turns[u].Role == "assistant" && session.Turns[u].ActivityCount > 0) { position = session.Turns[u].FirstActivity; break; }
            requests.Add((position, session.Turns[t].Text.Trim()));
        }
        var timeline = new List<(int Position, int Order, Func<IEnumerable<FrameworkElement>> Make)>();
        foreach (var (position, text) in requests) timeline.Add((position, 0, () => [AskedMoment(text)]));
        // "Mason caught" entries sit just above the step they were about (or the last step before them).
        CodeCaught[] caught; try { caught = session.Caught.ToArray(); } catch (ArgumentException) { caught = []; }
        // A helper's own catches are drawn inside its card, not again in the feed.
        var helperCalls = activities.Where(a => a.Tool == "delegate_task").Select(a => a.Id).ToHashSet();
        foreach (var entry in caught)
        {
            if (entry.ActivityId is { } about && helperCalls.Contains(about)) continue;
            int position = entry.ActivityId is { } id ? activities.FindIndex(a => a.Id == id) : -1;
            if (position < 0) position = activities.FindLastIndex(a => a.At <= entry.At);
            var shown = entry; timeline.Add((Math.Max(0, position), 2, () => new[] { CaughtMoment(shown, Ago(shown.At), dark) }));
        }
        int last = scenes.Count - 1;
        for (int s = 0; s < scenes.Count; s++)
        {
            var scene = scenes[s]; bool newest = s == last && running;
            timeline.Add((scene.First, 1, () => SceneMoments(session, scene, newest, dark, open, openScene, openFile)));
        }
        foreach (var item in timeline.OrderByDescending(x => x.Position).ThenByDescending(x => x.Order))
            foreach (var view in item.Make()) yield return view;
    }

    IEnumerable<FrameworkElement> SceneMoments(CodeSession session, CodeScene scene, bool newest, bool dark, Action<string, string> open, Action<CodeActivity> openScene, Action<CodeActivity, string> openFile)
    {
        var calls = Indices(scene).Select(i => session.Activities[i]).ToArray();
        var when = Ago(calls[^1].At);
        switch (scene.Kind)
        {
            case CodeSceneKind.Edit:
                foreach (var path in calls.Select(CodeScenes.PathOf).OfType<string>().Reverse().Distinct(StringComparer.OrdinalIgnoreCase))
                    yield return EditMoment(session, calls.Last(a => string.Equals(CodeScenes.PathOf(a), path, StringComparison.OrdinalIgnoreCase)), path, when, newest, dark, open, openFile);
                break;
            case CodeSceneKind.Command: yield return CommandMoment(session, scene, calls, when, newest, dark, () => openScene(calls[^1])); break;
            case CodeSceneKind.Page: yield return PageMoment(session, scene, calls, when, newest, open, () => openScene(calls[^1])); break;
            case CodeSceneKind.Helper:
                foreach (var call in calls) yield return HelperMoment(session, call, when, newest, dark, () => openScene(call));
                break;
            default:
                var label = CodeScenes.Label(scene, session.Activities);
                if (label.Length > 0) label = char.ToUpperInvariant(label[0]) + label[1..];
                var detail = scene.Kind == CodeSceneKind.Read && CodeScenes.Folders(calls) is { Length: > 0 } folders ? string.Join(", ", folders.Take(3).Select(f => f.Folder)) : "";
                bool failed = calls.Any(CodeScenes.Failed);
                yield return QuietMoment(label, detail, when, failed, () => openScene(calls[^1]));
                break;
        }
    }

    static CodeHelperRun? HelperFor(CodeSession session, CodeActivity call)
    {
        try { return session.Helpers.LastOrDefault(h => h.ActivityId == call.Id); } catch (InvalidOperationException) { return null; }
    }

    /// <summary>H2: a helper is one collapsible card with an accent left border: what it was asked, the model and its fresh
    /// context, the files it may edit, then its own rows and what it reported back to the main run.</summary>
    static FrameworkElement HelperMoment(CodeSession session, CodeActivity call, string when, bool newest, bool dark, Action openDetail)
    {
        var helper = HelperFor(session, call);
        var task = helper?.Headline ?? (CodeScenes.Argument(call, "task") ?? "helper").ReplaceLineEndings(" ");
        bool running = helper?.Running ?? call.State is "Running" or "Pending";
        var card = new StackPanel { Spacing = 6 };
        card.Children.Add(MomentTitle("⑂", Tone.Accent, "Helper · " + task, when, dark,
            running ? Pill("● Live", Tone.Accent) : helper?.Report is { } done ? Pill(done.Done ? "Done" : "Stopped", done.Done ? Tone.Good : Tone.Warn) : null));
        if (helper != null)
        {
            var who = (helper.Model.Length > 0 ? helper.Model : "Same model") + " · fresh context " + ModelDeclaration.Tokens(helper.ContextTokens) +
                " · may edit " + string.Join(", ", helper.Files) + " · same permissions as this run";
            var subtitle = Muted(who, 12); subtitle.TextWrapping = TextWrapping.Wrap; subtitle.MaxLines = 2;
            card.Children.Add(subtitle);
            if (running)
            {
                var step = Muted("Running step " + Math.Min(helper.StepLimit, helper.Step + 1) + " of " + helper.StepLimit +
                    (helper.Activities.LastOrDefault() is { } latest ? " · " + latest.Tool.Replace('_', ' ') + (CodeScenes.PathOf(latest) is { } path ? " " + path : "") : ""), 12);
                card.Children.Add(step);
            }
            card.Children.Add(new Expander { Header = helper.Activities.Count == 1 ? "1 step" : helper.Activities.Count + " steps", Content = HelperRows(helper, dark),
                IsExpanded = running, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
            if (helper.Report is { } report)
            {
                var said = Muted("Report sent back to the main run: " + (report.Summary.Length > 0 ? report.Summary : "no summary") + (report.Done ? "" : " · stopped: " + report.StoppedBecause), 12.5);
                said.TextWrapping = TextWrapping.Wrap; said.MaxLines = 4;
                card.Children.Add(said);
            }
        }
        card.Children.Add(Row(CodeLink("Details", (_, _) => openDetail())));
        var view = MomentCard(card, newest);
        view.BorderBrush = ModelTones.InkBrush(Tone.Accent, dark);
        view.BorderThickness = new Thickness(3, newest ? 1.5 : 1, newest ? 1.5 : 1, newest ? 1.5 : 1);
        AutomationProperties.SetName(view, "Helper: " + task + ", " + when);
        return view;
    }

    /// <summary>The helper's own compact rows: reads, edits with +/−, Mason caught and checks.</summary>
    static FrameworkElement HelperRows(CodeHelperRun helper, bool dark)
    {
        var rows = new StackPanel { Spacing = 4 };
        foreach (var step in helper.Activities.ToArray())
        {
            var kind = CodeScenes.KindOf(step.Tool);
            var path = CodeScenes.PathOf(step);
            string words = kind switch
            {
                CodeSceneKind.Read => (step.Tool is "list_files" or "search_text" or "search_next" or "semantic_search" ? "Searched " : "Read ") + (path ?? CodeScenes.Argument(step, "query") ?? ""),
                CodeSceneKind.Edit => (step.Tool == "create_file" ? "Created " : "Changed ") + (path ?? ""),
                CodeSceneKind.Command => "Ran " + CodeActivityText.Command(step),
                CodeSceneKind.Page => "Checked " + (path ?? "the page"),
                _ => step.Tool.Replace('_', ' ')
            };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var label = Text(words.Length > 90 ? words[..89] + "…" : words, 12.5); label.TextTrimming = TextTrimming.CharacterEllipsis; label.MaxLines = 1;
            line.Children.Add(new TextBlock { Text = CodeScenes.Failed(step) ? "✕" : step.State == "Completed" ? "✓" : "·", FontSize = 12, Foreground = ModelTones.InkBrush(CodeScenes.Failed(step) ? Tone.Bad : Tone.Good, dark) });
            line.Children.Add(label);
            if (kind == CodeSceneKind.Edit && step.State == "Completed" && path != null && helper.Changed.FirstOrDefault(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) is { } changed)
            { line.Children.Add(Pill("+" + changed.Added, Tone.Good)); if (changed.Removed > 0) line.Children.Add(Pill("−" + changed.Removed, Tone.Bad)); }
            if (step.State == "Denied") line.Children.Add(Pill(StateWords(step.State), Tone.Bad));
            rows.Children.Add(line);
            if (step.State == "Denied" && step.Result.Length > 0) { var why = Muted(step.Result, 12); why.TextWrapping = TextWrapping.Wrap; why.MaxLines = 2; rows.Children.Add(why); }
        }
        foreach (var entry in helper.Caught.ToArray()) rows.Children.Add(CaughtMoment(entry, Ago(entry.At), dark));
        foreach (var check in helper.Report?.Checks ?? CodeHelpers.Checks(helper.Activities.ToArray()))
            rows.Children.Add(Row(Pill(check.Passed ? "check passed" : "check failed", check.Passed ? Tone.Good : Tone.Bad), Muted(check.What, 12)));
        if (rows.Children.Count == 0) rows.Children.Add(Muted("Starting with a fresh context…", 12));
        return rows;
    }

    static Border MomentCard(UIElement content, bool newest)
    {
        var card = ChatSurface(content, new Thickness(14, 12, 14, 12));
        if (newest) { card.BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"]; card.BorderThickness = new Thickness(1.5); }
        return card;
    }

    static FrameworkElement MomentTitle(string glyph, Tone tone, string title, string when, bool dark, params FrameworkElement?[] extras)
    {
        var badge = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Background = ModelTones.FillBrush(tone, dark), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = glyph, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = ModelTones.InkBrush(tone, dark), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        var name = Text(title, 14); name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; name.TextTrimming = TextTrimming.CharacterEllipsis; name.MaxLines = 1; name.VerticalAlignment = VerticalAlignment.Center;
        var middle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        middle.Children.Add(name);
        foreach (var extra in extras) if (extra != null) { extra.VerticalAlignment = VerticalAlignment.Center; middle.Children.Add(extra); }
        var time = Muted(when, 12); time.VerticalAlignment = VerticalAlignment.Center;
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.Children.Add(badge); Grid.SetColumn(middle, 1); grid.Children.Add(middle); Grid.SetColumn(time, 2); grid.Children.Add(time);
        return grid;
    }

    static FrameworkElement EditMoment(CodeSession session, CodeActivity call, string path, string when, bool newest, bool dark, Action<string, string> open, Action<CodeActivity, string> openFile)
    {
        var change = ChangeFor(session, path);
        bool created = change?.Before == null && change != null;
        string file = Path.GetFileName(path);
        var card = new StackPanel { Spacing = 8 };
        if (change == null)
        {
            bool failed = CodeScenes.Failed(call);
            card.Children.Add(MomentTitle(failed ? "✕" : "✎", failed ? Tone.Bad : Tone.Accent, (failed ? "Couldn't change " : "Changing ") + file, when, dark,
                failed ? Pill(StateWords(call.State), StateTone(call.State)) : call.State is "Running" or "Pending" ? Pill("Writing…", Tone.Accent) : null));
        }
        else if (created)
        {
            int lines = change.After.Count(c => c == '\n') + (change.After.EndsWith('\n') || change.After.Length == 0 ? 0 : 1);
            card.Children.Add(MomentTitle("+", Tone.Good, "Created " + file, when, dark, Muted(lines == 1 ? "1 line" : lines + " lines", 12)));
            var head = string.Join('\n', change.After.Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 0).Take(3));
            if (head.Length > 0) { var peek = CodeSource(head, 12); peek.TextWrapping = TextWrapping.NoWrap; peek.Opacity = .75; peek.MaxLines = 3; card.Children.Add(peek); }
        }
        else
        {
            var (added, removed) = LineCounts(change);
            card.Children.Add(MomentTitle("✎", Tone.Accent, "Changed " + file, when, dark, Pill("+" + added, Tone.Good), removed > 0 ? Pill("−" + removed, Tone.Bad) : null));
            if (CodeProtocol.Diff(change.Before, change.After).FirstOrDefault(l => l.Kind == '+') is { } line)
            {
                var text = new TextBlock { Text = line.Text.Trim(), FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
                card.Children.Add(new Border { Child = text, Background = ModelTones.FillBrush(Tone.Good, dark), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3, 8, 3), HorizontalAlignment = HorizontalAlignment.Left });
            }
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (created) { var target = change!.Path; actions.Children.Add(Button("Open", (_, _) => open("file", target), newest)); actions.Children.Add(CodeLink("Diff", (_, _) => openFile(call, path))); }
        else actions.Children.Add(Button("Open", (_, _) => openFile(call, path), newest));
        card.Children.Add(actions);
        var view = MomentCard(card, newest);
        AutomationProperties.SetName(view, (created ? "Created " : "Changed ") + path + ", " + when);
        return view;
    }

    static FrameworkElement CommandMoment(CodeSession session, CodeScene scene, CodeActivity[] calls, string when, bool newest, bool dark, Action openReport)
    {
        var call = calls[^1];
        var summary = CodeScenes.Command(call);
        bool failed = CodeScenes.Failed(call) || summary.ExitCode is not (null or 0) || summary.Failed > 0;
        bool active = call.State is "Running" or "Pending";
        var card = new StackPanel { Spacing = 8 };
        card.Children.Add(MomentTitle(active ? "…" : failed ? "✕" : "✓", active ? Tone.Accent : failed ? Tone.Bad : Tone.Good, CodeScenes.Label(scene, session.Activities), when, dark,
            summary.Passed is { } passed ? Pill(passed + " passed", Tone.Good) : null,
            summary.Failed is > 0 ? Pill(summary.Failed + " failed", Tone.Bad) : null,
            summary.Passed == null && summary.Failed == null && summary.ExitCode is { } exit ? Pill("exit " + exit, exit == 0 ? Tone.Good : Tone.Bad) : null,
            call.State == "Skipped" ? Pill("Repeat skipped", Tone.Warn) : null));
        if (summary.Passed is { } good && summary.Failed is var bad && good + (bad ?? 0) > 0)
        {
            var bar = new Grid { Height = 6, ColumnSpacing = 2, CornerRadius = new CornerRadius(3) };
            bar.ColumnDefinitions.Add(new() { Width = new GridLength(Math.Max(good, 0.01), GridUnitType.Star) });
            if (bad > 0) bar.ColumnDefinitions.Add(new() { Width = new GridLength(bad.Value, GridUnitType.Star) });
            bar.Children.Add(new Border { Background = ModelTones.InkBrush(Tone.Good, dark) });
            if (bad > 0) { var red = new Border { Background = ModelTones.InkBrush(Tone.Bad, dark) }; Grid.SetColumn(red, 1); bar.Children.Add(red); }
            card.Children.Add(bar);
        }
        foreach (var failure in summary.Failures.Take(3)) { var line = CodeSource(failure, 12); line.TextWrapping = TextWrapping.NoWrap; line.MaxLines = 1; card.Children.Add(line); }
        card.Children.Add(Row(CodeLink(failed || summary.Passed != null ? "Open the report" : "Open the output", (_, _) => openReport())));
        var view = MomentCard(card, newest);
        AutomationProperties.SetName(view, CodeScenes.Label(scene, session.Activities) + (failed ? ", failed" : "") + ", " + when);
        return view;
    }

    FrameworkElement PageMoment(CodeSession session, CodeScene scene, CodeActivity[] calls, string when, bool newest, Action<string, string> open, Action openDetail)
    {
        var url = calls.Select(a => CodeScenes.Argument(a, "url")).LastOrDefault(u => u is { Length: > 0 });
        var words = new StackPanel { Spacing = 6 };
        var titleText = CodeScenes.Label(scene, session.Activities);
        var name = Text(titleText, 14); name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var time = Muted(when, 12);
        words.Children.Add(Toolbar(name, time));
        var said = calls.Select(CodeActivityText.Result).LastOrDefault(r => r.Trim().Length > 0)?.Trim() ?? "";
        // A8: the visual check's verdict in words, and the picture the judge looked at.
        var look = calls.LastOrDefault(a => a.Tool == "visual_check");
        string? lookShot = null;
        if (look != null)
        {
            lookShot = CodeScenes.Argument(look, "screenshot");
            try
            {
                using var verdict = System.Text.Json.JsonDocument.Parse(look.Result);
                string Field(string k) => verdict.RootElement.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString()! : "";
                if (Field("verdict").Length > 0)
                    said = $"{(Field("model").Length > 0 ? Field("model") : "A model")} looked at the page: {Field("verdict")}" + (Field("reason").Length > 0 ? " · " + Field("reason") : "") + (Field("verdict") == "no" && Field("missing").Length > 0 ? " Missing: " + Field("missing") : "");
            }
            catch (System.Text.Json.JsonException) { if (look.Result.Trim().Length > 0) said = look.Result.Trim(); }
        }
        if (url != null) { var where = CodeSource(url, 12); where.MaxLines = 1; words.Children.Add(where); }
        if (said.Length > 0) { var line = Muted(said.Length > 220 ? said[..219] + "…" : said, 13); line.TextWrapping = TextWrapping.Wrap; line.MaxLines = 3; words.Children.Add(line); }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (url != null) actions.Children.Add(Button("Open page", (_, _) => { try { open("web", CodeProtocol.PreviewUri(url).AbsoluteUri); } catch (ArgumentException) { openDetail(); } }, newest));
        actions.Children.Add(CodeLink("Details", (_, _) => openDetail()));
        words.Children.Add(actions);
        // The screenshot the check took, from the evidence recorded with the turn that made these calls.
        var shot = session.Turns.Where(t => t.Role == "assistant" && t.ActivityCount > 0 && t.FirstActivity <= scene.Last && t.FirstActivity + t.ActivityCount > scene.First)
            .SelectMany(t => t.Evidence).LastOrDefault(e => e.HasScreenshot);
        FrameworkElement content = words;
        string? picture = lookShot is { Length: > 0 } && Path.IsPathFullyQualified(lookShot) && File.Exists(lookShot) ? lookShot
            : shot != null && File.Exists(DeveloperEvidence.ImageFile(Store.Root, session.Id, shot.Id)) ? DeveloperEvidence.ImageFile(Store.Root, session.Id, shot.Id) : null;
        if (picture != null)
        {
            var image = new Image { Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(picture)) { DecodePixelWidth = 340 }, Stretch = Stretch.UniformToFill };
            var frame = ThemedBorder("BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}' BorderThickness='1' CornerRadius='6'");
            frame.Width = 168; frame.Height = 112; frame.Child = image; frame.VerticalAlignment = VerticalAlignment.Top;
            AutomationProperties.SetName(frame, "Screenshot of the page");
            var grid = new Grid { ColumnSpacing = 14 };
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(frame); Grid.SetColumn(words, 1); grid.Children.Add(words);
            content = grid;
        }
        var view = MomentCard(content, newest);
        AutomationProperties.SetName(view, titleText + ", " + when);
        return view;
    }

    static FrameworkElement QuietMoment(string label, string detail, string when, bool failed, Action openDetail)
    {
        var dot = new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center };
        dot.Background = (Brush)Application.Current.Resources[failed ? "SystemFillColorCriticalBrush" : "TextFillColorTertiaryBrush"];
        var name = Text(label, 13); name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; name.VerticalAlignment = VerticalAlignment.Center;
        var words = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(name);
        if (detail.Length > 0) { var more = Muted("· " + detail, 13); more.TextTrimming = TextTrimming.CharacterEllipsis; more.MaxLines = 1; more.VerticalAlignment = VerticalAlignment.Center; words.Children.Add(more); }
        var time = Muted(when, 12); time.VerticalAlignment = VerticalAlignment.Center;
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.Children.Add(dot); Grid.SetColumn(words, 1); grid.Children.Add(words); Grid.SetColumn(time, 2); grid.Children.Add(time);
        var button = new Button { Content = grid, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(14, 6, 14, 6), Style = Token("SubtleButtonStyle") };
        button.Click += (_, _) => openDetail();
        AutomationProperties.SetName(button, label + (detail.Length > 0 ? ", " + detail : "") + ", " + when);
        return button;
    }

    /// <summary>C2: a ledger entry, drawn apart from the grey quiet steps: accent colour, shield, what Mason did and why.</summary>
    static FrameworkElement CaughtMoment(CodeCaught entry, string when, bool dark)
    {
        var shield = new FontIcon { Glyph = "", FontSize = 13, Foreground = ModelTones.InkBrush(Tone.Accent, dark), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var badge = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Background = ModelTones.FillBrush(Tone.Accent, dark), VerticalAlignment = VerticalAlignment.Top, Child = shield };
        var label = CodeCaught.Label(entry.Kind);
        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var name = Text(label, 13); name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; name.Foreground = ModelTones.InkBrush(Tone.Accent, dark);
        head.Children.Add(Muted("Mason caught", 12)); head.Children.Add(name);
        words.Children.Add(head);
        if (entry.Detail.Length > 0) { var detail = Muted(entry.Detail, 12); detail.TextWrapping = TextWrapping.Wrap; detail.MaxLines = 2; detail.TextTrimming = TextTrimming.CharacterEllipsis; words.Children.Add(detail); }
        var time = Muted(when, 12); time.VerticalAlignment = VerticalAlignment.Top;
        var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 6, 14, 6) };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.Children.Add(badge); Grid.SetColumn(words, 1); grid.Children.Add(words); Grid.SetColumn(time, 2); grid.Children.Add(time);
        AutomationProperties.SetName(grid, "Mason caught: " + label + (entry.Detail.Length > 0 ? ", " + entry.Detail : "") + ", " + when);
        return grid;
    }

    static FrameworkElement AskedMoment(string text)
    {
        if (text.Length > 160) text = text[..159] + "…";
        var words = Muted("You asked: " + text, 12.5); words.TextWrapping = TextWrapping.Wrap; words.MaxLines = 2;
        var line = new Border { Child = words, Padding = new Thickness(14, 10, 14, 4) };
        AutomationProperties.SetName(line, "You asked: " + text);
        return line;
    }

    static FrameworkElement EndMoment(CodeSession session, Action<string, string> open, Action openSummary)
    {
        var ending = session.Ending!;
        var calls = session.Activities.Skip(CodeScenes.RequestStart(session)).ToArray();
        var changes = session.Changes.Where(c => !c.Restored).ToArray();
        var counts = changes.Take(40).Select(LineCounts).ToArray();
        int commands = calls.Count(a => CodeScenes.KindOf(a.Tool) == CodeSceneKind.Command);
        var card = new StackPanel { Spacing = 10 };
        var request = session.Turns.LastOrDefault(t => t.Role == "user")?.Text.Trim() is { Length: > 0 } asked ? asked : CodeRunEnding.Look(ending.Code)?.Headline ?? "Run ended";
        if (request.Length > 90) request = request[..89] + "…";
        var title = Text(request, 15); title.TextTrimming = TextTrimming.CharacterEllipsis; title.MaxLines = 1; title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.VerticalAlignment = VerticalAlignment.Center;
        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        if (EndingPill(ending) is { } pill) top.Children.Add(pill);
        top.Children.Add(title);
        card.Children.Add(top);
        var facts = new List<string>();
        facts.Add(changes.Length == 1 ? "1 file changed" : changes.Length + " files changed");
        if (changes.Length > 0) facts.Add("+" + counts.Sum(c => c.Added) + " −" + counts.Sum(c => c.Removed));
        if (commands > 0) facts.Add(commands == 1 ? "1 command" : commands + " commands");
        facts.Add(calls.Length == 1 ? "1 step" : calls.Length + " steps");
        // C2: checks passed, then the problems Mason caught with a per-kind breakdown (steps saved is not measured, so not shown).
        if (session.Turns.LastOrDefault(t => t.Role == "user")?.Acceptance is { Checks.Count: > 0 } plan)
            facts.Add(CodeRunStrip.ChecksHeadline(plan.Checks.Count, plan.Results.Count, plan.Results.Count(r => r.Passed), false));
        card.Children.Add(Muted(string.Join(" · ", facts), 13));
        var caught = CodeCaught.LatestRequest(session);
        if (caught.Count > 0)
        {
            var breakdown = new StackPanel { Spacing = 4 };
            foreach (var (kind, count) in CodeCaught.Breakdown(caught)) breakdown.Children.Add(Muted(CodeRunStrip.Phrase(kind, count), 12));
            var header = Row(new FontIcon { Glyph = "", FontSize = 13 }, Text($"Problems caught · {caught.Count}", 13));
            var expander = new Expander { Header = header, Content = breakdown, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(expander, $"Mason caught {caught.Count} problems");
            card.Children.Add(expander);
            facts.Add($"Mason caught {caught.Count}");
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (changes.Length > 0)
        {
            actions.Children.Add(Button("Review all changes", (_, _) => open("changes", "")));
            actions.Children.Add(Button(session.Delivery?.Url != null ? "Pull request & CI" : "Commit & open pull request…", (_, _) => open("delivery", ""), true));
        }
        actions.Children.Add(CodeLink("Summary", (_, _) => openSummary()));
        card.Children.Add(actions);
        var view = ChatSurface(card, new Thickness(16, 14, 16, 14));
        AutomationProperties.SetName(view, (CodeRunEnding.Look(ending.Code)?.Headline ?? "Run ended") + ". " + string.Join(", ", facts));
        return view;
    }

    /// <summary>Moments before any step: a pose, what the feed will show, and the kinds of moment that can be opened.</summary>
    static FrameworkElement LiveViewerEmpty(bool running, bool dark)
    {
        var page = new StackPanel { Spacing = 14, MaxWidth = 440, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24) };
        var pose = MascotImage(running ? PosePlanning : PoseReading, 132, running ? "planning the first step" : "waiting to read the project");
        pose.HorizontalAlignment = HorizontalAlignment.Center;
        page.Children.Add(pose);
        var title = Heading(running ? "Working out the first step" : "Moments show up here", 20); title.HorizontalAlignment = HorizontalAlignment.Center; title.TextAlignment = TextAlignment.Center; title.TextWrapping = TextWrapping.Wrap;
        var lead = Muted(running ? "The first thing Mason reads, changes or runs appears here as a moment."
            : "Each thing Mason does becomes a moment, newest first. Open one to see the file, change, test report or page it made.", 13);
        lead.TextAlignment = TextAlignment.Center; lead.TextWrapping = TextWrapping.Wrap; lead.HorizontalAlignment = HorizontalAlignment.Center;
        page.Children.Add(title); page.Children.Add(lead);
        // The kinds of moment, with the badge each card uses and what opening it shows.
        var key = new Grid { ColumnSpacing = 12, RowSpacing = 8, Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        key.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); key.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var rows = new (string Tick, Tone Tone, string Meaning)[]
        {
            ("+", Tone.Good, "A new file · opens the file"),
            ("✎", Tone.Accent, "A change · opens the lines that changed"),
            ("✓", Tone.Good, "Tests and commands · opens the report, failures first"),
            ("◫", Tone.Search, "A page Mason checked · opens the page"),
            ("•", Tone.Neutral, "Reading and searching · a quiet line"),
        };
        for (int i = 0; i < rows.Length; i++)
        {
            key.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var tick = new Border { Child = new TextBlock { Text = rows[i].Tick, FontSize = 11, FontFamily = new FontFamily("Cascadia Mono, Consolas"), Foreground = ModelTones.InkBrush(rows[i].Tone, dark) },
                Background = ModelTones.FillBrush(rows[i].Tone, dark), CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2, 7, 2), MinWidth = 26, VerticalAlignment = VerticalAlignment.Center };
            ((TextBlock)tick.Child).HorizontalAlignment = HorizontalAlignment.Center;
            var meaning = Muted(rows[i].Meaning, 12); meaning.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(tick, i); Grid.SetRow(meaning, i); Grid.SetColumn(meaning, 1);
            key.Children.Add(tick); key.Children.Add(meaning);
        }
        AutomationProperties.SetName(key, "The kinds of moment");
        page.Children.Add(key);
        var scroll = CodeScroll(page); scroll.VerticalContentAlignment = VerticalAlignment.Center;
        return scroll;
    }

    static IEnumerable<int> Indices(CodeScene scene) => Enumerable.Range(scene.First, scene.Count);

    /// <summary>Mason's own words for why it started this scene: the update it sent with the scene's first call.</summary>
    static string Why(CodeSession session, CodeScene scene)
    {
        var text = session.Turns.FirstOrDefault(t => t.Role == "assistant" && t.ActivityCount > 0 && scene.Contains(t.FirstActivity))?.Text.Trim() ?? "";
        return text.Length > 360 ? text[..359] + "…" : text;
    }

    static FrameworkElement WhyLine(string text)
    {
        var bar = ThemedBorder("Background='{ThemeResource AccentFillColorDefaultBrush}' Width='3' CornerRadius='2'");
        var words = Muted(text, 13); words.TextWrapping = TextWrapping.Wrap;
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(bar); Grid.SetColumn(words, 1); grid.Children.Add(words);
        return grid;
    }

    /// <summary>One tool call as the old Activity list showed it: what ran, how it was authorised, and what came back.</summary>
    static FrameworkElement ActivityCard(CodeSession session, int index, bool raw)
    {
        var activity = session.Activities[index];
        var result = raw ? activity.Result : CodeActivityText.Result(activity);
        var value = result.Length > 12000 ? result[..12000] + "\n[Viewer clipped to 12,000 characters; full result remains in the session.]" : result;
        var toolName = Text(activity.Tool.Replace('_', ' '), 15); toolName.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var card = Stack(Toolbar(toolName, activity.State == "Skipped" ? Pill("↻ Skipped · repeated", Tone.Warn) : Badge(activity.State)), CodeNote(activity.Authorization));
        card.Spacing = 8;
        card.Children.Add(ChatInline(raw ? activity.Arguments : CodeActivityText.Command(activity), 12, true));
        if (value.Length > 0) card.Children.Add(ChatInline(value, 13, true));
        return ChatSurface(card, new Thickness(14, 10, 14, 12));
    }

    static Tone StateTone(string state) => state switch { "Completed" => Tone.Good, "Running" or "Pending" => Tone.Accent, "Skipped" => Tone.Warn, "Failed" or "Denied" or "Outcome unknown" => Tone.Bad, _ => Tone.Neutral };
    static string StateWords(string state) => state switch { "Denied" => "Declined", "Skipped" => "Repeat skipped", _ => state };

    static StackPanel PillRow(params FrameworkElement?[] pills)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var pill in pills) if (pill != null) row.Children.Add(pill);
        return row;
    }

    static (int Added, int Removed) LineCounts(CodeChange change)
    {
        int added = 0, removed = 0;
        foreach (var line in CodeProtocol.Diff(change.Before, change.After)) { if (line.Kind == '+') added++; else if (line.Kind == '-') removed++; }
        return (added, removed);
    }

    static FrameworkElement DiffBlock(CodeChange change, bool dark, int limit = 160)
    {
        var rows = new StackPanel();
        int count = 0;
        bool contrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        foreach (var line in CodeProtocol.Diff(change.Before, change.After))
        {
            if (++count > limit) { rows.Children.Add(Muted("More lines below · open the file or Review to see all of it", 12)); break; }
            if (line.Kind == '@') { var gap = Muted("⋯ " + line.Text, 12); gap.Margin = new Thickness(8, 3, 8, 3); rows.Children.Add(gap); continue; }
            var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(6, 1, 10, 1) };
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(40) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var number = new TextBlock { Text = (line.After ?? line.Before)?.ToString() ?? "", FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Opacity = .6, HorizontalTextAlignment = TextAlignment.Right };
            var text = new TextBlock { Text = (line.Kind == ' ' ? "  " : line.Kind + " ") + line.Text, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, IsTextSelectionEnabled = true };
            grid.Children.Add(number); Grid.SetColumn(text, 1); grid.Children.Add(text);
            if (line.Kind != ' ' && !contrast) grid.Background = ModelTones.FillBrush(line.Kind == '+' ? Tone.Good : Tone.Bad, dark);
            AutomationProperties.SetName(grid, (line.Kind == '+' ? "Added line " : line.Kind == '-' ? "Removed line " : "Line ") + (line.After ?? line.Before) + ": " + line.Text);
            rows.Children.Add(grid);
        }
        var scroll = new ScrollViewer { Content = rows, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled };
        var frame = ThemedBorder("BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}' BorderThickness='1' CornerRadius='6' Padding='0,4,0,4'");
        frame.Child = scroll;
        return frame;
    }

    void EditLens(CodeSession session, CodeScene scene, StackPanel body, Action<string, string> open, bool dark, string? only = null)
    {
        var calls = Indices(scene).Select(i => session.Activities[i]).ToArray();
        var paths = calls.Select(CodeScenes.PathOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (only != null) paths = paths.Where(p => string.Equals(p, only, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var path in paths)
        {
            var mine = calls.Where(a => string.Equals(CodeScenes.PathOf(a), path, StringComparison.OrdinalIgnoreCase)).ToArray();
            var change = session.Changes.LastOrDefault(c => !c.Restored && string.Equals(CodeScenes.Normalize(c.Path), path, StringComparison.OrdinalIgnoreCase));
            var name = Text(path, 14); name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; name.TextTrimming = TextTrimming.CharacterEllipsis;
            FrameworkElement? counts = null, extra = null;
            if (change != null)
            {
                var (added, removed) = LineCounts(change);
                counts = PillRow(change.Before == null ? Badge("new file") : null, Pill("+" + added, Tone.Good), removed > 0 ? Pill("−" + removed, Tone.Bad) : null);
            }
            if (mine.LastOrDefault(CodeScenes.Failed) is { } failure) extra = Pill(StateWords(failure.State), StateTone(failure.State));
            else if (mine.Any(a => a.State is "Running" or "Pending")) extra = Pill("Writing…", Tone.Accent);
            var target = change?.Path ?? path;
            var actions = Row(CodeLink("Open file", (_, _) => open("file", target)));
            body.Children.Add(Toolbar(Row(name, PillRow(counts, extra)), actions));
            if (change != null)
            {
                body.Children.Add(DiffBlock(change, dark));
                body.Children.Add(Muted(change.Before == null ? "The whole file, as this session wrote it." : "Everything this session has changed in the file so far, against its original.", 12));
            }
            else if (mine.LastOrDefault() is { } last && CodeActivityText.Result(last) is { Length: > 0 } result)
                body.Children.Add(CodeNote(result.Length > 800 ? result[..800] + "…" : result));
        }
        foreach (var other in calls.Where(a => only == null && CodeScenes.PathOf(a) == null)) body.Children.Add(ActivityCard(session, session.Activities.IndexOf(other), false));
        if (session.Changes.Any(c => !c.Restored)) body.Children.Add(Row(CodeLink("Review all changes", (_, _) => open("changes", ""))));
    }

    static void CommandLens(CodeSession session, CodeScene scene, StackPanel body)
    {
        var indices = Indices(scene).ToArray();
        const int shown = 6;
        if (indices.Length > shown) body.Children.Add(Muted($"{indices.Length - shown} earlier commands are under Step details.", 12));
        foreach (int i in indices.Skip(Math.Max(0, indices.Length - shown)))
        {
            var call = session.Activities[i];
            var summary = CodeScenes.Command(call);
            var command = CodeActivityText.Command(call);
            var line = CodeBadge(command.Length > 160 ? command[..159] + "…" : command);
            var pills = PillRow(
                summary.ExitCode is { } exit ? Pill("exit " + exit, exit == 0 ? Tone.Good : Tone.Bad) : Pill(StateWords(call.State), StateTone(call.State)),
                summary.Passed is { } passed ? Pill(passed + " passed", Tone.Good) : null,
                summary.Failed is { } failedCount && failedCount > 0 ? Pill(failedCount + " failed", Tone.Bad) : null,
                summary.Truncated ? Pill("output clipped", Tone.Warn) : null,
                call.State == "Skipped" ? Pill("Repeat skipped", Tone.Warn) : null);
            var card = Stack(line, pills);
            card.Spacing = 8;
            if (call.Authorization.Length > 0) card.Children.Add(Muted(call.Authorization, 12));
            foreach (var failure in summary.Failures)
            {
                var bar = ThemedBorder("Background='{ThemeResource SystemFillColorCriticalBrush}' Width='3' CornerRadius='2'");
                var words = CodeSource(failure, 12); words.TextWrapping = TextWrapping.Wrap;
                var grid = new Grid { ColumnSpacing = 10 };
                grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                grid.Children.Add(bar); Grid.SetColumn(words, 1); grid.Children.Add(words);
                card.Children.Add(grid);
            }
            var output = summary.Output.TrimEnd();
            if (output.Length > 0)
            {
                int lines = output.Count(c => c == '\n') + 1;
                var tail = output.Length > 8000 ? "[earlier output omitted · full output is under Raw]\n" + output[^8000..] : output;
                var text = CodeSource(tail, 12); text.TextWrapping = TextWrapping.NoWrap;
                var scroll = new ScrollViewer { Content = text, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 360 };
                bool open = summary.Failures.Length == 0 && (summary.ExitCode is not (null or 0) || call.State is "Running" or "Pending");
                card.Children.Add(new Expander { Header = lines == 1 ? "Output · 1 line" : $"Output · {lines} lines", Content = scroll, IsExpanded = open, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
            }
            body.Children.Add(ChatSurface(card, new Thickness(14, 12, 14, 12)));
        }
    }

    static void ReadLens(CodeSession session, CodeScene scene, StackPanel body)
    {
        var calls = Indices(scene).Select(i => session.Activities[i]).ToArray();
        bool Search(CodeActivity a) => a.Tool is "search_text" or "search_next" or "semantic_search" or "list_files";
        int files = calls.Where(a => !Search(a)).Select(CodeScenes.PathOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count();
        int searches = calls.Count(Search);
        body.Children.Add(PillRow(files > 0 ? Badge(files == 1 ? "1 file" : files + " files") : null, searches > 0 ? Badge(searches == 1 ? "1 search" : searches + " searches") : null,
            calls.Count(CodeScenes.Failed) is > 0 and var failed ? Pill(failed + " failed", Tone.Bad) : null));
        var folders = CodeScenes.Folders(calls);
        if (folders.Length > 1)
        {
            body.Children.Add(Text("Where Mason looked", 14));
            var grid = new Grid { ColumnSpacing = 10, RowSpacing = 4 };
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(160) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            int max = folders.Max(f => f.Count), row = 0;
            foreach (var (folder, count) in folders.Take(8))
            {
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var name = CodeSource(folder, 12); name.TextTrimming = TextTrimming.CharacterEllipsis; name.TextWrapping = TextWrapping.NoWrap;
                var bar = ThemedBorder("Background='{ThemeResource AccentFillColorDefaultBrush}' Height='8' CornerRadius='4' HorizontalAlignment='Left' VerticalAlignment='Center'");
                bar.Width = Math.Max(8, 220.0 * count / max);
                var number = Muted(count.ToString(), 12);
                Grid.SetRow(name, row); Grid.SetRow(bar, row); Grid.SetColumn(bar, 1); Grid.SetRow(number, row); Grid.SetColumn(number, 2);
                grid.Children.Add(name); grid.Children.Add(bar); grid.Children.Add(number);
                AutomationProperties.SetName(bar, $"{folder}: {count}");
                row++;
            }
            body.Children.Add(grid);
        }
        var list = new StackPanel { Spacing = 6 };
        foreach (var call in calls)
        {
            string subject = CodeScenes.Argument(call, "query") ?? CodeScenes.Argument(call, "pattern") ?? CodeScenes.Argument(call, "symbol") ?? CodeActivityText.Command(call);
            var verb = Muted(call.Tool.Replace('_', ' '), 12); verb.VerticalAlignment = VerticalAlignment.Center;
            var what = CodeSource(subject.Length > 140 ? subject[..139] + "…" : subject, 12); what.TextWrapping = TextWrapping.Wrap;
            var line = new Grid { ColumnSpacing = 10 };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(110) }); line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            line.Children.Add(verb); Grid.SetColumn(what, 1); line.Children.Add(what);
            if (call.State != "Completed") { var pill = Pill(StateWords(call.State), StateTone(call.State)); Grid.SetColumn(pill, 2); line.Children.Add(pill); }
            list.Children.Add(line);
            if (Search(call) && call.State == "Completed")
            {
                var hits = CodeActivityText.Result(call).Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 0).ToArray();
                if (hits.Length > 0)
                {
                    var preview = CodeSource(string.Join('\n', hits.Take(5)) + (hits.Length > 5 ? $"\n… {hits.Length - 5} more" : ""), 11); preview.Opacity = .8; preview.Margin = new Thickness(120, 0, 0, 4);
                    preview.TextWrapping = TextWrapping.NoWrap;
                    list.Children.Add(preview);
                }
            }
        }
        body.Children.Add(list);
    }

    static void PageLens(CodeSession session, CodeScene scene, StackPanel body, Action<string, string> open)
    {
        foreach (int i in Indices(scene))
        {
            var call = session.Activities[i];
            var url = CodeScenes.Argument(call, "url");
            var title = Text(call.Tool.Replace('_', ' '), 14); title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var card = Stack(Toolbar(Row(title, Pill(StateWords(call.State), StateTone(call.State))), url is { Length: > 0 } ? CodeLink("Open page", (_, _) => { try { open("web", CodeProtocol.PreviewUri(url).AbsoluteUri); } catch (ArgumentException) { } }) : new Border()));
            card.Spacing = 8;
            var subject = url ?? CodeActivityText.Command(call);
            if (subject.Length > 0) card.Children.Add(CodeBadge(subject.Length > 160 ? subject[..159] + "…" : subject));
            var result = CodeActivityText.Result(call).Trim();
            if (result.Length > 0) { var text = CodeSource(result.Length > 2400 ? result[..2400] + "…" : result, 12); text.TextWrapping = TextWrapping.Wrap; card.Children.Add(text); }
            body.Children.Add(ChatSurface(card, new Thickness(14, 12, 14, 12)));
        }
    }

    static void PlanLens(CodeSession session, StackPanel body, Action<string, string> open)
    {
        body.Children.Add(Text("Plan", 19));
        var statuses = CodeMilestones.Inspect(new CodeWorkspace(session.Workspace), session.Milestones).ToArray();
        foreach (var status in statuses)
        {
            bool done = status.State.Equals("Done", StringComparison.OrdinalIgnoreCase) || status.State.Equals("Complete", StringComparison.OrdinalIgnoreCase) || status.State.Equals("Completed", StringComparison.OrdinalIgnoreCase);
            var mark = new FontIcon { Glyph = done ? "" : "", FontSize = 14, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
            var words = new StackPanel { Spacing = 2 };
            var title = Text(status.Item.Title, 14); title.TextWrapping = TextWrapping.Wrap; words.Children.Add(title);
            if (status.Reason.Length > 0) { var reason = Muted(status.Reason, 12); reason.TextWrapping = TextWrapping.Wrap; words.Children.Add(reason); }
            var pill = Badge(status.State); pill.VerticalAlignment = VerticalAlignment.Top;
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.Children.Add(mark); Grid.SetColumn(words, 1); grid.Children.Add(words); Grid.SetColumn(pill, 2); grid.Children.Add(pill);
            body.Children.Add(ChatSurface(grid, new Thickness(12, 10, 12, 10)));
        }
        body.Children.Add(Row(CodeLink("Open plan & repository map", (_, _) => open("plan", "")), CodeLink("Model roles & decisions", (_, _) => open("roles", ""))));
    }

    static void ReceiptLens(CodeSession session, StackPanel body, Action<string, string> open)
    {
        var ending = session.Ending!;
        var look = CodeRunEnding.Look(ending.Code);
        int start = CodeScenes.RequestStart(session);
        var calls = session.Activities.Skip(start).ToArray();
        var request = session.Turns.LastOrDefault(t => t.Role == "user")?.Text.Trim() ?? session.Title;
        if (request.Length > 120) request = request[..119] + "…";
        var span = calls.Length > 1 ? calls[^1].At - calls[0].At : TimeSpan.Zero;
        string duration = span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} min {span.Seconds} s" : $"{Math.Max(1, (int)span.TotalSeconds)} s";

        var title = Text(request, 18); title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(Stack(PillRow(EndingPill(ending), Badge(duration), Badge(calls.Length == 1 ? "1 step" : calls.Length + " steps")), title));

        var changes = session.Changes.Where(c => !c.Restored).ToArray();
        var counts = changes.Take(40).Select(LineCounts).ToArray();
        int commands = calls.Count(a => CodeScenes.KindOf(a.Tool) == CodeSceneKind.Command);
        int failedCommands = calls.Count(a => CodeScenes.KindOf(a.Tool) == CodeSceneKind.Command && (CodeScenes.Failed(a) || CodeScenes.Command(a).ExitCode is not (null or 0)));
        var stats = new Grid { ColumnSpacing = 1 };
        var tiles = new (string Value, string Label)[]
        {
            (changes.Length.ToString(), changes.Length == 1 ? "file changed" : "files changed"),
            ("+" + counts.Sum(c => c.Added) + " −" + counts.Sum(c => c.Removed), "lines"),
            (commands.ToString(), commands == 1 ? "command run" : "commands run"),
            (failedCommands.ToString(), failedCommands == 1 ? "command failed" : "commands failed"),
        };
        for (int i = 0; i < tiles.Length; i++)
        {
            stats.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            var value = Heading(tiles[i].Value, 22); var label = Muted(tiles[i].Label, 12);
            var tile = new StackPanel { Spacing = 0, Padding = new Thickness(12, 8, 12, 8) }; tile.Children.Add(value); tile.Children.Add(label);
            Grid.SetColumn(tile, i); stats.Children.Add(tile);
        }
        body.Children.Add(ChatSurface(stats, new Thickness(4)));

        if (changes.Length > 0)
        {
            var list = new StackPanel { Spacing = 6 };
            for (int i = 0; i < changes.Length && i < 40; i++)
            {
                var path = changes[i].Path;
                var name = CodeSource(path, 12); name.TextWrapping = TextWrapping.NoWrap; name.TextTrimming = TextTrimming.CharacterEllipsis; name.VerticalAlignment = VerticalAlignment.Center;
                list.Children.Add(Toolbar(Row(name, PillRow(changes[i].Before == null ? Badge("new") : null, Pill("+" + counts[i].Added, Tone.Good), counts[i].Removed > 0 ? Pill("−" + counts[i].Removed, Tone.Bad) : null)),
                    CodeLink("Open", (_, _) => open("file", path))));
            }
            if (changes.Length > 40) list.Children.Add(Muted($"{changes.Length - 40} more in Review", 12));
            body.Children.Add(list);
        }

        var notes = new List<string>();
        if (ending.Code == CodeRunEnding.ModelLoop && session.RepeatStop is { } repeat) notes.Add(repeat.Explanation(ending.Kept > 0));
        else if (CodeRunEnding.Explains(ending.Code) && session.Detail.Length > 0) notes.Add(session.Detail);
        if (CodeRunEnding.Hint(ending.Code, terminal: false) is { Length: > 0 } hint) notes.Add(hint);
        if (calls.Count(a => a.State == "Skipped") is > 0 and var skipped && ending.Code != CodeRunEnding.ModelLoop) notes.Add(skipped == 1 ? "Mason skipped one repeated call." : $"Mason skipped {skipped} repeated calls.");
        if (calls.Any(a => a.State == "Outcome unknown")) notes.Add("Some steps were interrupted and their outcome is unknown. Check Step details before continuing.");
        foreach (var note in notes) { var words = Muted(note, 13); words.TextWrapping = TextWrapping.Wrap; body.Children.Add(words); }

        if (changes.Length > 0)
        {
            var review = Button("Review all changes", (_, _) => open("changes", ""));
            var ship = Button(session.Delivery?.Url != null ? "Pull request & CI" : "Commit & open pull request…", (_, _) => open("delivery", ""), true);
            body.Children.Add(Row(review, ship));
        }
    }
}
