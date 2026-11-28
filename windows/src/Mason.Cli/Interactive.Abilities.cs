using Mason;
using Mason.Code;

/// <summary>What each model declares and what Mason recorded for it, in /models; and the explanation when computer use
/// or visual checks are turned on for a model that does not read images. The same words as the desktop app.</summary>
internal sealed partial class Interactive
{
    ModelRecord? RecordOf(LocalModel model) => ModelRecords.Find(host, ModelAbilities.KeyFor(model));

    /// <summary>The declared abilities (with their source), the jobs and the track record, for the picker.</summary>
    List<string> AbilityLines(LocalModel model)
    {
        var lines = new List<string>();
        var (groups, merged, specialty) = ModelAbilities.Describe(model);
        foreach (var line in ModelAbilities.Lines(groups)) lines.Add(Term.Paint(Term.Dim, "  " + line));
        if (specialty != null) lines.Add(Term.Paint(Term.Dim, "  Its card says it is for " + specialty + ", not coding."));
        var record = RecordOf(model);
        lines.Add(Term.Paint(Term.Dim, "  Jobs    ") + string.Join(Term.Paint(Term.Dim, "  ·  "), ModelRecords.Jobs(merged, record).Select(j => j.Job + Term.Paint(Term.Dim, " " + j.State))));
        lines.Add(Term.Paint(Term.Dim, "  " + ModelRecords.RecordTitle(record)));
        if (record == null || record.Empty) lines.Add(Term.Paint(Term.Dim, "    " + ModelRecords.EmptyRecord));
        else foreach (var bar in ModelRecords.Bars(record))
            lines.Add(Term.Paint(Term.Dim, "    " + bar.Label.PadRight(22)) + (bar.Part is { } part ? Term.Paint(Term.Accent, new string('█', (int)Math.Round(part * 12))) + Term.Paint(Term.Dim, new string('░', 12 - (int)Math.Round(part * 12))) + " " + bar.Text : Term.Paint(Term.Dim, bar.Text)));
        return lines;
    }

    /// <summary>A size's line under the ladder: the record there, "too small for the agent", the estimate, or "memory measured when started".</summary>
    static string SizeNote(int tokens, ModelRecord? record, ModelFit fit) =>
        ContextAdvice.Note(tokens, record, fit.LowGiB is { } low ? (fit.Estimated ? $"{low:0.0}–{fit.HighGiB:0.0} GiB estimated" : null) : null);

    /// <summary>B6: when the model that would look at pages does not declare image input, say so and offer the user's
    /// models that do, each with its record for the job, as numbered choices. Choosing one makes it the visual role.</summary>
    void ExplainImages(AiEndpointProfile? model, string job)
    {
        if (model == null) return;
        var reads = ModelAbilities.ReadsImages(model);
        if (reads == true) return;
        Term.Line(Term.Paint(Term.Yellow, "  " + ModelAbilities.NoImagesLine(model.DisplayName, reads)));
        var options = ModelAbilities.ImageModels(Connections().Where(p => p.Id != model.Id), job);
        if (options.Length == 0) { Term.Line(Term.Paint(Term.Dim, "  None of your saved models declares image input yet. /models search vision looks on Hugging Face.")); return; }
        Term.Line(Term.Paint(Term.Dim, "  Your models that read images:"));
        for (int i = 0; i < options.Length; i++) Term.Line($"  {Term.Paint(Term.Accent, (i + 1).ToString().PadLeft(2))}  {options[i].Profile.DisplayName}" + Term.Paint(Term.Dim, "  " + options[i].Record));
        if (!Term.Interactive) { Term.Line(Term.Paint(Term.Dim, "  /roles visual NUMBER uses one of them to look at pages and windows.")); return; }
        Term.Write("  " + Term.Paint(Term.Bold, "Use which?") + Term.Paint(Term.Dim, " (number, Enter to keep the current model) ") + Term.Paint(Term.Accent, "› "));
        var typed = Console.ReadLine()?.Trim();
        if (int.TryParse(typed, out var n) && n >= 1 && n <= options.Length)
        {
            session.VisualModel = options[n - 1].Profile.Id; store.Save(session);
            Term.Line(Term.Paint(Term.Green, "  ✓ ") + options[n - 1].Profile.DisplayName + " now looks at pages and windows for this session.");
        }
    }

    /// <summary>The connection that looks at pages: the session's visual role, else the coding model.</summary>
    AiEndpointProfile? LookingModel() => session.VisualModel is { } id ? Connections().FirstOrDefault(p => p.Id == id) ?? profile : profile;
}
