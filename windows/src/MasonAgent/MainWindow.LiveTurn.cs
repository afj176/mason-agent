using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mason;

/// <summary>
/// The live turn on screen (live-runs.md). Each item of a <see cref="CodeLiveTurn"/> gets one row, created once and then
/// updated in place: thinking as an open "Thinking · 12s" row, text as append-only Markdown (closed blocks are
/// frozen, only the open tail is re-parsed), tool and check rows with a spinner, their words and their time. Nothing
/// here is cleared or rebuilt while the run streams.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>How often the live views rebuilt a container (should stay 0 while streaming) and how many rows they made.</summary>
    internal static class LiveStats { public static int ThreadRebuilds, RowsCreated, TailRenders, Flushes; }

    /// <summary>The model's thinking: a quiet one-line "Thinking · 12s" / "Thought for 12s" header, folded (run-fixes.md §1,
    /// as Codex and Claude). Clicking the header opens the thinking and clicking again folds it; the choice lasts for this
    /// row until the thread is rebuilt.</summary>
    static (FrameworkElement View, Action<string, string> Update) ReasoningView()
    {
        var chevron = Glyph("", 10);
        var label = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var button = new Button { Content = Row(chevron, label), Style = Token("MasonWorkedButton") };
        var words = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Opacity = .75, Margin = new Thickness(18, 2, 0, 0) };
        // run-fixes.md §1: folded at first, the chevron pointing right (as Codex and Claude); the header opens it.
        words.Visibility = CodeReasoning.StartsOpen ? Visibility.Visible : Visibility.Collapsed;
        chevron.Glyph = CodeReasoning.StartsOpen ? "" : "";
        string latest = "";
        button.Click += (_, _) =>
        {
            bool open = words.Visibility != Visibility.Visible;
            words.Visibility = open ? Visibility.Visible : Visibility.Collapsed; chevron.Glyph = open ? "" : "";
            if (open && words.Text != latest) words.Text = latest;
        };
        var stack = new StackPanel(); stack.Children.Add(button); stack.Children.Add(words);
        return (stack, (caption, text) =>
        {
            if (label.Text != caption) { label.Text = caption; AutomationProperties.SetName(button, caption + ". Fold or show the thinking"); }
            latest = text;
            // Folded thinking is not laid out until it is shown again.
            if (words.Visibility == Visibility.Visible && words.Text != latest) words.Text = latest;
        });
    }

    sealed class LiveTurnView(Func<string, FrameworkElement> markdown, Func<Guid, (string Key, Func<FrameworkElement> Build)?>? detail = null, Func<bool>? full = null,
        Func<string, FrameworkElement>? thumb = null, Action<string>? focusFrame = null)
    {
        public StackPanel Panel { get; } = new() { Spacing = 14 };
        readonly Dictionary<int, Action<CodeLiveView>> rows = [];
        readonly Dictionary<int, LiveText> texts = [];
        public long Version = -1;
        /// <summary>The streamed text item that became reply <paramref name="turn"/>, so the finished thread reuses it in place.</summary>
        public FrameworkElement? TextFor(int turn)
        {
            var view = texts.Values.FirstOrDefault(t => t.Turn == turn && t.Done)?.View;
            // Handed over to the finished thread: it leaves the live panel first, so it can be placed in the reply.
            if (view?.Parent is Panel parent) parent.Children.Remove(view);
            return view;
        }

        public void Update(IReadOnlyList<CodeLiveView> items)
        {
            LiveStats.Flushes++;
            if (LiveTrace.On) LiveTrace.Log("flush", $"items={items.Count} text={items.Where(i => i.Kind == CodeLiveKind.Text).Sum(i => i.Text.Length)}");
            foreach (var item in items)
            {
                if (!rows.TryGetValue(item.Id, out var update))
                {
                    FrameworkElement view;
                    (view, update) = item.Kind switch
                    {
                        CodeLiveKind.Thinking => Thinking(),
                        CodeLiveKind.Text => TextRow(item.Id),
                        CodeLiveKind.Ready => ToolRow(null),
                        CodeLiveKind.Steer => SteerRow(item.Text),
                        _ when item.Note => (CodeNote(item.Label, 11), _ => { }),
                        _ => ToolRow(item.Activity)
                    };
                    LiveStats.RowsCreated++;
                    rows[item.Id] = update; Panel.Children.Add(view); Fluent.Appear(view);
                }
                update(item);
            }
        }

        (FrameworkElement, Action<CodeLiveView>) Thinking()
        {
            var (view, update) = ReasoningView();
            return (view, item => update(item.Caption, item.Text));
        }

        (FrameworkElement, Action<CodeLiveView>) SteerRow(string text)
        {
            var view = SteerBubble(text, out var caption);
            return (view, item => caption.Visibility = item.Done ? Visibility.Collapsed : Visibility.Visible);
        }

        (FrameworkElement, Action<CodeLiveView>) TextRow(int id)
        {
            var text = new LiveText(markdown); texts[id] = text;
            return (text.View, item => text.Update(item.Text, item.Done, item.TurnIndex));
        }

        (FrameworkElement, Action<CodeLiveView>) ToolRow(Guid? activity)
        {
            var ring = new ProgressRing { Width = 14, Height = 14, IsActive = true, VerticalAlignment = VerticalAlignment.Center };
            var mark = new FontIcon { FontSize = 12, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
            var icon = new Grid { Width = 16 }; icon.Children.Add(ring); icon.Children.Add(mark);
            var label = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
            // Tabular time at a fixed width, so the row does not shift as it ticks.
            var time = new TextBlock { Style = Token("MasonCaptionTertiary"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, MinWidth = 44, TextAlignment = TextAlignment.Right, FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI") };
            var grid = new Grid { ColumnSpacing = 8, MinHeight = 24 };
            foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) grid.ColumnDefinitions.Add(new() { Width = width });
            Grid.SetColumn(label, 1); Grid.SetColumn(time, 2);
            grid.Children.Add(icon); grid.Children.Add(label); grid.Children.Add(time);
            FrameworkElement view = grid;
            // A step opens in place (steps-and-rewind.md §2); with full step details on, it starts open and follows the output.
            var holder = new StackPanel();
            FrameworkElement? shown = null; string shownKey = ""; bool? chosen = null;
            void Refresh()
            {
                if (activity is not { } id || detail?.Invoke(id) is not { } next) return;
                bool open = chosen ?? full?.Invoke() == true;
                if (!open) { if (shown != null) shown.Visibility = Visibility.Collapsed; return; }
                if (shown == null || shownKey != next.Key)
                {
                    var built = next.Build();
                    if (shown != null) holder.Children[holder.Children.IndexOf(shown)] = built; else holder.Children.Add(built);
                    shown = built; shownKey = next.Key;
                }
                shown.Visibility = Visibility.Visible;
            }
            if (activity is { } && detail != null)
            {
                var button = new Button { Content = grid, Style = Token("MasonQuietButton"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4, 2, 4, 2) };
                button.Click += (_, _) => { chosen = shown?.Visibility != Visibility.Visible; Refresh(); };
                holder.Children.Add(button); view = holder;
            }
            bool wasDone = false; string lastLabel = "", lastTime = "";
            // design-live.md §0: a frame being written shows as a card with its live thumbnail; clicking focuses it in Design.
            var outer = new StackPanel { Spacing = 6 }; outer.Children.Add(view);
            TextBlock? cardLabel = null;
            void FrameCard(string frame)
            {
                var title = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
                var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                words.Children.Add(title); words.Children.Add(new TextBlock { Text = CodeDesign.Words.FocusIt, Style = Token("MasonCaptionTertiary") });
                // Board F: the ring, the 96×60 live thumbnail, the label and "Click to focus it in Design", the time at the right.
                var line = new Grid { ColumnSpacing = 12 };
                foreach (var w in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) line.ColumnDefinitions.Add(new() { Width = w });
                grid.Children.Remove(icon); grid.Children.Remove(time);
                icon.VerticalAlignment = VerticalAlignment.Center; line.Children.Add(icon);
                var picture = thumb!(frame); picture.VerticalAlignment = VerticalAlignment.Center;
                var pictureFrame = new Border { Child = picture, BorderThickness = new Thickness(1), BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"], CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(pictureFrame, 1); line.Children.Add(pictureFrame);
                Grid.SetColumn(words, 2); line.Children.Add(words);
                time.VerticalAlignment = VerticalAlignment.Top; Grid.SetColumn(time, 3); line.Children.Add(time);
                var card = new Button { Content = new Border { Child = line, Padding = new Thickness(10, 8, 12, 8) }, Style = Token("MasonQuietButton"), Height = double.NaN, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0) };
                card.Click += (_, _) => focusFrame?.Invoke(frame);
                ToolTipService.SetToolTip(card, CodeDesign.Words.FocusIt);
                outer.Children.Add(new Border { Child = card, Style = Token("MasonInsetCard"), Padding = new Thickness(0), MaxWidth = 432, HorizontalAlignment = HorizontalAlignment.Stretch });
                cardLabel = title;
                view.Visibility = Visibility.Collapsed;
            }
            return (outer, item =>
            {
                if (detail != null && (chosen ?? full?.Invoke() == true)) Refresh();
                if (item.Kind == CodeLiveKind.Ready && item.Done) { view.Visibility = Visibility.Collapsed; return; }
                if (item.Frame is { } frame && cardLabel == null && thumb != null) FrameCard(frame);
                string words = item.Kind == CodeLiveKind.Ready ? "Getting ready" : item.Label;
                if (cardLabel != null && cardLabel.Text != words) { cardLabel.Text = words; AutomationProperties.SetName(outer, words); }
                if (words != lastLabel) { label.Text = words; lastLabel = words; AutomationProperties.SetName(view, words); }
                string clock = CodeLiveTurn.Elapsed(item.Seconds);
                if (clock != lastTime) { time.Text = clock; lastTime = clock; }
                if (item.Done && !wasDone)
                {
                    wasDone = true; ring.IsActive = false; ring.Visibility = Visibility.Collapsed; mark.Visibility = Visibility.Visible;
                    mark.Glyph = item.Failed ? "" : "";
                    mark.Foreground = item.Failed ? (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"] : (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"];
                }
            });
        }
    }

    /// <summary>
    /// Append-only Markdown: the text is cut at closed blocks (CodeStreamText.BlockBoundary). Each closed segment is
    /// rendered once and never touched again; only the open tail is re-rendered on a flush. A table in the tail is shown
    /// as its plain lines until it closes, then laid out once.
    /// </summary>
    sealed class LiveText(Func<string, FrameworkElement> markdown)
    {
        public StackPanel View { get; } = new() { Spacing = 13 };
        int frozen; string tail = ""; FrameworkElement? tailView; public int? Turn; public bool Done;
        public void Update(string text, bool done, int? turn)
        {
            Turn ??= turn;
            if (Done) return;
            int boundary = done ? text.Length : CodeStreamText.BlockBoundary(text);
            if (boundary > frozen)
            {
                if (tailView != null) { View.Children.Remove(tailView); tailView = null; tail = ""; }
                var segment = text[frozen..boundary];
                if (segment.Trim().Length > 0) View.Children.Add(Drawn(segment, false));
                frozen = boundary;
            }
            var open = text[frozen..];
            if (open != tail)
            {
                tail = open; LiveStats.TailRenders++;
                FrameworkElement next = open.Trim().Length == 0 ? new Border() : CodeStreamText.OpenTable(open)
                    ? new TextBlock { Text = open.TrimEnd(), FontSize = 13, LineHeight = 20, Opacity = .8, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Cascadia Mono, Consolas") }
                    : Drawn(open, true);
                if (tailView != null) { int at = View.Children.IndexOf(tailView); View.Children[at] = next; }
                else View.Children.Add(next);
                tailView = next;
            }
            if (done) { Done = true; tailView = null; }
        }
        // This runs on a timer, where an error ends the app: text that can't be drawn at all shows as it was written.
        FrameworkElement Drawn(string part, bool more)
        {
            arriving = more;
            try { return markdown(part); }
            catch (Exception) { return new TextBlock { Text = part.Trim(), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }; }
            finally { arriving = false; }
        }
    }

    /// <summary>Keeps a panel's children equal to <paramref name="desired"/> without clearing it: the shared prefix stays,
    /// only the rest is replaced. Returns how many children were removed.</summary>
    static int SyncChildren(Panel panel, IReadOnlyList<UIElement> desired)
    {
        var children = panel.Children; int same = 0;
        while (same < children.Count && same < desired.Count && ReferenceEquals(children[same], desired[same])) same++;
        int removed = children.Count - same;
        for (int i = children.Count - 1; i >= same; i--) children.RemoveAt(i);
        for (int i = same; i < desired.Count; i++)
        {
            if (desired[i] is FrameworkElement { Parent: Panel other } && other != panel) other.Children.Remove(desired[i]);
            children.Add(desired[i]);
        }
        if (same == 0 && removed > 1) LiveStats.ThreadRebuilds++;
        if (LiveTrace.On) LiveTrace.Log("render", $"kept={same} removed={removed} added={desired.Count - same} rebuilt={same == 0 && removed > 1}");
        return removed;
    }

    /// <summary>run-fixes.md §2: a message sent during a run, as the user's bubble, with "Mason reads this at its next step"
    /// under it in the caption style until the model was given it.</summary>
    static FrameworkElement SteerBubble(string text, out TextBlock caption)
    {
        var bubble = RequestBubble(text);
        caption = new TextBlock { Text = CodeSteer.Caption, Style = Token("MasonCaptionTertiary"), HorizontalAlignment = HorizontalAlignment.Right };
        var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        stack.Children.Add(bubble); stack.Children.Add(caption);
        return stack;
    }

    /// <summary>A message the model was given: the bubble without its caption.</summary>
    static FrameworkElement GivenSteer(string text)
    {
        var view = SteerBubble(text, out var caption); caption.Visibility = Visibility.Collapsed;
        return view;
    }

    /// <summary>A finished reply's thinking, folded like the live row (Chat).</summary>
    static FrameworkElement ThoughtRow(string caption, string reasoning)
    {
        var (view, show) = ReasoningView(); show(caption, reasoning);
        return view;
    }

    /// <summary>Runs on the UI thread: directly when already there, otherwise queued.</summary>
    /// <summary>Runs async work on the window's thread and waits for it.</summary>
    Task OnUiAsync(Func<Task> work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async void Run() { try { await work(); done.TrySetResult(); } catch (OperationCanceledException e) { done.TrySetCanceled(e.CancellationToken); } catch (Exception e) { done.TrySetException(e); } }
        OnUi(Run); return done.Task;
    }
    void OnUi(Action action) { if (DispatcherQueue.HasThreadAccess) action(); else DispatcherQueue.TryEnqueue(() => action()); }
}
