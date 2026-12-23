using Mason;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §25: what is typed stays when an earlier message, a suggestion or a command is put into
/// the box, and while an earlier chat message is edited or sent again.</summary>
static class TypedTextChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        static string Box(string typed, string words, params string[] offered) { var (text, caret) = CodeTypedText.Put(typed, words, offered); return text.Insert(caret, "|"); }
        check(Box("", "Fix the menu") == "Fix the menu|" && Box("  \n", "Fix the menu") == "Fix the menu|", "an earlier message goes into an empty box as it is");
        check(Box("and the footer", "Fix the menu") == "Fix the menu|\n\nand the footer", "what was typed stays, under the message, with the caret behind the message");
        check(Box("two\rlines", "Fix\r\nthe menu") == "Fix\nthe menu|\n\ntwo\nlines", "line breaks stay line breaks, however the box writes them");
        check(Box("Fix the menu\n\nand the footer", "Fix the menu") == "Fix the menu|\n\nand the footer" && Box("Fix the menu", "Fix the menu") == "Fix the menu|", "putting it in twice changes nothing");
        check(Box("Fix the menus everywhere", "Fix the menu") == "Fix the menu|\n\nFix the menus everywhere", "a text that only begins the same is the user's own");
        string[] ideas = ["Explain this project", "Find likely bugs", "Design ", "Review this code:\n\n"];
        check(Box("Explain this project", "Find likely bugs", ideas) == "Find likely bugs|", "a suggestion takes the place of another one");
        check(Box("Explain this project in two lines", "Find likely bugs", ideas) == "Find likely bugs|\n\nExplain this project in two lines", "but not of one that was changed");
        check(Box("a page for the menu", "Design ", ideas) == "Design |a page for the menu", "the start of a request goes in front of what was typed");
        check(Box("Design a page", "Design ", ideas) == "Design |a page", "and only once");
        check(Box("Review this code:\n\nint x = 1;", "Find likely bugs", ideas) == "Find likely bugs|\n\nint x = 1;", "what was typed after a suggestion goes with the next one");
        check(Box("12", "/fix-issue ", "/review ", "/fix-issue ") == "/fix-issue |12" && Box("/review 12", "/fix-issue ", "/review ", "/fix-issue ") == "/fix-issue |12", "a command from the palette takes what is typed along, and replaces another command");

        // Chat: editing the last message, with one half written.
        var area = Directory.CreateDirectory(Path.Combine(root, "typed-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        using var library = new ChatLibrary(area);
        static ChatAttachment File(string name) => new(Guid.NewGuid(), name, "text", "words in it", "");
        var chat = library.New(); var asked = new ChatTurn { Text = "What is a monad?", Attachments = [File("notes.txt")] };
        chat.Turns.Add(asked); chat.Turns.Add(new ChatTurn { Role = "assistant", Text = "A box." });
        chat.Draft = "And what is a functor?"; chat.DraftAttachments.Add(File("draft.txt"));
        chat.Edit = new(asked); chat.Box += " Shortly."; chat.BoxAttachments.Clear();
        check(chat.Box == "What is a monad? Shortly." && chat.Draft == "And what is a functor?" && chat.DraftAttachments.Count == 1 && asked is { Text: "What is a monad?", Attachments.Count: 1 },
            "Chat: an edit has a box of its own; the unsent message, its files and the message itself stay as they are");
        library.Save();
        using (var other = new ChatLibrary(area))
        {
            var same = other.State.Conversations.Single(c => c.Id == chat.Id);
            check(same.Edit == null && same.Box == "And what is a functor?" && same.BoxAttachments is [{ Name: "draft.txt" }], "Chat: after closing Mason in the middle of an edit the unsent message is there");
            same.Title = "Monads"; other.Save();
        }
        library.Refresh();
        check(chat.Title == "Monads" && chat.Edit?.Text == "What is a monad? Shortly." && chat.Draft == "And what is a functor?", "Chat: a change to the chat in mason leaves the edit alone");
        chat.Edit = null;
        check(chat.Box == "And what is a functor?" && chat.BoxAttachments.Count == 1, "Chat: once the edit is sent or given up, the unsent message is back in the box");
    }
}
