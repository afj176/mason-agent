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
    /// <param name="page">What every web page holds that the model reads for its answer.</param>
    static async Task<(string Answer, string Notice)> Ask(ScriptedModelServer server, ChatConversation chat, string text, string root, int? before = null, string page = "")
    {
        using var client = new LocalAiClient(server); var info = await client.ChatServer(Profile, "", default); var options = new ChatGenerationOptions();
        ChatPreparedRequest prepared = null!;
        ChatPreparedRequest Take(ChatPreparedRequest next) { prepared = next; chat.CompactionStatus = next.Notice; if (next.Summary is { } summary) chat.Compactions.Add(summary); return next; }
        Take(await ChatCompactor.Prepare(client, Profile, "", chat, text, before ?? chat.Turns.Count, options, info, root, _ => { }, default));
        if (before is int at) chat.Turns.RemoveRange(at, chat.Turns.Count - at);
        var words = new StringBuilder(); var thought = new StringBuilder();
        await ChatTools.Run(client, Profile, "", prepared.Messages, prepared.Plan.Output, chat.MaxTokens, options, info, chat.Tools,
            new(root, (_, _) => Task.FromResult(page.Length > 0 ? ChatApprovalAnswer.Once : ChatApprovalAnswer.No))
            {
                Resolve = (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34")]),
                Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "text/plain") })
            },
            _ => { }, piece => words.Append(piece), piece => thought.Append(piece), () => { }, default, shorter: async (refusal, added) => Take(await prepared.Shorter!(refusal, added, default)));
        chat.Turns.Add(new() { Text = text, RequestText = text }); chat.Turns.Add(new() { Role = "assistant", Text = words.ToString(), Reasoning = thought.ToString() });
        return (words.ToString(), chat.CompactionStatus);
    }
    /// <summary>What a message fails with; empty when it is answered.</summary>
    static async Task<string> Fails(ScriptedModelServer server, ChatConversation chat, string text, string root)
    {
        try { await Ask(server, chat, text, root); return ""; }
        catch (Exception e) when (e is not NullReferenceException) { return e.Message; }
    }
    static ChatConversation Chat() => new() { Tools = new() { Web = false, Skills = false } };
    static ChatConversation Grown(int exchanges, int words)
    {
        var chat = Chat();
        for (int i = 1; i <= exchanges; i++) { chat.Turns.Add(new() { Text = $"Question {i}. Part {1000 + i}. " + Prose(i, words / 4), RequestText = "" }); chat.Turns.Add(new() { Role = "assistant", Text = Prose(-i, words) }); }
        return chat;
    }

    const string Alone = "This message does not fit the model's context, even without the earlier ones. Shorten it or its attachments, or load a larger context. Nothing was removed.";
    const string Off = "Chat context is full and automatic compaction is off. Originals are retained; start a new chat or load a larger context.";
    const string DidNotFit = "The earlier messages did not fit beside this one, so it was sent without them. They stay in the conversation.";
    const string SomeDidNotFit = "Some earlier messages did not fit beside this one, so it was sent without them. They stay in the conversation.";
    const string NoSummary = "The model wrote no summary of the older messages, so it got only what you wrote in them. They stay in the conversation.";

    public static async Task Run(string root, Action<bool, string> check)
    {
        Directory.CreateDirectory(root);
        // ── what the model thought (docs/design/agent-loop.md §16) ──────────────────────────────
        static string[] Thoughts(JsonElement chat) => [.. chat.GetProperty("messages").EnumerateArray().Where(m => m.TryGetProperty("reasoning_content", out _)).Select(m => m.GetProperty("reasoning_content").GetString()!)];
        static ChatConversation Thought(ChatConversation chat, int words) { int n = 0; foreach (var turn in chat.Turns.Where(t => t.Role == "assistant")) turn.Reasoning = $"Thought {++n}. " + Prose(n, words); return chat; }
        foreach (bool keeps in new[] { true, false })
        {
            var host = new ScriptedModelServer((_, n) => Stream(Event(new { reasoning_content = $"Thought {n}." }) + Event(new { content = $"Answer {n}." }, "stop") + "data: [DONE]\n\n")) { Context = 8192, KeepsThinking = keeps };
            var talk = Chat(); await Ask(host, talk, "One.", root); await Ask(host, talk, "Two.", root);
            check(Thoughts(host.Chats[1]).SequenceEqual(keeps ? ["Thought 0."] : []) && talk.Turns[1].Reasoning == "Thought 0.", $"earlier thinking {(keeps ? "goes back when the template keeps it" : "stays in the conversation when it does not")}");
        }
        {
            // Ten answers with thoughts of about 600 tokens: some of them are enough.
            var host = new ScriptedModelServer((c, n) => Asks(c, Notes) ? Words("Exact facts: none.") : Words("Answer.")) { Context = 8192, KeepsThinking = true };
            var talk = Thought(Grown(10, 60), 400); var (_, said) = await Ask(host, talk, "And now?", root); var kept = Thoughts(host.Chats[0]);
            check(host.Chats.Count == 1 && said.Length == 0 && kept.Length is > 0 and < 10 && kept[^1].StartsWith("Thought 10.") && Prompt(host.Chats[0]) * 100 < 8192 * 62 && host.Chats[0].GetProperty("messages").GetArrayLength() == 22,
                $"at three quarters the oldest thinking gives way and every message still goes: {kept.Length} of 10, {Prompt(host.Chats[0])} tokens");
            int from = talk.ThinkingFrom; await Ask(host, talk, "And then?", root);
            check(from > 0 && talk.ThinkingFrom == from && talk.Turns.Count(t => t.Reasoning.Length > 0) == 10, "the next question starts from the same place, and the conversation keeps every thought");
            // Where the messages alone fill the context all of it goes, and then the older messages are summarized.
            var full = Thought(Grown(10, 500), 1); int sent = host.Chats.Count; await Ask(host, full, "And now?", root);
            check(host.Chats.Count == sent + 2 && Asks(host.Chats[sent], Notes) && Thoughts(host.Chats[^1]).Length == 0, "when that is not enough all of it goes, and the older messages are summarized");
            var fixedChat = Thought(Grown(4, 60), 2000); fixedChat.AutomaticCompaction = false; sent = host.Chats.Count; await Ask(host, fixedChat, "And now?", root);
            check(host.Chats.Count == sent + 1 && host.Chats[^1].GetProperty("messages").GetArrayLength() == 10, "a full chat that may not be shortened gives up its thinking");
            // The server finds the prompt longer than Mason does.
            bool refusedOnce = false; var strict = new ScriptedModelServer((c, n) => { if (refusedOnce) return Words("Answer."); refusedOnce = true; return Sizes(9000, 8192); }) { Context = 8192, KeepsThinking = true };
            var tight = Thought(Grown(4, 60), 300); var (answered, _) = await Ask(strict, tight, "And now?", root);
            check(answered == "Answer." && strict.Chats.Count == 2 && Thoughts(strict.Chats[1]).Length == 0 && strict.Chats[1].GetProperty("messages").GetArrayLength() == 10, "a prompt the server turns down goes again without the thinking");
        }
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
                if (server.Chats.Skip(sent).Count(c => Asks(c, Notes)) > 1) return (chat, server, notices, most, "question " + i + ": more than one request for a summary");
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
            check(Enumerable.Range(1012, 9).All(n => last.Contains("Part " + n)) && notices.Any(n => n == NoSummary), $"  the user's own words stand in for it, and Mason says so");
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
            var said = await Fails(server, chat, Prose(6, 6000), root);
            check(said == Alone && server.Chats.Count == 1, "a message that cannot fit even alone is refused before anything is sent: " + said);
            chat.MaxTokens = 4000; said = await Fails(server, chat, Prose(6, 6000), root);
            check(said == Alone.Replace("attachments, or", "attachments, choose Automatic output, or"), "with a limit for the answer that is named too: " + said);
        }
        {
            // The limit counts what is sent, so letters outside English reach it earlier.
            var server = new ScriptedModelServer(Good) { Props = false }; var most = new string('a', 4 * 1024 * 1024); var (answer, notice) = await Ask(server, Chat(), most, root);
            var said = await Fails(server, Chat(), most + "a", root); var umlauts = await Fails(server, Chat(), new string('ü', 2 * 1024 * 1024 + 1), root);
            check(answer.Length > 0 && notice.Length == 0 && server.Chats.Count == 1 && said == "That message is too long for a chat." && umlauts == said, "a message of 4 MB is sent, and a longer one is refused in plain words: " + said);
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
        foreach (int limit in new[] { 8192, 200_000 })
        {
            // A quarter of the context is kept for the answer at most: a chat is shortened when it is three quarters full, and the answer gets what is left.
            var chat = Chat(); chat.MaxTokens = limit; var (_, server, notices, most, problem) = await Twenty(new(Good) { Context = 8192 }, chat);
            var answers = server.Chats.Where(c => !Asks(c, Notes)).ToArray(); int[] room = [.. answers.Select(c => c.GetProperty("max_tokens").GetInt32())];
            check(problem == null && notices.All(n => n.Length == 0) && most <= 2, $"a limit of {limit:N0} tokens in a context of 8,192 never sends a message alone: {problem ?? "twenty answers"}");
            check(answers.Length == 20 && answers.Select((c, i) => Prompt(c) + room[i] <= 8192 && room[i] >= 2048).All(fits => fits) && answers.Max(Tokens) > 8192 / 2 && All(answers[^1]).Contains(chat.Turns[^3].Text), $"  each request leaves its answer {room.DefaultIfEmpty().Min():N0} to {room.DefaultIfEmpty().Max():N0} tokens, and prompt and answer fit together");
        }
        {
            var server = new ScriptedModelServer(Good) { Context = 8192 }; var chat = Grown(40, 200); chat.AutomaticCompaction = false; var said = await Fails(server, chat, "Go on.", root);
            check(said == Off && server.Chats.Count == 0, "with automatic compaction off nothing is shortened: " + said);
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

        // ── a server that says how large its context is, and counts nothing ───────────────────────────
        {
            var (chat, server, notices, most, problem) = await Twenty(new(Good) { Props = false, Named = 8192, Context = 8192 }, Chat());
            check(problem == null && most <= 2 && Within(server) && notices.All(n => n.Length == 0) && server.Chats.Any(c => Asks(c, Notes)) && Enumerable.Range(1001, 20).All(n => All(server.Chats[^1]).Contains("Part " + n)),
                $"where the server counts nothing Mason's own estimate shortens in time: {problem ?? "twenty answers, none refused"}");
        }

        // ── a prompt the model's server finds too long ────────────────────────────────────────────────
        const string Exceeds = "the request exceeds the available context size, try increasing it";
        static HttpResponseMessage Refuses(object answer, int status = 400) => new((HttpStatusCode)status) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };
        static HttpResponseMessage Sizes(int prompt, int context) => Refuses(new { error = new { code = 400, message = Exceeds, type = "exceed_context_size_error", n_prompt_tokens = prompt, n_ctx = context } });
        foreach (var (name, says) in new (string, Func<int, HttpResponseMessage>)[]
        {
            ("with both sizes", prompt => Sizes(prompt, 8192)),
            ("in words with both sizes", prompt => Refuses(new { @object = "error", message = $"This model's maximum context length is 8,192 tokens. However, your request has {prompt:N0} input tokens." })),
            ("in words without a size", _ => Refuses(new { error = "Prompt is too long for the context" }, 413)),
            ("inside a reply that had begun", _ => Stream("data: " + JsonSerializer.Serialize(new { error = new { message = Exceeds } }) + "\n\n"))
        })
        {
            var server = new ScriptedModelServer((c, n) => Tokens(c) > 8192 ? says(Tokens(c)) : Good(c, n)) { Props = false }; var chat = Grown(40, 200); var (answer, notice) = await Ask(server, chat, "And now?", root);
            check(answer.Length > 0 && notice.Length == 0 && server.Chats.Count == 3 && Asks(server.Chats[1], Notes) && All(server.Chats[2]).EndsWith("And now?") && All(server.Chats[2]).Contains("Part 1040") && All(server.Chats[2]).Contains("Part 1001"),
                $"a server that says it {name}: the chat is shortened and asked once more, with a summary of the older messages");
            (answer, _) = await Ask(server, chat, "Next one.", root); check(answer.Length > 0 && server.Chats.Count == 4 && All(server.Chats[3]).Contains("And now?"), "  the next message goes with that summary at once");
        }
        {
            ScriptedModelServer server = null!; server = new((c, n) => Tokens(c) > 4096 ? Sizes(Tokens(c), 4096) : Good(c, n)) { Context = 16384 }; var chat = Grown(20, 200); var (answer, notice) = await Ask(server, chat, "And now?", root);
            check(answer.Length > 0 && notice.Length == 0 && server.Chats.Count == 3 && Tokens(server.Chats[0]) is > 4096 and < 16384 * 3 / 4 && Tokens(server.Chats[2]) * 100 <= 4096 * 90, "a server that came back with a smaller context is asked with what fits that one");
        }
        {
            // Its own count is twice what it tells Mason beforehand.
            var (_, server, _, most, problem) = await Twenty(new((c, n) => Tokens(c) * 2 > 8192 ? Sizes(Tokens(c) * 2, 8192) : Good(c, n)) { Context = 8192 }, Chat());
            check(problem == null && most <= 4 && Enumerable.Range(1001, 20).All(n => All(server.Chats[^1]).Contains("Part " + n)), $"a server that takes twice as much as it said still answers all twenty: {problem ?? "at most " + most + " requests for one"}");
        }
        {
            // Refused again: the message goes without the earlier ones, and nothing more is tried after that.
            ScriptedModelServer Only(int messages) => new((c, n) => Asks(c, Notes) || c.GetProperty("messages").GetArrayLength() <= messages ? Good(c, n) : Sizes(9000, 8192)) { Props = false };
            var server = Only(2); var chat = Grown(20, 100); var (answer, notice) = await Ask(server, chat, "And now?", root);
            check(answer.Length > 0 && notice == DidNotFit && server.Chats.Count == 4 && server.Chats.Count(c => Asks(c, Notes)) == 1 && server.Chats[3].GetProperty("messages").GetArrayLength() == 2 && All(server.Chats[3]).EndsWith("And now?"), "refused twice, the message goes without the earlier ones, and Mason says so: " + notice);
            check(ChatCompactionHistory.Note(chat) == DidNotFit, "  the line over the message box says the same");
            server = Only(0); chat = Grown(20, 100); var said = await Fails(server, chat, "And now?", root);
            check(said.StartsWith(Alone + " ") && said.Contains(Exceeds) && server.Chats.Count == 4, "refused alone too, the chat ends with what to do and the server's own words: " + said);
            server = Only(0); said = await Fails(server, Chat(), "Hello.", root); check(said.StartsWith(Alone + " ") && said.Contains(Exceeds) && server.Chats.Count == 1, "a first message is not sent twice");
            server = Only(0); chat = Grown(20, 100); chat.AutomaticCompaction = false; said = await Fails(server, chat, "And now?", root);
            check(said.StartsWith(Off + " ") && said.Contains(Exceeds) && server.Chats.Count == 1, "with automatic compaction off nothing is shortened: " + said);
            server = new((_, _) => Refuses(new { error = new { message = "messages must alternate in this context" } })) { Props = false }; said = await Fails(server, Grown(20, 100), "And now?", root);
            check(said.Contains("messages must alternate in this context") && !said.Contains(Alone) && server.Chats.Count == 1, "any other error is only shown: " + said);
        }
        {
            var server = new ScriptedModelServer((c, n) => Asks(c, Notes) ? Nothing() : Tokens(c) > 8192 ? Sizes(Tokens(c), 8192) : Good(c, n)) { Props = false }; var chat = Grown(40, 200); var (answer, notice) = await Ask(server, chat, "And now?", root);
            check(answer.Length > 0 && notice == NoSummary && server.Chats.Count == 3 && All(server.Chats[2]).Contains("Part 1038"), "without a summary the user's own words stand in for it here too");
        }
        {
            // The reply had begun, so it is on the screen: asking again would write it twice.
            var server = new ScriptedModelServer((_, _) => Stream(Event(new { content = "The first" }) + "data: " + JsonSerializer.Serialize(new { error = new { message = Exceeds } }) + "\n\n")) { Props = false };
            var said = await Fails(server, Grown(20, 100), "And now?", root); check(server.Chats.Count == 1 && said.EndsWith(Exceeds), "a reply that had begun to arrive is not asked for again: " + said);
        }

        // ── the line over the message box ─────────────────────────────────────────────────────────────
        {
            var server = new ScriptedModelServer(Good) { Context = 8192 }; var chat = Grown(3, 60); await Ask(server, chat, "Go on.", root); check(ChatCompactionHistory.Note(chat).Length == 0, "nothing is said while the model reads the whole conversation");
            chat.CompactionStatus = "Compaction validation failed · the digest did not confirm the model."; check(ChatCompactionHistory.Note(chat).Length == 0, "  nor what an earlier version left there");
            chat = Grown(20, 200); await Ask(server, chat, "Go on.", root); check(ChatCompactionHistory.Note(chat) == "The 36 oldest messages are summarized for the model. They stay in the conversation.", "with a summary it says how many messages that stands for: " + ChatCompactionHistory.Note(chat));
            // A summary far longer than it was asked for.
            server = new((c, n) => Asks(c, Notes) ? Words("Exact facts: " + Prose(3, 2600)) : Good(c, n)) { Context = 8192 }; chat = Grown(20, 600); var (_, notice) = await Ask(server, chat, "Go on.", root);
            check(notice == SomeDidNotFit && ChatCompactionHistory.Note(chat) == notice && Within(server) && All(server.Chats[^1]).Contains(chat.Turns[^3].Text), "when only some were left out beside the summary it says that: " + notice);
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

            // A model that reads six long pages for one answer, after a conversation that fills more than half of the context.
            static int Read(JsonElement chat) => chat.GetProperty("messages").EnumerateArray().Count(m => m.GetProperty("role").GetString() == "tool");
            HttpResponseMessage Reader(JsonElement c, int n) => Asks(c, Notes) ? Good(c, n) : Read(c) < 6 ? Calls("tool_calls", Call("web_fetch", new { url = "https://pages.example.com/" + Read(c) })) : Words("Read all six.");
            ChatConversation Reading(int exchanges) { var chat = Grown(exchanges, 150); chat.Tools = new() { Web = true, Skills = false }; return chat; }
            foreach (int? limit in new int?[] { null, 8192 })
            {
                server = new(Reader) { Context = 8192 }; chat = Reading(14); chat.MaxTokens = limit; string answer = "", failed = "";
                try { (answer, _) = await Ask(server, chat, "Read them.", home, page: Prose(1, 3000)); } catch (Exception e) when (e is not NullReferenceException) { failed = e.Message; }
                var steps = server.Chats.Where(c => !Asks(c, Notes)).ToArray();
                check(answer == "Read all six." && steps.Length == 7 && Within(server) && server.Chats.Count - steps.Length <= 1, $"the older messages give way to what the model reads for its answer{(limit == null ? "" : ", with a limit for the answer too")}: {(failed.Length > 0 ? failed : steps.Length + " requests")}");
                check(steps.Select((c, i) => Read(c) == i).All(whole => whole) && Said(steps[^1], "user").EndsWith("Read them.") && steps.All(c => c.GetProperty("max_tokens").GetInt32() * 100 >= 8192 * 9), $"  every page it read stays, and each step has room for {steps.Min(c => c.GetProperty("max_tokens").GetInt32()):N0} tokens or more");
            }
            // The server holds half of what it said, and finds that out between two pages.
            server = new((c, n) => Tokens(c) > 8192 ? Sizes(Tokens(c), 8192) : Reader(c, n)) { Context = 16384 }; chat = Reading(18); var (read, _) = await Ask(server, chat, "Read them.", home, page: Prose(1, 3000));
            check(read == "Read all six." && server.Chats.Count(c => Asks(c, Notes)) <= 1 && Read(server.Chats[^1]) == 6 && server.Chats.Count(c => Tokens(c) > 8192) is > 0 and <= 2, "a prompt that is refused after some pages is shortened too, and no page is read again");
            server = new((c, n) => Read(c) > 0 ? Sizes(Tokens(c), 2048) : Reader(c, n)) { Context = 8192 }; var why = await Fails(server, Reading(0), "Read them.", home);
            check(why.Contains(Exceeds) && !why.Contains(Alone) && server.Chats.Count == 2, "with nothing left to give way the server's own words are shown: " + why);
        }
    }
}
