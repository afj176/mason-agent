using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>The Models page's one card (docs/design/models-page.md): its states and buttons, context sizes, graphics memory
/// sentence and settings; the rules for several loaded models; and old sessions that still hold the retired roles.</summary>
internal static class ModelsCardChecks
{
    const double GiB = 1073741824;

    internal static void Run(string root, Action<bool, string> check)
    {
        // ---- state and buttons ------------------------------------------------------------------------------------
        string Words(ModelCardState state, bool changed = false) => string.Join(" | ", ModelsCard.Buttons(state, 32768, changed).Select(b => b.Main ? "[" + b.Label + "]" : b.Label));
        check(Words(ModelCardState.NotLoaded) == "[Load at 32K]" && Words(ModelCardState.InUse) == "Test speed | Unload" && Words(ModelCardState.Changed) == "[Reload at 32K] | Test speed | Unload",
            "buttons with one model: load, test and unload, and reload when a setting differs");
        check(Words(ModelCardState.OtherInUse) == "Load alongside | [Switch to this model]" && Words(ModelCardState.Loaded) == "Unload | [Use this model]" && Words(ModelCardState.Loading) == "Cancel",
            "buttons beside another model: load alongside or switch, then unload or use");
        check(ModelsCard.State(false, false, false, false, false) == ModelCardState.NotLoaded && ModelsCard.State(false, true, true, true, false) == ModelCardState.InUse && ModelsCard.State(false, true, true, true, true) == ModelCardState.Changed
            && ModelsCard.State(false, false, false, true, false) == ModelCardState.OtherInUse && ModelsCard.State(false, true, false, true, false) == ModelCardState.Loaded && ModelsCard.State(true, false, false, true, false) == ModelCardState.Loading,
            "the card's state follows what is loaded, what is in use and whether a setting changed");
        check(ModelsCard.StateLine(ModelCardState.OtherInUse, "LFM3-Omni-2B") == "Not loaded · LFM3-Omni-2B is running" && ModelsCard.StateLine(ModelCardState.Loaded, "LFM3-Omni-2B") == "Loaded · LFM3-Omni-2B is in use" && ModelsCard.StateLine(ModelCardState.InUse, "") == "Ready",
            "the line over the name says which model is running or in use");

        // ---- context sizes ----------------------------------------------------------------------------------------
        GpuSample Card(double freeGiB) => new(DateTimeOffset.Now, [new GpuReading("0", "Test card", 0, 24 * 1024, (24 - freeGiB) * 1024, freeGiB * 1024)], [], null, null);
        var memory = new ModelMemoryProfile(16 * GiB, .5 * GiB / 16384, 1 * GiB, 131072, "test") { Blocks = 48 };
        check(ModelsCard.Contexts(memory).SequenceEqual([16384, 32768, 65536, 131072]) && ModelsCard.Contexts(memory with { MaxContext = 40960 }).SequenceEqual([16384, 32768, 40960])
            && ModelsCard.Contexts(memory, 24576).SequenceEqual([16384, 24576, 32768, 65536, 131072]) && ModelsCard.Contexts(memory with { MaxContext = 8192 }).SequenceEqual([8192]),
            "sizes are 16K to 128K up to the model's own limit, with a size already in use kept");
        var setup = new LaunchPreset(16384, true, new());
        var tile = ModelsCard.Tile(ModelsCard.Tuned(memory, setup), Card(22.9), 16384, true, 0, null);
        var assessed = ModelMemory.Assess(ModelsCard.Tuned(memory, setup), Card(22.9), 16384);
        check(tile is { Verdict: "Fits", Good: true } && tile.NeedGiB == assessed.LowGiB, "a size's memory is the loader's own estimate: " + tile);
        check(ModelsCard.Tile(memory, Card(10), 16384, true, 0, null) is { Good: false } spills && spills.Verdict.StartsWith("Spills ") && ModelsCard.Tile(memory, Card(22.9), 16384, true, 0, true).Verdict == "Ran here before"
            && ModelsCard.Tile(null, Card(22.9), 16384, true, 0, null) is { NeedGiB: null, Verdict: "Checked when it loads" }, "a size says it spills, ran here before, or is checked when it loads");
        check(ModelsCard.Tile(ModelsCard.Tuned(memory, setup with { Gpu = false }), Card(0), 16384, false, 64, null) is { Good: true, Verdict: "Fits" }, "Processor only is measured against system memory, not the graphics card");
        ContextTile[] two = [new(16384, 18, "Fits", true, -4), new(32768, 19, "Tight", false, -1)];
        check(ModelsCard.Best(two) == 16384 && ModelsCard.Short(two) == ("Up to 16K", true) && ModelsCard.Short([two[1]]) == ("Tight at 32K", false) && ModelsCard.Short([new(16384, 26, "Spills 2.0 GB", false, 2)]) == ("Spills at 16K", false) && ModelsCard.Short([]).Text == "Checked when it loads",
            "a list row says the largest size that fits, or what happens at the smallest");

        // ---- the graphics memory sentence -------------------------------------------------------------------------
        var use = new MemoryUse(23.9, 1.1, 16.4, 1.8, []);
        check(ModelsCard.Sentence(ModelCardState.NotLoaded, use) == "If you load it: 18.2 GB for the model and its context, 1.1 GB for other apps, 4.6 GB free.", ModelsCard.Sentence(ModelCardState.NotLoaded, use));
        check(ModelsCard.Sentence(ModelCardState.Loaded, new(23.9, 1.1, 4.8, 1.7, [("LFM3-Omni-2B", 5.9)])) == "Loaded: 6.5 GB for the model and its context, 5.9 GB for LFM3-Omni-2B, 1.1 GB for other apps, 10.4 GB free.", "the other loaded model is named");
        var switching = ModelsCard.Sentence(ModelCardState.OtherInUse, new(23.9, 1.1, 4.8, 1.7, []), "LFM3-Omni-2B", 12.4);
        check(switching.StartsWith("If you switch, LFM3-Omni-2B stops first: 6.5 GB") && switching.EndsWith("Both together: 12.4 GB, which fits."), switching);
        check(ModelsCard.Sentence(ModelCardState.NotLoaded, use with { Model = 24 }).EndsWith("3.0 GB spills into system memory."), "a model that doesn't fit says how much spills");

        // ---- Run on and Context memory ----------------------------------------------------------------------------
        var split = ModelsCard.With(setup, RunOn.Split, 48);
        check(split.Cache!.Layers == 24 && ModelsCard.On(split) == RunOn.Split && ModelsCard.With(split, RunOn.GraphicsCard, 48).Cache!.Layers == -1 && !ModelsCard.With(split, RunOn.Processor, 48).Gpu, "Split puts half of the model on the graphics card");
        var custom = setup with { Cache = new CachePlan { Layers = 30 } };
        check(ModelsCard.On(custom) == RunOn.Split && ModelsCard.With(custom, RunOn.Split, 48).Cache!.Layers == 30, "an amount chosen in the terminal shows as Split and is kept");
        check(Enumerable.Range(0, 3).Select(i => ModelsCard.WithMemory(setup, i).Cache!.Kv).SequenceEqual(["f16", "q8_0", "q4_0"]) && Enumerable.Range(0, 3).All(i => ModelsCard.Memory(ModelsCard.WithMemory(setup, i)) == i), "Full quality, Smaller and Smallest are the three context memory formats");
        check(ModelsCard.Same(setup, new(16384, true, null)) && !ModelsCard.Same(setup, setup with { Context = 32768 }) && !ModelsCard.Same(setup, split) && ModelsCard.Same(setup with { Gpu = false }, split with { Gpu = false }), "only a real difference asks for a reload");
        LaunchPreset.Save(root, @"C:\models\a.gguf", 32768, true, split.Cache);
        check(LaunchPreset.Read(root, @"c:\MODELS\a.gguf") is { Context: 32768, Gpu: true } saved && ModelsCard.On(saved) == RunOn.Split && LaunchPreset.Read(root, @"C:\models\b.gguf") == null, "the last setup is remembered per model");
        check(ModelsCard.Valid(new(262144, true, new CachePlan { Layers = 90 }), memory) is { Context: 131072, Cache.Layers: -1 }, "a remembered setup the file can't take falls back");

        // ---- what it can do ---------------------------------------------------------------------------------------
        var file = new LocalModel("m", @"C:\m\m.gguf", "", "GGUF", "Chat", 1 << 30, "");
        var writes = new ModelDeclaration { ToolCalls = true };
        check(ModelsCard.ForCode(file, writes, null) && !ModelsCard.ForCode(file, writes, "OCR") && !ModelsCard.ForCode(file, new ModelDeclaration { Vision = true, ToolCalls = false }, null) && !ModelsCard.ForCode(file, new ModelDeclaration(), null),
            "the coding test is for models that say they do agent work");
        check(ModelsCard.TestCell(false, null) == "Not for code" && ModelsCard.TestCell(true, null) == "Not tested" && ModelsCard.TestCell(true, new TestRecord { Passing = 3, Of = 4 }) == "Test again"
            && ModelsCard.ImagesCell(null) == "Doesn’t say" && ModelsCard.ImagesCell(true) == "Yes" && ModelsCard.ImagesCell(false) == "No", "the Files page's cells");
        check(ModelsCard.Abilities(writes, null, false).Select(a => a.Text).SequenceEqual(["Calls tools", "Can’t read images"]) && ModelsCard.Abilities(writes, null, true).Any(a => a is (true, "Reads images")), "an image reader beside the file counts");

        // ---- when the model can't read images ---------------------------------------------------------------------
        (string, bool?, bool, int, long)[] models = [("blind", false, true, 131072, 9), ("small", true, false, 16384, 3), ("roomy", true, false, 131072, 4), ("silent", null, false, 131072, 9)];
        check(ModelsCard.Seeing(models) == "roomy" && ModelsCard.Seeing([.. models, ("ready", true, true, 16384, 1)]) == "ready" && ModelsCard.Seeing([models[0], models[3]]) == null, "the model offered says it reads images: a loaded one first, then the one with the most room");
        check(ModelsCard.CantSeeTitle("Qwen3-Coder-30B") == "Qwen3-Coder-30B can’t read images" && ModelsCard.CantSee("Inkling-2-Mini", "128K") == "So it can’t look at the page. Inkling-2-Mini can, and it fits at 128K.", "the card names a model that can");

        // ---- several loaded models --------------------------------------------------------------------------------
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), server = Guid.NewGuid();
        check(ModelInUse.Replaces(b, a, [a], false) == a && ModelInUse.Replaces(b, a, [a], true) == null && ModelInUse.Replaces(a, a, [a], true) == a && ModelInUse.Replaces(b, a, [a, b], false) == b
            && ModelInUse.Replaces(b, server, [a], false) == null && ModelInUse.Replaces(b, null, [], false) == null,
            "loading stops the model in use unless it loads alongside; a reload stops only itself; a connected server is never stopped");
        check(ModelInUse.TakesOver(b, a, [a], false, false) && !ModelInUse.TakesOver(b, a, [a], true, false) && ModelInUse.TakesOver(b, null, [], true, false) && !ModelInUse.TakesOver(b, server, [], true, true) && ModelInUse.TakesOver(b, server, [], true, false),
            "a switched model is used at once; one loaded alongside waits while the model in use still answers");
        var shared = new ModelInUse(root); int heard = 0; shared.Changed += () => heard++;
        shared.Use(a); shared.Use(a); shared.Use(b);
        check(heard == 2 && new ModelInUse(root).Id == b, "one model in use is shared by chat and code, heard once per change and kept for the next start");

        ModelRecords.SaveLaunch(root, a, @"C:\models\Qwen4-35B.gguf");
        check(ModelRecords.LaunchedFile(root, a) == @"C:\models\Qwen4-35B.gguf" && ModelRecords.LaunchedFile(root, b) == null
            && ModelRecords.KeyForConnection(root, a, "http://127.0.0.1:18310/", "mason-chat-1") == ModelRecords.Key(@"C:\models\Qwen4-35B.gguf", "", ""), "a loaded model's runs are recorded with its file, whatever port and name it was given");

        // ---- sessions saved before there was one model ------------------------------------------------------------
        var project = Directory.CreateDirectory(Path.Combine(root, "old-session")).FullName; var home = Path.Combine(root, "old-session-home");
        Guid id;
        using (var store = new CodeStore(home)) { var session = store.New(project); session.Title = "Before"; store.Save(session); id = session.Id; }
        var path = Path.Combine(home, "code-sessions", id.ToString("N") + ".json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["ReviewerModel"] = a.ToString(); json["VisualModel"] = b.ToString(); json["RoleCallLimit"] = 12; json["RecordModelDecisions"] = true; json["ManageRoleMemory"] = true; json["ReviewStatus"] = "Reviewed 1 file"; json["Reasoning"] = "max";
        File.WriteAllText(path, json.ToJsonString());
        using (var store = new CodeStore(home))
        {
            var opened = store.Sessions.FirstOrDefault(s => s.Id == id);
            check(opened is { Title: "Before", Reasoning: "high" }, "a session saved with a reviewer, a visual model and role limits still opens");
            if (opened != null) { store.Save(opened); check(!File.ReadAllText(path).Contains("ReviewerModel"), "and is saved without them"); }
        }
    }
}
