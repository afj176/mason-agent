using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>Discover (docs/design/discover.md): the shared examples, what fits, search, the title bar's row and the
/// reader against a stand-in for Hugging Face.</summary>
internal static class DiscoverChecks
{
    internal static string Shared()
    {
        var root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "shared", "discover", "rules.json"))) root = Path.GetDirectoryName(root);
        return Path.Combine(root ?? throw new FileNotFoundException("shared/discover/rules.json"), "shared", "discover", "rules.json");
    }
    static HubVariant Build(string quant, double gib, string repo = "Nova-30B") => new(repo + "-" + quant + ".gguf", "GGUF", [new(repo + "-" + quant + ".gguf", (long)(gib * ModelsPage.GiB), new string('a', 64), true)], "");
    static DiscoverModel Model(string id, double trending, double? score, double gib, long context = 262144, bool images = false, int days = 5) => new()
    {
        Id = id, Trending = trending, Downloads = (long)(trending * 1000), Created = Now.AddDays(-days), Context = context, Images = images, Tools = true, Thinks = true, License = "apache-2.0",
        Scores = score is { } s ? [new("b/swe", "main", s, false, "")] : [], Build = new(id + "-GGUF", new string('0', 40), "", false, [Build("Q4_K_M", gib), Build("Q8_0", gib * 1.8)])
    };
    static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    public static async Task Run(string area, Action<bool, string> check)
    {
        Directory.CreateDirectory(area);
        using var shared = JsonDocument.Parse(File.ReadAllText(Shared())); var r = shared.RootElement;
        void Same<T>(T got, T want, string name) => check(EqualityComparer<T>.Default.Equals(got, want), $"Discover {name}: {got} (wants {want})");
        foreach (var c in r.GetProperty("titles").EnumerateArray()) Same(Discover.Title(c[0].GetString()!), c[1].GetString()!, "title");
        var same = r.GetProperty("sameTitles"); var ids = same.GetProperty("ids").EnumerateArray().Select(x => x.GetString()!).ToArray(); var names = Discover.Titles(ids);
        Same(string.Join("|", ids.Select(i => names[i])), string.Join("|", same.GetProperty("names").EnumerateArray().Select(x => x.GetString())), "same titles");
        foreach (var c in r.GetProperty("counts").EnumerateArray()) Same(Discover.Count(c[0].GetInt64()), c[1].GetString()!, "count");
        foreach (var c in r.GetProperty("weights").EnumerateArray()) Same(Discover.Weight(c[0].GetInt64()), c[1].GetString()!, "weight");
        foreach (var c in r.GetProperty("licences").EnumerateArray()) Same(Discover.Licence(c[0].GetString()!), c[1].GetString()!, "licence");
        var ages = r.GetProperty("ages"); foreach (var c in ages.GetProperty("cases").EnumerateArray()) Same(Discover.Age(c[0].GetDateTimeOffset(), ages.GetProperty("now").GetDateTimeOffset()), c[1].GetString()!, "age");
        var parents = r.GetProperty("roots").GetProperty("parents");
        Discover.Parent? Parent(string id) => parents.TryGetProperty(id, out var p) && p.ValueKind == JsonValueKind.Array ? new(p[0].GetString()!, p[1].EnumerateArray().Select(x => x.GetString()!).ToArray()) : null;
        foreach (var c in r.GetProperty("roots").GetProperty("cases").EnumerateArray())
            Same(await Discover.Root(c[0].GetString()!, Parent(c[0].GetString()!), id => Task.FromResult(Parent(id)), c[1].GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries)), c[2].GetString()!, "root of " + c[0] + " for '" + c[1] + "'");
        foreach (var c in r.GetProperty("helpers").EnumerateArray()) Same(Discover.Helper(c[0].GetString()!, c[1].EnumerateArray().Select(t => t.GetString()!)), c[2].GetBoolean(), "speed helper " + c[0]);
        foreach (var c in r.GetProperty("plainCopies").EnumerateArray()) Same(Discover.PlainCopy(c[0].GetString()!, c[1].GetString()!), c[2].GetBoolean(), "plain copy " + c[0]);
        foreach (var c in r.GetProperty("buildOf").EnumerateArray()) Same(Discover.BuildOf(c.GetProperty("model").GetString()!, c.GetProperty("made").EnumerateArray().Select(m => (m[0].GetString()!, m[1].GetBoolean()))), c.GetProperty("is").GetString(), "build");
        foreach (var c in r.GetProperty("whole").EnumerateArray())
            Same(string.Join("|", Discover.Whole(new("a/b", "r", "", false, c.GetProperty("builds").EnumerateArray().Select(b => Build(b[0].GetString()!, b[1].GetDouble())).ToArray()), c.GetProperty("parameters").GetInt64())!.Variants.Select(v => v.Name)),
                string.Join("|", c.GetProperty("is").EnumerateArray().Select(q => "Nova-30B-" + q.GetString() + ".gguf")), "files that hold the model");
        foreach (var c in r.GetProperty("ladders").EnumerateArray())
        {
            var builds = c.GetProperty("builds").EnumerateArray().Select(b => Build(b[0].GetString()!, b[1].GetDouble())).ToArray(); var best = builds.First(b => b.Name.Contains(c.GetProperty("best").GetString()!));
            var alone = c.TryGetProperty("alone", out var lone) ? builds.First(b => b.Name.Contains(lone.GetString()!)) : null;
            Same(string.Join("|", Discover.Ladder(builds, best, c.GetProperty("fits").GetBoolean(), alone).Select(s => s.Label + "=" + s.Variant.Name)), string.Join("|", c.GetProperty("is").EnumerateArray().Select(s => s[0] + "=Nova-30B-" + s[1] + ".gguf")), "ladder");
        }
        foreach (var c in r.GetProperty("scores").EnumerateArray())
            Same(Discover.Score(new() { Scores = c.GetProperty("results").EnumerateArray().Select(s => new DiscoverScore("b/x", "t", s[0].GetDouble(), s[1].GetBoolean(), s[2].GetString()!)).ToArray() }, "b/x|t")?.Value, c.GetProperty("is").GetDouble(), "score");
        var coding = r.GetProperty("codingKey");
        Same(Discover.CodingKey(coding.GetProperty("models").EnumerateArray().Select(m => new DiscoverModel { Scores = m.EnumerateArray().Select(k => k.GetString()!.Split('|')).Select(k => new DiscoverScore(k[0], k[1], 1, false, "")).ToArray() }),
            id => coding.GetProperty("tags").GetProperty(id).EnumerateArray().Select(t => t.GetString()!).ToArray()), coding.GetProperty("is").GetString()!, "coding score");
        foreach (var c in r.GetProperty("asks").EnumerateArray())
        {
            var w = c[1]; string Text(string k) => w.TryGetProperty(k, out var v) ? v.GetString()! : ""; bool On(string k) => w.TryGetProperty(k, out var v) && v.GetBoolean();
            Same(Discover.Parse(c[0].GetString()!), new DiscoverAsk { Name = Text("name"), Repository = Text("repository"), Quant = Text("quant"), UnderGb = w.TryGetProperty("underGb", out var gb) ? gb.GetDouble() : null, Context = w.TryGetProperty("context", out var k) ? k.GetInt32() : null,
                Fits = On("fits"), Images = On("images"), Audio = On("audio"), Tools = On("tools"), Thinks = On("thinks"), Coding = On("coding"), New = On("new") }, "ask '" + c[0] + "'");
        }
        Same(Discover.Join(Discover.Parse("n/Nova-30B"), new() { Images = true, Fits = true }).AnyNeed, false, "a link drops the kept filters");
        Same(Discover.Join(Discover.Parse("nova"), new() { Images = true }).Images, true, "a name keeps them");
        foreach (var c in r.GetProperty("chips").EnumerateArray()) Same(string.Join("|", Discover.Chips(Discover.Parse(c[0].GetString()!)).Select(x => x.Label)), string.Join("|", c[1].EnumerateArray().Select(x => x.GetString())), "chips");
        foreach (var c in r.GetProperty("words").EnumerateArray()) Same(Discover.Words(c.GetProperty("page").GetString()!, c.GetProperty("id").GetString()!), c.GetProperty("is").GetString()!, "words");
        foreach (var c in r.GetProperty("sentences").EnumerateArray()) Same(Discover.Sentence(c[0].EnumerateArray().Select(x => x.GetString()!).ToArray()), c[1].GetString()!, "sentence");

        // What fits, on a 24 GB card and 64 GB of system memory.
        var pc = new DiscoverPc(new PcMemory(24, 64, "Card")); const string key = "b/swe|main";
        var strong = Model("a/Strong-30B", 50, 74.1, 14.6, images: true); var popular = Model("b/Popular-27B", 90, 42.2, 16.4, images: true); var tiny = Model("c/Tiny-3B", 20, 21.2, 2.6);
        var wide = Model("d/Wide-95B", 70, 60, 30); var huge = Model("e/Huge-600B", 80, 80, 217); var none = strong with { Id = "f/None", Build = null };
        var day = new DiscoverDay(Now, [strong, popular, tiny, wide, huge], new() { ["a"] = new("Acme", "") }, key, "SWE");
        DiscoverHit Hit(DiscoverModel m, string here = "") => new(m, Discover.Fit(m, pc, here: here));
        check(Hit(strong).Fit is { Wholly: true, Enough: true } && Hit(strong).Fit.Line.Tone == SizeTone.Good, "a model that fits says its context");
        check(Hit(wide).Fit.Place == DiscoverPlace.Split && Hit(wide).Fit.Line.Text == "Slower: part in system memory", "a model that needs system memory says slower");
        check(Hit(huge).Fit.Place == DiscoverPlace.TooBig && Hit(huge).Fit.Line.Text.StartsWith("Too big, needs 2", StringComparison.Ordinal), "a model that is too big says what it needs: " + Hit(huge).Fit.Line.Text);
        check(Hit(none).Fit.Line.Text == "No build to run yet" && Hit(strong, "On this computer").Fit.Line.Text == "On this computer", "no build and here already");
        check(Discover.Fit(strong with { Build = strong.Build! with { Gated = true } }, pc).Line.Text == "Needs access" && Discover.Fit(strong, pc, loads: _ => false).Line.Text == "Needs a newer llama.cpp", "access and engine");
        check(Discover.Fit(Model("g/Big-30B", 1, null, 11.5), pc, underGb: 12).Variant!.Name.Contains("Q4_K_M") && Discover.Fit(strong, pc, underGb: 5).Variant!.Bytes > 5 * ModelsPage.GiB, "a size that was asked for picks a build under it when there is one");
        check(QuickSetup.Quant(Discover.Fit(strong, pc, "Q8_0").Variant!.Name) == "Q8_0", "a build asked for by name is taken");
        // A read header is judged by the card's own rules, and changes what the estimate said.
        var gpu = new GpuReading("0", "Card", 0, 24576, 1024, 23552); var reading = pc with { Room = new(DateTimeOffset.Now, [gpu], [], null, null) { Devices = [gpu], SystemTotalGiB = 64, SystemFreeGiB = 48 } };
        ModelMemoryProfile Need(DiscoverModel m, HubVariant v) => new(v.Bytes, 2000, 1L << 30, 262144, "") { Blocks = 32 };
        var read = Discover.Fit(strong, reading, known: Need); check(read is { Place: DiscoverPlace.Graphics, Room: 262144 }, "a file's header says more fits than its size alone: " + read);
        check(Discover.Fit(huge, reading, known: Need).Place == DiscoverPlace.TooBig && Discover.Fit(wide, reading, known: Need).Place == DiscoverPlace.Split, "and what doesn't");

        // Search.
        var all = new[] { popular, tiny, wide, huge, strong, none }.Select(m => (m, Discover.Fit(m, pc))).ToArray();
        var ask = Discover.Parse("reads images, under 20 GB"); var (matches, close) = Discover.Find(all, ask, DiscoverOrder.BestMatch, key, Now);
        check(string.Join(",", matches.Select(m => m.Model.Id)) == "a/Strong-30B,b/Popular-27B", "matches in order of the coding score: " + string.Join(",", matches.Select(m => m.Model.Id)));
        check(close.Any(c => c.Model.Id == "c/Tiny-3B" && c.Miss == "Can’t read images") && close.All(c => c.Model.Id != "d/Wide-95B"), "a near miss says why, and two misses aren't near");
        check(Discover.Find(all, ask, DiscoverOrder.Trending, key, Now).Matches[0].Model.Id == "b/Popular-27B" && Discover.Find(all, new(), DiscoverOrder.Smallest, key, Now).Matches[0].Model.Id == "c/Tiny-3B", "the other orders");
        check(Discover.Find(all, Discover.Parse("huge under 10 gb with audio"), DiscoverOrder.BestMatch, key, Now).Close[0].Model.Id == "e/Huge-600B", "with a name, a match that misses more is still listed");
        var small = tiny with { Id = "o/Mini-1B", Context = 8192, Trending = 9, Scores = [] }; var copy = small with { Id = "q/Mini-1B-GGUF", Context = null, Trending = 1 }; var tuned = copy with { Id = "r/Mini-1B-Wild" };
        check(string.Join(",", Discover.Find(new[] { copy, tuned, small }.Select(m => (m, Discover.Fit(m, pc))), Discover.Parse("mini 1b"), DiscoverOrder.BestMatch, key, Now).Matches.Select(m => m.Model.Id)) == "o/Mini-1B,r/Mini-1B-Wild,q/Mini-1B-GGUF", "a name finds the original before its copies");
        check(Discover.Chips(ask).First(c => c.Label == "Under 20 GB").Without is { UnderGb: null, Images: true, Fits: true }, "removing a chip leaves the rest");

        // The page's sections.
        var hits = day.Models.Select(m => Hit(m)).ToArray();
        check(string.Join(",", Discover.Spotlight(hits).Select(h => h.Model.Id)) == "b/Popular-27B,a/Strong-30B,c/Tiny-3B", "the spotlight fits and trends: " + string.Join(",", Discover.Spotlight(hits).Select(h => h.Model.Id)));
        check(Discover.Trending(hits, 2)[1].Model.Id == "e/Huge-600B", "trending hides nothing");
        check(string.Join(",", Discover.BestAtCoding(hits, key).Select(h => h.Model.Id)) == "a/Strong-30B,b/Popular-27B,c/Tiny-3B" && Discover.Small(hits) is [{ Model.Id: "c/Tiny-3B" }], "coding and small");
        check(Discover.Facts(Hit(strong), day, hits) is ["74.1 on SWE, the top coding score of today’s models that fit here", "Calls tools, thinks and reads images"], "the spotlight's facts: " + string.Join(" / ", Discover.Facts(Hit(strong), day, hits)));
        check(Discover.Alike(Hit(popular), hits, day) is [{ Differs: "Scores higher on SWE" }, { Differs: "Longer context, 256K" } or { Differs: "A fifth of the size or less" }, ..], "if you like this: " + string.Join(" / ", Discover.Alike(Hit(popular), hits, day).Select(a => a.Hit.Model.Id + " " + a.Differs)));

        // The title bar.
        check(Discover.NewAndFits(hits, key, popular, [], Now)?.Model.Id == "a/Strong-30B" && Discover.NewAndFits(hits, key, strong, [], Now) == null && Discover.NewAndFits(hits, key, popular, ["a/Strong-30B"], Now) == null
            && Discover.NewAndFits(hits, key, popular with { Scores = [] }, [], Now) == null && Discover.NewAndFits([Hit(strong with { Created = Now.AddDays(-31) })], key, popular, [], Now) == null, "the title bar's row");
        check(Discover.IsFile(strong, new("Strong", @"C:\m\Strong-30B-Q4_K_M.gguf", "", "GGUF", "Chat", 1, "")) && !Discover.IsFile(strong, new("Other", @"C:\m\Other-Q4_K_M.gguf", "", "GGUF", "Chat", 1, "")), "a file here is matched by name");
        var two = strong with { Build = strong.Build! with { Variants = [Build("Q2_K", 10), Build("Q4_K_M", 20)] } }; LocalModel Here(string file, double gib) => new("Nova", @"C:\m\" + file, "", "GGUF", "Chat", (long)(gib * ModelsPage.GiB), "");
        check(Discover.Mine(two, Here("Nova-30B-Q2_K.gguf", 10)) == two.Build!.Variants[0], "the build that is here is the one shown");
        check(Discover.Mine(two, Here("Nova-30B-Q3_K_M.gguf", 14)) is { Name: "Nova-30B-Q3_K_M.gguf" } other && other.Bytes == (long)(14 * ModelsPage.GiB), "a file from elsewhere keeps its own size");
        check(Discover.Mine(two, Here("Nova-30B-Q2_K.gguf", 10), "Q4_K_M") == null && Discover.Mine(two, Here("Nova-30B-Q4_K_M.gguf", 20), "", 15) == null && Discover.Mine(two, Here("Nova-30B-Q2_K.gguf", 10), "Q2_K", 15) != null, "a file that isn't what was asked for steps aside");
        // A build that is here is as large as what is on the disk; one that isn't is as large as its download.
        var seeing = two with { Build = two.Build! with { Variants = [two.Build!.Variants[0] with { Files = [.. two.Build!.Variants[0].Files, new("mmproj-F16.gguf", (long)ModelsPage.GiB, "", true)] }] } };
        LocalModel bare = Here("Nova-30B-Q2_K.gguf", 10), whole = bare with { ImageReader = @"C:\m\mmproj-F16.gguf", ImageReaderBytes = (long)ModelsPage.GiB }; var fresh = Discover.Fit(seeing, pc);
        check(fresh.Bytes == (long)(11 * ModelsPage.GiB) && (fresh with { OnDisk = bare.OnDisk }).Bytes == bare.Bytes && (fresh with { OnDisk = whole.OnDisk }).Bytes == fresh.Bytes, "a build that is here has its size on the disk");
        check(Discover.Mine(seeing, bare, underGb: 10.5) == seeing.Build!.Variants[0] && Discover.Mine(seeing, whole, underGb: 10.5) == null, "a file here is under a size by what it takes on the disk");
        LocalModel[] pair = [Here("Nova-30B-Q2_K.gguf", 10), Here("Nova-30B-Q4_K_M.gguf", 20)]; var among = Discover.Fit(two, pc).Variant;
        check(among == two.Build!.Variants[1] && Discover.Mine(two, pair, false, pc) == among && Discover.Mine(two, [pair[1], pair[0]], false, pc) == among && Discover.Mine(two, pair, true, pc) == two.Build!.Variants[0], "of two files here the best fit is meant, not the first by name, unless one is running");
        check(Discover.Mine(two, pair, false, pc, quant: "Q2_K") == two.Build!.Variants[0] && Discover.Mine(two, pair, true, pc, underGb: 5) == null && Discover.Mine(two, [], false, pc) == null, "of two files here the one that was asked for is meant");

        await Reader(area, check); await ModelPagesChecks.Run(area, r, check);
    }

    /// <summary>A stand-in for Hugging Face: one model with two copies, a page, scores, a benchmark and a maker.</summary>
    sealed class Hub : HttpMessageHandler
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Asked = []; public bool Busy, Down;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery); Asked.Enqueue(url);
            if (Down) throw new HttpRequestException("no network");
            if (Busy) return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests));
            const string made = "\"baseModels\":{\"relation\":\"quantized\",\"models\":[{\"id\":\"acme/Nova-30B\"}]}"; string hash = new('a', 64), sha = new('b', 40);
            string? body = url switch
            {
                _ when url.StartsWith("/api/models?", StringComparison.Ordinal) && url.Contains("base_model:quantized:acme/Nova-30B") => "[{\"id\":\"u/Nova-30B-GGUF\",\"tags\":[\"gguf\"],\"gguf\":{\"total\":30000000000,\"context_length\":262144,\"architecture\":\"nova\",\"chat_template\":\"{% if tools %}{% for tool in tools %}<tool_call>{% endfor %}{% endif %}\"}}]",
                _ when url.StartsWith("/api/models?", StringComparison.Ordinal) && url.Contains("search=nothing") => "[]",
                _ when url.StartsWith("/api/models?", StringComparison.Ordinal) => "[{\"id\":\"u/Nova-30B-GGUF\",\"pipeline_tag\":\"image-text-to-text\",\"tags\":[\"gguf\"],\"trendingScore\":40," + made + "},{\"id\":\"w/Nova-30B-Wild-GGUF\",\"tags\":[\"gguf\"],\"trendingScore\":2," + made + "},{\"id\":\"v/Speak\",\"pipeline_tag\":\"text-to-speech\",\"trendingScore\":90}]",
                _ when url.StartsWith("/api/models/acme/Nova-30B?", StringComparison.Ordinal) => "{\"id\":\"acme/Nova-30B\",\"pipeline_tag\":\"image-text-to-text\",\"tags\":[],\"downloads\":2000000,\"createdAt\":\"2026-12-10T00:00:00Z\",\"cardData\":{\"license\":\"mit\"},\"childrenModelCount\":{\"quantized\":338,\"finetune\":83,\"adapter\":19,\"drafter\":12},\"evalResults\":[{\"verified\":false,\"data\":{\"dataset\":{\"id\":\"b/swe\",\"task_id\":\"m\"},\"value\":74.1}}]}",
                _ when url.StartsWith("/api/models/u/Nova-30B-GGUF?", StringComparison.Ordinal) => "{\"id\":\"u/Nova-30B-GGUF\",\"tags\":[\"gguf\"]," + made + "}",
                "/api/models/u/Nova-30B-GGUF" => "{\"id\":\"u/Nova-30B-GGUF\",\"sha\":\"" + sha + "\",\"tags\":[\"gguf\"]}",
                _ when url.StartsWith("/api/models/u/Nova-30B-GGUF/tree/", StringComparison.Ordinal) => "[" + string.Join(',', new[] { ("Nova-30B-Q4_K_M.gguf", 15000000000L), ("mmproj-F16.gguf", 900000000L), ("README.md", 10L) }.Select(f => $"{{\"type\":\"file\",\"path\":\"{f.Item1}\",\"size\":{f.Item2},\"oid\":\"{sha}\"" + (f.Item1.EndsWith("gguf") ? $",\"lfs\":{{\"oid\":\"{hash}\"}}" : "") + "}")) + "]",
                "/acme/Nova-30B/raw/main/README.md" => "# Nova\n\nNova 30B is a model for coding and long agent work on your own computer. It reads images.",
                "/api/organizations/acme/overview" => "{\"fullname\":\"Acme Inc.\",\"avatarUrl\":\"https://cdn-avatars.huggingface.co/a.png\"}",
                "/a.png" => "png", _ => null
            };
            var answer = new HttpResponseMessage(body == null ? System.Net.HttpStatusCode.NotFound : System.Net.HttpStatusCode.OK) { Content = new StringContent(body ?? "") };
            if (url == "/a.png") answer.Content.Headers.ContentType = new("image/png");
            return Task.FromResult(answer);
        }
    }
    static async Task Reader(string area, Action<bool, string> check)
    {
        var web = new Hub(); using var hub = new HubClient(handler: web); var home = Path.Combine(area, "discover-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(home);
        var reader = new DiscoverReader(hub, home); check(reader.Saved() == null && web.Asked.IsEmpty, "nothing is asked before Discover opens");
        var day = await reader.Day(default);
        check(day.Models is [{ Id: "acme/Nova-30B", Trending: 42, Builds: 338, FineTunes: 83, AddOns: 19, SpeedHelpers: 12, License: "mit", Context: 262144, Images: true, Tools: true, Architecture: "nova" } one] && one.Build is { Id: "u/Nova-30B-GGUF", Variants.Length: > 0 } && one.Words.StartsWith("Nova 30B is a model", StringComparison.Ordinal) && one.Scores.Length == 1, "two copies are one model with its page, builds and scores: " + JsonSerializer.Serialize(day.Models));
        check(day.Makers["acme"].Name == "Acme", "the maker's display name: " + day.Makers.GetValueOrDefault("acme")?.Name);
        check(new DiscoverReader(hub, home).Saved() is { Models: [{ Id: "acme/Nova-30B", Build.Variants.Length: > 0 }] }, "the day's list is kept and read again");
        check(await reader.Picture("acme", default) is { } picture && File.Exists(picture) && await reader.Picture("../evil", default) == null, "a maker's picture is kept; a bad name isn't a path");
        int before = web.Asked.Count; check((await reader.Search(Discover.Parse("nova"), day, default)).Single().Id == "acme/Nova-30B" && web.Asked.Count - before <= 2, "a model read before isn't read again");
        check((await reader.Search(Discover.Parse("nothing"), day, default)).Length == 0, "no match is no error");
        check((await reader.Model("u/Nova-30B-GGUF", default))?.Id == "acme/Nova-30B", "a build's link opens its model");
        // Searches are kept: the same words again, also after a restart, ask nothing.
        var searches = Path.Combine(home, DiscoverReader.SearchFile); before = web.Asked.Count; var again = new DiscoverReader(hub, home);
        check((await again.Search(Discover.Parse("NOVA reads images"), day, default)).Single() is { Id: "acme/Nova-30B", Build.Variants.Length: > 0 } && web.Asked.Count == before && again.MakerOf("acme")?.Name == "Acme", "a search from the last hour is answered from here, whatever filters stand beside it");
        void Older(double hours) => File.WriteAllText(searches, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(searches), "\"At\":\"[^\"]+\"", "\"At\":\"" + DateTimeOffset.UtcNow.AddHours(-hours).ToString("O") + "\""));
        Older(2); await new DiscoverReader(hub, home).Search(Discover.Parse("nova"), day, default); check(web.Asked.Count > before, "after an hour it is asked again");
        Older(2); web.Down = true; check((await new DiscoverReader(hub, home).Search(Discover.Parse("nova"), day, default)).Single().Id == "acme/Nova-30B", "without a network the older answer is shown");
        bool silent = false; try { await new DiscoverReader(hub, home).Search(Discover.Parse("other words"), day, default); } catch (IOException) { silent = true; } check(silent && !File.ReadAllText(searches).Contains("other words"), "a search that got no answer says so and isn't kept"); web.Down = false;
        File.WriteAllText(searches, "[ broken"); check((await new DiscoverReader(hub, home).Search(Discover.Parse("nova"), day, default)).Length == 1, "a broken file is asked again");
        web.Busy = true; bool busy = false; try { await new DiscoverReader(hub, home).Day(default); } catch (HubBusyException) { busy = true; } check(busy, "too many requests stops the reading");
        int calls = web.Asked.Count; web.Busy = false; web.Down = true; bool down = false; try { await new DiscoverReader(hub, home).Day(default); } catch (IOException e) when (e is not HubBusyException) { down = true; } check(down && web.Asked.Count - calls <= 2, "no network says so at once");
        check(new DiscoverReader(hub, home).Saved() != null, "the last list stays when Hugging Face doesn't answer");
    }
    /// <summary>By hand only (--discover-live): today's list from Hugging Face.</summary>
    public static async Task Live(string area)
    {
        Directory.CreateDirectory(area); using var hub = new HubClient(); var reader = new DiscoverReader(hub, area); var watch = System.Diagnostics.Stopwatch.StartNew(); var day = reader.Saved() is { } kept && !kept.Old(DateTimeOffset.UtcNow) ? kept : await reader.Day(default);
        // DISCOVER_ENGINE: a llama-server.exe, whose own tool then says what the models need.
        if (Environment.GetEnvironmentVariable("DISCOVER_ENGINE") is { Length: > 0 } server) reader.Engine = new(server, "CUDA0", false);
        Console.WriteLine($"{day.Models.Length} models in {watch.Elapsed.TotalSeconds:0.0}s, coding score {day.CodingName} ({day.CodingKey})"); var live = new GpuReading("0", "Card", 0, 24576, 1024, 23552); DiscoverPc Pc() => new(new PcMemory(24, 64, "Card"), new(DateTimeOffset.Now, [live], [], null, null) { Devices = [live], SystemTotalGiB = 64, SystemFreeGiB = 48 }); await reader.Learn(day.Models, 24, null, default, m => Discover.Fit(m, Pc(), known: reader.Known).Variant is { } best ? [best] : []); var pc = Pc(); Console.WriteLine($"headers after {watch.Elapsed.TotalSeconds:0.0}s, coding floor {ContextSizes.CodingFloor()}"); var names = Discover.Titles(day.Models.Select(m => m.Id));
        foreach (var m in day.Models) { var fit = Discover.Fit(m, pc, known: reader.Known); Console.WriteLine($"{m.Trending,5:0} {names[m.Id],-34} {Discover.MakerName(day, m.Maker),-18} {(fit.Variant is { } v ? ModelsPage.Size(v.Bytes) + " " + QuickSetup.Quant(v.Name) : "-"),-18} {fit.Line.Text,-30} {Discover.Score(m, day.CodingKey)?.Value} {string.Join("/", Discover.CanDo(m))} | {m.Build?.Id}\n      {m.Words}"); }
        if (Environment.GetEnvironmentVariable("DISCOVER_BUILDS") is { Length: > 0 } of && day.Models.FirstOrDefault(m => m.Id == of) is { } seen)
        {
            await reader.Learn([seen], 1, null, default, m => Discover.Runnable(m.Build)); pc = Pc(); Console.WriteLine($"all lists after {watch.Elapsed.TotalSeconds:0.0}s");
            foreach (var v in Discover.Runnable(seen.Build)) { var f = Discover.Fit(seen, v, pc, known: reader.Known); Console.WriteLine($"  {v.Name,-50} {ModelsPage.Size(v.Bytes)} reader {ModelsPage.Size(v.Bytes - v.Weights.Sum(w => w.Size))} {f.Place} {f.Room} {f.NeedGiB:0.0} {(reader.Known(seen, v)?.Exact?.At("f16", false, 32768) is { } n ? $"exact {n.Model:0} {n.Context:0} {n.Compute:0} host {n.Host:0}" : "estimate")}"); }
            return;
        }
        foreach (var text in new[] { "reads images, under 20 GB", "qwen coder", "small and new", "swarm" })
        {
            watch.Restart(); var ask = Discover.Parse(text); var (matches, close) = Discover.Find((await reader.Search(ask, day, default)).Select(m => (m, Discover.Fit(m, pc, known: reader.Known, underGb: ask.UnderGb))), ask, DiscoverOrder.BestMatch, day.CodingKey, DateTimeOffset.UtcNow);
            Console.WriteLine($"\n{text}  [{watch.Elapsed.TotalSeconds:0.0}s]"); foreach (var h in matches) Console.WriteLine("  " + h.Model.Id + "  " + h.Fit.Line.Text); foreach (var h in close) Console.WriteLine("  ~ " + h.Model.Id + "  " + h.Miss);
        }
    }
}
