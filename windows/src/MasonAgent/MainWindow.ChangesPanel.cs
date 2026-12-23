using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace Mason;

/// <summary>
/// The Changes tab of the review panel (docs/design/thread-first.md §3): a 220 px file list with each file's state and
/// size, the selected file's parts with Undo this part, Keep file and Undo file, and a comment box under any line number
/// that is clicked. Comments wait in the session and ride with the next message. J / K move between files and
/// Ctrl+Enter keeps the file in view.
/// </summary>
public sealed partial class MainWindow
{
    sealed class ChangesPanel
    {
        public required Grid View { get; init; }
        public required Action Refresh { get; init; }
        public string? Selected { get; set; }
        /// <summary>Which changes are listed (steps-and-rewind.md §3): This run after a run, else Whole session.</summary>
        public CodeChangeScope Scope { get; set; } = CodeChangeScope.WholeSession;
        /// <summary>Set when you pick a scope; a new run or another session goes back to the default.</summary>
        public bool ScopeChosen { get; set; }
        public string RunKey { get; set; } = "";
        /// <summary>The changes listed now, for the header's Undo these / Keep these.</summary>
        public IReadOnlyList<CodeChange> Listed { get; set; } = [];
    }

    ChangesPanel BuildChangesPanel(CodeStore store, Func<CodeSession?> current, Action changed, Action<string> openFile, Func<Task> sendNow, Action<string> say)
    {
        var view = new Grid();
        // The file list is 220 px unless its edge was dragged (160 px up to half the panel).
        view.ColumnDefinitions.Add(new() { Width = new GridLength(preferences.ChangesListWidth > 0 ? preferences.ChangesListWidth : 220) });
        view.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        view.RowDefinitions.Add(new() { Height = GridLength.Auto });
        view.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        // The 44 px filter row (§3): This run · Whole session · Not committed, then what is listed.
        var segments = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        var track = new Border { Child = segments, Style = Token("MasonSegmentTrack"), Height = 28, Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(track, "Which changes");
        var caption = new TextBlock { Style = Token("MasonCaptionTertiary"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var filterLine = Row(track, caption); filterLine.Spacing = 10; filterLine.Padding = new Thickness(14, 0, 14, 0);
        var filterRow = new Border { Child = filterLine, Height = 44, Style = Token("MasonCardSection"), BorderThickness = new Thickness(0, 0, 0, 1) };
        Grid.SetColumnSpan(filterRow, 2); view.Children.Add(filterRow);
        IReadOnlyList<CodeChange> committed = []; string? committedFor = null; bool loading = false;
        var files = new StackPanel { Spacing = 1 };
        var tally = new TextBlock { Style = Token("MasonCaptionTertiary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), FontSize = 11.5 };
        var list = new Grid { Padding = new Thickness(8) };
        list.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        list.RowDefinitions.Add(new() { Height = GridLength.Auto });
        list.Children.Add(new ScrollViewer { Content = files, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Grid.SetRow(tally, 1); list.Children.Add(tally);
        var listEdge = new Border { Child = list, BorderBrush = null, Style = Token("MasonSidebar"), Background = null };
        Grid.SetRow(listEdge, 1); view.Children.Add(listEdge);
        var listSeam = new PanelDivider { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, -3, 0) };
        AutomationProperties.SetName(listSeam, "Resize the list of changed files");
        Grid.SetRow(listSeam, 1); view.Children.Add(listSeam);
        double ListWidth(double width) => Math.Clamp(width, 160, Math.Max(160, view.ActualWidth / 2));
        listSeam.Moved += change => view.ColumnDefinitions[0].Width = new GridLength(ListWidth(view.ColumnDefinitions[0].ActualWidth + change));
        void SaveListWidth(double width)
        {
            preferences = preferences with { ChangesListWidth = width };
            try { Store.Write("appearance.json", preferences); } catch (IOException) { }
        }
        listSeam.Finished += () => SaveListWidth(view.ColumnDefinitions[0].Width.Value);
        listSeam.Reset += () => { view.ColumnDefinitions[0].Width = new GridLength(220); SaveListWidth(0); };

        var fileName = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var fileState = new TextBlock { Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center };
        var undoFile = new Button { Content = "Undo file", Style = Token("MasonToolButton"), FontSize = 12, Height = 26 };
        var keepFile = new Button { Content = "Keep file", Style = Token("MasonToolButton"), FontSize = 12, Height = 26 };
        var open = new Button { Content = "Open ↗", Style = Token("MasonQuietButton") };
        AutomationProperties.SetName(open, "Open the file");
        var head = new Grid { ColumnSpacing = 8, Padding = new Thickness(14, 0, 10, 0), Height = 40 };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var nameLine = Row(fileName, fileState); nameLine.Spacing = 8;
        head.Children.Add(nameLine);
        Grid.SetColumn(undoFile, 2); Grid.SetColumn(keepFile, 3); Grid.SetColumn(open, 4);
        head.Children.Add(undoFile); head.Children.Add(keepFile); head.Children.Add(open);
        var headEdge = new Border { Child = head, Style = Token("MasonHeaderBar"), Height = 40 };
        var lines = new StackPanel { Padding = new Thickness(0, 6, 0, 6) };
        var scroll = new ScrollViewer { Content = lines, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        var hint = new TextBlock { Text = "Click a line number to comment · J / K next file · Ctrl+Enter keep file", Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var foot = new Border { Child = hint, Style = Token("MasonCardSection"), Height = 36, Padding = new Thickness(14, 0, 14, 0) };
        var empty = new TextBlock { Text = "Nothing to review. Files Mason changes in this session appear here.", Style = Token("MasonBodySecondary"), Margin = new Thickness(18), TextWrapping = TextWrapping.Wrap };
        var body = new Grid();
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.Children.Add(headEdge); Grid.SetRow(scroll, 1); body.Children.Add(scroll); Grid.SetRow(foot, 2); body.Children.Add(foot);
        Grid.SetRow(empty, 1); body.Children.Add(empty);
        Grid.SetColumn(body, 1); Grid.SetRow(body, 1); view.Children.Add(body);

        ChangesPanel panel = null!;
        bool ReadOnly() => panel.Scope == CodeChangeScope.NotCommitted;
        IReadOnlyList<CodeChange> Items(CodeSession s) => panel.Scope switch
        {
            CodeChangeScope.ThisRun => CodeChangeScopes.ThisRun(store, s),
            CodeChangeScope.NotCommitted => committedFor == s.Workspace ? committed : [],
            _ => CodeChangeDecisions.Listed(s)
        };
        CodeChange? Shown(CodeSession s) => Items(s).FirstOrDefault(c => c.Path.Equals(panel.Selected, StringComparison.OrdinalIgnoreCase));
        async void LoadCommitted(CodeSession s)
        {
            if (loading) return; loading = true;
            caption.Text = "Reading Git…";
            try { committed = await CodeChangeScopes.NotCommitted(s.Workspace, CancellationToken.None); committedFor = s.Workspace; }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { committed = []; committedFor = s.Workspace; say(e.Message); }
            finally { loading = false; }
            if (current() == s && panel.Scope == CodeChangeScope.NotCommitted) Render();
        }
        void Choose(CodeChangeScope scope)
        {
            panel.Scope = scope; panel.ScopeChosen = true; panel.Selected = null;
            if (scope == CodeChangeScope.NotCommitted) committedFor = null;
            Render(); changed();
        }

        void Act(Func<CodeSession, string?> action)
        {
            if (current() is not { } s) return;
            try { if (action(s) is { Length: > 0 } words) say(words); }
            catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or InvalidDataException) { say(e.Message); }
            Render(); changed();
        }
        void Step(int by)
        {
            if (current() is not { } s) return;
            var all = Items(s);
            if (all.Count == 0) return;
            int at = Math.Max(0, all.ToList().FindIndex(c => c.Path.Equals(panel.Selected, StringComparison.OrdinalIgnoreCase)));
            panel.Selected = all[Math.Clamp(at + by, 0, all.Count - 1)].Path; Render();
        }
        void KeepShown() { if (panel.Selected is { } path && !ReadOnly()) Act(s => { CodeChangeDecisions.Keep(store, s, path); return null; }); }
        undoFile.Click += (_, _) => { if (panel.Selected is { } path) Act(s => CodeChangeDecisions.Undo(store, s, path)); };
        keepFile.Click += (_, _) => KeepShown();
        open.Click += (_, _) => { if (panel.Selected is { } path) openFile(path); };
        view.KeyDown += (_, e) =>
        {
            if (e.OriginalSource is TextBox) return;
            bool ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (e.Key == VirtualKey.J && !ctrl) { Step(1); e.Handled = true; }
            else if (e.Key == VirtualKey.K && !ctrl) { Step(-1); e.Handled = true; }
            else if (e.Key == VirtualKey.Enter && ctrl) { KeepShown(); e.Handled = true; }
        };

        Button FileRow(CodeChange change, bool selected)
        {
            var (_, added, removed) = CodeChangeDecisions.Size(new CodeSession(), [change]);
            FrameworkElement mark;
            string right; string rightStyle = "MasonMonoMuted";
            if (change.Decision == CodeChangeDecisions.Kept) { mark = new TextBlock { Text = "✓", Style = Token("MasonMarkGlyphPassed"), FontSize = 12 }; right = "kept"; }
            else if (change.Decision == CodeChangeDecisions.Undone) { mark = new TextBlock { Text = "↺", Style = Token("MasonMarkGlyphFailed"), FontSize = 12 }; right = "undone"; }
            else { mark = new Ellipse { Width = 7, Height = 7, Style = Token(selected ? "MasonDotAccent" : "MasonDotNeutral"), VerticalAlignment = VerticalAlignment.Center }; ((Ellipse)mark).Width = ((Ellipse)mark).Height = 7; right = removed > 0 && added == 0 ? "−" + removed : "+" + added; rightStyle = removed > 0 && added == 0 ? "MasonRemovedText" : "MasonAddedText"; }
            var name = new TextBlock { Text = System.IO.Path.GetFileName(change.Path), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            if (change.Decision == CodeChangeDecisions.Undone) { name.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough; name.Style = Token("MasonCaptionTertiary"); name.FontSize = 12.5; }
            var size = new TextBlock { Text = right, Style = Token(rightStyle) };
            var line = new Grid { ColumnSpacing = 6 };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(14) }); line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            mark.HorizontalAlignment = HorizontalAlignment.Center; line.Children.Add(mark);
            Grid.SetColumn(name, 1); line.Children.Add(name); Grid.SetColumn(size, 2); line.Children.Add(size);
            var row = new Button { Content = line, Style = Token(selected ? "MasonSidebarRowSelected" : "MasonSidebarRow"), Height = 28, Padding = new Thickness(8, 0, 8, 0), CornerRadius = new CornerRadius(5) };
            ToolTipService.SetToolTip(row, change.Path);
            AutomationProperties.SetName(row, change.Path + ", " + (change.Decision ?? "to review"));
            row.Click += (_, _) => { panel.Selected = change.Path; Render(); };
            return row;
        }

        FrameworkElement LineRow(CodeChange change, CodeDiffLine line, CodeSession s)
        {
            var grid = new Grid { MinHeight = 22 };
            if (line.Kind == '+') grid.Style = Token("MasonDiffAddedRow"); else if (line.Kind == '-') grid.Style = Token("MasonDiffRemovedRow");
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(54) });
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            int? number = line.After ?? line.Before;
            var numberButton = new Button { Content = number?.ToString() ?? "", Style = Token("MasonQuietButton"), Height = 22, FontSize = 11, Padding = new Thickness(0, 0, 10, 0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Right, FontFamily = new FontFamily("Cascadia Mono, Consolas"), CornerRadius = new CornerRadius(0) };
            AutomationProperties.SetName(numberButton, "Comment on line " + number);
            var text = new TextBlock { Text = (line.Kind is '+' or '-' ? "" : "") + line.Text, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, LineHeight = 22, VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = true };
            grid.Children.Add(numberButton); Grid.SetColumn(text, 1); grid.Children.Add(text);
            var holder = new StackPanel();
            holder.Children.Add(grid);
            var existing = ReadOnly() ? null : s.ReviewComments.FirstOrDefault(c => c.Path.Equals(change.Path, StringComparison.OrdinalIgnoreCase) && c.Line == number && c.Original == (line.After == null));
            if (existing != null) holder.Children.Add(CommentBox(change, line, existing, s));
            numberButton.Click += (_, _) =>
            {
                if (holder.Children.Count > 1 || ReadOnly()) return;
                if (number == null) return;
                holder.Children.Add(CommentBox(change, line, null, s));
            };
            return holder;
        }

        FrameworkElement CommentBox(CodeChange change, CodeDiffLine line, CodeReviewComment? comment, CodeSession s)
        {
            var note = new TextBox { Text = comment?.Note ?? "", PlaceholderText = "What should change here?", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 40, MaxHeight = 140, FontSize = 13 };
            AutomationProperties.SetName(note, "Comment on line " + (line.After ?? line.Before));
            var id = comment?.Id;
            bool Save()
            {
                var words = Typed(note).Trim();
                if (words.Length == 0) return false;
                try
                {
                    var made = id is { } known ? (s.ReviewComments.FirstOrDefault(c => c.Id == known) ?? CodeReviewComment.OnDiff(change, line, words)) with { Note = words } : CodeReviewComment.OnDiff(change, line, words);
                    id = made.Id;
                    var next = s.ReviewComments.Where(c => c.Id != made.Id).Append(made).ToList();
                    SaveReviewDrafts(s, next, changed);
                    return true;
                }
                catch (Exception e) when (e is ArgumentException or IOException or InvalidOperationException) { say(e.Message); return false; }
            }
            note.LostFocus += (_, _) => Save();
            var delete = new Button { Content = "Delete", Style = Token("MasonToolButton"), FontSize = 12, Height = 26 };
            var fix = new Button { Content = "Ask Mason to fix", Style = Token("MasonPrimaryButton"), FontSize = 12, Height = 26 };
            var words = new TextBlock { Text = "Sent with your next message — or now:", Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            var actions = new Grid { ColumnSpacing = 8 };
            actions.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); actions.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); actions.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            actions.Children.Add(words); Grid.SetColumn(delete, 1); actions.Children.Add(delete); Grid.SetColumn(fix, 2); actions.Children.Add(fix);
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(note); stack.Children.Add(actions);
            var card = new Border { Child = stack, Style = Token("MasonResultCard"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(54, 6, 14, 6) };
            Fluent.Float(card, 8);
            delete.Click += (_, _) =>
            {
                try { if (id is { } known) SaveReviewDrafts(s, s.ReviewComments.Where(c => c.Id != known).ToList(), changed); }
                catch (Exception e) when (e is IOException or InvalidOperationException) { say(e.Message); return; }
                Render();
            };
            fix.Click += async (_, _) => { if (Save()) await sendNow(); };
            if (comment == null) DispatcherQueue.TryEnqueue(() => note.Focus(FocusState.Programmatic));
            return card;
        }

        FrameworkElement HunkHeader(CodeChange change, CodeHunk hunk, bool canUndo)
        {
            var title = new TextBlock { Text = hunk.Title, Style = Token("MasonCaptionSecondary"), VerticalAlignment = VerticalAlignment.Center };
            var line = new Grid();
            line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            line.Children.Add(title);
            if (canUndo)
            {
                var undo = CodeLink("Undo this part", (_, _) => Act(s => CodeChangeDecisions.UndoPart(store, s, change.Path, hunk.Index)));
                undo.FontSize = 12; undo.Padding = new Thickness(0, 2, 0, 2); undo.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(undo, 1); line.Children.Add(undo);
            }
            return new Border { Child = line, Style = Token("MasonHunkHeader") };
        }

        void RenderFile(CodeSession s, CodeChange change)
        {
            lines.Children.Clear();
            fileName.Text = change.Path;
            bool open = change.Decision != CodeChangeDecisions.Undone && !change.Restored;
            var parts = CodeChangeDecisions.Hunks(change).Count;
            fileState.Text = change.Decision == CodeChangeDecisions.Kept ? "kept" : change.Decision == CodeChangeDecisions.Undone ? "undone" : change.Before == null ? "new file" : parts > 1 ? parts + " parts changed" : "changed";
            undoFile.IsEnabled = open; keepFile.IsEnabled = open && change.Decision == null;
            // Not committed is read-only: it shows the working tree against the last commit, nothing to keep or undo here.
            undoFile.Visibility = keepFile.Visibility = open && !ReadOnly() ? Visibility.Visible : Visibility.Collapsed;
            if (!open) { lines.Children.Add(new TextBlock { Text = "This file is back as it was before this session.", Style = Token("MasonBodySecondary"), Margin = new Thickness(14, 8, 14, 8) }); return; }
            var rows = CodeProtocol.Diff(change.Before, change.After).ToList();
            var hunks = CodeChangeDecisions.Hunks(change);
            bool split = hunks.Count > 1;
            int hunk = -1;
            const int Context = 3;
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                bool changedRow = row.Kind is '+' or '-';
                if (changedRow && (i == 0 || rows[i - 1].Kind is not ('+' or '-')))
                {
                    hunk++;
                    if (split && hunk < hunks.Count) lines.Children.Add(HunkHeader(change, hunks[hunk], !ReadOnly()));
                }
                if (!changedRow)
                {
                    // Show a few unchanged lines around each part and fold the rest.
                    int nextChange = rows.FindIndex(i, r => r.Kind is '+' or '-');
                    int prevChange = rows.FindLastIndex(i, r => r.Kind is '+' or '-');
                    bool near = (nextChange >= 0 && nextChange - i <= Context) || (prevChange >= 0 && i - prevChange <= Context);
                    if (!near)
                    {
                        int end = i; while (end + 1 < rows.Count && rows[end + 1].Kind is not ('+' or '-') && !((rows.FindIndex(end + 1, r => r.Kind is '+' or '-') is var n && n >= 0 && n - (end + 1) <= Context))) end++;
                        int folded = end - i + 1;
                        lines.Children.Add(new TextBlock { Text = "⋯ " + folded + (folded == 1 ? " unchanged line" : " unchanged lines"), Style = Token("MasonCaptionTertiary"), Margin = new Thickness(54, 4, 0, 4) });
                        i = end; continue;
                    }
                }
                lines.Children.Add(LineRow(change, row, s));
            }
            if (!split && hunks.Count == 1) lines.Children.Insert(0, HunkHeader(change, hunks[0], false));
        }

        void Render()
        {
            files.Children.Clear(); lines.Children.Clear(); segments.Children.Clear();
            if (current() is not { } s) { panel.Listed = []; return; }
            // A new run (or another session) goes back to the default scope: This run after a run.
            string runKey = s.Id + "|" + CodeChangeScopes.LatestRun(store, s)?.Id;
            if (runKey != panel.RunKey) { panel.RunKey = runKey; panel.ScopeChosen = false; committedFor = null; }
            bool repository = CodeChangeScopes.IsRepository(s.Workspace);
            if (!panel.ScopeChosen) panel.Scope = CodeChangeScopes.Default(store, s);
            if (panel.Scope == CodeChangeScope.NotCommitted && !repository) panel.Scope = CodeChangeScopes.Default(store, s);
            if (panel.Scope == CodeChangeScope.NotCommitted && committedFor != s.Workspace) LoadCommitted(s);
            foreach (var scope in new[] { CodeChangeScope.ThisRun, CodeChangeScope.WholeSession, CodeChangeScope.NotCommitted })
            {
                if (scope == CodeChangeScope.NotCommitted && !repository) continue;
                bool on = scope == panel.Scope;
                var segment = new Button { Content = CodeChangeScopes.Name(scope), Style = Token(on ? "MasonSegmentSelected" : "MasonSegmentItem"), Height = 24, FontSize = 12, Padding = new Thickness(10, 0, 10, 0) };
                AutomationProperties.SetName(segment, CodeChangeScopes.Name(scope) + (on ? ", selected" : ""));
                var chosen = scope; segment.Click += (_, _) => Choose(chosen);
                segments.Children.Add(segment);
            }
            var all = Items(s);
            panel.Listed = all;
            caption.Text = loading && panel.Scope == CodeChangeScope.NotCommitted ? "Reading Git…" : CodeChangeScopes.Caption(store, s, panel.Scope, all.Count);
            if (panel.Selected == null || !all.Any(c => c.Path.Equals(panel.Selected, StringComparison.OrdinalIgnoreCase)))
                panel.Selected = (all.FirstOrDefault(c => c.Decision == null && !c.Restored) ?? all.FirstOrDefault())?.Path;
            foreach (var item in all) files.Children.Add(FileRow(item, item.Path.Equals(panel.Selected, StringComparison.OrdinalIgnoreCase)));
            tally.Text = all.Count == 0 ? "" : panel.Scope switch
            {
                CodeChangeScope.ThisRun => CodeChangeScopes.Footer(store, s, all),
                CodeChangeScope.NotCommitted => "Read-only: your working tree against the last commit.",
                _ => CodeChangeDecisions.Tally(s)
            };
            bool any = all.Count > 0;
            empty.Text = panel.Scope == CodeChangeScope.NotCommitted ? (loading ? "Reading Git…" : "Nothing changed since the last commit.") : "Nothing to review. Files Mason changes in this session appear here.";
            empty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            headEdge.Visibility = scroll.Visibility = foot.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            if (Shown(s) is { } change) RenderFile(s, change);
        }
        panel = new ChangesPanel { View = view, Refresh = Render };
        Render();
        return panel;
    }
}
