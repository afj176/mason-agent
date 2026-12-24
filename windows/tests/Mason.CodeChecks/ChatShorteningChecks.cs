using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static ScriptedModelServer;

namespace Mason;

/// <summary>A long chat is shortened and goes on (docs/design/review-fixes.md §25): every question is answered, one more request
/// for each at most, and what the user said is still known at the end.</summary>
static class ChatShorteningChecks
{
    const string Notes = "conversation continuity notes";
    static bool Asks(JsonElement chat, string words) => Said(chat, "system").Contains(words);
    static int Tokens(JsonElement chat) => chat.GetProperty("messages").EnumerateArray().Sum(m => m.GetRawText().Length + 1) / 4 + (chat.TryGetProperty("tools", out var tools) ? tools.GetRawText().Length / 4 : 0);
    static string All(JsonElement chat) => string.Join("\n", chat.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()));
    static string Prose(int seed, int words)
    {
        var random = new Random(seed); string[] all = ["river", "stone", "garden", "window", "morning", "letter", "bridge", "market", "winter", "harbour", "silver", "travel", "copper", "island", "forest"];
        return string.Join(" ", Enumerable.Range(0, words).Select(i => all[random.Next(all.Length)] + (i % 12 == 11 ? "." : "")));
    }

    /// <summary>One message, as the app and the command line send it.</summary>
    static async Task<(string Answer, string Notice)> Ask(ScriptedModelServer server, ChatConversation chat, string text, string root, int? before = null)
    {
        using var client = new LocalAiClient(server); var info = await client.ChatServer(Profile, "", default); var options = new ChatGenerationOptions();
        var prepared = await ChatCompactor.Prepare(client, Profile, "", chat, text, before ?? chat.Turns.Count, options, info, root, _ => { }, default);
        if (prepared.Summary is { } summary) chat.Compactions.Add(summary);
        if (before is int at) chat.Turns.RemoveRange(at, chat.Turns.Count - at);
        var words = new StringBuilder();
        await ChatTools.Run(client, Profile, "", prepared.Messages, prepared.Plan.Output, chat.MaxTokens, options, info, chat.Tools,
            new(root, (_, _) => Task.FromResult(ChatApprovalAnswer.No)), _ => { }, piece => words.Append(piece), null, () => { }, default);
        chat.Turns.Add(new() { Text = text, RequestText = text }); chat.Turns.Add(new() { Role = "assistant", Text = words.ToString() });
        return (words.ToString(), prepared.Notice);
    }
    static ChatConversation Chat() => new() { Tools = new() { Web = false, Skills = false } };
    static ChatConversation Grown(int exchanges, int words)
    {
        var chat = Chat();
        for (int i = 1; i <= exchanges; i++) { chat.Turns.Add(new() { Text = $"Question {i}. Part {1000 + i}. " + Prose(i, words / 4), RequestText = "" }); chat.Turns.Add(new() { Role = "assistant", Text = Prose(-i, words) }); }
        return chat;
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        Directory.CreateDirectory(root);
        // ── twenty questions in a small context ───────────────────────────────────────────────────────
        // A model that does its work: its notes hold every part number that stands in what it was given.
        HttpResponseMessage Good(JsonElement chat, int _) => Asks(chat, Notes)
            ? Words("Exact facts: " + string.Join(", ", Regex.Matches(All(chat), @"Part \d+|Zoë Müller").Select(m => m.Value).Distinct()) + ".\nDecisions and progress: none.\nOpen tasks: none.")
            : Words("Answer. " + Prose(chat.GetProperty("messages").GetArrayLength(), 320));
        async Task<(ChatConversation Chat, ScriptedModelServer Server, List<string> Notices, int Most, string? Problem)> Twenty(ScriptedModelServer server, ChatConversation chat)
        {
            var notices = new List<string>(); int most = 0;
            for (int i = 1; i <= 20; i++)
            {
                int sent = server.Chats.Count;
                try { notices.Add((await Ask(server, chat, $"Question {i}. Part {1000 + i}. " + (i == 1 ? "I am Zoë Müller. " : "") + Prose(i, 40), root)).Notice); }
                catch (Exception e) when (e is not NullReferenceException) { return (chat, server, notices, most, "question " + i + ": " + e.Message); }
                most = Math.Max(most, server.Chats.Count - sent);
            }
            return (chat, server, notices, most, null);
        }
        bool Within(ScriptedModelServer server) => server.Chats.All(c => Tokens(c) <= server.Context);
        {
            var (chat, server, notices, most, problem) = await Twenty(new(Good) { Context = 8192 }, Chat());
            int summaries = server.Chats.Count(c => Asks(c, Notes)); var last = All(server.Chats[^1]);
            check(problem == null && chat.Turns.Count == 40 && chat.Turns.All(t => t.Text.Length > 0), problem ?? "twenty questions in 8,192 tokens get twenty answers");
            check(most <= 2 && server.Chats.Count == 20 + summaries && summaries is > 1 and < 6 && Within(server), $"one more request for a message at most: {summaries} summaries for twenty questions");
            check(Enumerable.Range(1001, 20).All(n => last.Contains("Part " + n)), "every part number from the first question on still reaches the model in the last one");
            check(last.Contains("Zoë Müller") && server.Chats.Where(c => Asks(c, Notes)).All(c => !All(c).Contains("\\u00")), "a name keeps its letters, also in the request for the summary");
            check(notices.All(n => n.Length == 0) && server.Chats.Skip(1).All(c => Asks(c, Notes) || Tokens(c) * 100 < server.Context * 76), "a chat is shortened at 75% of the context, as a coding session is");
            check(last.EndsWith(Prose(20, 40)) && last.Contains(chat.Turns[^3].Text), "the last answer and the new question are sent as they are");
        }
        // ── a model that writes no summary ────────────────────────────────────────────────────────────
        foreach (var (name, broken) in new (string, Func<HttpResponseMessage>)[]
        {
            ("writes nothing", () => Nothing()), ("only thinks", () => Thinking("The notes should hold …")), ("is cut off by the server", () => Stream(Event(new { content = "Exact facts: Pa" }))),
            ("answers with an error", () => new(HttpStatusCode.InternalServerError) { Content = new StringContent("{\"error\":{\"message\":\"out of memory\"}}") })
        })
        {
            var (chat, server, notices, most, problem) = await Twenty(new((c, n) => Asks(c, Notes) ? broken() : Good(c, n)) { Context = 8192 }, Chat());
            var last = All(server.Chats[^1]);
            check(problem == null && chat.Turns.Count == 40 && most <= 2 && Within(server), $"a model that {name} for a summary still answers all twenty: {problem ?? "one more request at most"}");
            check(Enumerable.Range(1012, 9).All(n => last.Contains("Part " + n)) && notices.Any(n => n == "The model wrote no summary of the older messages, so it got only what you wrote in them. They stay in the conversation."), $"  the user's own words stand in for it, and Mason says so");
        }
        {
            // The next summary starts again from the first message, so nothing is lost to a summary that was missing once.
            int asked = 0; var (_, server, _, _, problem) = await Twenty(new((c, n) => Asks(c, Notes) && asked++ == 0 ? Nothing() : Good(c, n)) { Context = 8192 }, Chat());
            check(problem == null && asked > 1 && Enumerable.Range(1001, 20).All(n => All(server.Chats[^1]).Contains("Part " + n)), "after one summary that was missing the next one covers everything again");
        }

        // ── long messages ─────────────────────────────────────────────────────────────────────────────
        {
            var server = new ScriptedModelServer(Good) { Context = 8192 }; var chat = Grown(6, 150); string big = "Part 77. " + Prose(5, 4100);
            var (answer, notice) = await Ask(server, chat, big, root);
            check(answer.Length > 0 && server.Chats.Count == 1 && All(server.Chats[0]).EndsWith(big) && Within(server) && notice == "This message fills most of the context, so it was sent without the earlier ones. They stay in the conversation.",
                $"a message that fills {Tokens(server.Chats[0]) * 100 / 8192}% of the context by itself is sent alone, without a request for a summary");
            var tooBig = Prose(6, 6000);
            try { await Ask(server, chat, tooBig, root); check(false, "a message that cannot fit is refused"); }
            catch (ArgumentException e) { check(e.Message.StartsWith("The current message, attachments or custom output limit cannot fit even without older history.") && server.Chats.Count == 1, "a message that cannot fit even alone is refused before anything is sent: " + e.Message); }
        }
        {
            var server = new ScriptedModelServer(Good) { Context = 8192 }; var chat = Grown(8, 150); chat.Turns.Add(new() { Text = "Write it all out.", RequestText = "Write it all out." }); chat.Turns.Add(new() { Role = "assistant", Text = Prose(9, 2600) + " The end." });
            var (answer, _) = await Ask(server, chat, "Now shorter, please.", root);
            check(answer.Length > 0 && All(server.Chats[^1]).Contains("The end.") && All(server.Chats[^1]).Contains(Prose(9, 2600)) && Within(server), $"a long answer is still whole when the next question is about it ({Tokens(server.Chats[^1]) * 100 / 8192}% of the context)");
        }
        {
            var server = new ScriptedModelServer(Good) { Context = 8192 }; var chat = Grown(6, 150); chat.MaxTokens = 4000;
            var (answer, _) = await Ask(server, chat, "Short question.", root);
            check(answer.Length > 0 && server.Chats[^1].GetProperty("max_tokens").GetInt32() == 4000 && Tokens(server.Chats[^1]) + 4000 <= 8192, "the output limit the user chose keeps its room");
        }
        {
            var server = new ScriptedModelServer(Good) { Context = 8192 }; var chat = Grown(40, 200); chat.AutomaticCompaction = false;
            try { await Ask(server, chat, "Go on.", root); check(false, "with compaction off a full chat stops"); }
            catch (ArgumentException e) { check(server.Chats.Count == 0 && e.Message.Contains("leaving no room for an answer") && e.Message.Contains("Nothing was removed"), "with automatic compaction off nothing is shortened: " + e.Message); }
        }

        // ── another model, another window ─────────────────────────────────────────────────────────────
        {
            var chat = Grown(400, 200); var large = new ScriptedModelServer(Good) { Context = 262144 }; await Ask(large, chat, "Go on.", root);
            check(large.Chats.Count == 1 && large.Chats[0].GetProperty("messages").GetArrayLength() == 802, "a chat of 800 messages goes whole to a model with room for it");
            var clock = Stopwatch.StartNew(); var small = new ScriptedModelServer(Good) { Context = 4096 }; var (answer, _) = await Ask(small, chat, "And now?", root); clock.Stop();
            check(answer.Length > 0 && small.Chats.Count == 2 && Within(small), $"the same chat goes on in 4,096 tokens after one summary ({clock.ElapsedMilliseconds:N0} ms of Mason's own time)");
            check(All(small.Chats[1]).Contains("Part 1398") && All(small.Chats[0]).Contains("prior_memory"), "the newest messages are in that summary");
        }

        // ── summaries from older versions, and turns that changed ─────────────────────────────────────
        {
            var chat = Grown(10, 60); var pairs = ChatCompactionHistory.Pairs(chat);
            var facts = pairs.Take(6).Select(p => new ChatRetainedFact(p.User.Id, "user", p.User.Text, p.EndIndex.ToString())).ToList();
            var old = new ChatCompactionSnapshot { ThroughTurnId = pairs[5].Assistant.Id, SourceHash = ChatCompactionHistory.Hash(pairs.Take(6)), Summary = "Exact facts: the old notes.", CoveredMessages = 12, AfterTokens = 900, ContextTokens = 8192, Batches = 1, Model = "m", RetentionVersion = 1, ValidationAudits = 1, ProtectedFacts = facts, RestoredFacts = 6 };
            old.ValidationHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { version = 1, old.SourceHash, old.Summary, old.ProtectedFacts, old.ValidationAudits, old.RestoredFacts, old.ExtractiveBatches })));
            chat.Compactions.Add(old); var server = new ScriptedModelServer(Good) { Context = 8192 }; await Ask(server, chat, "Go on.", root);
            var sent = All(server.Chats[^1]);
            check(server.Chats.Count == 1 && sent.Contains("the old notes") && sent.Contains("Part 1001") && sent.Contains(pairs[6].Assistant.Text) && !sent.Contains(pairs[5].Assistant.Text), "a summary an older version wrote is still used");
            chat.Compactions[0].Summary += " Changed."; check(ChatCompactionHistory.Active(chat) == null, "  but not when it was changed afterwards"); chat.Compactions.Clear();
            var (_, first, _, _, _) = await Twenty(new(Good) { Context = 8192 }, chat); var active = ChatCompactionHistory.Active(chat);
            check(active is { Written: true } && active.Markdown.Contains("Kept word for word") && active.Description.Contains("older messages summarized"), "the summary can be read: " + active?.Description);
            chat.Turns[0].Text += " And one more thing."; check(ChatCompactionHistory.Active(chat) == null, "a summary of messages that changed since is not used");
            chat.Turns[0].Text = chat.Turns[0].Text.Replace(" And one more thing.", ""); check(ChatCompactionHistory.Active(chat) == active && ChatCompactionHistory.Active(chat, 4) == null, "nor one that covers messages after the one being edited");
            // What the previous version checks before it opens the file.
            check(chat.Compactions.All(s => s.Summary.Trim().Length > 0 && s.Summary.Length <= 65536 && s.SourceHash.Length == 64 && s.CoveredMessages % 2 == 0 && s.ProtectedFacts.All(f => f.Quote.Trim().Length > 0 && f.SourceTurns != null)), "the previous version can still open a chat with a new summary in it");
        }

        // ── a server that does not say how large its context is ───────────────────────────────────────
        {
            var server = new ScriptedModelServer(Good) { Props = false }; var chat = Grown(225, 30); var (answer, notice) = await Ask(server, chat, "Go on.", root);
            int sent = server.Chats[^1].GetProperty("messages").GetArrayLength();
            check(answer.Length > 0 && server.Chats.Count == 1 && sent == 400 && All(server.Chats[^1]).Contains("Part 1225") && notice.StartsWith("This connection does not say how large its context is, so Mason sends at most 400 messages") && notice.Contains("52 oldest messages"),
                $"where the context's size is unknown a fixed limit holds, and Mason says which: {notice}");
            chat = Grown(30, 30); (_, notice) = await Ask(server, chat, "Go on.", root); check(notice.Length == 0 && server.Chats[^1].GetProperty("messages").GetArrayLength() == 62, "  a shorter chat goes whole");
        }

        // ── tools take room too ───────────────────────────────────────────────────────────────────────
        {
            var home = Path.Combine(root, "tools"); Directory.CreateDirectory(home);
            var chat = Chat(); chat.Tools = new() { Web = true, Skills = false }; var (_, server, _, _, problem) = await Twenty(new(Good) { Context = 4096 }, chat);
            check(problem == null && Within(server) && server.Chats.Any(c => c.TryGetProperty("tools", out _)), problem ?? "with tools on offer their definitions are counted: every request fits 4,096 tokens");
            var fetches = 0; JsonElement? result = null;
            var second = new ScriptedModelServer((c, n) => { if (n == 1) result = c; return n == 0 ? Calls("tool_calls", Call("web_fetch", new { url = "https://pages.example.com/long" })) : Words("Read."); }) { Context = 8192 };
            using var reader = new LocalAiClient(second); var info = await reader.ChatServer(Profile, "", default); var options = new ChatGenerationOptions();
            await ChatTools.Run(reader, Profile, "", [new("system", "You cannot execute tools or commands."), new("user", "Read it.")], 2000, null, options, info, new() { Web = true, Skills = false },
                new(home, (_, _) => Task.FromResult(ChatApprovalAnswer.Once)) { Resolve = (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34")]), Send = (_, _) => { fetches++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Prose(1, 6000), Encoding.UTF8, "text/plain") }); } },
                _ => { }, _ => { }, null, () => { }, default);
            check(fetches == 1 && result is { } got && Said(got, "tool") is { Length: > 2000 and <= 4300 } page && page.Contains("(more: call web_fetch with offset "), "a long page is read in parts that fit the context, in Chat too");
        }
    }
}
