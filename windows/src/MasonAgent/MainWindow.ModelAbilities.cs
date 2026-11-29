using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mason;

/// <summary>The model detail's abilities, jobs and track record (B1, B2, B4), and the explanation shown when computer
/// use or visual checks are turned on for a model that does not read images (B6). Declarations say what a model
/// accepts; only the record says how well it did here.</summary>
public sealed partial class MainWindow
{
    /// <summary>Forgets cached declarations, so a model started since shows what its server declared.</summary>
    Action? refreshDeclarations;
    /// <summary>The library's models (set when Models is built), for the image-model chooser.</summary>
    Func<LocalModel[]>? libraryModels;
    /// <summary>Starts a library model with its suggested context and returns its saved connection, or null.</summary>
    Func<LocalModel, Task<AiEndpointProfile?>>? startLibraryModel;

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

    /// <summary>One declaration group: its source ("Declared by its Hugging Face entry") over its chips, or "Not declared".</summary>
    static FrameworkElement DeclaredView(ModelDeclaration? declared)
    {
        var panel = new StackPanel { Spacing = 6 };
        var chips = declared?.Chips() ?? [];
        panel.Children.Add(Muted(chips.Length == 0 ? ModelDeclaration.NotDeclared : ModelDeclaration.SourceLabel(declared!.Source), 12));
        if (chips.Length > 0) panel.Children.Add(PillRows(chips.Select(c => (c, ChipTone(c)))));
        return panel;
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
    static FrameworkElement AbilitiesView(AbilityGroup[] groups, ModelDeclaration? merged, string? specialty, ModelRecord? record)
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

        var jobs = new StackPanel { Spacing = 6 };
        jobs.Children.Add(SectionLabel("Jobs"));
        foreach (var (job, state, can) in ModelRecords.Jobs(merged, record))
        {
            var tone = state == ModelRecords.NotDeclared ? Tone.Neutral : state == ModelRecords.NotTried || state == ModelRecords.ActionFormat ? Tone.Accent : Tone.Good;
            var line = new Grid { ColumnSpacing = 8 };
            line.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); line.ColumnDefinitions.Add(new() { Width = new GridLength(110) }); line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            var dot = Dot(tone); line.Children.Add(dot);
            var name = Text(job, 13); Grid.SetColumn(name, 1); line.Children.Add(name);
            var what = Muted(state, 12); what.TextWrapping = TextWrapping.Wrap; what.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(what, 2); line.Children.Add(what);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(line, job + " · " + state);
            jobs.Children.Add(line);
        }

        var history = new StackPanel { Spacing = 6 };
        history.Children.Add(SectionLabel(ModelRecords.RecordTitle(record)));
        if (record == null || record.Empty) history.Children.Add(Muted(ModelRecords.EmptyRecord, 12));
        else foreach (var bar in ModelRecords.Bars(record)) history.Children.Add(RecordBar(bar.Label, bar.Part, bar.Text));

        var body = Stack(declared, jobs, history); body.Spacing = 14;
        return new Border { Child = body, Style = Token("MasonInsetCard"), CornerRadius = new CornerRadius(8) };
    }

    /// <summary>B6: shown where computer use or the visual role is turned on. When the model that would look at pages does
    /// not declare image input, explain why and list the user's models that do, each with a Use button that makes it the
    /// session's visual role. Returns false when nothing needed saying.</summary>
    async Task<bool> ExplainImages(AiEndpointProfile? looking, string job, Action<AiEndpointProfile> use)
    {
        if (looking == null) return false;
        // Headers, cards and records are read off the UI thread.
        var locals = libraryModels?.Invoke() ?? [];
        var (reads, options) = await Task.Run(() =>
        {
            var declared = ModelAbilities.ReadsImages(looking);
            if (declared == true) return (declared, Array.Empty<(ImageChoice Choice, AiEndpointProfile? Profile, LocalModel? Model)>());
            List<AiEndpointProfile> saved; try { saved = Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []; } catch { saved = []; }
            var lookingKey = ModelAbilities.KeyFor(looking);
            return (declared, ModelAbilities.ImageModels(saved.Where(p => p.Id != looking.Id), locals, job).Where(o => o.Choice.Key != lookingKey).ToArray());
        });
        if (reads == true) return false;
        var body = new StackPanel { Spacing = 10, MaxWidth = 460 };
        var why = Text(ModelAbilities.NoImagesLine(looking.DisplayName, reads), 14); why.TextWrapping = TextWrapping.Wrap; body.Children.Add(why);
        var dialog = new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = "This model doesn't read images", CloseButtonText = "Keep the current model" };
        if (options.Length == 0) body.Children.Add(Muted("None of your models declares image input yet. Find one in Models · Discover.", 13));
        else
        {
            body.Children.Add(Muted("Your models that read images", 12));
            var status = Muted("", 12); status.TextWrapping = TextWrapping.Wrap;
            foreach (var (choice, profile, model) in options)
            {
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var facts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                facts.Children.Add(Text(choice.Name, 14)); facts.Children.Add(Muted(choice.Record + (choice.Local ? " · on this computer, starts when you use it" : ""), 12));
                row.Children.Add(facts);
                Button? button = null;
                button = Button("Use", async (_, _) =>
                {
                    if (profile != null) { use(profile); dialog.Hide(); return; }
                    // A library model is started first, with its suggested context, then becomes the visual role.
                    if (model == null || startLibraryModel == null) { status.Text = "Open Models once so Mason can start library models from here."; return; }
                    // The dialog closes first: starting can ask questions of its own (CPU instead of GPU), and Models shows its progress.
                    dialog.Hide();
                    var started = await startLibraryModel(model);
                    if (started != null) use(started);
                });
                Grid.SetColumn(button, 1); row.Children.Add(button);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "Use " + choice.Name);
                body.Children.Add(row);
            }
            body.Children.Add(status);
        }
        dialog.Content = new ScrollViewer { Content = body, MaxHeight = 420 };
        await dialog.ShowAsync();
        return true;
    }
}
