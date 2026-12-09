namespace Mason.Code;

/// <summary>§7 Local servers, a project setting kept with the project's approvals: commands may run servers on this
/// computer and reach them (needs the administrator network setup).</summary>
public static class CodeLocalServers
{
    public const string Tool = "sandbox_local";
    /// <summary>Local servers, a project setting: commands may run and reach servers on this computer.</summary>
    public static bool Enabled(string? settingsRoot, string workspace) =>
        settingsRoot != null && CodeApprovalRules.Load(settingsRoot, workspace).Any(r => r.Tool == Tool && r.Allow);
    public static void Set(string settingsRoot, string workspace, bool on)
    {
        var rules = CodeApprovalRules.Load(settingsRoot, workspace).Where(r => r.Tool != Tool).ToList();
        if (on) rules.Add(new(Tool, "on", true, DateTimeOffset.UtcNow));
        CodeApprovalRules.Save(settingsRoot, workspace, rules);
    }

}
