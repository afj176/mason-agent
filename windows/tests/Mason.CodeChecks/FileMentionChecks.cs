using Mason.Code;

/// <summary>The Files panel's finder, the @ picker in the message box and @path in a request (CodeFileMentions).</summary>
static class FileMentionChecks
{
    public static void Run(Action<bool, string> check)
    {
        string[] files = ["App.xaml", "Views/HomePage.xaml", "Views/SettingsPage.xaml", "ViewModels/HomeViewModel.cs", "docs/My Notes.md", "Avixar.csproj"];

        // Typing: the partial after an @ the caret is in; an email address is not a mention.
        check(CodeFileMentions.Typing("fix @Ho", 7) == "Ho" && CodeFileMentions.Typing("@", 1) == "" && CodeFileMentions.Typing("fix it", 6) == null &&
              CodeFileMentions.Typing("mail a@b", 8) == null && CodeFileMentions.Typing("fix @Home now", 13) == null,
            "the @ picker opens only while the caret is in an @partial");

        // Insert replaces the partial with the path and a space; a path with spaces is quoted.
        var (text, caret) = CodeFileMentions.Insert("fix @Ho please", 7, "Views/HomePage.xaml");
        check(text == "fix @Views/HomePage.xaml please" && caret == "fix @Views/HomePage.xaml ".Length, "picking a file replaces the partial and leaves the caret after it");
        check(CodeFileMentions.Insert("see @my", 7, "docs/My Notes.md").Text == "see @\"docs/My Notes.md\" ", "a path with spaces is quoted");

        // Find: exact and case-insensitive paths, quotes, trailing punctuation, no repeats, no emails.
        var found = CodeFileMentions.Find("Update @Views/HomePage.xaml, then @app.xaml and @\"docs/My Notes.md\". Again @Views/HomePage.xaml; mail me@App.xaml @missing.cs", files);
        check(found.SequenceEqual(["Views/HomePage.xaml", "App.xaml", "docs/My Notes.md"]), "@path finds workspace files once each and ignores emails and unknown names");

        // Suggest: name prefix first, then name contains, then path, then letters in order.
        var suggested = CodeFileMentions.Suggest("home", files);
        check(suggested.Count == 2 && suggested[0] == "Views/HomePage.xaml" && suggested[1] == "ViewModels/HomeViewModel.cs", "names that start with the text come first, shorter paths first");
        check(CodeFileMentions.Suggest("views", files).First().StartsWith("Views/"), "a folder name matches by path");
        check(CodeFileMentions.Suggest("hpx", files).SequenceEqual(["Views/HomePage.xaml"]), "letters in order match as a last resort");
        check(CodeFileMentions.Suggest("", files, 2).SequenceEqual(["App.xaml", "Avixar.csproj"]), "an empty @ lists top-level files first");

        // Tree: folders first, marks on changed files.
        var tree = CodeFileMentions.Tree(files, new Dictionary<string, string> { ["Views/HomePage.xaml"] = "M" });
        check(tree[0] == (0, "docs/", true, "") && tree.Any(r => r == (1, "HomePage.xaml", false, "M")) && tree.Last() == (0, "Avixar.csproj", false, ""),
            "the /files tree puts folders first and marks changed files");

        // Attach adds references up to the session's limit.
        var session = new CodeSession { Workspace = Path.GetTempPath() };
        for (int i = 0; i < CodeFileMentions.ReferenceLimit - 1; i++) session.References.Add("ref" + i);
        var added = CodeFileMentions.Attach(session, "@App.xaml @Avixar.csproj", files);
        check(added.SequenceEqual(["App.xaml"]) && session.References.Count == CodeFileMentions.ReferenceLimit, "@path attaches files up to the reference limit");
    }
}
