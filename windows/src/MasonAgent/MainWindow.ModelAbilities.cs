using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mason;

/// <summary>The model detail's abilities, jobs and track record (B1, B2, B4), and the explanation shown when computer
/// use or visual checks are turned on for a model that does not read images (B6). Declarations say what a model
/// accepts; only the record says how well it did here.</summary>
public sealed partial class MainWindow
{
    static TextBlock SectionLabel(string text) { var t = Text(text, 14); t.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; return t; }

    /// <summary>Pills in rows of up to three, so long chips wrap inside the 370 px detail column.</summary>
    static StackPanel PillRows(IEnumerable<(string Text, Tone Tone)> pills)
    {
        var rows = new StackPanel { Spacing = 6 };
        StackPanel? row = null;
        foreach (var (pill, i) in pills.Select((p, i) => (p, i)))
        {
            if (i % 3 == 0) { row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 }; rows.Children.Add(row); }
            row!.Children.Add(Pill(pill.Text, pill.Tone, 12));
        }
        return rows;
    }

    static Tone ChipTone(string chip) => chip.StartsWith("Reads ", StringComparison.Ordinal) || chip == "Calls tools" ? Tone.Accent : Tone.Neutral;

    /// <summary>One bar of the track record on the fit-bar styles: label, bar and "12 of 14", or "none yet" with no bar.</summary>
    static FrameworkElement RecordBar(string label, double? part, string text)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(150) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var name = Muted(label, 12); name.VerticalAlignment = VerticalAlignment.Center; grid.Children.Add(name);
        if (part is { } value)
        {
            var bar = new Grid { Height = 6, VerticalAlignment = VerticalAlignment.Center };
            bar.ColumnDefinitions.Add(new() { Width = new GridLength(Math.Clamp(value, 0, 1), GridUnitType.Star) }); bar.ColumnDefinitions.Add(new() { Width = new GridLength(1 - Math.Clamp(value, 0, 1), GridUnitType.Star) });
            var track = new Border { Style = Token("MasonFitTrack") }; Grid.SetColumnSpan(track, 2); bar.Children.Add(track);
            if (value > 0) bar.Children.Add(new Border { Style = Token(value >= .75 ? "MasonFitFillSuccess" : value >= .4 ? "MasonFitFillCaution" : "MasonFitFillCritical") });
            Grid.SetColumn(bar, 1); grid.Children.Add(bar);
        }
        var count = Muted(text, 12); count.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(count, part == null ? 1 : 2); grid.Children.Add(count);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(grid, label + " · " + text);
        return grid;
    }

    /// <summary>What it declares (each group labelled with its source), the jobs it can take with their state, and the record.</summary>
    static FrameworkElement AbilitiesView(AbilityGroup[] groups, string? specialty, ModelRecord? record)
    {
        var declared = new StackPanel { Spacing = 6 };
        declared.Children.Add(SectionLabel("What it declares"));
        if (groups.Length == 0) declared.Children.Add(Muted(ModelDeclaration.NotDeclared, 12));
        foreach (var group in groups)
        {
            declared.Children.Add(Muted(group.Source, 12));
            declared.Children.Add(PillRows(group.Chips.Select(c => (c, ChipTone(c)))));
        }
        if (specialty != null) { var note = Muted($"Its card says it is for {specialty}, not coding.", 12); note.TextWrapping = TextWrapping.Wrap; declared.Children.Add(note); }

        var history = new StackPanel { Spacing = 6 };
        history.Children.Add(SectionLabel(ModelRecords.RecordTitle(record)));
        if (record == null || record.Empty) history.Children.Add(Muted(ModelRecords.EmptyRecord, 12));
        else foreach (var bar in ModelRecords.Bars(record)) history.Children.Add(RecordBar(bar.Label, bar.Part, bar.Text));

        var body = Stack(declared, history); body.Spacing = 14;
        return new Border { Child = body, Style = Token("MasonInsetCard"), CornerRadius = new CornerRadius(8) };
    }
}
