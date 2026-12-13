using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>
/// docs/design/models-page.md on Windows, without a window: pick sizing and ranked picks, fit sentences, the
/// Library's job filters and counts, the Discover best fit, the coding test's record in model-records.json (read and
/// write, same JSON shape on every platform) and the test's score from a recorded run. Nothing reaches the network.
/// </summary>
internal static class ModelsPageChecks
{
    static HubVariant Gguf(string name, double gib, bool projector = false)
    {
        var files = new List<HubFile> { new(name + ".gguf", (long)(gib * ModelsPage.GiB), new string('a', 64), true) };
        if (projector) files.Add(new("mmproj-F16.gguf", 858L << 20, new string('b', 64), true));
        return new(name + (projector ? " + vision" : ""), "GGUF", files.ToArray(), "") { Role = projector ? AgentRole.Vision : AgentRole.Implementer };
    }
    static LocalModel Local(string file, string task = "Chat", AgentRole? role = null, long bytes = 4L << 30) =>
        new(Path.GetFileNameWithoutExtension(file), Path.Combine(@"C:\models", file), "test", "GGUF", task, bytes, "") { Role = role ?? (task == "Chat" ? AgentRole.Implementer : task == "Embeddings" ? AgentRole.CodeSearch : AgentRole.NotUsed) };

    internal static void Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "models-page"); Directory.CreateDirectory(area);

        // ---- new-session suggestions name a real file (same rules and words as Linux starter_suggestions) ----------
        var starters = Path.Combine(area, "starters-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(starters);
        File.WriteAllText(Path.Combine(starters, "calc.py"), "def add(a, b): return a + b\n");
        check(Mason.Code.CodeStarters.For(starters).SequenceEqual(["Explain this project", "Find bugs in calc.py", "Add tests for calc.py"]), "starters: the first source file is named");
        File.WriteAllText(Path.Combine(starters, "app.py"), "print('hi')\n");
        check(Mason.Code.CodeStarters.For(starters)[1] == "Find bugs in app.py", "starters: a usual entry file wins");
        File.WriteAllText(Path.Combine(starters, "index.html"), "<h1>Hi</h1>\n");
        check(Mason.Code.CodeStarters.For(starters).SequenceEqual(["Explain this project", "Find bugs in index.html", "Add a dark mode"]), "starters: a site gets the dark mode suggestion");
        var empty = Path.Combine(starters, "empty"); Directory.CreateDirectory(empty);
        check(Mason.Code.CodeStarters.For(empty).SequenceEqual(["Explain this project", "Find likely bugs", "Add tests for the main code"]), "starters: an empty project gets the general three");

        // ---- sizing -----------------------------------------------------------------------------------------------
        var pc = new PcMemory(23.9, 63.4, "NVIDIA GeForce RTX 5090 Laptop GPU", "cuda");
        check(Math.Abs(pc.UsableGiB!.Value - 22.466) < .01, "graphics memory models can use is the total less a 6% reserve (about 22.5 GB of 23.9)");
        check(ModelsPage.NeededGiB(15L << 30, 16384) > 15 && ModelsPage.NeededGiB(15L << 30, 32768) > ModelsPage.NeededGiB(15L << 30, 16384), "a file's estimate includes its context and grows with it");
        check(ModelsPage.Fit((long)(9.1 * ModelsPage.GiB), pc) == PcFitKind.OnGraphicsCard, "a 9.1 GB file is all on a 24 GB graphics card");
        check(ModelsPage.Fit((long)(19.4 * ModelsPage.GiB), pc) == PcFitKind.JustFits, "a 19.4 GB file just fits at 16k on a 24 GB card");
        check(ModelsPage.Fit((long)(28.9 * ModelsPage.GiB), pc) == PcFitKind.GraphicsAndMemory, "a 28.9 GB file needs graphics + memory");
        check(ModelsPage.Fit((long)(70.1 * ModelsPage.GiB), pc) == PcFitKind.TooLarge, "a 70 GB file is too large for 24 GB + 63 GB");
        check(ModelsPage.Fit(35L << 20, pc) == PcFitKind.Tiny, "a 35 MB code-search file is tiny");
        check(ModelsPage.Fit((long)(9.1 * ModelsPage.GiB), new PcMemory(null, 32)) == PcFitKind.GraphicsAndMemory && ModelsPage.FitCell(PcFitKind.GraphicsAndMemory, gpu: false) == "◐ System memory", "with no graphics card reading nothing is said to be on the graphics card");
        var room = ModelsPage.Room(t => ModelsPage.NeededGiB((long)(9.1 * ModelsPage.GiB), t), pc.UsableGiB);
        check(room >= 65536, "a 9.1 GB file has room for 64k tokens or more on a 24 GB card (" + room + ")");
        check(ModelsPage.Room(t => ModelsPage.NeededGiB((long)(9.1 * ModelsPage.GiB), t), pc.UsableGiB, max: 32768) == 32768, "room never passes the model's own maximum");
        check(ModelsPage.Room(t => 5, null) == null, "no graphics card, no room line");
        // A local file's profile is used when Mason read it.
        var profile = new ModelMemoryProfile(19.8 * ModelsPage.GiB, 20_000, 300 << 20, 262144, "test");
        check(ModelsPage.NeededGiB(profile, 16384) is { } local && local > 19.8 * 1.12 && ModelsPage.NeededGiB(null, 16384) == null, "a local estimate uses the model's own cache size, and none without metadata");

        // ---- fit sentences ----------------------------------------------------------------------------------------
        check(ModelsPage.FitSentence(PcFitKind.OnGraphicsCard, 65536) == "All on the graphics card, room for 64k tokens", "fit sentence: all on the graphics card with room");
        check(ModelsPage.FitSentence(PcFitKind.JustFits, 16384) == "Just fits · keep the context near 16k", "fit sentence: just fits");
        check(ModelsPage.FitSentence(PcFitKind.TooLarge, null) == "Too large for this PC", "fit sentence: too large");
        check(ModelsPage.FileFit(PcFitKind.OnGraphicsCard, 16384, 131.4) == "● All on the graphics card · 16k context · about 131 tok/s", "Discover file fit with a measured speed says about");
        check(ModelsPage.FileFit(PcFitKind.GraphicsAndMemory, null, null) == "◐ Graphics + memory", "no measured speed, no speed");
        check(ModelsPage.SimilarSpeed(15L << 30, [(19L << 30, 130), (16L << 30, 90)]) == 90 && ModelsPage.SimilarSpeed(4L << 30, [(19L << 30, 130)]) == null, "a speed is borrowed only from a measured file of about the same size");
        check(ModelsPage.FitCell(PcFitKind.JustFits) == "◐ Just fits" && ModelsPage.FitCell(PcFitKind.TooLarge) == "● Too large for this PC", "Library Fits column words");
        // One set of fit words: the Library column, the In use / Picks sentence and Discover rows start the same for every fit.
        foreach (var kind in new[] { PcFitKind.OnGraphicsCard, PcFitKind.JustFits, PcFitKind.GraphicsAndMemory, PcFitKind.TooLarge })
            check(ModelsPage.FitCell(kind)[2..] == ModelsPage.FitWords(kind) && ModelsPage.FitSentence(kind, 32768).StartsWith(ModelsPage.FitWords(kind), StringComparison.Ordinal)
                && ModelsPage.FileFit(kind, 32768, null)[2..].StartsWith(ModelsPage.FitWords(kind), StringComparison.Ordinal), "the same fit words everywhere: " + kind);

        // ---- picks ------------------------------------------------------------------------------------------------
        var repo = new[] { Gguf("Q2_K", 12), Gguf("Q3_K_XL", 15.3), Gguf("Q4_K_XL", 21.6), Gguf("Q6_K", 28.9), Gguf("BF16", 70.1) };
        check(ModelsPage.BestFit(repo, pc)?.Name == "Q4_K_XL" || ModelsPage.BestFit(repo, pc)?.Name == "Q3_K_XL", "the largest quant that fits with 16k is picked");
        check(ModelsPage.BestFit(repo, pc)?.Name == "Q3_K_XL", "BEST FIT is the largest that fits all on the graphics card at 16k");
        check(ModelsPage.BestFit([Gguf("Q8_0", 40)], pc) == null, "a repository with nothing that fits has no pick");

        // ---- Discover's file table: every quant, no prediction heads or projectors as rows ------------------------
        // The shape of unsloth/Qwen3.8-27B-GGUF as Hugging Face's tree API lists it (2026-12-07): quants at the top,
        // BF16 split in a folder, a prediction head in MTP/, two projectors and an importance matrix.
        (string Path, long Size)[] tree = [("BF16/Qwen3.8-27B-BF16-00001-of-00002.gguf", 49986159616), ("BF16/Qwen3.8-27B-BF16-00002-of-00002.gguf", 4671576000),
            ("MTP/mtp-Qwen3.8-27B-Q4_0.gguf", 1369590656), ("Qwen3.8-27B-Q4_0.gguf", 16056478688), ("Qwen3.8-27B-Q4_1.gguf", 17540705248), ("Qwen3.8-27B-Q8_0.gguf", 29047086048),
            ("Qwen3.8-27B-UD-IQ1_M.gguf", 6729166848), ("Qwen3.8-27B-UD-IQ1_S.gguf", 6192222208), ("Qwen3.8-27B-UD-IQ2_S.gguf", 8422719488), ("Qwen3.8-27B-UD-IQ2_XS.gguf", 7625883648),
            ("Qwen3.8-27B-UD-IQ2_XXS.gguf", 7206043648), ("Qwen3.8-27B-UD-IQ3_S.gguf", 12040883104), ("Qwen3.8-27B-UD-IQ3_XXS.gguf", 10934860704), ("Qwen3.8-27B-UD-IQ4_XS.gguf", 14352911264),
            ("Qwen3.8-27B-UD-Q2_K_XL.gguf", 9948666784), ("Qwen3.8-27B-UD-Q3_K_XL.gguf", 13146393504), ("Qwen3.8-27B-UD-Q4_K_M.gguf", 16564259744), ("Qwen3.8-27B-UD-Q4_K_S.gguf", 15358213024),
            ("Qwen3.8-27B-UD-Q4_K_XL.gguf", 17659407264), ("Qwen3.8-27B-UD-Q5_K_M.gguf", 19870878624), ("Qwen3.8-27B-UD-Q5_K_S.gguf", 18764794784), ("Qwen3.8-27B-UD-Q5_K_XL.gguf", 20976962464),
            ("Qwen3.8-27B-UD-Q6_K.gguf", 21980441504), ("Qwen3.8-27B-UD-Q6_K_L.gguf", 24181549984), ("Qwen3.8-27B-UD-Q6_K_M.gguf", 23087180704), ("Qwen3.8-27B-UD-Q6_K_XL.gguf", 25299061664),
            ("Qwen3.8-27B-UD-Q8_K_L.gguf", 28045695904), ("Qwen3.8-27B-UD-Q8_K_XL.gguf", 31457991680), ("README.md", 6945), ("config.json", 3760), ("imatrix_unsloth.gguf", 13642656),
            ("mmproj-BF16.gguf", 931146432), ("mmproj-F16.gguf", 927607488)];
        var qwen = HubClient.Variants(tree.Select(f => new HubFile(f.Path, f.Size, new string('c', 64), true)));
        var plainRows = ModelsPage.DiscoverRows(qwen, reader: false);
        var labels = plainRows.Select(r => r.Label).ToArray();
        check(plainRows.Length == 26, $"every quant of the repository is a row, the BF16 split as one ({plainRows.Length} rows: {string.Join(" ", labels)})");
        check(labels.Contains("Q4_K_M") && labels.Contains("Q4_K_XL") && labels.Contains("Q6_K_XL") && labels.Contains("Q8_K_XL") && labels.Contains("IQ2_XXS") && labels.Contains("BF16") && labels.Distinct().Count() == labels.Length,
            "rows are labelled by their quant, Q4_K_XL and BF16 included, none twice");
        check(plainRows.All(r => !r.Variant.Files.Any(f => Path.GetFileName(f.Path).StartsWith("mtp-") || f.Path.Contains("mmproj") || f.Path.Contains("imatrix"))),
            "no row is a prediction head, a projector or an importance matrix, and without the reader no row carries a projector");
        check(plainRows.Single(r => r.Label == "BF16").Variant.Files.Length == 2 && plainRows.Single(r => r.Label == "BF16").Variant.Bytes == 49986159616 + 4671576000, "the BF16 split is one row of both parts");
        var readerRows = ModelsPage.DiscoverRows(qwen, reader: true);
        check(readerRows.Length == 26 && readerRows.All(r => r.Variant.Files.Count(f => f.Path == "mmproj-F16.gguf") == 1), "with the picture reader every row (the BF16 folder too) carries the F16 projector");
        check(ModelsPage.ReaderSize(qwen) == 927607488, "the picture-reader box shows the projector's size");
        check(ModelsPage.BestFit(plainRows.Select(r => r.Variant), pc) is { } bestQwen && bestQwen.Bytes > 15L << 30 && !bestQwen.Files[0].Path.Contains("mtp-"), "BEST FIT is a real quant, never the 1.3 GB prediction head");
        var twin = ModelsPage.DiscoverRows(HubClient.Variants([new HubFile("M-Q4_K_M.gguf", 10, new string('c', 64), true), new HubFile("M-UD-Q4_K_M.gguf", 11, new string('c', 64), true)]), false);
        check(twin.Select(r => r.Label).OrderBy(l => l).SequenceEqual(["Q4_K_M", "UD-Q4_K_M"]), "two files with the same quant keep the UD- prefix to tell them apart");

        // ---- the Downloads button and the file table's queue cell ---------------------------------------------------
        var shownAt = DateTimeOffset.UtcNow;
        ModelDownload Job(string state, DateTimeOffset? completed = null) => new() { Repository = "unsloth/Qwen3.8-27B-GGUF", Variant = "Qwen3.8-27B-UD-Q4_K_XL.gguf", State = state, Completed = completed, Files = [new("Qwen3.8-27B-UD-Q4_K_XL.gguf", 100, new string('c', 64), true)], Received = 42 };
        check(ModelsPage.DownloadsShown([Job("Cancelled"), Job("Ready in library", shownAt.AddMinutes(-5))], shownAt).Length == 0, "the Downloads button hides with nothing waiting (cancelled, or finished over a minute ago)");
        check(ModelsPage.DownloadsLabel(ModelsPage.DownloadsShown([Job("Ready in library", shownAt.AddSeconds(-20))], shownAt)) == "Ready · Qwen3.8-27B-GGUF", "a download that just finished says Ready for a minute");
        check(ModelsPage.DownloadsLabel([Job("Paused"), Job("Paused"), Job("Needs attention")]) == "Downloads · 1 needs attention" && ModelsPage.DownloadsLabel([Job("Needs attention"), Job("Needs attention"), Job("Paused")]) == "Downloads · 2 need attention"
            && ModelsPage.DownloadsLabel([Job("Paused")]) == "Downloads · 1 paused" && ModelsPage.DownloadsLabel([Job("Paused"), Job("Paused"), Job("Ready in library", shownAt)]) == "Downloads · 2 paused",
            "the Downloads button's words when nothing runs: needs attention before paused before Ready, singular and plural");
        check(ModelsPage.DownloadsLabel([Job("Downloading"), Job("Paused")]) == null, "while one runs the button is the progress chip");
        check(ModelsPage.QueueCell(Job("Downloading")) == "Downloading · 42%" && ModelsPage.QueueCell(Job("Paused")) == "Paused" && ModelsPage.QueueCell(Job("Needs attention")) == "Needs attention"
            && ModelsPage.QueueCell(Job("Ready in library")) == null && ModelsPage.QueueCell(null) == null, "Discover's On this PC cell shows a queued file's state");
        var head = Gguf("BF16", 4.1); head = head with { Files = [head.Files[0] with { Path = "mtp-Model-BF16.gguf" }] };
        check(ModelsPage.BestFit([head, Gguf("Q3_K_M", 12)], pc)?.Name == "Q3_K_M", "a multi-token prediction head (mtp-) is never a pick");
        check(ModelsPage.BestFit([Gguf("UD-IQ1_S", 10), Gguf("IQ2_XXS", 11), Gguf("Q2_K", 12), Gguf("Q3_K_S", 13)], pc) == null, "a model that only fits at IQ1, IQ2, Q2 or Q3_K_S is left out");
        check(new[] { "Q3_K_M", "UD-Q3_K_XL", "IQ3_M", "Q4_K_M", "IQ4_XS", "Q8_0", "BF16" }.All(n => !ModelsPage.BelowPickFloor(Gguf(n, 1))) &&
              new[] { "IQ3_XXS", "IQ3_XS", "IQ3_S", "TQ1_0", "Q2_K_L" }.All(n => ModelsPage.BelowPickFloor(Gguf(n, 1))), "the pick floor is Q3_K_M / IQ3_M");
        var declared = new ModelDeclaration { ToolCalls = true, Thinks = true };
        var options = new[]
        {
            ModelsPage.Option("unsloth/Flash-GGUF", Gguf("Q4_K_M", 9.1), pc, new ModelDeclaration { ToolCalls = true }),
            ModelsPage.Option("unsloth/Qwen4-35B-A3B-GGUF", Gguf("UD-Q3_K_XL", 15.3), pc, declared),
            ModelsPage.Option("unsloth/Qwen3.8-27B-GGUF", Gguf("Q5_K_M", 19.4), pc, declared),
            ModelsPage.Option("someone/NoTools-GGUF", Gguf("Q4_K_M", 12), pc, new ModelDeclaration { ToolCalls = false }),
        };
        var ranked = ModelsPage.Choose(options);
        check(ranked.Length == 4 && !ranked.Last().ToolCalls, "models without tools follow tool-capable models");
        check(options[1].Name == "Qwen4-35B-A3B" && options[1].Publisher == "unsloth", "a pick's name drops -GGUF");
        check(ModelsPage.Declares(true, true) == "Declares tool calls · thinking", "pick checklist line");
        check(ModelsPage.Choose([]).Length == 0, "no options, no picks");
        var low = new PcMemory(3.3, 8);
        var tiny = ModelsPage.Option("a/Tiny", Gguf("Q8_0", .135), low, new ModelDeclaration { TrainContext = 8192 });
        var shortTask = ModelsPage.Option("b/Short", Gguf("Q4_K_M", 1.9), low, new ModelDeclaration { ToolCalls = true });
        check(tiny.Room == 8192 && shortTask.Room == 4096 && ModelsPage.Choose([tiny, shortTask]).Length == 2, "short contexts and sub-512 MB chat files are eligible");
        check(ModelsPage.BestFit([tiny.Variant], new PcMemory(null, 8)) != null && ModelsPage.BestFit([tiny.Variant], new PcMemory(.8, 8)) == null, "CPU fallback respects budget and a busy GPU never overcommits");
        check(ModelsPage.BestFit([Gguf("F16", 1.9), Gguf("Q8_0", .996), Gguf("Q4_K_M", .75)], low)?.Name == "Q8_0", "Gemma 1B fits at 16k");
        var middle = new[]
        {
            ModelsPage.Option("a/Small-GGUF", Gguf("Q4_K_M", 4), pc, declared) with { Downloads = 10 },
            ModelsPage.Option("a/MidLess-GGUF", Gguf("Q4_K_M", 12), pc, declared) with { Downloads = 500 },
            ModelsPage.Option("a/MidMore-GGUF", Gguf("Q4_K_M", 14), pc, declared) with { Downloads = 900 },
            ModelsPage.Option("a/Large-GGUF", Gguf("Q4_K_M", 19.4), pc, declared) with { Downloads = 5 },
        };
        check(ModelsPage.Choose(middle)[0].Name == "MidMore", "popular models first");
        middle[1] = middle[1] with { OwnRecord = true };
        check(ModelsPage.Choose(middle)[0].Name == "MidLess", "the user's own family record moves a pick up");
        check(ModelsPage.Choose(middle.Take(1)).Length == 1 && ModelsPage.Choose([middle[0], middle[3]]).Length == 2, "one or two matches only");
        HubModel Hub(string id, long downloads, string updated, bool? tools) => new(id, "text-generation", ["gguf"], downloads, updated) { Declared = new ModelDeclaration { ToolCalls = tools } };
        var hubs = Enumerable.Range(0, 35).Select(i => Hub("unsloth/M" + i + "-GGUF", 1000 - i, "2026-10-01T00:00:00Z", i % 2 == 0)).Append(Hub("unsloth/Old-GGUF", 99999, "2025-06-01T00:00:00Z", true)).ToArray();
        var candidates = ModelsPage.PickCandidates(hubs.Append(Hub("p/Tiny", 1, "", null) with { Parameters = 135000000, HasChatTemplate = true })
            .Append(Hub("p/Gated", 999999, "", true) with { Gated = true }).Append(Hub("p/GLM-OCR", 999999, "", true)));
        check(candidates.Length == 30 && candidates.Any(c => c.Id == "p/Tiny") && candidates.Any(c => c.Id == "unsloth/Old-GGUF")
            && !candidates.Any(c => c.Id == "p/Gated" || c.Id == "p/GLM-OCR"), "popular small and stable chat models stay eligible");
        check(ModelsPage.PickQuery("bartowski") == "https://huggingface.co/api/models?author=bartowski&filter=gguf&sort=downloads&direction=-1&limit=100" && ModelsPage.PickPublishers.SequenceEqual(["ggml-org", "unsloth", "bartowski", "Qwen", "lmstudio-community"]), "picks are read live from the five publishers, never a hand-kept list");
        var vision = Gguf("Q4_K_M", 9, projector: true);
        check(ModelsPage.Option("x/y-GGUF", vision, pc, declared).PictureReader, "a bundled projector is a picture reader");

        // ---- library jobs and counts ------------------------------------------------------------------------------
        var images = new ModelDeclaration { ToolCalls = true, Vision = true };
        var jobs = new[]
        {
            ModelsPage.Job(Local("Qwen4-35B-A3B-UD-IQ1_S.gguf"), new ModelDeclaration { ToolCalls = true }, null),
            ModelsPage.Job(Local("Inkling-2-Mini-IQ4_NL.gguf"), images, null),
            ModelsPage.Job(Local("Qwen4-Next-80B-A3B-Q2_K.gguf"), null, null),
            ModelsPage.Job(Local("LFM3-Omni-2B-BF16.gguf"), new ModelDeclaration { Vision = true, ToolCalls = false }, null),
            ModelsPage.Job(Local("bge-small-en-v1.5-Q8_0.gguf", "Embeddings"), null, null),
            ModelsPage.Job(Local("OCRia-1-Q8_0.gguf"), new ModelDeclaration { Vision = true }, "OCR"),
            ModelsPage.Job(Local("mmproj-F16.gguf", "Projector", AgentRole.Projector), null, null),
        };
        check(jobs.SequenceEqual([ModelJob.WritesCode, ModelJob.CodeAndPages, ModelJob.WritesCode, ModelJob.LooksAtPages, ModelJob.SearchesCode, ModelJob.NotForMason, ModelJob.Companion]), "each model's job: " + string.Join(", ", jobs));
        var counts = ModelsPage.Counts(jobs);
        check(counts.SequenceEqual([6, 3, 2, 1, 1]), "filter counts All 6, Writes code 3, Looks at pages 2, Searches code 1, Not for Mason 1 (" + string.Join(",", counts) + ")");
        check(ModelsPage.FilterLabel(1, 3) == "Writes code 3" && !ModelsPage.InFilter(ModelJob.Companion, 0), "companion files are never rows; labels carry counts");
        check(ModelsPage.JobLabel(ModelJob.CodeAndPages) == "Code and pages", "a coding model that reads pictures does code and pages");
        check(ModelsPage.Name(Local("Qwen4-35B-A3B-UD-IQ1_S.gguf")) == "Qwen4-35B-A3B" && ModelsPage.Name(Local("bge-small-en-v1.5-Q8_0.gguf")) == "bge-small-en-v1.5", "a model's name drops its quantization");
        check(ModelsPage.Size(35L << 20) == "35 MB" && ModelsPage.Size((long)(19.8 * ModelsPage.GiB)) == "19.8 GB", "sizes read as the boards show them");

        // ---- records and words ------------------------------------------------------------------------------------
        var record = new ModelRecord(); record.Jobs.Coding.Runs = 3; record.Jobs.Coding.Completed = 1;
        check(ModelsPage.Runs(record) == ("1 of 3 finished", true) && ModelsPage.Runs(null) == ("not used yet", false), "your runs: red when under half finished");
        record.Tools["edit"] = new() { Ok = 6, Failed = 4 }; record.Contexts["32768"] = new() { Runs = 2, PeakPromptTokens = 31000 };
        var can = ModelsPage.CanDo(new ModelDeclaration { ToolCalls = true, Thinks = true }, record, 1048576, pictureReader: false);
        check(can[0] == ("Calls tools", "declared", "proven · 3 runs", true) && can[1].Proven == "1 of 3" && !can[1].Good && can[2].Declared == "1M declared" && can[2].Proven == "proven to 32k" && can[4].Proven == "Pick a helper",
            "what it can do: " + string.Join(" | ", can.Select(c => c.Ability + "=" + c.Declared + "/" + c.Proven)));
        check(ModelsPage.StateLine(ModelJob.WritesCode, .42) == "WRITES CODE · READY · ANSWERED IN 0.4 S", "the loaded model's state line");
        check(ModelsPage.MemoryLine(21.1, 23.9) == ("21.1 of 23.9 GB", "2.8 GB to spare", false) && ModelsPage.MemoryLine(25, 23.9).Spills, "memory line spare or spill");
        var now = DateTimeOffset.UtcNow;
        check(ModelsPage.LibraryLine(6, (long)(45.1 * ModelsPage.GiB), 2, now.AddMinutes(-1), 0, now) == ("6 models on this PC", "45.1 GB · found in 2 places · checked 1 min ago, nothing new"), "the Library line");

        // ---- the coding test: fixture, record, score --------------------------------------------------------------
        var copy = ModelCodingTest.Prepare(area);
        check(ModelCodingTest.Files.All(f => File.Exists(Path.Combine(copy, f))) && !File.Exists(Path.Combine(copy, "README.md")), "the fixture is copied without its README");
        check(ModelCodingTest.Request.Contains("Clear done") && File.ReadAllText(Path.Combine(copy, "app.js")).Contains("chores.length + \" left\""), "the copy is the fixture with its bugs");
        check(!File.Exists(Path.Combine(copy, "mason.acceptance.json")), "the scenarios the test is scored by are not in the copy the model works in");
        var scenarios = ModelTestScorer.Parse(ModelCodingTest.Read("mason.acceptance.json"));
        check(scenarios.Select(s => s.Id).SequenceEqual(["count", "clear", "add", "empty"]), "the four scenarios are the score");

        if (OperatingSystem.IsWindows() && (Environment.GetEnvironmentVariable("MASON_TEST_BROWSER") == "1" ||
            File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"))))
        {
            var script = Path.Combine(copy, "app.js");
            var source = File.ReadAllText(script);
            void Expect(string js, params string[] failures)
            {
                File.WriteAllText(script, js);
                var failed = new List<string>();
                int pass = ModelTestScorer.Passing(copy, scenarios, default, failed).GetAwaiter().GetResult();
                check(pass == 4 - failures.Length && failed.SequenceEqual(failures), $"browser score {pass}/4 · failed {string.Join(", ", failed)}");
            }
            var solution = source + "\n" + ModelCodingTest.Read("repair.js");
            try
            {
                Expect(source, "count", "clear", "add", "empty");
                Expect(solution);
                Expect(solution.Replace("if (chores[i].done)", "if (i > 0)"), "clear", "empty");
                Expect(solution.Replace("chores.push({ text, done: false })", "void 0"), "add", "empty");
                Expect("""
                    document.querySelector("#list").innerHTML = "<li>Feed the cat</li>";
                    document.querySelector("#left").textContent = "1 left";
                    document.querySelector("footer").insertAdjacentHTML("beforeend", "<button id=clear>Clear done</button>");
                    document.querySelector("#add").onclick = e => { e.preventDefault(); document.querySelector("#left").textContent = "2 left"; };
                    document.querySelector("#empty").outerHTML = "<p id=empty>Nothing to do</p>";
                    """, "count", "clear", "add", "empty");
            }
            finally { File.WriteAllText(script, source); }
        }

        var data = Path.Combine(area, "data"); Directory.CreateDirectory(data);
        var first = ModelRecords.RecordTest(data, "qwen4.gguf", "Qwen4", new TestRecord { Finished = true, Seconds = 190.04, ToolsRight = 21, ToolsFixed = 1, Passing = 4, TokensPerSecond = 131.26, At = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) });
        var second = ModelRecords.RecordTest(data, "qwen4.gguf", "Qwen4", new TestRecord { Revision = 2, FailedScenarios = ["clear", "add", "empty"], Finished = false, Seconds = 300, ToolsRight = 6, ToolsWrong = 4, Passing = 1, At = DateTimeOffset.UtcNow });
        check(first.Jobs.Test!.Runs == 1 && second.Jobs.Test!.Runs == 2 && !second.Jobs.Test.Finished && second.Jobs.Test.Passing == 1, "each test run counts and the latest result is kept");
        using (var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, ModelRecords.FileName))))
        {
            var test = json.RootElement.GetProperty("models").GetProperty("qwen4.gguf").GetProperty("jobs").GetProperty("test");
            check(ModelRecords.Find(data, "qwen4.gguf")?.Jobs.Test is { NeedsRetest: false, FailedScenarios: ["clear", "add", "empty"] }, "test revision and failed scenarios survive storage");
            string[] keys = ["revision", "failedScenarios", "runs", "finished", "seconds", "toolsRight", "toolsWrong", "toolsFixed", "passing", "of", "tokensPerSecond", "at"];
            check(keys.All(k => test.TryGetProperty(k, out _)) && test.GetProperty("of").GetInt32() == 4 && test.GetProperty("runs").GetInt32() == 2, "model-records.json keeps the test at models[key].jobs.test with the shared keys");
        }
        ModelRecords.Change(data, "other.gguf", "Other", r => r.Jobs.Coding.Runs = 1);
        check(!File.ReadAllText(Path.Combine(data, ModelRecords.FileName)).Contains("\"test\": null"), "an untested model has no test entry");
        File.WriteAllText(Path.Combine(data, ModelRecords.FileName), "{\"version\":1,\"models\":{\"mac.gguf\":{\"name\":\"From macOS\",\"jobs\":{\"test\":{\"runs\":3,\"finished\":true,\"seconds\":95.5,\"toolsRight\":12,\"toolsWrong\":0,\"toolsFixed\":2,\"passing\":4,\"of\":4,\"tokensPerSecond\":88,\"at\":\"2026-12-06T09:00:00Z\"}}}}}");
        var read = ModelRecords.Find(data, "mac.gguf")?.Jobs.Test;
        check(read is { Runs: 3, Finished: true, ToolsFixed: 2, Passing: 4, TokensPerSecond: 88 }, "a test record written by another platform reads back");
        check(ModelsPage.TestRow(read!) == ("Retest needed", "", "", "", false), "a legacy score is not comparable");
        check(ModelsPage.TestRow(second.Jobs.Test!) is { Finished: "no · 5m 0s", Tools: "6 right · 4 wrong", Tests: "1 of 4 pass", Speed: "" }, "a run that didn't finish");
        check(ModelsPage.TestButton(2L << 30, null) == "Test · ~2 min" && ModelsPage.TestButton(20L << 30, 100) == "Test · ~2 min", "the test button says about how long");

        // Scoring from a recorded run: the model's tool calls, Mason's repairs, the server's speed and the four checks.
        var session = new CodeSession { Workspace = copy, Mode = "build", Permission = CodePermission.Auto };
        session.Turns.Add(new CodeTurn { Role = "user", Text = ModelCodingTest.Request });
        void Step(string tool, string state) => session.Activities.Add(new CodeActivity { Tool = tool, State = state });
        Step("read_file", "Completed"); Step("edit_file", "Failed"); Step("edit_file", "Completed"); Step("edit_file", "Completed"); Step("run_command", "Completed"); Step("model_response", "Completed"); Step("edit_file", "Denied"); Step("read_file", "Skipped");
        session.Caught.Add(new(CodeCaught.RecoveredCall, null, DateTimeOffset.UtcNow, "")); session.Caught.Add(new(CodeCaught.Loop, null, DateTimeOffset.UtcNow, ""));
        session.Turns.Add(new CodeTurn { Role = "assistant", Text = "Done.", PerformanceSummary = "131.2 tok/s generation · first token 0.48s" });
        session.State = "Stopped";
        check(!ModelCodingTest.Score(session, 0, TimeSpan.FromMinutes(1), 4, false, DateTimeOffset.UtcNow).Finished, "A stopped run with passing scenarios is unfinished");
        session.State = "Completed";
        check(!ModelCodingTest.Score(session, 0, ModelCodingTest.Limit, 4, false, DateTimeOffset.UtcNow).Finished, "A consumed deadline still limits the score");
        var scored = ModelCodingTest.Score(session, 0, TimeSpan.FromSeconds(190), 4, stoppedByLimit: false, DateTimeOffset.UtcNow);
        check(scored is { Finished: true, ToolsRight: 4, ToolsWrong: 3, ToolsFixed: 1, Passing: 4, Of: 4, TokensPerSecond: 131.2 }, $"score from a recorded run: {scored.ToolsRight} right, {scored.ToolsWrong} wrong, {scored.ToolsFixed} fixed, {scored.TokensPerSecond} tok/s");
        check(!ModelCodingTest.Score(session, 0, TimeSpan.FromSeconds(190), 3, false, DateTimeOffset.UtcNow).Finished, "three of four passing is not finished");
        check(!ModelCodingTest.Score(session, 0, TimeSpan.FromMinutes(20), 4, stoppedByLimit: true, DateTimeOffset.UtcNow).Finished, "a run stopped by the time limit is not finished");
        check(!ModelCodingTest.Score(new CodeSession { Workspace = copy }, 0, TimeSpan.Zero, 4, false, DateTimeOffset.UtcNow).Finished, "a run that never started is not finished");

        // ---- M4 downloads strip: pause and resume against a local stub; M1 Thinking: on for planning only ------------
        ModelDownloadChecks.Run(area, check).GetAwaiter().GetResult();
    }
}
