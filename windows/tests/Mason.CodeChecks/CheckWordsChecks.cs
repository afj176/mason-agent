using Mason.Code;
using Words = Mason.Code.CodeCheckWords;

/// <summary>The checks card in plain words (docs/design/run-screen.md §1): headlines follow the run's state, rows say
/// what was checked and how, failures show Expected / Saw, and no internal identifiers reach the text.</summary>
static class CheckWordsChecks
{
    public static void Run(Action<bool, string> check)
    {
        var heading = new AcceptanceCheck(1, "About page creation", "browser_heading", "about.html", "", "About");
        var text = new AcceptanceCheck(1, "About page content", "browser_text", "about.html", "", "Made with Mason");
        var colour = new AcceptanceCheck(2, "Heading color", "unverified", "", "", "Heading must be dark blue");
        var duplicate = new AcceptanceCheck(1, "About page creation again", "browser_heading", "./about.html", "", "About");
        var plan = new CodeAcceptancePlan
        {
            Units = ["Create about.html with a heading \"About\"", "Style the heading dark blue"],
            Checks = [heading, text, colour, duplicate],
            Results = [new(heading, true, "about.html · Edge 158.0.4370.45 · 390px and 1280px · About"),
                       new(text, true, "about.html · Edge 158.0.4370.45 · 390px and 1280px · Made with Mason"),
                       new(colour, true, "checked by looking · mason-chat-2ab9a710f231 looked at the page at 1280px and said it matches: dark blue"),
                       new(duplicate, true, "about.html · Edge 158.0.4370.45 · 390px and 1280px · About")]
        };
        var card = Words.Build(plan, "Needs verification",
            "6 feature checks passed. The model could not design valid independent browser tests, so that extra review did not run. Look at the page yourself, or run again with a larger model.", false);
        var rows = card.Groups.SelectMany(g => g.Rows).ToList();
        check(card.Headline == "Works, but take a look" && card.Subline == "3 checks passed · the extra review couldn't run on this page" && card.Tone == Words.Tone.Look,
            "a run that passed its checks but needs verification says so instead of celebrating: " + card.Headline + " / " + card.Subline);
        check(rows.Count == 3 && rows[0].What == "Heading reads “About”" && rows[0].How == "Opened about.html in Edge · phone and desktop width" &&
              rows[1].What == "Page says “Made with Mason”", "rows say what was checked and how, and a repeated check shows once");
        check(rows[2].Mark == Words.Mark.Looked && rows[2].How == "The model looked at the page", "a model's look is named plainly, never by its served alias");
        var everything = Words.Text(card, details: true);
        check(!everything.Contains("browser_") && !everything.Contains("SHA-256") && !everything.Contains("2ab9a710") && !everything.Contains("unverified"),
            "no check kind, hash or model alias reaches the words: " + everything);

        var cart = new AcceptanceCheck(1, "Add to cart", "browser_click", "index.html", "Add", "1 item");
        var failing = new CodeAcceptancePlan { Units = ["A shop"], Checks = [cart], Results = [new(cart, false, "index.html · click 'Add' and observe new visible text '1 item' · Timeout 2200ms exceeded.")] };
        var failed = Words.Build(failing, "Failed", "", false);
        var row = failed.Groups[0].Rows[0];
        check(failed.Headline == "1 of 1 check failed" && row.What == "Clicking “Add” shows “1 item”" && row.Expected == "1 item" && row.Saw == "Not on the page after 2.2 seconds",
            "a failure shows Expected and Saw in plain words, not the raw timeout: " + row.Saw);
        var flow = new AcceptanceCheck(1, "Independent review · cart", "browser_flow", "index.html", "independent-1", "");
        check(Words.Saw(flow, "index.html · Step 2 after click #add, text #cart: expected '1 item', observed '' (0 visible).") == "Nothing matching was on the page, at step 2",
            "a scenario step's failure becomes a sentence");

        var replaced = new CodeAcceptancePlan { Units = ["A page"], Checks = [heading], Results = [new(heading, true, "about.html · Edge 1 · 390px and 1280px · About")],
            Superseded = ["Page [browser_heading] · expected: Tap counter"] };
        check(Words.Build(replaced, "Completed", "", false).Replaced.Single() == "Page · “Tap counter”", "replaced checks drop their kind");
        check(Words.StatusLine("6 feature checks passed. The model could not design valid independent browser tests, so that extra review did not run. Look at the page yourself.")
              == "6 checks passed · the extra review couldn't run on this page" && Words.StatusLine("Running step 3") == "Running step 3",
            "the status line keeps one short line");
        var good = Words.Build(new CodeAcceptancePlan { Units = ["A page"], Checks = [heading], Results = [new(heading, true, "about.html · Edge 1 · 390px and 1280px · About")] }, "Completed", "", false);
        check(good.Headline == "The check passed" && good.Tone == Words.Tone.Good && good.Subline == "In Edge at phone and desktop width", "a clean pass reads as one");
    }
}
