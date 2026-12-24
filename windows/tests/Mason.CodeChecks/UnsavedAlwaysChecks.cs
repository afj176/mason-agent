using Mason.Code;

/// <summary>docs/design/review-fixes.md §26: an "Always" that can't be saved still counts, and one line says that it wasn't saved.</summary>
static class UnsavedAlwaysChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        var home = Path.Combine(root, "always-" + Guid.NewGuid().ToString("N")[..8]); var project = Directory.CreateDirectory(Path.Combine(home, "project")).FullName;
        string? Host(string host) => CodeApprovalRules.Keep(() => CodeNetworkSettings.Allow(home, project, host));
        string? Command(string start) => CodeApprovalRules.Keep(() => CodeApprovalRules.Add(home, project, CodeApprovalRules.Make("run_command", true, start, project).Rule!));
        bool Kept(string subject) => CodeApprovalRules.Load(home, project).Any(r => r.Subject == subject);
        static bool Says(string? words) => words?.StartsWith("“Always” was not saved: ", StringComparison.Ordinal) == true;

        check(Host("docs.example.org") == null && Command("dotnet test") == null && Kept("docs.example.org") && Kept("dotnet test"), "“Always” is saved, and nothing is said about it");
        var file = Directory.GetFiles(CodeApprovalRules.Folder(home)).Single();
        File.SetAttributes(file, FileAttributes.ReadOnly);
        var (site, command) = (Host("one.example.org"), Command("dotnet build"));
        File.SetAttributes(file, FileAttributes.Normal);
        check(Says(site) && Says(command), "a file that can't be written keeps no answer from counting: " + site);
        check(!Kept("one.example.org") && Kept("docs.example.org"), "what was saved before is still there");
        File.WriteAllText(file, "[{");
        check(Says(Host("two.example.org")) && File.ReadAllText(file) == "[{", "nor does a damaged one, which stays as it is");
        File.WriteAllText(file, "[]");
        check(Host("two.example.org") == null && Kept("two.example.org"), "once it can be written, “Always” is saved again");
        home = Directory.CreateDirectory(Path.Combine(home, "other")).FullName; File.WriteAllText(CodeApprovalRules.Folder(home), "");
        check(Says(Command("dotnet run")), "nor does a folder that can't be made keep an answer from counting");
    }
}
