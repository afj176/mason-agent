using System.Text;
using Mason.Code;

/// <summary>/search: where web_search sends searches (search-providers.md §5). The same web-search.json and keys the app
/// reads, so a change here shows in Settings › Web search and the other way round.</summary>
internal sealed partial class Interactive
{
    static readonly (string, string)[] WebSearchHelp =
    [
        ("/search", "Where web_search sends searches, and whether its key is saved"),
        ("/search use duckduckgo|searxng URL|brave|tavily", "Choose the provider; brave and tavily ask for the key without showing it"),
        ("/search test [query]", "Run one search and say how it went"),
    ];

    async Task WebSearchCommand(string rest)
    {
        var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var verb = words.FirstOrDefault()?.ToLowerInvariant() ?? "";
        switch (verb)
        {
            case "":
                Term.Line("  " + CodeWebSearchSettings.Status(host));
                Term.Line(Term.Paint(Term.Dim, "  /search use duckduckgo|searxng URL|brave|tavily · /search test [query]"));
                return;
            case "use":
            {
                if (words.Length < 2 || CodeWebSearchSettings.FromId(words[1]) is not { } provider)
                { Term.Line(Term.Paint(Term.Yellow, "  Use /search use duckduckgo, searxng URL, brave or tavily.")); return; }
                try
                {
                    // Before a key or an address is asked for that could not be used.
                    var saved = CodeWebSearchSettings.ToChange(host);
                    if (provider == CodeWebSearchProvider.SearXNG)
                    {
                        var address = words.Length > 2 ? words[2] : saved.SearXNG;
                        if (address.Length == 0) { Term.Line(Term.Paint(Term.Yellow, "  " + CodeWebSearchSettings.AddressHelp)); return; }
                        CodeWebSearchSettings.SetSearXNG(host, address);
                    }
                    else
                    {
                        if (CodeWebSearchSettings.NeedsKey(provider))
                        {
                            bool kept = CodeWebSearchSettings.HasKey(host, provider);
                            var key = ReadHidden("  " + CodeWebSearchSettings.Name(provider) + " API key" + (kept ? " (Enter keeps the saved one)" : "") + ": ");
                            if (key == null) { Term.Line(Term.Paint(Term.Dim, "  Nothing changed.")); return; }
                            if (key.Trim().Length > 0) CodeWebSearchSettings.SaveKey(host, provider, key);
                        }
                        CodeWebSearchSettings.SetProvider(host, provider);
                    }
                }
                catch (ArgumentException e) { Term.Line(Term.Paint(Term.Yellow, "  " + e.Message)); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Term.Line(Term.Paint(Term.Red, "  The setting could not be saved: " + e.Message)); return; }
                Term.Line("  " + CodeWebSearchSettings.Status(host));
                if (CodeWebSearchSettings.NeedsKey(provider) && !CodeWebSearchSettings.HasKey(host, provider))
                {
                    Term.Line(Term.Paint(Term.Yellow, "  " + CodeWeb.KeyMissing(provider).Replace("Add it in Settings › Web search.", "Add it with /search use " + CodeWebSearchSettings.Id(provider) + ".")));
                    return;
                }
                // Choosing a provider runs Test once, as in Settings, so a broken setup shows straight away.
                await WebSearchTest(CodeWebSearchSettings.TestQuery);
                return;
            }
            case "test":
                await WebSearchTest(words.Length > 1 ? string.Join(' ', words.Skip(1)) : CodeWebSearchSettings.TestQuery);
                return;
            default:
                Term.Line(Term.Paint(Term.Yellow, "  Use /search, /search use duckduckgo|searxng URL|brave|tavily, or /search test [query]."));
                return;
        }
    }

    async Task WebSearchTest(string query)
    {
        CodeWebSearchChoice choice;
        try { choice = CodeWebSearchSettings.Load(host); }
        catch (CodeSearchException e) { Term.Line("  " + Term.Paint(Term.Yellow, "! " + e.Message)); return; }
        using var stop = new CancellationTokenSource();
        var work = Task.Run(() => CodeWebSearchSettings.Test(choice, stop.Token, query: query));
        while (!work.IsCompleted)
        {
            Term.Status("  " + Term.Spinner + " Searching " + CodeWebSearchSettings.Name(choice.Provider) + " for “" + Term.Clip(query, 40) + "”");
            if (Term.Interactive && Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Escape) stop.Cancel();
            await Task.WhenAny(work, Task.Delay(100));
        }
        Term.Status("");
        (bool Ok, string Words) outcome;
        try { outcome = await work; }
        catch (OperationCanceledException) { Term.Line(Term.Paint(Term.Dim, "  Stopped.")); return; }
        Term.Line(outcome.Ok ? "  " + Term.Paint(Term.Green, "✓") + " " + outcome.Words : "  " + Term.Paint(Term.Yellow, "! " + outcome.Words));
    }

    /// <summary>Reads a line without showing it (for API keys). Null when the user pressed Esc.</summary>
    static string? ReadHidden(string prompt)
    {
        Term.Write(prompt);
        if (!Term.Interactive || Console.IsInputRedirected) { var line = Console.ReadLine(); Term.Line(); return line; }
        var typed = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Escape) { Term.Line(); return null; }
            if (key.Key == ConsoleKey.Backspace) { if (typed.Length > 0) typed.Length--; continue; }
            if (!char.IsControl(key.KeyChar)) typed.Append(key.KeyChar);
        }
        Term.Line();
        return typed.ToString();
    }
}
