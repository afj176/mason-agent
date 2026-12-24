namespace Mason.Code;

/// <summary>What a copy Mason makes beside a project, an experiment or a worktree, takes from it (docs/design/review-fixes.md
/// §4). The copy is a project of its own and begins as the project stands: trusted or not, the same tools, skills and
/// workflows switched off, the same notes and saved rules. Later changes stay where they are made.</summary>
public static class CodeCopySettings
{
    /// <summary>Reads the project's settings before the copy is made; what is returned gives them to the copy. When one can't
    /// be read there is no copy: it would begin with weaker rules, and nobody would know.</summary>
    public static Action<string> Of(string dataHome, string project)
    {
        var policy = CodeProjectPolicy.Load(dataHome, project, includeExpired: true);
        var rules = CodeApprovalRules.ToChange(dataHome, project);
        var notes = CodeNotes.ForCopy(dataHome, project);
        return copy =>
        {
            CodeTrust.TrustCopy(dataHome, project, copy);
            // A folder that had this name before may have left settings of its own behind.
            CodeProjectPolicy.Set(dataHome, copy, policy == null ? null : policy with { Workspace = copy });
            if (rules.Count > 0 || CodeApprovalRules.Read(dataHome, copy) is not { Rules.Count: 0, Problem: null }) CodeApprovalRules.Save(dataHome, copy, rules);
            notes(copy);
        };
    }
}
