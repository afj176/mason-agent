using System.Net;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>docs/design/model-pages.md: choosing a build, what couldn't be read, fits from the header and what fits with nothing else open.</summary>
static class ModelPagesChecks
{
    const double MiB = 1048576;
    public static async Task Run(string area, JsonElement shared, Action<bool, string> check)
    {
        area = Directory.CreateDirectory(Path.Combine(area, "pages-" + Guid.NewGuid().ToString("N"))).FullName;
        Examples(shared, check); Fits(check); Words(check); Least(area, check); await Unread(area, check); await Headers(area, check);
    }

    static HubVariant Build(string quant, double gib) => new("Nova-30B-" + quant + ".gguf", "GGUF", [new("Nova-30B-" + quant + ".gguf", (long)(gib * ModelsPage.GiB), new string('a', 64), true)], "");
    /// <summary>The shared examples of the new rules. The ladders with a build that is best alone are run with the others.</summary>
    static void Examples(JsonElement r, Action<bool, string> check)
    {
        void Same<T>(T got, T want, string name) => check(EqualityComparer<T>.Default.Equals(got, want), $"model pages, {name}: {got} (wants {want})");
        foreach (var c in r.GetProperty("rows").EnumerateArray())
        {
            var builds = c.GetProperty("builds").EnumerateArray().Select(b => Build(b[0].GetString()!, b[1].GetDouble())).ToArray(); string Name(JsonElement q) => "Nova-30B-" + q.GetString() + ".gguf";
            var also = c.GetProperty("also").EnumerateArray().Select(Name).ToHashSet(); var best = builds.First(b => b.Name == Name(c.GetProperty("best")));
            Same(string.Join("|", Discover.Rows(builds, best, c.GetProperty("fits").GetBoolean(), null, v => also.Contains(v.Name), c.GetProperty("all").GetBoolean()).Select(x => x.Variant.Name + "=" + x.Tag)),
                string.Join("|", c.GetProperty("is").EnumerateArray().Select(x => Name(x[0]) + "=" + x[1].GetString())), "rows, " + c.GetProperty("about").GetString());
        }
        foreach (var c in r.GetProperty("leastUsed").EnumerateArray())
        {
            double? least = c.GetProperty("least").ValueKind == JsonValueKind.Number ? c.GetProperty("least").GetDouble() : null, before = null;
            foreach (var v in c.GetProperty("values").EnumerateArray()) { least = LeastUsed.Next(least, before, v.GetDouble()); before = v.GetDouble(); }
            Same(least, c.GetProperty("is").ValueKind == JsonValueKind.Number ? c.GetProperty("is").GetDouble() : null, "least used, " + c.GetProperty("about").GetString());
        }
        foreach (var c in r.GetProperty("fittingLines").EnumerateArray())
        {
            DiscoverFit[] Of(int fit) => [.. Enumerable.Range(0, c[2].GetInt32()).Select(i => new DiscoverFit(i < fit ? DiscoverPlace.Graphics : DiscoverPlace.TooBig, null, null, 0))];
            Same(Discover.FittingLine(Of(c[0].GetInt32()), Of(c[1].GetInt32())), c[3].GetString()!, "how many fit");
        }
        var list = r.GetProperty("onTheList"); var day = list.GetProperty("ids").EnumerateArray().Select(i => new DiscoverModel { Id = i.GetString()! }).ToArray();
        foreach (var c in list.GetProperty("cases").EnumerateArray())
            Same(string.Join("|", Discover.OnTheList(day, Discover.Parse(c[0].GetString()!)).Select(m => m.Id)), string.Join("|", c[1].EnumerateArray().Select(x => x.GetString())), "on the list for '" + c[0] + "'");
        foreach (var c in r.GetProperty("buildsHere").EnumerateArray()) Same(ModelsCard.BuildsHere(c[0].GetInt32(), c[1].ValueKind == JsonValueKind.Number ? c[1].GetInt32() : null), c[2].GetString()!, "builds here");
        foreach (var c in r.GetProperty("howKnown").EnumerateArray())
        {
            var how = c[0].GetString(); var profile = new ModelMemoryProfile(1, 1, 1, 1, "") { Exact = how == "engine" ? new ModelNeedTable(new Dictionary<string, ModelNeed>()) : null };
            Same(Discover.HowKnown("Unsloth", how is "engine" or "header" ? profile : null, how == "reading"), c[1].GetString()!, "how the fit is known");
        }
        foreach (var c in r.GetProperty("when").EnumerateArray()) Same(ModelsCard.When(c[0].GetString()!, c[1].GetBoolean()), c[2].GetString()!, "now or alone");
    }

    static void Fits(Action<bool, string> check)
    {
        var a = Build("Q4_K_M", 15); var fits = new DiscoverFit(DiscoverPlace.Graphics, a, 131072, 18); var slow = new DiscoverFit(DiscoverPlace.Split, a, null, 30); var big = new DiscoverFit(DiscoverPlace.TooBig, a, null, 90);
        check(fits.Word.Text == "128K context" && slow.Word.Text == "Slower" && big.Word.Text == "Too big" && (big with { Here = "On this computer" }).Word.Text == "Too big" && (slow with { Checking = true }).Word.Text == "Checking…", "a row says how it runs in a word or two");
        check(!fits.Differs(fits with { NeedGiB = 19 }) && fits.Differs(fits with { Room = 65536 }) && fits.Differs(slow) && fits.Differs(fits with { Variant = Build("Q5_K_M", 18) }), "another answer is another build, another context, or that it fits");
        var pc = new DiscoverPc(new PcMemory(24, 64, "Card")); var none = new DiscoverModel { Id = "n/Nova-30B" }; var unread = none with { Unread = true, Missed = true };
        check(Discover.Fit(none, pc).Place == DiscoverPlace.NoBuild && Discover.Fit(unread, pc) is { Place: DiscoverPlace.Unread, Line.Text: "Couldn’t read its builds" }, "builds that couldn't be read aren't builds that don't exist");
        // A file that is here is judged and listed also while nothing on Hugging Face could be read.
        // An older file of a build that has been replaced since, here in parts: it stands for the newer one, in its place.
        HubFile Part(string folder, int n, double gib) => new($"{folder}Nova-30B-UD-IQ1_S-0000{n}-of-00002.gguf", (long)(gib * ModelsPage.GiB), new string('a', 64), true);
        HubVariant parts = new("Nova-30B-UD-IQ1_S (split) + vision", "GGUF", [Part("UD-IQ1_S/", 1, 10), Part("UD-IQ1_S/", 2, 11), new("mmproj-F16.gguf", (long)ModelsPage.GiB, "", true)], "") { Role = AgentRole.Vision };
        var older = new LocalModel("Nova-30B-UD-IQ1_S", @"C:\m\UD-IQ1_S\Nova-30B-UD-IQ1_S-00001-of-00002.gguf", "", "GGUF", "Chat", (long)(20 * ModelsPage.GiB), "");
        var stands = Discover.Runnable(Discover.WithFiles(none with { Build = new("u/N", "", "", false, [Build("Q8_0", 28), parts, Build("Q2_K", 20.5)]) }, [older]).Build);
        check(stands.Select(v => (Discover.BuildName(v), v.WeightBytes / ModelsPage.GiB)).SequenceEqual([("IQ1_S", 20d), ("Q2_K", 20.5), ("Q8_0", 28d)]), "a file here stands for a newer one of the same name, in parts too");
        HubVariant[] alike = [Build("Q4_K_M", 15) with { Files = [new("a/model.gguf", (long)(15 * ModelsPage.GiB), "", true)] }, Build("Q8_0", 28) with { Files = [new("b/model.gguf", (long)(28 * ModelsPage.GiB), "", true)] }];
        check(Discover.WithFiles(none with { Build = new("u/N", "", "", false, alike) }, [older with { Path = @"C:\m\model.gguf" }]).Build!.Variants.Length == 3, "of several builds with one file name none is replaced");
        LocalModel here = new("Nova", @"C:\m\Nova-30B-Q4_K_M.gguf", "", "GGUF", "Chat", (long)(15 * ModelsPage.GiB), ""); var with = Discover.WithFiles(unread, [here]);
        check(with.Build is { Variants: [{ Name: "Nova-30B-Q4_K_M.gguf" }] } && Discover.WithFiles(none with { Build = new("u/N", "", "", false, [Build("Q4_K_M", 15), a with { Name = "Nova-30B-Q8_0.gguf" }]) }, [here]).Build!.Variants.Length == 2 && Discover.WithFiles(none, []).Build == null, "the list has the files here, each once");
        var day = new DiscoverDay(DateTimeOffset.UtcNow, [], [], "", "") { Facts = DiscoverDay.CurrentFacts }; var now = day.At;
        check(!day.Old(now.AddHours(23)) && day.Old(now.AddHours(25)) && (day with { Loose = true }).Old(now.AddHours(2)) && !(day with { Loose = true }).Old(now.AddMinutes(50)) && (day with { Facts = 0 }).Old(now), "a list with something missing is read again after an hour, one from an earlier Mason at once");
    }

    static void Words(Action<bool, string> check)
    {
        check(ModelsCard.BuildInUse("Q4_K_M") == "Q4_K_M is in use" && ModelsCard.SwitchButtons("Q4_K_M", "Q6_K") is [("Switch to Q6_K", true), ("Keep Q4_K_M", false)], "another build of the model in use has a switch and a way back");
        check(ModelsCard.KeepsRunning("Q4_K_M", "Q6_K", true) == "Q4_K_M keeps running until you switch. Mason unloads it first, then loads Q6_K." && ModelsCard.KeepsRunning("Q4_K_M", "Q6_K", false) == "Q4_K_M keeps running until you switch.", "and says what runs until then");
    }

    /// <summary>What other programs hold at the least, learned and used.</summary>
    static void Least(string area, Action<bool, string> check)
    {
        GpuReading Chip(double used, bool shared = false) => new("0", "NVIDIA GeForce RTX 4090", 0, 24576, used, 24576 - used) { Device = "CUDA0", Shared = shared };
        GpuSample Sample(double used, double free = 40, bool shared = false) { var d = Chip(used, shared); return new(DateTimeOffset.Now, [d], [], null, null) { Devices = [d], SystemTotalGiB = 64, SystemFreeGiB = free }; }
        var home = Directory.CreateDirectory(Path.Combine(area, "least")).FullName; var file = Path.Combine(home, LeastUsed.FileName);
        LeastUsed.Learn(home, Sample(700, 52)); check(!File.Exists(file) && LeastUsed.Read(home) is { Devices.Count: 0, SystemGiB: null }, "one reading alone is not learned");
        LeastUsed.Learn(home, Sample(720, 51)); var least = LeastUsed.Read(home); check(least.On(Chip(0)) == 720 && least.SystemGiB == 13 && File.Exists(file), "two readings in a row are: " + least.On(Chip(0)) + " MiB, " + least.SystemGiB + " GB");
        LeastUsed.Learn(home, Sample(9000, 30)); LeastUsed.Learn(home, Sample(9000, 30)); LeastUsed.Learn(home, null); LeastUsed.Learn(home, Sample(0) with { Error = "no reading" });
        check(LeastUsed.Read(home).On(Chip(0)) == 720 && LeastUsed.Read(home).On(Chip(0) with { TotalMiB = 8192 }) == null, "more in use changes nothing, and another card has its own");
        // The other Mason (the terminal) wrote a lower one.
        File.WriteAllText(file, File.ReadAllText(file).Replace("720", "300")); File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5)); check(LeastUsed.Read(home).On(Chip(0)) == 300, "what the terminal learned is used by the app");
        File.WriteAllText(file, "{ broken"); File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(9)); check(LeastUsed.Read(home).Devices.Count == 0, "a broken file is nothing learned");

        var known = new LeastUse(new Dictionary<string, double> { [LeastUse.Key(Chip(0))] = 700 }, 12); var held = new HeldMemory[] { new(10, "CUDA0") };
        var full = Sample(10240 + 8192, 44); var now = ModelsCard.Room(full, held, [])!; var open = ModelsCard.Room(full, held, [], null, known)!;
        check(now.Adapters[0] is { AppsMiB: 8192, FreeMiB: 16384 } && open.Adapters[0] is { AppsMiB: 700, FreeMiB: 23876 } && now.SystemAppsGiB == 20 && open is { SystemAppsGiB: 12, SystemFreeGiB: 52 }, "with nothing else open other apps hold the least they ever did: " + open.Adapters[0].FreeMiB + ", " + open.SystemFreeGiB);
        check(ModelsCard.Room(Sample(500, 58), [], [], null, known) is { Adapters: [{ AppsMiB: 500 }], SystemFreeGiB: 58 }, "and never more than they hold now");
        check(LeastUsed.Gain(now, open) == (7492, 8) && LeastUsed.AppsLine(now, open) == "Other apps are using 8.0 GB of graphics memory.", "it says what other apps use: " + LeastUsed.AppsLine(now, open));
        File.WriteAllText(file, JsonSerializer.Serialize(new { Devices = known.Devices, System = 12.0 })); File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(12));
        check(LeastUsed.Room(home, full, held, []) != null && LeastUsed.Room(home, Sample(900, 51.5), [], []) == null, "less than half a gigabyte is nothing to speak of");
        var inRam = Sample(700, 20); var ramOpen = ModelsCard.Room(inRam, [], [], null, known); check(LeastUsed.AppsLine(ModelsCard.Room(inRam, [], []), ramOpen) == "Other apps are using 44.0 GB of system memory.", "or of system memory when that is where it is");
        check(ModelsCard.FreeLine(now) == "RTX 4090, 16.0 of 24 GB free" && ModelsCard.AppsHold(now) is [("Graphics memory", 8, 24), ("System memory", 20, 64)] && ModelsCard.AppsHold(ModelsCard.Room(Sample(2048, 40, true), [], [])) is [("Shared memory", _, _)], "the memory line and the two bars: " + ModelsCard.FreeLine(now));

        // The pages keep what they show while readings only shiver.
        var shown = Sample(8000, 40); check(GpuTelemetry.Steady(shown, Sample(8200, 40.3)).Adapters[0].UsedMiB == 8000 && GpuTelemetry.Steady(shown, Sample(8300, 40)).Adapters[0].UsedMiB == 8300 && GpuTelemetry.Steady(shown, Sample(8000, 41)).SystemFreeGiB == 41 && GpuTelemetry.Steady(null, shown) == shown, "a reading that moved by less than a quarter of a gigabyte shows the same");
    }

    /// <summary>A stand-in for Hugging Face with three models, where some questions get no answer.</summary>
    sealed class Hub : HttpMessageHandler
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Asked = []; public Func<string, bool> Silent = _ => false;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery); Asked.Enqueue(url); if (Silent(url)) throw new HttpRequestException("the line dropped");
            static string Made(string of) => "\"baseModels\":{\"relation\":\"quantized\",\"models\":[{\"id\":\"n/" + of + "\"}]}"; string sha = new('b', 40), hash = new('a', 64); string[] all = ["Ada", "Bo", "Cy"];
            string? body = null; var one = all.FirstOrDefault(m => url.Contains("/" + m + "?") || url.Contains("/" + m + "/") || url.Contains("n/" + m + "&") || url.Contains("/" + m + "-GGUF"));
            if (url.StartsWith("/api/models?", StringComparison.Ordinal) && one != null) body = "[{\"id\":\"u/" + one + "-GGUF\",\"tags\":[\"gguf\"],\"gguf\":{\"total\":3000000000,\"context_length\":262144,\"architecture\":\"nova\"}}]";
            else if (url.StartsWith("/api/models?", StringComparison.Ordinal)) body = url.Contains("search=") && !url.Contains("search=a") && !url.Contains("search=n/ad") && !url.Contains("search=n%2Fad") ? "[]" : "[" + string.Join(',', all.Select((m, i) => "{\"id\":\"u/" + m + "-GGUF\",\"pipeline_tag\":\"text-generation\",\"tags\":[\"gguf\"],\"trendingScore\":" + (30 - i) + "," + Made(m) + "}")) + "]";
            else if (url.StartsWith("/api/models/w/Ada-Mix-GGUF", StringComparison.Ordinal)) body = url.Contains("/tree/") ? "[{\"type\":\"file\",\"path\":\"Ada-Mix-Q6_K.gguf\",\"size\":3000000000,\"oid\":\"" + sha + "\",\"lfs\":{\"oid\":\"" + hash + "\"}}]" : "{\"id\":\"w/Ada-Mix-GGUF\",\"sha\":\"" + sha + "\",\"tags\":[\"gguf\"]," + Made("Ada") + "}";
            else if (one != null && url.StartsWith("/api/models/n/" + one + "?", StringComparison.Ordinal)) body = "{\"id\":\"n/" + one + "\",\"pipeline_tag\":\"text-generation\",\"tags\":[],\"createdAt\":\"2026-12-10T00:00:00Z\"}";
            else if (one != null && url.StartsWith("/api/models/u/" + one + "-GGUF?", StringComparison.Ordinal)) body = "{\"id\":\"u/" + one + "-GGUF\",\"tags\":[\"gguf\"]," + Made(one) + "}";
            else if (one != null && url == "/api/models/u/" + one + "-GGUF") body = "{\"id\":\"u/" + one + "-GGUF\",\"sha\":\"" + sha + "\",\"tags\":[\"gguf\"]}";
            else if (one != null && url.StartsWith("/api/models/u/" + one + "-GGUF/tree/", StringComparison.Ordinal)) body = "[{\"type\":\"file\",\"path\":\"" + one + "-Q4_K_M.gguf\",\"size\":2000000000,\"oid\":\"" + sha + "\",\"lfs\":{\"oid\":\"" + hash + "\"}}]";
            else if (url == "/api/organizations/n/overview") body = "{\"fullname\":\"Nova Labs\"}";
            return Task.FromResult(new HttpResponseMessage(body == null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body ?? "") });
        }
    }
    static async Task Unread(string area, Action<bool, string> check)
    {
        var web = new Hub(); using var hub = new HubClient(handler: web); string Home(string name) => Directory.CreateDirectory(Path.Combine(area, name)).FullName; var quick = TimeSpan.FromMilliseconds(5);
        // One answer that never comes: the model is there, says so, and is asked for again.
        var home = Home("unread"); web.Silent = u => u.Contains("/Bo-GGUF/tree/"); var reader = new DiscoverReader(hub, home) { Again = quick }; var steps = new List<(int Have, int Of)>();
        var day = await reader.Day(default, (have, of) => { lock (steps) steps.Add((have.Length, of)); });
        check(day.Models.Length == 3 && day.Models.Single(m => m.Id == "n/Bo") is { Unread: true, Missed: true, Build: null } && day.Models.Where(m => m.Id != "n/Bo").All(m => m is { Missed: false, Build.Variants.Length: 1 }) && !day.Loose, "a model whose builds got no answer says so, the others are whole");
        check(web.Asked.Count(u => u.Contains("/Bo-GGUF/tree/")) == 2, "what got no answer is asked for once more");
        check(steps[0] == (0, 3) && steps[^1] == (3, 3) && steps.Select(s => s.Have).SequenceEqual(steps.Select(s => s.Have).Order()), "models arrive one by one, and the page knows how many come");
        int before = web.Asked.Count; var still = await reader.Mend(day, default); check(still.Models.Single(m => m.Id == "n/Bo").Unread && web.Asked.Skip(before).All(u => u.Contains("Bo")), "only that one is read again");
        web.Silent = _ => false; var mended = await reader.Mend(still, default); check(mended.Models.All(m => m is { Missed: false, Build: not null }) && mended.Models.Select(m => m.Id).SequenceEqual(day.Models.Select(m => m.Id)) && new DiscoverReader(hub, home).Saved()!.Models.All(m => !m.Missed), "and is whole once it answers, in its place, and kept");
        before = web.Asked.Count; check(await reader.Mend(mended, default) == mended && web.Asked.Count == before, "with nothing missing nothing is asked");
        // A line that drops once costs a second, not the answer.
        var dropped = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(); web.Silent = u => !u.Contains("/tree/") && dropped.TryAdd(u, true); day = await new DiscoverReader(hub, Home("once")) { Again = quick }.Day(default); check(day.Models.All(m => !m.Missed) && day.Models.Length == 3, "a line that drops once for every question changes nothing");
        // What belongs together couldn't be read: the whole list is read again sooner.
        web.Silent = u => u.StartsWith("/api/models/n/Cy?", StringComparison.Ordinal); day = await new DiscoverReader(hub, Home("loose")) { Again = quick }.Day(default); check(day.Loose || day.Models.Single(m => m.Id.Contains("Cy")).Missed, "a model Hugging Face said nothing of is read again");
        // A search says "none" only of an answer.
        reader = new DiscoverReader(hub, Home("search")) { Again = quick }; web.Silent = u => u.Contains("search="); bool silent = false; try { await reader.Search(Discover.Parse("quasar"), null, default); } catch (IOException) { silent = true; } check(silent, "a search without an answer isn't a search without results");
        web.Silent = _ => false; check((await reader.Search(Discover.Parse("quasar"), null, default)).Length == 0, "and with one it is");
        silent = false; web.Silent = _ => true; try { await reader.Model("n/Ada", default); } catch (IOException) { silent = true; } web.Silent = _ => false; check(silent && await reader.Model("x/Nothing", default) == null && (await reader.Model("n/Ada", default))?.Build != null, "nor is a model that isn't there one that couldn't be read");
        silent = false; web.Silent = u => u.Contains("filter=base_model:finetune"); try { await reader.MadeFrom("n/Ada", "finetune", default); } catch (IOException) { silent = true; } web.Silent = _ => false; check(silent && (await reader.MadeFrom("n/Ada", "finetune", default)).Length > 0, "a list of what was made from a model that didn't come isn't an empty one");
        // Another maker's repository of builds that was asked for: its own list, or that it couldn't be read. Never another repository's.
        web.Silent = u => u.StartsWith("/api/models/w/Ada-Mix-GGUF/tree/", StringComparison.Ordinal); check(await new DiscoverReader(hub, Home("asked")) { Again = quick }.Model("w/Ada-Mix-GGUF", default) is { Id: "n/Ada", Unread: true, Missed: true, Build: null }, "builds that were asked for and couldn't be read say so");
        web.Silent = _ => false; check(await new DiscoverReader(hub, Home("asked-again")) { Again = quick }.Model("w/Ada-Mix-GGUF", default) is { Id: "n/Ada", Unread: false, Build.Id: "w/Ada-Mix-GGUF" }, "and are shown once they answer");
        // An OWNER/NAME typed by hand may be the start of one: it is looked for like any other words, and "none" is only said of that answer.
        reader = new DiscoverReader(hub, Home("begun")) { Again = quick }; check((await reader.Search(Discover.Parse("n/ad"), null, default)).Any(m => m.Id == "n/Ada") && (await reader.Search(Discover.Parse("n/quasar"), null, default)).Length == 0 && (await reader.Search(Discover.Parse("n/Ada"), null, default)) is [{ Id: "n/Ada" }], "the start of an OWNER/NAME finds what begins so");
        string[] beside = ["imatrix.gguf", "imatrix_unsloth.gguf", "imatrix-Q4_K_M.gguf", "Ada-f16.imatrix.gguf", "Ada-imatrix.gguf", "mtp-Ada-Q8_0.gguf", "mmproj-Ada-F16.gguf"], builds = ["Ada-imatrix-Q4_K_M.gguf", "Ada-Q4_K_M-imatrix.gguf", "Ada-imatrix-BF16.gguf", "Ada-Q4_K_M.gguf"];
        check(beside.All(ModelsPage.Companion) && !builds.Any(ModelsPage.Companion), "a build made with an importance matrix is a build, the matrix itself isn't");
        var none = new DiscoverFit(DiscoverPlace.Graphics, null, 8192, 1); check(Discover.LabelOf(none, true) == "Best fit for this computer" && Discover.LabelOf(none with { Place = DiscoverPlace.Split }, true) == "Suggested for this computer" && Discover.LabelOf(none with { Place = DiscoverPlace.TooBig }, true) == "Too big for this computer"
            && Discover.LabelOf(none with { Place = DiscoverPlace.NeedsAccess }, true) == "" && Discover.LabelOf(none, false) == "Your choice", "\"Your choice\" is only said of a build that was chosen");
        // A search with something missing isn't kept for an hour.
        web.Silent = u => u.Contains("/Ada-GGUF/tree/"); home = Home("partly"); var part = await new DiscoverReader(hub, home) { Again = quick }.Search(Discover.Parse("a"), null, default); check(part.Any(m => m.Unread) && !File.Exists(Path.Combine(home, DiscoverReader.SearchFile)), "a search with something missing isn't kept");
    }

    /// <summary>Serves files by name, whole or a part of them.</summary>
    sealed class Files(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<(string File, long Bytes)> Served = []; public Func<string, bool> Never = _ => false;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath); var all = files[name]; if (Never(name)) await Task.Delay(Timeout.Infinite, ct);
            long from = request.Headers.Range?.Ranges.First().From ?? 0, to = Math.Min(all.Length - 1, request.Headers.Range?.Ranges.First().To ?? all.Length - 1); Served.Enqueue((name, to - from + 1));
            return new HttpResponseMessage(request.Headers.Range != null ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new ByteArrayContent(all, (int)from, (int)(to - from + 1)) };
        }
    }
    static async Task Headers(string area, Action<bool, string> check)
    {
        long Size(ModelHeaderChecks.Tensor t) { double n = t.Shape.Aggregate(1d, (a, b) => a * b); return (long)(t.Type == 8 ? n / 32 * 34 : n * 4); }
        // Two builds of one model: the second keeps its middle block in 32 bits, and its name and settings are longer.
        byte[] File_(string name, bool sharp, bool other = false) => ModelHeaderChecks.Gguf([("general.architecture", "llama"), ("general.name", name), ("llama.context_length", 262144u), ("llama.block_count", 3u), ("llama.embedding_length", 256u), ("llama.attention.head_count", 4u)],
            [new(other ? "first.weight" : "token_embd.weight", 8, 256, 4096), new("blk.0.ffn_up.weight", 8, 256, 4096), new("blk.1.ffn_up.weight", sharp ? 0u : 8u, 256, 4096), new("blk.2.ffn_up.weight", 8, 256, 4096), new("output.weight", 8, 256, 4096), new("output_norm.weight", 0, 256)], Size);
        byte[] small = File_("Nova", false), sharp = File_("Nova, a build with a longer name", true), odd = File_("Nova", true, true); double row = 256 * 4096 / 32 * 34, wide = 256 * 4096 * 4;
        var first = GgufHeader.Read(new MemoryStream(small)); var place = first.Place!; check(place is { First: "token_embd.weight" } && place.End > place.Start && first.Tensors!.Card == row * 4 + 1024, "the header says where its list of tensors is");
        var found = GgufHeader.ListIn(sharp, 0, place, sharp.Length); check(found?.Card == row * 3 + wide + 1024 && found.Host == row, "the list of another build is found by its first name: " + found?.Card);
        int cut = (int)place.Start - 20; check(GgufHeader.ListIn(sharp[cut..(int)(place.End + 200)], cut, place, sharp.Length)?.Card == found!.Card, "also in a part of the file");
        check(GgufHeader.ListIn(sharp, 0, place, sharp.Length + 4096) == null && GgufHeader.ListIn(odd, 0, place, odd.Length) == null && GgufHeader.ListIn(sharp[..(int)(place.End - 100)], 0, place, sharp.Length) == null, "a list that doesn't end with the file, has other names or is cut off isn't taken");

        // Stand-ins: as long as the file, empty but for the header, and gone afterwards.
        var home = Directory.CreateDirectory(Path.Combine(area, "headers")).FullName; HubVariant Of(string quant, byte[] bytes, char hash) => new("Nova-" + quant + ".gguf", "GGUF", [new("Nova-" + quant + ".gguf", bytes.Length, new string(hash, 64), true)], "");
        var files = new Files(new() { ["Nova-Q4_K_M.gguf"] = small, ["Nova-Q8_0.gguf"] = sharp, ["Nova-Q6_K.gguf"] = odd }); using var hub = new HubClient(handler: files); HubVariant q4 = Of("Q4_K_M", small, 'a'), q8 = Of("Q8_0", sharp, 'b'), q6 = Of("Q6_K", odd, 'c');
        string folder; using (var copies = FitCheck.Open(home)!)
        {
            var header = await hub.Header("u/Nova-GGUF", new string('0', 40), q4, default, copies); folder = Path.GetDirectoryName(copies.Model)!;
            var stand = File.ReadAllBytes(copies.Model); check(header.Copied && stand.Length == small.Length && stand.AsSpan(0, (int)place.End).SequenceEqual(small.AsSpan(0, (int)place.End)), "a stand-in has the header and the length of the file");
            check(copies.Add("Big.gguf", 80L << 30) is { } part && Finish(part) && new FileInfo(Path.Combine(folder, "Big.gguf")).Length == 80L << 30 && new DriveInfo(folder).AvailableFreeSpace > 0, "and 80 GB of it take no room");
            static bool Finish(FitCheck.Part p) { p.Write(new byte[64]); p.Finish(); p.Dispose(); return p.Whole; }
        }
        check(!Directory.Exists(folder), "it is deleted after the question");
        var left = Directory.CreateDirectory(Path.Combine(home, FitCheck.FolderName, "left")).FullName; Directory.SetLastWriteTimeUtc(left, DateTime.UtcNow.AddHours(-2)); var fresh = Path.Combine(area, "elsewhere", FitCheck.FolderName); Directory.CreateDirectory(Path.Combine(fresh, "new")); Directory.CreateDirectory(Path.Combine(fresh, "old")); Directory.SetLastWriteTimeUtc(Path.Combine(fresh, "old"), DateTime.UtcNow.AddHours(-2));
        FitCheck.Open(Path.GetDirectoryName(fresh)!)!.Dispose(); check(!Directory.Exists(Path.Combine(fresh, "old")) && Directory.Exists(Path.Combine(fresh, "new")), "what a stopped Mason left goes, what another one uses stays");

        // The reader: the header once, then each build's own list, kept also when nobody waits any more.
        var model = new DiscoverModel { Id = "n/Nova", Architecture = "llama", Parameters = 5_000_000, Context = 262144, Build = new("u/Nova-GGUF", new string('0', 40), "", false, [q4, q8, q6]) };
        using var line = new HubClient(handler: files); var reader = new DiscoverReader(line, home); check(reader.Known(model, q8) == null && !reader.Checking(model), "nothing is known before");
        files.Served.Clear(); int told = 0; await reader.Learn([model, model with { Id = "n/Nova-Tuned" }], 9, () => told++, default, m => [q8]);
        check(reader.Known(model, q4) is { } low && low.WeightBytes == row * 4 + 1024 && reader.Known(model, q8) is { } high && high.WeightBytes == row * 3 + wide + 1024 && reader.Known(model with { Id = "n/Other-Tune" }, q8) != null, "a build weighs what its own list says, for every model of its shape");
        check(files.Served.Count(s => s.File == "Nova-Q4_K_M.gguf") == 1 && files.Served.Where(s => s.File == "Nova-Q8_0.gguf").Sum(s => s.Bytes) < 64 * 1024 && told > 0 && !reader.Checking(model), "from one header and one small part: " + string.Join(", ", files.Served));
        files.Served.Clear(); await new DiscoverReader(hub, home).Learn([model], 9, null, default, m => [q8]); check(files.Served.IsEmpty && new DiscoverReader(hub, home).Known(model, q8)!.WeightBytes == row * 3 + wide + 1024, "which the next start still knows");
        await reader.Learn([model], 9, null, default, m => [q6]); var estimate = reader.Known(model, q6)!.WeightBytes; files.Served.Clear(); await reader.Learn([model], 9, null, default, m => [q6]);
        check(Math.Abs(estimate - (row * 4 + 1024) * (odd.Length - row) / (small.Length - row)) < 4096 && files.Served.IsEmpty, "a build without the same names follows its size, and isn't read again: " + estimate);
        // Waiting ends while the second header is still on its way: the first one stays known.
        var slow = model with { Id = "n/Slow", Parameters = 6_000_000, Build = new("u/Slow-GGUF", new string('1', 40), "", false, [q6]) }; files.Never = f => f == "Nova-Q6_K.gguf"; var cancelled = Directory.CreateDirectory(Path.Combine(area, "cancelled")).FullName;
        reader = new DiscoverReader(hub, cancelled); using (var stop = new CancellationTokenSource())
        {
            var learning = reader.Learn([model, slow], 9, () => { if (reader.Known(model, q4) != null) stop.Cancel(); }, stop.Token); check(reader.Checking(slow), "what is being read says so");
            bool ended = false; try { await learning.WaitAsync(TimeSpan.FromSeconds(20)); } catch (OperationCanceledException) { ended = true; }
            check(ended && new DiscoverReader(hub, cancelled).Known(model, q4) != null && !reader.Checking(slow), "what was read is kept when waiting ends");
        }
        // The engine's own figures, for the build it was asked about and moved by the weights of another.
        var exact = Directory.CreateDirectory(Path.Combine(area, "exact")).FullName; File.Copy(Path.Combine(home, DiscoverReader.ShapesFile), Path.Combine(exact, DiscoverReader.ShapesFile));
        var name = ModelNeeds.HubKey("llama|5000000|262144", small.Length, "CUDA0"); File.WriteAllText(Path.Combine(exact, ModelNeeds.FileName), JsonSerializer.Serialize(new Dictionary<string, object> { [name] = new { At = DateTimeOffset.UtcNow, Figures = new Dictionary<string, object> { ["f16|16384"] = new { Model = 5.0, Context = 100.0, Compute = 50.0, Host = 7.0 }, ["f16|262144"] = new { Model = 5.0, Context = 1600.0, Compute = 80.0, Host = 7.0 } } } }));
        reader = new DiscoverReader(hub, exact) { Engine = new(@"C:\engine\llama-server.exe", "CUDA0", false) }; var own = reader.Known(model, q4)?.Exact?.At("f16", false, 16384); var moved = reader.Known(model, q8)?.Exact?.At("f16", false, 16384);
        check(own is { Model: 5, Context: 100 } && moved is { Context: 100, Compute: 50 } && Math.Abs(moved.Value().Model - (5 + (wide - row) / MiB)) < .001 && (reader.Engine = null) == null && reader.Known(model, q4)!.Exact == null, "the engine's figures, moved by what another build weighs more: " + moved?.Model);
    }
    static ModelNeed Value(this ModelNeed? need) => need!;
}
