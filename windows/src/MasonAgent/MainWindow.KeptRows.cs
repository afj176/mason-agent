using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Mason;

public sealed partial class MainWindow
{
    /// <summary>A row of a list: which one it is, everything its look depends on, and how to make it.</summary>
    sealed record KeptRow(string Key, string Look, Func<FrameworkElement> Build);

    /// <summary>Keeps a panel's rows up to date by touching only those that differ (docs/design/review-fixes.md §25). Focus
    /// stays on its row, and what is in view stays where it is when rows come or go above it.</summary>
    sealed class KeptRows(Panel panel, ScrollViewer? scroll = null)
    {
        IReadOnlyList<KeptRow> shown = [];

        public void Show(IReadOnlyList<KeptRow> wanted)
        {
            static string Words(KeptRow row) => row.Key + "\n" + row.Look;
            var steps = CodeKeptRows.Steps([.. shown.Select(Words)], [.. wanted.Select(Words)]);
            var before = shown; shown = wanted;
            if (steps.Count == 0) return;

            var island = panel.XamlRoot;
            var focused = island == null ? null : FocusManager.GetFocusedElement(island) as DependencyObject;
            int focusedAt = RowOf(focused);
            var focus = (focused as Control)?.FocusState ?? FocusState.Programmatic;
            string? focusedKey = focusedAt >= 0 ? before[focusedAt].Key : null;
            // A list at its very top stays there, so a new first row is seen.
            string? anchor = null; double was = 0;
            if (island != null && scroll is { ActualHeight: > 0, VerticalOffset: > 0 })
            {
                var stay = wanted.Select(row => row.Key).ToHashSet();
                int at = focusedAt >= 0 && stay.Contains(before[focusedAt].Key) && InView(focusedAt) ? focusedAt : -1;
                for (int i = 0; at < 0 && i < before.Count; i++) if (stay.Contains(before[i].Key) && Top(i) >= 0) at = i;
                if (at >= 0) { anchor = before[at].Key; was = Top(at); }
            }

            foreach (var step in steps)
                switch (step.Change)
                {
                    case KeptRowChange.Remove: panel.Children.RemoveAt(step.At); break;
                    case KeptRowChange.Insert: panel.Children.Insert(step.At, wanted[step.From].Build()); break;
                    default: panel.Children.Move((uint)step.From, (uint)step.At); break;
                }

            if (anchor != null)
            {
                scroll!.UpdateLayout();
                double moved = Top(Find(anchor)) - was;
                if (Math.Abs(moved) >= 1) scroll.ChangeView(null, scroll.VerticalOffset + moved, null, true);
            }
            if (focusedKey != null && Find(focusedKey) is >= 0 and var row && RowOf(FocusManager.GetFocusedElement(island) as DependencyObject) != row)
            {
                panel.UpdateLayout();
                ((panel.Children[row] as Control) ?? FocusManager.FindFirstFocusableElement(panel.Children[row]) as Control)?.Focus(focus == FocusState.Unfocused ? FocusState.Programmatic : focus);
            }
        }

        int Find(string key) { for (int i = 0; i < shown.Count; i++) if (shown[i].Key == key) return i; return -1; }
        double Top(int row) => panel.Children[row].TransformToVisual(scroll).TransformPoint(default).Y;
        bool InView(int row) => Top(row) is var top && top < scroll!.ViewportHeight && top + panel.Children[row].ActualSize.Y > 0;
        int RowOf(DependencyObject? element)
        {
            while (element != null && VisualTreeHelper.GetParent(element) is { } parent) { if (parent == panel) return panel.Children.IndexOf((UIElement)element); element = parent; }
            return -1;
        }
    }
}
