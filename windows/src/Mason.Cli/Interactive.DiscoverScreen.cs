using System.Diagnostics;
using System.Globalization;
using Mason;
using Mason.Code;

/// <summary>
/// mason discover, full screen: the day's lists or a search on the left, the model under the cursor on the right.
/// Enter opens a model with all its builds, g downloads. One loop draws and reads keys;
/// what is read from Hugging Face arrives in fields the loop looks at.
/// </summary>
internal sealed partial class Interactive
{
    enum DiscoverSight { Home, Search, Model }
    /// <summary>One line of the left side. A line without a model is a heading or a gap; <c>All</c> opens the whole day.</summary>
    sealed record ScreenRow(string Text, DiscoverHit? Hit = null, string Size = "", string Word = "", bool All = false) { public bool Stops => Hit != null || All; }
    static readonly (DiscoverOrder Order, string Name)[] DiscoverOrders = [(DiscoverOrder.BestMatch, "best match"), (DiscoverOrder.Trending, "trending"), (DiscoverOrder.Newest, "newest"), (DiscoverOrder.MostDownloaded, "most downloaded"), (DiscoverOrder.Smallest, "smallest")];

    async Task DiscoverScreen()
    {
        using var closing = new CancellationTokenSource(); var clock = Stopwatch.StartNew();
        var sight = DiscoverSight.Home; var back = new Stack<(DiscoverSight Sight, string Id, string Chosen)>(); string openId = "", chosen = "", typed = "", note = ""; bool typing = false, quit = false, leaving = false; int build = -1, right = 0, order = 0;
        Guid? job = null; string jobName = "";
        // Hugging Face is asked after a pause in the typing, or at once with Enter.
        const long pause = 700; long askAt = 0;
        DiscoverAsk ask = new(); DiscoverModel[]? found = null; CancellationTokenSource? asking = null; string problem = ""; var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var opening = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var unread = new HashSet<string>(StringComparer.OrdinalIgnoreCase); bool reading = false;
        ScreenRow[] rows = []; DiscoverModel[] alike = []; HubVariant[] builds = []; string last = "";
        var inbox = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        void Later(Action action) => inbox.Enqueue(action);

        DiscoverModel? Known(string id) => (discoverDay?.Models ?? []).Concat(found ?? []).FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        DiscoverModel? ModelOf(string id) => discoverOpened.GetValueOrDefault(id) is { Missed: false } opened ? opened : Known(id) is { Missed: false } listed ? listed : discoverOpened.GetValueOrDefault(id) ?? Known(id);
        void Learn(IEnumerable<DiscoverModel> models, int most, bool every = false, TimeSpan? longest = null)
        {
            var wanted = models.ToArray(); var weights = BuildsToRead(every); var files = every ? FilesToMeasure(wanted) : [];
            _ = Task.Run(async () =>
            {
                try { await Reader().Learn(wanted, most, () => Later(discoverFits.Clear), closing.Token, weights, longest); await MeasureFiles(files, closing.Token); if (files.Length > 0) Later(() => { FilesMeasured(files); discoverFits.Clear(); }); }
                catch (OperationCanceledException) { }
            });
        }
        void LearnDay() { if (discoverDay is { } day) Learn(day.Models.OrderByDescending(m => m.Trending), DiscoverReader.DayModels, longest: TimeSpan.FromMinutes(1)); }
        void ReadDay()
        {
            if (reading) return; discoverDay ??= Reader().Saved(); discoverProblem = ""; bool old = DayIsOld; if (!old && !discoverDay!.Models.Any(m => m.Missed)) { LearnDay(); return; }
            // An earlier list stays until the new one is whole; without one, models show as they arrive.
            reading = true; var before = discoverDay; if (before == null) discoverArriving = ([], 0);
            _ = Task.Run(async () =>
            {
                try
                {
                    var day = !old ? await Reader().Mend(before!, closing.Token) : await Reader().Day(closing.Token, before != null ? null : (models, total) => Later(() => { if (discoverArriving is { } now && models.Length >= now.Models.Length) discoverArriving = (models, total); }));
                    Later(() => { discoverDay = day; reading = false; discoverArriving = null; discoverFits.Clear(); LearnDay(); });
                }
                catch (OperationCanceledException) { }
                catch (Exception e) when (Hubs(e)) { Later(() => { discoverProblem = Trouble(e); reading = false; discoverArriving = null; LearnDay(); }); }
            });
        }
        // What other programs hold changes while this is open.
        async Task Follow()
        {
            while (!closing.IsCancellationRequested)
                try
                {
                    await Task.Delay(4000, closing.Token); var settings = Library(); var sample = await EngineDevices.Read(settings.LlamaServer, settings.Python, closing.Token);
                    Later(() => { LeastUsed.Learn(host, sample); var shown = discoverReading.Sample; var next = GpuTelemetry.Steady(shown, sample); if (ReferenceEquals(next.Adapters, shown?.Adapters)) discoverReading = discoverReading with { Sample = next }; else SetRooms(discoverReading with { Sample = next }); });
                }
                catch (OperationCanceledException) { return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException) { }
        }
        void AskHub()
        {
            askAt = 0; asking?.Cancel(); var mine = CancellationTokenSource.CreateLinkedTokenSource(closing.Token); mine.CancelAfter(TimeSpan.FromSeconds(60)); asking = mine; var wanted = ask; problem = "";
            _ = Task.Run(async () =>
            {
                try
                {
                    var answer = await Reader().Search(wanted, discoverDay, mine.Token);
                    Later(() => { if (asking != mine) return; asking = null; found = answer; discoverFits.Clear(); var (t, m, c) = SearchHits(ask, DiscoverOrders[order].Order, found); Learn(m.Concat(t).Concat(c).Select(h => h.Model), 6); });
                }
                catch (OperationCanceledException) { Later(() => { if (asking == mine) { asking = null; problem = "Hugging Face took too long to answer."; } }); }
                catch (Exception e) when (Hubs(e)) { Later(() => { if (asking == mine) { asking = null; problem = Trouble(e); } }); }
            });
        }
        void ReadModel(string id)
        {
            if (ModelOf(id) is { Missed: false } known) { Learn([known], 1, true); return; }
            if (!opening.Add(id)) return; missing.Remove(id); unread.Remove(id);
            _ = Task.Run(async () =>
            {
                DiscoverModel? m = null; bool answered = true; try { m = await Reader().Model(id, closing.Token); } catch (OperationCanceledException) { return; } catch (Exception e) when (Hubs(e)) { answered = false; }
                Later(() =>
                {
                    opening.Remove(id); if (m == null) { (answered ? missing : unread).Add(id); return; }
                    if (m.Unread && ModelOf(id) is { Unread: false }) return;
                    // A repository of builds that was asked for may be what couldn't be read, not the model's own.
                    if (!(m.Unread && ModelOf(m.Id) is { Unread: false })) discoverOpened[m.Id] = m; discoverOpened[id] = m; if (m.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && discoverDay is { } day) discoverDay = Reader().With(day, [m]); discoverFits.Clear(); Learn([m], 1, true);
                });
            });
        }
        void Go(DiscoverSight to, string id = "") { back.Push((sight, openId, chosen)); sight = to; openId = id; build = -1; right = 0; if (to == DiscoverSight.Model) ReadModel(id); }
        void Back()
        {
            right = 0; build = -1; if (back.TryPop(out var was)) { (sight, openId, chosen) = was; if (sight == DiscoverSight.Home) { typed = ""; ask = new(); found = null; asking?.Cancel(); asking = null; problem = ""; askAt = 0; } return; }
            if (job != null && !leaving) { leaving = true; note = $"{jobName} is still downloading. Leave now and it stops here, and continues next time. Esc again leaves."; return; }
            quit = true;
        }
        void Typed()
        {
            // New words end the search before them at once: an answer to other words is never shown.
            ask = Discover.Parse(typed); found = null; chosen = ""; right = 0; asking?.Cancel(); asking = null; problem = "";
            // One letter is a search only when nothing on today's list has it.
            askAt = !ask.Empty && (typed.Trim().Length > 1 || SearchHits(ask, DiscoverOrder.BestMatch, null).Today.Length == 0) ? clock.ElapsedMilliseconds + pause : 0;
            if (ask.Empty) { if (sight == DiscoverSight.Search) { sight = DiscoverSight.Home; back.Clear(); } return; }
            if (sight != DiscoverSight.Search) { back.Clear(); back.Push((DiscoverSight.Home, "", "")); sight = DiscoverSight.Search; order = 0; }
        }
        void Get(DiscoverModel m, HubVariant? v)
        {
            var (text, good, id) = GetBuild(m, v, true); note = text; if (id != null) { job = id; jobName = Discover.Title(m.Id); note = ""; }
        }

        // ---- what is on the left ----
        ScreenRow[] Rows()
        {
            var list = new List<ScreenRow>();
            if (sight == DiscoverSight.Home)
            {
                if (discoverDay is not { } day)
                {
                    if (discoverArriving is not { Models: { Length: > 0 } here } now) return [];
                    var names = Discover.Titles(here.Select(m => m.Id)); list.Add(new(ArrivingLine(here.Length, now.Total))); list.AddRange(here.Select(m => new DiscoverHit(m, FitHere(m))).Select(h => new ScreenRow(names[h.Model.Id], h, SizeWord(h.Fit), FitWord(h.Fit)))); return [.. list];
                }
                var all = DayHits(); var titles = Discover.Titles(all.Select(h => h.Model.Id));
                foreach (var (title, hits) in DaySections(all, day))
                {
                    if (list.Count > 0) list.Add(new("")); list.Add(new(title)); list.AddRange(hits.Select(r => new ScreenRow(titles[r.Hit.Model.Id], r.Hit, r.Size, r.Word)));
                    if (title.StartsWith("Trending", StringComparison.Ordinal) && all.Length > hits.Length) list.Add(new($"All {all.Length} trending", All: true));
                }
                if (CountLine.Length > 0) { list.Add(new("")); list.AddRange(AloneLines().Select(l => new ScreenRow(l) { Word = "said" })); }
            }
            else
            {
                var (today, more, close) = SearchHits(ask, DiscoverOrders[order].Order, found); var titles = Discover.Titles(today.Concat(more).Concat(close).Select(h => h.Model.Id)); ScreenRow Of(DiscoverHit h) => new(titles[h.Model.Id], h, SizeWord(h.Fit), FitWord(h.Fit));
                void Group(string title) { if (list.Count > 0) list.Add(new("")); list.Add(new(title)); } void Said(string text) => list.Add(new(text) { Word = "said" }); bool waits = asking != null || askAt > 0;
                if (today.Length > 0) { Group(ask.Empty ? $"All {today.Length} trending" : "On today’s list"); list.AddRange(today.Select(Of)); }
                // Hugging Face's answer comes under it: nothing above moves.
                if (waits) { Group("More on Hugging Face"); list.Add(new("Searching…") { Word = "waits" }); }
                else if (problem.Length > 0) { Group("More on Hugging Face"); list.Add(new(problem) { Word = "warns" }); Said(today.Length > 0 ? "There may be more than today’s list has." : "Mason couldn’t look any further than today’s list."); Said("Press r to try again."); }
                else if (more.Length > 0) { Group("More on Hugging Face"); list.AddRange(more.Select(Of)); }
                else if (today.Length + close.Length == 0 && found != null)
                {
                    bool called = ask.Name.Length + ask.Repository.Length > 0; list.Add(new(called ? $"No model is called “{Plain(ask.Name.Length > 0 ? ask.Name : ask.Repository)}”." : "No model has all of that."));
                    Said(called ? "Mason searched today’s list and all of Hugging Face." : "Mason looked at today’s list and what is trending on Hugging Face.");
                }
                if (close.Length > 0 && !waits) { Group("Close to what you asked"); list.AddRange(close.Select(Of)); }
            }
            return [.. list];
        }
        // A model can be in two sections, so a row is known by where it is as well.
        string Key(int i) => i + "|" + (rows[i].All ? "all" : rows[i].Hit!.Model.Id);
        int At()
        {
            int at = Array.FindIndex(rows, r => r.Stops); if (at < 0) return -1; if (chosen.Length == 0) return at;
            int bar = chosen.IndexOf('|'); int was = int.Parse(chosen[..bar], CultureInfo.InvariantCulture); if (was < rows.Length && rows[was].Stops && Key(was) == chosen) return was;
            int same = Array.FindIndex(rows, r => r.Hit?.Model.Id == chosen[(bar + 1)..]); return same < 0 ? at : same;
        }
        DiscoverModel? Current() => sight switch { DiscoverSight.Model => ModelOf(openId), _ => At() is var at && at >= 0 ? rows[at].Hit?.Model : null };

        // ---- drawing ----
        List<string> About(DiscoverModel m, DiscoverHit? hit, int width)
        {
            var asked = sight == DiscoverSight.Search ? ask : null; var fit = FitHere(m, null, asked); var lines = new List<string> { Fill(Term.Paint(Term.Bold, Cut(Discover.Title(m.Id), width)), Math.Min(width, Columns(Discover.Title(m.Id)))), Dim(Cut(AboutLine(m), width)), "" };
            if (m.Words.Length > 0) { var said = Wrap(Plain(m.Words), width).ToArray(); lines.AddRange(said.Take(4).Select((l, i) => i == 3 && said.Length > 4 ? Cut(l + " …", width) : l)); lines.Add(""); }
            if (AbilityLine(m) is { Length: > 0 } can) { lines.AddRange(Columns(can) <= width ? [can] : Discover.CanDo(m).Select(c => Term.Paint(Term.Green, "✓") + " " + LowerFirst(c))); lines.Add(""); }
            var table = BuildTable(m, fit.Variant?.Name ?? "", false, width, asked);
            lines.AddRange(Fits(m, fit, width, !table.Two)); if (fit.Here.Length > 0 && !m.Unread) lines.Add(Term.Paint(Term.Green, fit.Here));
            if (table.Rows.Length > 1) { lines.Add(""); if (!table.Two) lines.Add(Heading("Builds")); lines.AddRange(table.Print); }
            lines.Add(""); if (Discover.Score(m, discoverDay?.CodingKey ?? "") is { } s) lines.AddRange(Wrap($"{Plain(Discover.ScoreName(s, discoverDay))} {Discover.ScoreText(s.Value)}, {(s.Verified ? "checked by Hugging Face" : "reported by " + MakerName(m.Maker))}", width).Select(Dim)); else lines.Add(Dim("No coding score reported yet."));
            if (sight == DiscoverSight.Search && hit?.Miss is { Length: > 0 } miss) { lines.Add(""); lines.Add(Heading("Why it’s only close")); lines.AddRange(Wrap(Plain(miss) + ".", width)); }
            return lines;
        }
        // The builds that couldn't be read are read again with r; meanwhile that is what is said.
        string again = Term.Paint(Term.Accent, "r") + Dim(" tries again");
        List<string> Fits(DiscoverModel m, DiscoverFit fit, int width, bool alone) => m.Unread && (opening.Contains(m.Id) || reading) ? [Term.Spinner + " Reading the builds on Hugging Face."] : [.. FitLines(m, fit, width, alone, again), .. OthersUnread(m, fit, width, again)];
        List<string> More(DiscoverModel m, int width)
        {
            var lines = new List<string> { Heading("From " + Cut(MakerName(m.Maker), width - 5)) }; lines.AddRange(Wrap(m.Words.Length > 0 ? Plain(m.Words) : "Its page has no description.", width));
            lines.Add(""); lines.Add(Heading("How it scores")); lines.AddRange(ScoreLines(m).SelectMany(l => Columns(l) > width ? Wrap(Bare(l), width).Select(Dim) : [l]));
            if (MadeLine(m) is { Length: > 0 } made) { lines.Add(""); lines.Add(Heading("Made from it")); lines.AddRange(Wrap(made, width)); }
            alike = []; if (discoverDay is { } day && Discover.Alike(new(m, FitHere(m)), DayHits(), day) is { Length: > 0 } like)
            {
                alike = like.Select(x => x.Hit.Model).ToArray(); lines.Add(""); lines.Add(Heading("If you like this"));
                for (int i = 0; i < like.Length; i++) { lines.Add(Term.Paint(Term.Accent, (i + 1).ToString(CultureInfo.InvariantCulture)) + "  " + Cut(Discover.Title(like[i].Hit.Model.Id), width - 3)); lines.Add("   " + Dim(Cut(like[i].Differs, width - 3))); }
            }
            return lines;
        }
        List<string> Left(int width, int height)
        {
            var lines = new List<string>(); int focus = 0;
            if (sight == DiscoverSight.Model)
            {
                if (ModelOf(openId) is not { } m) return missing.Contains(openId) ? ["Mason couldn’t find that model.", .. Wrap(openId + " isn’t on Hugging Face.", width).Select(Dim)] : unread.Contains(openId) ? [Term.Paint(Term.Yellow, "Hugging Face didn’t answer."), Term.Paint(Term.Accent, "r") + Dim(" tries again")] : [Term.Spinner + " Reading " + Cut(openId, width - 12)];
                m = WithFilesHere(m); builds = Discover.Runnable(m.Build); var best = FitHere(m).Variant; if (build < 0 || build >= builds.Length) build = Math.Max(0, Array.FindIndex(builds, v => v.Name == best?.Name)); var v = builds.Length > 0 ? builds[build] : null;
                lines.Add(Term.Paint(Term.Bold, Cut(Discover.Title(m.Id), width))); lines.AddRange(Wrap(AboutLine(m, licence: true), width).Select(Dim)); if (AbilityLine(m) is { Length: > 0 } can) lines.Add(can); lines.Add("");
                var table = BuildTable(m, v?.Name ?? "", true, width); lines.AddRange(Fits(m, v == null ? FitHere(m) : FitHere(m, v), width, !table.Two));
                if (v != null)
                {
                    lines.Add(""); lines.Add(Heading(builds.Length == 1 ? "Its build" : $"All {builds.Length} builds") + Dim(" from " + Cut(MakerName(m.BuildMaker), 20))); if (table.Heads.Length > 0) lines.Add(table.Heads); int room = Math.Max(3, height - lines.Count), from = Math.Clamp(build - room / 2, 0, Math.Max(0, table.Lines.Length - room));
                    for (int i = from; i < Math.Min(table.Lines.Length, from + room); i++) lines.Add(i == build ? Term.Paint(Term.Selected, Fill(Bare(table.Lines[i]), width)) : table.Lines[i]);
                }
                return lines;
            }
            int at = At(); int name = Math.Max(16, width - 26);
            for (int i = 0; i < rows.Length; i++)
            {
                var r = rows[i]; if (i == at) focus = lines.Count;
                if (!r.Stops) { if (r.Word is "said" or "warns") lines.AddRange(Wrap(r.Text, width - 2).Select(l => "  " + (r.Word == "warns" ? Term.Paint(Term.Yellow, l) : Dim(l)))); else lines.Add(r.Text.Length == 0 ? "" : r.Word == "waits" ? "  " + Term.Spinner + " " + Dim(r.Text) : "  " + Heading(r.Text)); continue; }
                string mark = i == at ? "› " : "  ", line = r.All ? mark + Dim(r.Text) : mark + Fill(Cut(r.Text, name), name) + " " + Dim(Right(r.Size, 8)) + "  " + r.Word;
                lines.Add(i == at ? Term.Paint(Term.Selected, Fill(Bare(line), width)) : line);
            }
            int start = Math.Clamp(focus - height * 2 / 3, 0, Math.Max(0, lines.Count - height)); if (at == Array.FindIndex(rows, r => r.Stops)) start = 0; return lines.Skip(start).ToList();
        }
        void Draw(int width, int height)
        {
            var page = new List<string>(); int inner = width - 4; string Edge(string text) => "  " + Fill(text, inner);
            page.Add(Edge(Term.Paint(Term.Bold, "Discover") + "   " + Dim((DayDiffers ? ModelsCard.FreeLine(discoverPc.Room) : PcLine) + (reading ? "   " + Term.Spinner + (discoverArriving is { Total: > 0 } now ? " " + ArrivingLine(now.Models.Length, now.Total) : " Reading today’s list on Hugging Face") : discoverProblem.Length > 0 && sight == DiscoverSight.Home ? "   " + (discoverDay is { } old ? $"From {old.At.ToLocalTime():d MMM}. " : "") + discoverProblem + " Press r to try again." : ""))));
            page.Add("  " + Term.Paint(typing ? Term.Accent : Term.Dim, "╭" + new string('─', inner - 2) + "╮"));
            string shown = typed; while (Columns(shown) > inner - 8) shown = shown[1..]; string box = Term.Paint(Term.Accent + Term.Bold, "/") + " " + (typed.Length == 0 && !typing ? Dim("Type to search, or say what you need") : Plain(shown) + (typing ? Term.Paint(Term.Accent, "▏") : ""));
            page.Add("  " + Term.Paint(typing ? Term.Accent : Term.Dim, "│") + " " + Fill(box, inner - 6) + " " + (asking != null ? Term.Spinner : " ") + " " + Term.Paint(typing ? Term.Accent : Term.Dim, "│")); page.Add("  " + Term.Paint(typing ? Term.Accent : Term.Dim, "╰" + new string('─', inner - 2) + "╯"));
            if (sight == DiscoverSight.Search) page.Add(Edge("  " + Dim((ask.Empty ? "Every model of today’s list" : AskLine(ask)) + ", " + DiscoverOrders[order].Name + " first")));
            page.Add(""); int body = height - page.Count - 3;
            if (sight == DiscoverSight.Home && discoverDay == null && rows.Length == 0)
                for (int i = 0; i < body; i++) page.Add(Edge(i == 1 ? reading ? "Reading today’s list on Hugging Face. The first time takes a few seconds." : "There is no list yet. Press r to try again." : ""));
            else
            {
                int left = Math.Clamp(inner * 48 / 100, 38, sight == DiscoverSight.Model ? 72 : 62), side = inner - left - 5; var here = Left(left, body); var model = Current();
                var there = model == null ? [] : sight == DiscoverSight.Model ? More(model, side) : About(model, At() is var at && at >= 0 ? rows[at].Hit : null, side); right = Math.Clamp(right, 0, Math.Max(0, there.Count - body)); bool below = there.Count - right > body;
                for (int i = 0; i < body; i++) page.Add("  " + Fill(i < here.Count ? here[i] : "", left) + "  " + Dim("│") + "  " + Fill(below && i == body - 1 ? Dim("… pgdn for more") : i + right < there.Count ? there[i + right] : "", side));
            }
            page.Add("  " + Dim(new string('─', inner))); string Hint(string key, string what) => Term.Paint(Term.Accent + Term.Bold, key) + Dim(" " + what);
            var download = job is { } id ? downloadQueue?.Snapshot().FirstOrDefault(j => j.Id == id) : null;
            page.Add(Edge(note.Length > 0 ? note : download != null ? Fill("Getting " + Cut(jobName, 24), 34) + JobBar(download, Math.Clamp(inner - 90, 10, 34)) : ""));
            string[] keys = typing ? [Hint("enter", "search now"), Hint("esc", "stop typing"), Dim("reads images under 20 GB, new coding models, a name or a link")]
                : sight == DiscoverSight.Model ? [Hint("↑↓", "build"), Hint("g", "get"), Hint("o", "open its page"), .. alike.Length > 0 ? [Hint("1–" + alike.Length, "like this")] : Array.Empty<string>(), Hint("esc", "back")]
                : [Hint("↑↓", "move"), Hint("enter", "details"), Hint("g", "get"), Hint("/", "search"), .. sight == DiscoverSight.Search ? [Hint("s", "sort")] : Array.Empty<string>(), Hint("esc", sight == DiscoverSight.Home ? "leave" : "back")];
            page.Add(Edge(string.Join("   ", keys))); string frame = string.Join('\n', page); if (frame == last) return; last = frame; Term.Screen(page);
        }

        // ---- keys ----
        void Press(ConsoleKeyInfo key)
        {
            if (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control) || key.KeyChar == '\x03') { quit = true; return; }
            if (key.Key != ConsoleKey.Escape) leaving = false; note = "";
            if (typing)
            {
                if (key.Key == ConsoleKey.Escape) { typing = false; return; }
                if (key.Key == ConsoleKey.Enter)
                {
                    typing = false; if (ask.Repository is { Length: > 0 } id) { typed = ""; ask = new(); if (sight == DiscoverSight.Search) { sight = DiscoverSight.Home; back.Clear(); } Go(DiscoverSight.Model, id); } else if (!ask.Empty && found == null && asking == null) AskHub(); return;
                }
                if (key.Key is ConsoleKey.DownArrow) { typing = false; return; }
                if (key.Key == ConsoleKey.Backspace) { if (typed.Length > 0) { typed = key.Modifiers.HasFlag(ConsoleModifiers.Control) ? typed[..(typed.TrimEnd().LastIndexOf(' ') + 1)] : typed[..^(typed.Length > 1 && char.IsLowSurrogate(typed[^1]) ? 2 : 1)]; Typed(); } return; }
                if (key.KeyChar >= ' ' && typed.Length < 200) { typed += key.KeyChar; Typed(); }
                return;
            }
            var model = Current(); int page = Math.Max(4, Console.WindowHeight - 14);
            switch (key.Key)
            {
                case ConsoleKey.Escape or ConsoleKey.Backspace or ConsoleKey.LeftArrow when key.Key != ConsoleKey.LeftArrow || back.Count > 0: Back(); return;
                case ConsoleKey.PageDown: right += page; return;
                case ConsoleKey.PageUp: right = Math.Max(0, right - page); return;
                case ConsoleKey.UpArrow or ConsoleKey.DownArrow or ConsoleKey.Home or ConsoleKey.End:
                    if (sight == DiscoverSight.Model) { if (builds.Length > 0) build = key.Key switch { ConsoleKey.UpArrow => Math.Max(0, build - 1), ConsoleKey.DownArrow => Math.Min(builds.Length - 1, build + 1), ConsoleKey.Home => 0, _ => builds.Length - 1 }; return; }
                    var stops = Enumerable.Range(0, rows.Length).Where(i => rows[i].Stops).ToArray(); if (stops.Length == 0) return; int now = Math.Max(0, Array.IndexOf(stops, At()));
                    chosen = Key(stops[key.Key switch { ConsoleKey.UpArrow => Math.Max(0, now - 1), ConsoleKey.DownArrow => Math.Min(stops.Length - 1, now + 1), ConsoleKey.Home => 0, _ => stops.Length - 1 }]); right = 0; return;
                case ConsoleKey.Enter or ConsoleKey.RightArrow:
                    if (sight == DiscoverSight.Model) return;
                    if (At() is var at && at >= 0 && rows[at].All) { back.Clear(); back.Push((DiscoverSight.Home, "", chosen)); sight = DiscoverSight.Search; ask = new(); found = null; order = 1; chosen = ""; return; }
                    if (model != null) { chosen = Key(at); Go(DiscoverSight.Model, model.Id); } return;
            }
            switch (char.ToLowerInvariant(key.KeyChar))
            {
                case '/': typing = true; break;
                case 'q': quit = true; break;
                case 'g' when model != null: Get(model, sight == DiscoverSight.Model && builds.Length > 0 ? builds[build] : FitHere(model, null, sight == DiscoverSight.Search ? ask : null) is { Here.Length: 0 } f ? f.Variant : null); break;
                case 's' when sight == DiscoverSight.Search: order = (order + 1) % DiscoverOrders.Length; chosen = ""; break;
                case 'r': if (sight == DiscoverSight.Search && !ask.Empty) AskHub(); else if (sight == DiscoverSight.Model) ReadModel(openId); else ReadDay(); break;
                case 'o' when model != null: try { Process.Start(new ProcessStartInfo("https://huggingface.co/" + HubFormat.Repo(model.Id)) { UseShellExecute = true }); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException) { note = "https://huggingface.co/" + model.Id; } break;
                case >= '1' and <= '3' when sight == DiscoverSight.Model && key.KeyChar - '1' < alike.Length: Go(DiscoverSight.Model, alike[key.KeyChar - '1'].Id); break;
            }
        }

        bool control = Console.TreatControlCAsInput; Console.TreatControlCAsInput = true; Term.FullScreen(true); DrainKeys(); ReadDay(); _ = Task.Run(Follow); long drawn = -1000;
        try
        {
            while (!quit)
            {
                bool changed = false; while (inbox.TryDequeue(out var action)) { action(); changed = true; }
                while (!quit && Console.KeyAvailable) { rows = sight is DiscoverSight.Home or DiscoverSight.Search ? Rows() : rows; Press(Console.ReadKey(true)); changed = true; }
                if (quit) break;
                if (askAt > 0 && clock.ElapsedMilliseconds >= askAt) { if (sight == DiscoverSight.Search && found == null && !ask.Empty) AskHub(); askAt = 0; changed = true; }
                if (job is { } id && downloadQueue?.Snapshot().FirstOrDefault(j => j.Id == id) is { } state)
                {
                    if (state.State == "Ready in library") { note = $"{jobName} is ready. Start it with mason, /models start {state.Name}."; job = null; await Task.Run(RefreshFiles); discoverFits.Clear(); changed = true; }
                    else if (state.State is "Needs attention" or "Cancelled" or "Paused") { note = state.State == "Needs attention" ? $"The download of {jobName} stopped. {state.Detail} Press g to try again." : ""; job = null; changed = true; }
                }
                if (changed || clock.ElapsedMilliseconds - drawn > 120)
                {
                    drawn = clock.ElapsedMilliseconds; int width = Console.WindowWidth, height = Console.WindowHeight;
                    if (width < 80 || height < 20) { string small = $"small {width} {height}"; if (last != small) { last = small; Term.Screen(["Make the window at least 80 by 20 to see Discover."]); } }
                    else { if (sight is DiscoverSight.Home or DiscoverSight.Search) rows = Rows(); Draw(width, height); }
                }
                await Task.Delay(20);
            }
        }
        finally { closing.Cancel(); Term.FullScreen(false); Console.TreatControlCAsInput = control; }
    }
    /// <summary>The files on this computer again, without a word on the screen.</summary>
    void RefreshFiles()
    {
        try
        {
            var settings = Library(); var roots = (settings.IncludeCommon ? ModelDiscovery.CommonLocations() : []).Concat(settings.Locations).Append(new ModelLocation("Mason downloads", Downloads().Folder)).Concat(ReadyDownloads()).Where(l => Directory.Exists(l.Path)).DistinctBy(l => l.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            local = LookAgain(roots, CancellationToken.None).Models.Where(m => m.Role != AgentRole.Projector).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
