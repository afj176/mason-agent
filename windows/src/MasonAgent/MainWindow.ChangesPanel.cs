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
        /// <summary>Whether a comment is being written: a run doesn't open another tab over it.</summary>
        public required Func<bool> Commenting { get; init; }
    }

    /// <summary>A comment open under a line of the changes. It stays the same box while the run goes on.</summary>
    sealed class CommentCard
    {
        /// <summary>The comment as it would be saved, and as it is saved (null until then).</summary>
        public required CodeReviewComment Comment { get; set; }
        public CodeReviewComment? Saved { get; set; }
        /// <summary>The line it stands under, of the old text when Original.</summary>
        public required int At { get; set; }
        public required bool Original { get; init; }
        public required TextBox Note { get; init; }
        public required FrameworkElement View { get; init; }
        /// <summary>Just opened: it gets the focus next.</summary>
        public bool Opening { get; set; }
        public string Key { get; } = "comment " + Guid.NewGuid();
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
        var fileScroll = new ScrollViewer { Content = files, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var tally = new TextBlock { Style = Token("MasonCaptionTertiary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), FontSize = 11.5 };
        var list = new Grid { Padding = new Thickness(8) };
        list.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        list.RowDefinitions.Add(new() { Height = GridLength.Auto });
        list.Children.Add(fileScroll);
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
            try { Store.Write("appearance.json", preferences); } catch (Exception e) when (CodeSavedFile.Failed(e)) { }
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
        // A step of a run changes only the rows that differ (docs/design/review-fixes.md §25).
        KeptRows scopeRows = new(segments), fileRows = new(files, fileScroll), lineRows = new(lines, scroll);
        // The comments open under the lines of the file on screen, and that file as it was when its lines were drawn.
        var cards = new List<CommentCard>(); CodeSession? cardsOf = null; CodeChange drawn = new(); bool behind = false;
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
            if (current() == s && panel.Scope == CodeChangeScope.NotCommitted) Render(true);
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

        KeptRow FileRow(CodeChange change, bool selected)
        {
            var (_, added, removed) = CodeChangeDecisions.Size(new CodeSession(), [change]);
            return new(change.Path, $"{change.Decision} {added} {removed} {selected}", () =>
            {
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
            });
        }

        FrameworkElement LineRow(CodeDiffLine line, CodeSession s)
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
            numberButton.Click += (_, _) =>
            {
                if (number is not { } at || ReadOnly() || cards.Any(c => c.At == at && c.Original == (line.After == null))) return;
                cards.Add(CommentBox(CodeReviewComment.OnDiff(drawn, line, ""), at, s)); Render(true);
            };
            return grid;
        }

        // Someone is writing in it, or it holds words that are not saved yet.
        static bool Typing(CommentCard card) => card.Opening || card.Note.FocusState != FocusState.Unfocused || Unsaved(card);
        static bool Unsaved(CommentCard card) => Typed(card.Note).Trim() is { Length: > 0 } words && card.Comment with { Note = words } != card.Saved;
        bool SaveCard(CommentCard card, CodeSession s)
        {
            var words = Typed(card.Note).Trim();
            if (words.Length == 0) return false;
            // Nothing new was written: a comment that was sent or removed meanwhile isn't put back.
            if (!Unsaved(card)) return s.ReviewComments.Contains(card.Saved!);
            try
            {
                var made = card.Comment with { Note = words };
                SaveReviewDrafts(s, s.ReviewComments.Where(c => c.Id != made.Id).Append(made).ToList(), changed);
                card.Comment = card.Saved = made;
                return true;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException || CodeSavedFile.Failed(e)) { say(e.Message); return false; }
        }
        // Another file or session shows: what was typed is saved first.
        void CloseCards()
        {
            foreach (var card in cards.ToArray()) if (cardsOf is { } owner && Unsaved(card) && store.Find(owner.Id) != null) SaveCard(card, owner);
            cards.Clear(); drawn = new();
        }

        CommentCard CommentBox(CodeReviewComment comment, int at, CodeSession s)
        {
            bool opening = comment.Note.Length == 0;
            var note = new TextBox { Text = comment.Note, PlaceholderText = "What should change here?", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 40, MaxHeight = 140, FontSize = 13 };
            AutomationProperties.SetName(note, "Comment on line " + at);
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
            var made = new CommentCard { Comment = comment, Saved = opening ? null : comment, At = at, Original = comment.Original, Note = note, View = card, Opening = opening };
            note.GotFocus += (_, _) => made.Opening = false;
            note.LostFocus += (_, _) =>
            {
                if (!cards.Contains(made)) return;
                SaveCard(made, s);
                if (behind) DispatcherQueue.Later(() => Render(true));
            };
            delete.Click += (_, _) =>
            {
                try { if (s.ReviewComments.Any(c => c.Id == made.Comment.Id)) SaveReviewDrafts(s, s.ReviewComments.Where(c => c.Id != made.Comment.Id).ToList(), changed); }
                catch (Exception e) when (e is InvalidOperationException || CodeSavedFile.Failed(e)) { say(e.Message); return; }
                cards.Remove(made); Render(true);
            };
            fix.Click += async (_, _) => { if (SaveCard(made, s)) await sendNow(); };
            if (opening) DispatcherQueue.Later(() => note.Focus(FocusState.Programmatic));
            return made;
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
            fileName.Text = change.Path;
            bool open = change.Decision != CodeChangeDecisions.Undone && !change.Restored;
            var parts = CodeChangeDecisions.Hunks(change).Count;
            fileState.Text = change.Decision == CodeChangeDecisions.Kept ? "kept" : change.Decision == CodeChangeDecisions.Undone ? "undone" : change.Before == null ? "new file" : parts > 1 ? parts + " parts changed" : "changed";
            undoFile.IsEnabled = open; keepFile.IsEnabled = open && change.Decision == null;
            // Not committed is read-only: it shows the working tree against the last commit, nothing to keep or undo here.
            undoFile.Visibility = keepFile.Visibility = open && !ReadOnly() ? Visibility.Visible : Visibility.Collapsed;
            KeepComments(s, change, open);
            // The rows wanted now, and beside each the number of its line before and after.
            var wanted = new List<KeptRow>(); var numbers = new List<(int? Before, int? After)>();
            void Add(string key, string look, Func<FrameworkElement> build, int? before = null, int? after = null) { wanted.Add(new(change.Path + "\n" + key, look, build)); numbers.Add((before, after)); }
            void AddPart(CodeHunk part, bool canUndo) => Add("part " + part.Index, part.Title + canUndo, () => HunkHeader(change, part, canUndo));
            if (!open) Add("back", "", () => new TextBlock { Text = "This file is back as you last had it.", Style = Token("MasonBodySecondary"), Margin = new Thickness(14, 8, 14, 8) });
            var rows = open ? CodeProtocol.Diff(change.Before, change.After).ToList() : [];
            var hunks = open ? CodeChangeDecisions.Hunks(change) : [];
            bool split = hunks.Count > 1;
            if (hunks.Count == 1) AddPart(hunks[0], false);
            int hunk = -1;
            const int Context = 3;
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                bool changedRow = row.Kind is '+' or '-';
                if (changedRow && (i == 0 || rows[i - 1].Kind is not ('+' or '-')))
                {
                    hunk++;
                    if (split && hunk < hunks.Count) AddPart(hunks[hunk], !ReadOnly());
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
                        Add("fold " + i, folded.ToString(), () => new TextBlock { Text = "⋯ " + folded + (folded == 1 ? " unchanged line" : " unchanged lines"), Style = Token("MasonCaptionTertiary"), Margin = new Thickness(54, 4, 0, 4) }, row.Before, row.After);
                        i = end; continue;
                    }
                }
                Add(row.Kind == '@' ? "gap " + i : $"line {row.Before},{row.After}", row.Kind + row.Text, () => LineRow(row, s), row.Before, row.After);
                if ((row.After ?? row.Before) is not { } number || ReadOnly() || cards.Any(c => c.At == number && c.Original == (row.After == null))) continue;
                if (s.ReviewComments.FirstOrDefault(c => c.Path.Equals(change.Path, StringComparison.OrdinalIgnoreCase) && c.Line == number && c.Original == (row.After == null) && !cards.Any(k => k.Comment.Id == c.Id)) is { } comment)
                    cards.Add(CommentBox(comment, number, s));
            }
            foreach (var card in cards)
            {
                int under = CodeReviewLines.Under(numbers, card.Original, card.At) + 1;
                wanted.Insert(under, new(card.Key, "", () => card.View)); numbers.Insert(under, (null, null));
            }
            lineRows.Show(wanted);
            drawn = new() { Path = change.Path, Before = change.Before, After = change.After, AfterHash = change.AfterHash };
        }

        // The open comments of a file that is drawn again. When its text changed, one that is being written goes with its line; the
        // others are taken from the session again.
        void KeepComments(CodeSession s, CodeChange change, bool open)
        {
            if (ReadOnly() || !change.Path.Equals(drawn.Path, StringComparison.OrdinalIgnoreCase)) { CloseCards(); return; }
            bool newText = change.Before != drawn.Before || change.After != drawn.After;
            foreach (var card in cards.ToArray())
            {
                if (Typing(card))
                {
                    if (!newText) continue;
                    card.At = (card.Original ? CodeReviewLines.Now(drawn.Before, change.Before, card.At) : CodeReviewLines.Now(drawn.After, change.After, card.At)).Line;
                    card.Comment = CodeReviewLines.Follow(card.Comment, drawn, change);
                    AutomationProperties.SetName(card.Note, "Comment on line " + card.At);
                }
                else if (newText || !open || card.Saved is { } saved && !s.ReviewComments.Contains(saved)) cards.Remove(card);
            }
        }

        // step: the run went on, nobody asked for another view.
        void Render(bool step = false)
        {
            var now = current();
            if (now != cardsOf) { CloseCards(); cardsOf = now; }
            if (now is not { } s) { panel.Listed = []; scopeRows.Show([]); fileRows.Show([]); lineRows.Show([]); return; }
            // While a comment is being written its file stays, even when a new run would list other changes. That follows when it is done.
            behind = step && panel.Selected == drawn.Path && cards.Any(Typing);
            bool repository = CodeChangeScopes.IsRepository(s.Workspace);
            if (!behind)
            {
                // A new run (or another session) goes back to the default scope: This run after a run.
                string runKey = s.Id + "|" + CodeChangeScopes.LatestRun(store, s)?.Id;
                if (runKey != panel.RunKey) { panel.RunKey = runKey; panel.ScopeChosen = false; committedFor = null; }
                if (!panel.ScopeChosen) panel.Scope = CodeChangeScopes.Default(store, s);
                if (panel.Scope == CodeChangeScope.NotCommitted && !repository) panel.Scope = CodeChangeScopes.Default(store, s);
                if (panel.Scope == CodeChangeScope.NotCommitted && committedFor != s.Workspace) LoadCommitted(s);
            }
            var scopes = new List<KeptRow>();
            foreach (var scope in new[] { CodeChangeScope.ThisRun, CodeChangeScope.WholeSession, CodeChangeScope.NotCommitted })
            {
                if (scope == CodeChangeScope.NotCommitted && !repository) continue;
                bool on = scope == panel.Scope;
                scopes.Add(new(scope.ToString(), on.ToString(), () =>
                {
                    var segment = new Button { Content = CodeChangeScopes.Name(scope), Style = Token(on ? "MasonSegmentSelected" : "MasonSegmentItem"), Height = 24, FontSize = 12, Padding = new Thickness(10, 0, 10, 0) };
                    AutomationProperties.SetName(segment, CodeChangeScopes.Name(scope) + (on ? ", selected" : ""));
                    var chosen = scope; segment.Click += (_, _) => Choose(chosen);
                    return segment;
                }));
            }
            scopeRows.Show(scopes);
            var all = Items(s);
            panel.Listed = all;
            caption.Text = loading && panel.Scope == CodeChangeScope.NotCommitted ? "Reading Git…" : CodeChangeScopes.Caption(store, s, panel.Scope, all.Count);
            if (!behind && (panel.Selected == null || !all.Any(c => c.Path.Equals(panel.Selected, StringComparison.OrdinalIgnoreCase))))
                panel.Selected = (all.FirstOrDefault(c => c.Decision == null && !c.Restored) ?? all.FirstOrDefault())?.Path;
            fileRows.Show([.. all.Select(item => FileRow(item, item.Path.Equals(panel.Selected, StringComparison.OrdinalIgnoreCase)))]);
            tally.Text = all.Count == 0 ? "" : panel.Scope switch
            {
                CodeChangeScope.ThisRun => CodeChangeScopes.Footer(store, s, all),
                CodeChangeScope.NotCommitted => "Read-only: your working tree against the last commit.",
                _ => CodeChangeDecisions.Tally(s)
            };
            bool any = all.Count > 0 || behind;
            empty.Text = panel.Scope == CodeChangeScope.NotCommitted ? (loading ? "Reading Git…" : "Nothing changed since the last commit.") : "Nothing to review. Files Mason changes in this session appear here.";
            empty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            headEdge.Visibility = scroll.Visibility = foot.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            if (Shown(s) is { } change) RenderFile(s, change);
            else if (!behind) { CloseCards(); lineRows.Show([]); }
        }
        panel = new ChangesPanel { View = view, Refresh = () => Render(true), Commenting = () => cards.Any(Typing) };
        Render();
        return panel;
    }
}
