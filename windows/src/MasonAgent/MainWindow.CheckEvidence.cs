using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Words = Mason.Code.CodeCheckWords;

namespace Mason;

/// <summary>The checks card, built to docs/design/run-screen.md §1: a state tile, headline and pills, then one plain
/// sentence per check grouped under the part of the request it belongs to.</summary>
public sealed partial class MainWindow
{
    sealed record EvidenceView(StackPanel Layout, Expander? Disclosure);
    const int RowsBeforeMore = 6;

    static EvidenceView CheckEvidence(CodeAcceptancePlan plan, bool expanded, CodeWorkspaceView view, bool running = false,
        string state = "Completed", string detail = "", int caught = 0, TestProofResult? proof = null)
    {
        var card = Words.Build(plan, proof, state, detail, running);
        bool review = view == CodeWorkspaceView.Review;

        // Header: 56 px tile, headline and second line, pills on the right.
        var header = new Grid { ColumnSpacing = 14 };
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        if (!review) header.Children.Add(StateTile(card.Tone));
        var headline = Heading(card.Headline, review ? 17 : 20);
        var subline = CodeNote(card.Subline, 13); subline.TextWrapping = TextWrapping.Wrap;
        var facts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        facts.Children.Add(headline);
        if (card.Subline.Length > 0) facts.Children.Add(subline);
        Grid.SetColumn(facts, review ? 0 : 1); if (review) Grid.SetColumnSpan(facts, 2);
        header.Children.Add(facts);
        var pills = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (card.Passed > 0) pills.Children.Add(Pill($"{card.Passed} passed", Tone.Good));
        if (card.Failed > 0) pills.Children.Add(Pill($"{card.Failed} failed", Tone.Bad));
        if (caught > 0) pills.Children.Add(Pill($"Mason caught {caught}", Tone.Accent));
        Grid.SetColumn(pills, 2); header.Children.Add(pills);

        // Rows, grouped. Past six, the rest sit behind "Show N more", which keeps its open state across refreshes.
        var shown = new StackPanel { Spacing = 0 };
        var more = new StackPanel { Spacing = 0 };
        int count = 0;
        foreach (var group in card.Groups)
        {
            var host = count < RowsBeforeMore ? shown : more;
            if (group.Label.Length > 0)
            {
                var label = CodeNote(group.Label, 12); label.Margin = new Thickness(0, host.Children.Count == 0 ? 2 : 12, 0, 4);
                label.TextWrapping = TextWrapping.Wrap; host.Children.Add(label);
            }
            foreach (var row in group.Rows)
            {
                (count++ < RowsBeforeMore ? shown : more).Children.Add(CheckRow(row));
            }
        }
        var layout = new StackPanel { Spacing = 10, Margin = review ? new Thickness(0, 5, 0, 5) : new Thickness(0, 8, 0, 0) };
        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(header);
        var list = new StackPanel { Spacing = 0, Margin = new Thickness(0, 12, 0, 0) };
        list.Children.Add(shown);
        Expander? disclosure = null;
        if (more.Children.Count > 0)
        {
            disclosure = new Expander { Header = $"Show {count - RowsBeforeMore} more", Content = more, IsExpanded = expanded,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 6, 0, 0) };
            list.Children.Add(disclosure);
        }
        if (card.Replaced.Count > 0)
        {
            var replacedList = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed, Margin = new Thickness(32, 4, 0, 0) };
            foreach (var r in card.Replaced) { var t = CodeNote(r + " · replaced by a later request", 12); t.TextWrapping = TextWrapping.Wrap; replacedList.Children.Add(t); }
            var toggle = CodeLink($"Show replaced checks ({card.Replaced.Count})", (_, _) => { });
            toggle.FontSize = 12;
            toggle.Click += (_, _) =>
            {
                bool open = replacedList.Visibility == Visibility.Collapsed;
                replacedList.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                toggle.Content = open ? "Hide replaced checks" : $"Show replaced checks ({card.Replaced.Count})";
            };
            list.Children.Add(toggle); list.Children.Add(replacedList);
        }
        body.Children.Add(list);
        if (review) { layout.Children.Add(body); return new(layout, disclosure); }
        var surface = SurfaceCard(body); surface.Padding = new Thickness(16, 14, 16, 14); surface.CornerRadius = new CornerRadius(12);
        layout.Children.Add(surface);
        return new(layout, disclosure);
    }

    // Colours come from styles with ThemeResource values, so they follow the window's light or dark theme.
    static FontIcon MarkIcon(string glyph, string style, double size) =>
        new() { Glyph = glyph, FontSize = size, Style = Token(style), VerticalAlignment = VerticalAlignment.Top };

    static FrameworkElement StateTile(Words.Tone tone)
    {
        var (glyph, ink, fill) = tone switch
        {
            Words.Tone.Good => ("", "MasonMarkSuccess", "MasonStateTileSuccess"),
            Words.Tone.Look => ("", "MasonMarkCaution", "MasonStateTileCaution"),
            Words.Tone.Bad => ("", "MasonMarkCritical", "MasonStateTileCritical"),
            _ => ("", "MasonMarkMuted", "MasonStateTileNeutral")
        };
        UIElement mark = tone == Words.Tone.Running
            ? new ProgressRing { Width = 24, Height = 24, IsActive = true }
            : MarkIcon(glyph, ink, 24);
        if (mark is FontIcon tileIcon) tileIcon.VerticalAlignment = VerticalAlignment.Center;
        return new Border { Width = 56, Height = 56, CornerRadius = new CornerRadius(12), Style = Token(fill), Child = mark, VerticalAlignment = VerticalAlignment.Center };
    }

    /// <summary>One check: icon · what (14 px) and how (12 px secondary), Expected / Saw for a failure · Details link.</summary>
    static FrameworkElement CheckRow(Words.Row row)
    {
        var grid = new Grid { ColumnSpacing = 10, Style = Token("MasonCheckRow") };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var (glyph, brush) = row.Mark switch
        {
            Words.Mark.Passed => ("", "MasonMarkSuccess"),
            Words.Mark.Looked => ("", "MasonMarkSuccess"),
            Words.Mark.Failed => ("", "MasonMarkCritical"),
            Words.Mark.Pending => ("", "MasonMarkMuted"),
            _ => ("", "MasonMarkMuted")
        };
        var icon = MarkIcon(glyph, brush, 16); icon.Margin = new Thickness(0, 2, 0, 0);
        grid.Children.Add(icon);
        var words = new StackPanel { Spacing = 2 };
        var what = Text(row.What, 14); what.TextWrapping = TextWrapping.Wrap;
        var how = CodeNote(row.How, 12); how.TextWrapping = TextWrapping.Wrap;
        words.Children.Add(what); words.Children.Add(how);
        if (row.Expected != null || row.Saw != null)
        {
            var pair = new Grid { ColumnSpacing = 8, RowSpacing = 2, Margin = new Thickness(0, 4, 0, 0) };
            pair.ColumnDefinitions.Add(new() { Width = new GridLength(70) });
            pair.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            int line = 0;
            void Add(string label, string? value)
            {
                if (value == null) return;
                pair.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var l = CodeNote(label, 12); var v = Text(value, 12); v.TextWrapping = TextWrapping.Wrap;
                Grid.SetRow(l, line); Grid.SetRow(v, line); Grid.SetColumn(v, 1);
                pair.Children.Add(l); pair.Children.Add(v); line++;
            }
            Add("Expected", row.Expected); Add("Saw", row.Saw);
            words.Children.Add(pair);
        }
        var details = CodeNote(row.Details, 12); details.TextWrapping = TextWrapping.Wrap; details.Visibility = Visibility.Collapsed; details.IsTextSelectionEnabled = true;
        words.Children.Add(details);
        Grid.SetColumn(words, 1); grid.Children.Add(words);
        if (row.Details.Length > 0)
        {
            var linkText = CodeNote("Details", 12); linkText.IsTextSelectionEnabled = false;
            var link = new HyperlinkButton { Content = linkText, Padding = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Top };
            link.Click += (_, _) => { bool open = details.Visibility == Visibility.Collapsed; details.Visibility = open ? Visibility.Visible : Visibility.Collapsed; linkText.Text = open ? "Hide" : "Details"; };
            Grid.SetColumn(link, 2); grid.Children.Add(link);
        }
        return grid;
    }
}
