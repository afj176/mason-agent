using Mason;

/// <summary>docs/design/review-fixes.md §25: a message in Chat keeps its line breaks, and stop sequences are checked where
/// they are typed.</summary>
static class ChatTextChecks
{
    public static void Run(Action<bool, string> check)
    {
        // WinUI's TextBox puts \r between lines, and messages were saved that way.
        const string message = "First line\nSecond line\n\nA new part:\n\n1. one\n2. two\n\n```python\nprint(1)\nprint(2)\n```\n\n| a | b |\n| --- | --- |\n| 1 | 2 |";
        var shown = ChatContent.Blocks(message);
        check(shown.Select(b => b.Kind).SequenceEqual(["text", "text", "list", "code", "table"]) && shown[0].Text == "First line\nSecond line", "a message is read as its paragraphs, list, code and table");
        foreach (var (name, ending) in new[] { ("a lone \\r", "\r"), ("\\r\\n", "\r\n") })
            check(ChatContent.Blocks(message.Replace("\n", ending)).SequenceEqual(shown), "a saved message with " + name + " between its lines shows the same");
        check(ChatConversation.TitleFrom("Plan a trip\rto Rome") == "Plan a trip to Rome" && ChatConversation.TitleFrom("a\n" + new string('b', 80)) == "a " + new string('b', 52) + "…", "a chat is named after its first message, on one line");

        var two = ChatStops.FromBox("END\r###");
        check(two.Stops.SequenceEqual(["END", "###"]) && two.Problem == "", "two lines in the box are two stop sequences");
        check(ChatStops.FromBox(" indented\r\n\r\nplain\n").Stops.SequenceEqual([" indented", "plain"]), "empty lines are left out and spaces kept");
        var eight = string.Join('\r', Enumerable.Range(1, 8)); var nine = eight + "\r9";
        check(ChatStops.FromBox(eight) is { Problem: "", Stops.Length: 8 }, "eight stop sequences are taken");
        check(ChatStops.FromBox(nine) is { Problem: "Use at most 8 stop sequences. Only the first 8 are used.", Stops.Length: 8 }, "a ninth is refused with the reason, and the first eight stay");
        check(ChatStops.FromBox(new string('x', 256)) is { Problem: "", Stops.Length: 1 } && ChatStops.FromBox("END\r" + new string('x', 257)) is { Problem: "A stop sequence can have at most 256 characters. The longer one is not used.", Stops: ["END"] }, "a line over 256 characters is refused with the reason, and the others stay");
        foreach (var typed in new[] { "", nine, new string('x', 2000), "\r\r\r" })
        {
            var options = new ChatGenerationOptions { Stop = ChatStops.FromBox(typed).Stops }; string? refused = null;
            try { options.Validate(); } catch (ArgumentException e) { refused = e.Message; }
            check(refused == null, "what is saved from the box can always be sent (" + typed.Length + " characters)" + (refused == null ? "" : ": " + refused));
        }
    }
}
