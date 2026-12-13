using Mason;
using Mason.Code;

/// <summary>What each model declares and what Mason recorded for it, in /models, with the same words as the desktop app.</summary>
internal sealed partial class Interactive
{
    ModelRecord? RecordOf(LocalModel model) => ModelRecords.Find(host, ModelAbilities.KeyFor(model));

    /// <summary>The declared abilities (with their source) and the track record, for the picker.</summary>
    List<string> AbilityLines(LocalModel model)
    {
        var lines = new List<string>();
        var (groups, _, specialty) = ModelAbilities.Describe(model);
        foreach (var line in ModelAbilities.Lines(groups)) lines.Add(Term.Paint(Term.Dim, "  " + line));
        if (specialty != null) lines.Add(Term.Paint(Term.Dim, "  Its card says it is for " + specialty + ", not coding."));
        var record = RecordOf(model);
        lines.Add(Term.Paint(Term.Dim, "  " + ModelRecords.RecordTitle(record)));
        if (record == null || record.Empty) lines.Add(Term.Paint(Term.Dim, "    " + ModelRecords.EmptyRecord));
        else foreach (var bar in ModelRecords.Bars(record))
            lines.Add(Term.Paint(Term.Dim, "    " + bar.Label.PadRight(22)) + (bar.Part is { } part ? Term.Paint(Term.Accent, new string('█', (int)Math.Round(part * 12))) + Term.Paint(Term.Dim, new string('░', 12 - (int)Math.Round(part * 12))) + " " + bar.Text : Term.Paint(Term.Dim, bar.Text)));
        return lines;
    }

    /// <summary>A size's line under the ladder: the record there, "too small for the agent", the estimate, or "memory measured when started".</summary>
    static string SizeNote(int tokens, ModelRecord? record, ModelFit fit) =>
        ContextAdvice.Note(tokens, record, fit.LowGiB is { } low ? (fit.Estimated ? $"{low:0.0}–{fit.HighGiB:0.0} GiB estimated" : null) : null);
}
