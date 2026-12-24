using System.Text.Json.Nodes;
using Mason;

/// <summary>docs/design/review-fixes.md §25: what was written in Chat is in the history the next time, and a chat that can't
/// be read is left out and named while the rest shows.</summary>
static class ChatHistoryChecks
{
    public static void Run(string area, Action<bool, string> check)
    {
        // As the app does it: the list is refreshed from the file, which mason chat shares, before every save.
        var answered = Directory.CreateDirectory(Path.Combine(area, "answered")).FullName;
        using (var app = new ChatLibrary(answered))
        {
            var chat = app.New(); chat.Title = "Names";
            var answer = new ChatTurn { Role = "assistant", State = "Streaming" };
            chat.Turns.Add(new ChatTurn { Text = "My name is Ada." }); chat.Turns.Add(answer);
            app.Refresh(); app.Save();
            answer.Text = "Hello Ada."; answer.State = "Complete";
            app.Refresh(); app.Save();
            check(chat.Turns[1].Text == "Hello Ada." && chat.Turns[1].State == "Complete", "a finished answer stays in the open chat when the history is refreshed before it is saved");
        }
        using (var later = new ChatLibrary(answered))
            check(later.State.Conversations.Single().Turns is [_, { Text: "Hello Ada.", State: "Complete" }], "a finished answer is in the history the next time Mason starts");
        using (var app = new ChatLibrary(answered))
        {
            app.State.Conversations.Single().Draft = "And yours?";
            app.Refresh(); app.Refresh(); app.Save();
        }
        using (var later = new ChatLibrary(answered)) check(later.State.Conversations.Single().Draft == "And yours?", "a message being typed is kept through several refreshes");

        // Every other chat shows when one can't be read, and that one stays in the file whatever is saved.
        var damaged = Directory.CreateDirectory(Path.Combine(area, "damaged")).FullName; var path = Path.Combine(damaged, "chat-library.json");
        using (var app = new ChatLibrary(damaged))
        {
            foreach (var name in new[] { "Good one", "Bread", "Taxes", "Garden", "Good two" })
            {
                var chat = new ChatConversation { Title = name }; chat.Turns.Add(new ChatTurn { Text = "About " + name }); chat.Turns.Add(new ChatTurn { Role = "assistant", Text = "Yes." });
                app.State.Conversations.Add(chat);
            }
            app.Save();
        }
        void Change(Action<JsonArray> change) { var file = JsonNode.Parse(File.ReadAllText(path))!; change(file["Conversations"]!.AsArray()); File.WriteAllText(path, file.ToJsonString()); }
        JsonNode Saved(string name) => JsonNode.Parse(File.ReadAllText(path))!["Conversations"]!.AsArray().Single(c => (string?)c?["Title"] == name)!;
        Change(chats => { chats[1]!["Turns"]![0]!["Role"] = "robot"; chats[1]!["Extra"] = "from a newer version"; chats[2]!["Turns"] = "gone"; chats[3]!["Generation"]!["Temperature"] = 7; });
        var kept = new[] { "Bread", "Taxes", "Garden" }.ToDictionary(n => n, n => Saved(n).ToJsonString());
        using (var app = new ChatLibrary(damaged))
        {
            check(app.State.Conversations.Select(c => c.Title).SequenceEqual(["Good one", "Good two"]), "the chats that can be read are all there when others can't be");
            check(app.UnreadNotice == "3 chats could not be read: Bread, Taxes, Garden", "the chats that can't be read are named: " + app.UnreadNotice);
            app.State.Conversations[0].Draft = "changed"; app.Refresh(); app.Save();
            app.State.Conversations.RemoveAt(1); app.Save();
            check(kept.All(k => Saved(k.Key).ToJsonString() == k.Value), "saving, changing and deleting other chats leaves the unreadable ones in the file as they were");
            check((string?)Saved("Good one")["Draft"] == "changed" && JsonNode.Parse(File.ReadAllText(path))!["Conversations"]!.AsArray().Count == 4, "the other changes are saved beside them");
        }
        Change(chats => { foreach (var chat in chats) if ((string?)chat!["Title"] == "Bread") chat["Turns"]![0]!["Role"] = "user"; });
        using (var app = new ChatLibrary(damaged)) check(app.State.Conversations.Any(c => c.Title == "Bread") && app.UnreadNotice == "2 chats could not be read: Taxes, Garden", "a chat that was put right shows again");
        File.WriteAllText(path, "{\"Version\":1,\"Conversations\":[null,{\"Title\":\"\\ud800\",\"Turns\":5},\"text\"]}");
        using (var app = new ChatLibrary(damaged)) { app.New().Draft = "new"; app.Save(); }
        using (var app = new ChatLibrary(damaged)) check(app.State.Conversations.Single().Draft == "new" && app.UnreadNotice == "3 chats could not be read: no name, no name, no name", "a list full of rubbish still takes a new chat: " + app.UnreadNotice);

        // Two mason chats at once (§14), and the app with an empty chat open.
        var both = Directory.CreateDirectory(Path.Combine(area, "both")).FullName; path = Path.Combine(both, "chat-library.json");
        using (var app = new ChatLibrary(both)) { app.New(); app.Save(); }
        using (ChatLibrary one = new(both), two = new(both))
        {
            ChatConversation first = ChatLibrary.Own(), second = ChatLibrary.Own();
            one.Save(); two.Save();
            check(JsonNode.Parse(File.ReadAllText(path))!["Conversations"]!.AsArray().Count == 1, "a mason chat nobody has written in isn't saved");
            foreach (var (library, chat, text) in new[] { (one, first, "To the first"), (two, second, "To the second"), (one, first, "Again to the first") })
            { library.Keep(chat); chat.Turns.Add(new ChatTurn { Text = text }); library.Save(); }
        }
        using (var app = new ChatLibrary(both))
            check(string.Join(" | ", app.State.Conversations.Select(c => string.Join(", ", c.Turns.Select(t => t.Text))).Order(StringComparer.Ordinal)) == " | To the first, Again to the first | To the second", "two mason chats at once each keep their own messages, and the app its empty chat");

        // Two chats with one id: the second is not mixed up with the first, and neither is lost.
        var twice = Directory.CreateDirectory(Path.Combine(area, "twice")).FullName; path = Path.Combine(twice, "chat-library.json");
        using (var app = new ChatLibrary(twice)) { app.State.Conversations.Add(new ChatConversation { Title = "First" }); app.State.Conversations.Add(new ChatConversation { Title = "Second" }); app.Save(); }
        Change(chats => chats[1]!["Id"] = (string?)chats[0]!["Id"]);
        using (var app = new ChatLibrary(twice)) { app.State.Conversations.Single().Draft = "typed"; app.Save(); }
        using (var app = new ChatLibrary(twice)) check(app.State.Conversations.Single() is { Title: "First", Draft: "typed" } && app.UnreadNotice == "1 chat could not be read: Second", "a second chat with the id of another is named and kept");

        // A summary that can't be used is only a shortcut to messages that are all there.
        var summed = Directory.CreateDirectory(Path.Combine(area, "summed")).FullName; path = Path.Combine(summed, "chat-library.json");
        using (var app = new ChatLibrary(summed)) { var chat = new ChatConversation { Title = "Long" }; chat.Turns.Add(new ChatTurn { Text = "First message" }); app.State.Conversations.Add(chat); app.Save(); }
        Change(chats => chats[0]!["Compactions"] = JsonNode.Parse("[{\"Summary\":\"half\"},null]"));
        using (var app = new ChatLibrary(summed)) check(app.State.Conversations.Single() is { Compactions.Count: 0, Turns.Count: 1 } && app.UnreadNotice == "", "a chat with an unusable summary shows its messages");

        // Version 2.38 saved any number of stop sequences, of any length.
        var stops = Directory.CreateDirectory(Path.Combine(area, "stops")).FullName; path = Path.Combine(stops, "chat-library.json");
        using (var app = new ChatLibrary(stops)) { app.State.Conversations.Add(new ChatConversation { Title = "Many" }); app.State.Conversations.Add(new ChatConversation { Title = "Other" }); app.Save(); }
        Change(chats => chats[0]!["Generation"]!["Stop"] = new JsonArray([new string('x', 300), "", .. Enumerable.Range(1, 9).Select(i => (JsonNode)("END" + i))]));
        using (var app = new ChatLibrary(stops))
        {
            var many = app.State.Conversations.First();
            check(app.State.Conversations.Count == 2 && many.Generation.Stop.SequenceEqual(Enumerable.Range(1, 8).Select(i => "END" + i)) && app.UnreadNotice == "", "a chat with too many stop sequences keeps the first eight that can be used");
            many.Draft = "go on"; app.Save();
        }
        check(Saved("Many")["Generation"]!["Stop"]!.AsArray().Count == 8, "and is saved with those");
    }
}
