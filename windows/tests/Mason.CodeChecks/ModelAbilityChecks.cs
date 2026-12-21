using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>B1 declarations from canned llama.cpp answers, B3 records from a fake session (merged across the app and the
/// CLI), B5 context suggestions, card tags, the download-folder scan and the "Mason caught" line. No server, no model.</summary>
static class ModelAbilityChecks
{
    // Real answers from llama.cpp b6xxx for Qwen2.5 Coder 7B Instruct Q4_K_M (trimmed to the fields Mason reads, plus noise).
    const string QwenProps = """
        {"default_generation_settings":{"n_ctx":32768,"params":{"temperature":0.8}},"total_slots":1,"model_path":"C:\\models\\qwen2.5-coder-7b-instruct-q4_k_m.gguf",
         "modalities":{"vision":false,"audio":false},"chat_template":"{%- if tools %}…","chat_template_caps":{"supports_parallel_tool_calls":true,"supports_preserve_reasoning":false,
         "supports_string_content":true,"supports_system_role":true,"supports_tool_calls":true,"supports_tools":true,"supports_typed_content":false},"build_info":"b6512-8f8f2276"}
        """;
    const string QwenModels = """
        {"models":[{"name":"mason-chat-1","model":"mason-chat-1"}],"object":"list","data":[{"id":"mason-chat-1","object":"model","created":1764300000,"owned_by":"llamacpp",
         "meta":{"vocab_type":2,"n_vocab":152064,"n_ctx_train":32768,"n_embd":3584,"n_params":7615616512,"size":4677120000}}]}
        """;
    const string InklingProps = """
        {"modalities":{"vision":true,"audio":false,"video":true},"chat_template_caps":{"supports_tool_calls":true,"reasoning_effort_levels":["none","low","medium","high","xhigh","max"]}}
        """;
    const string InklingModels = """
        {"object":"list","data":[{"id":"mason-chat-2","object":"model","meta":{"n_ctx_train":1048576,"n_params":27300000000}}]}
        """;

    public static void Run(string root, Action<bool, string> check)
    {
        // ---- B1 declarations ------------------------------------------------------------------------------------
        var qwen = ModelDeclaration.FromLlamaCpp(QwenProps, QwenModels);
        check(qwen.Source == "server" && qwen.Vision == false && qwen.Audio == false && qwen.Video == null && qwen.ToolCalls == true && qwen.TrainContext == 32768 && qwen.Parameters == 7615616512 && qwen.Reasoning.Length == 0,
            "llama.cpp /props and /v1/models: Qwen2.5 Coder 7B declares no image input, tool calls, a 32,768-token trained context and 7.6B parameters");
        check(qwen.Chips().SequenceEqual(["Calls tools", "Up to 32K context", "7.6B parameters"]) && !qwen.ReadsImages && qwen.ImagesDeclared,
            "its chips read Calls tools · Up to 32K context · 7.6B parameters, and image input is declared as absent, not unknown");
        var inkling = ModelDeclaration.FromLlamaCpp(InklingProps, InklingModels);
        check(inkling.Vision == true && inkling.Video == true && inkling.Reasoning.SequenceEqual(["none", "low", "medium", "high", "xhigh", "max"]) && inkling.TrainContext == 1048576 && inkling.ReadsImages,
            "Inkling declares image and video input, reasoning levels none to max and a 1,048,576-token trained context");
        check(inkling.Chips().SequenceEqual(["Reads images", "Reads video", "Calls tools", "Reasoning: low, medium, high, xhigh, max", "Up to 1M context", "27.3B parameters"]),
            "Inkling's chips: Reads images · Reads video · Calls tools · Reasoning without none · Up to 1M context · 27.3B parameters: " + string.Join(" · ", inkling.Chips()));
        check(ModelDeclaration.Tokens(262144) == "262K" && ModelDeclaration.SourceLabel("server") == "Declared by the model file and llama.cpp" && ModelDeclaration.SourceLabel("card") == "Declared by its model card"
              && ModelDeclaration.SourceLabel("name") == "Guessed from the file name" && ModelDeclaration.SourceLabel("") == "Not declared",
            "262,144 tokens count as 262K and a context of that size reads Up to 256K (one label for sizes); each group is labelled with its source, and a name guess says so");
        var empty = ModelDeclaration.FromLlamaCpp("{}", null);
        check(empty.Vision == null && empty.ToolCalls == null && empty.Chips().Length == 0 && !empty.ImagesDeclared, "a server that declares nothing is not declared, never \"no\"");
        var ollama = ModelDeclaration.FromOllama("""{"capabilities":["completion","vision","tools"],"model_info":{"general.architecture":"gemma3","general.parameter_count":4300000000,"gemma3.context_length":131072}}""");
        var studio = ModelDeclaration.FromLmStudio("""{"data":[{"id":"qwen3-8b","type":"llm","capabilities":["tool_use"],"max_context_length":40960}]}""", "qwen3-8b");
        check(ollama.Vision == true && ollama.ToolCalls == true && ollama.TrainContext == 131072 && studio is { Vision: false, ToolCalls: true, TrainContext: 40960 },
            "Ollama /api/show capabilities and LM Studio /api/v0/models type and capabilities are read the same way");
        var merged = ModelDeclaration.Merge(null, ModelDeclaration.FromFiles("qwen2vl", 32768, null, companionVision: true), ModelDeclaration.FromCard("image-text-to-text", ["ocr"]));
        check(merged is { ReadsImages: true, TrainContext: 32768, ToolCalls: null } && ModelDeclaration.FromFiles("qwen2", null, null, true).Chips()[0] == "Reads images · with companion file",
            "before a start, a companion vision file in the folder and the saved card declare image input; tool calls stay not declared");

        // ---- B1b: the chat template rule, the GGUF header's template, and the Hugging Face entry -----------------------------
        const string qwenTemplate = "{%- if tools %}{{- '<|im_start|>system\n' }}{%- for tool in tools %}{{ tool | tojson }}{%- endfor %}{%- endif %}{%- if message.tool_calls %}<tool_call>{%- endif %}";
        const string thinkTemplate = "{%- if enable_thinking is defined and enable_thinking is false %}<think>\n\n</think>{%- endif %}";
        check(ModelDeclaration.FromTemplate(qwenTemplate) == (true, null) && ModelDeclaration.FromTemplate(thinkTemplate) == (null, true)
              && ModelDeclaration.FromTemplate("{{ messages[0].content }}") == (null, null) && ModelDeclaration.FromTemplate(null) == (null, null),
            "the template rule: tools or tool_calls declare tool calls, enable_thinking or <think> declares reasoning, and a plain template declares neither");
        var withTemplate = ModelDeclaration.FromFiles("qwen2", 32768, null, false, qwenTemplate + thinkTemplate);
        check(withTemplate.Chips().SequenceEqual(["Calls tools", "Reasoning", "Up to 32K context"]),
            "before any start the model file's template shows Calls tools and Reasoning (no levels: only llama.cpp lists them): " + string.Join(" · ", withTemplate.Chips()));
        var confirmed = ModelDeclaration.Merge(ModelDeclaration.FromLlamaCpp("""{"chat_template_caps":{"supports_tool_calls":false,"reasoning_effort_levels":["none","low","high"]}}""", null), withTemplate)!;
        check(confirmed.ToolCalls == false && confirmed.Chips().SequenceEqual(["Reasoning: low, high", "Up to 32K context"]) && ModelDeclaration.SourceLabel(confirmed.Source) == "Declared by the model file and llama.cpp",
            "on start llama.cpp confirms: where it differs from the template it wins, and it adds the reasoning levels");
        var gguf = Path.Combine(root, "abilities-template.gguf");
        using (var output = new BinaryWriter(File.Create(gguf), System.Text.Encoding.UTF8))
        {
            void Text(string value) { var bytes = System.Text.Encoding.UTF8.GetBytes(value); output.Write((ulong)bytes.Length); output.Write(bytes); }
            output.Write(0x46554747u); output.Write(3u); output.Write(0ul); output.Write(5ul);
            Text("general.architecture"); output.Write(8u); Text("qwen2");
            Text("general.parameter_count"); output.Write(10u); output.Write(7615616512ul);
            Text("qwen2.context_length"); output.Write(4u); output.Write(32768u);
            Text("tokenizer.ggml.tokens"); output.Write(9u); output.Write(8u); output.Write(3ul); Text("a"); Text("b"); Text("c");
            Text("tokenizer.chat_template"); output.Write(8u); Text(qwenTemplate);
            output.Write(new byte[4096]);
        }
        var header = GgufHeader.TryRead(gguf, template: true);
        check(header is { Architecture: "qwen2", ContextLength: 32768, Parameters: 7615616512 } && header.ChatTemplate == qwenTemplate && GgufHeader.TryRead(gguf)!.ChatTemplate.Length == 0,
            "the GGUF header gives tokenizer.chat_template past the tokenizer arrays when asked, and the fast discovery read skips it");
        const string hubEntry = """
            {"_id":"x","id":"unsloth/Qwen3.6-27B-GGUF","pipeline_tag":"image-text-to-text","tags":["gguf","qwen3_5","image-text-to-text","conversational","en","license:apache-2.0","base_model:Qwen/Qwen3.6-27B","unsloth","vision"],
             "gguf":{"total":27320697856,"architecture":"qwen35","context_length":262144,"chat_template":"{%- if tools %}{{ tools | tojson }}{%- endif %}{%- if enable_thinking %}<think>{%- endif %}","bos_token":"<|endoftext|>"}}
            """;
        var hub = ModelDeclaration.FromHub(hubEntry);
        check(hub.Source == "hub" && hub.Parameters == 27320697856 && hub.TrainContext == 262144 && hub.Architecture == "qwen35" && hub.ToolCalls == true && hub.Thinks == true && hub.ReadsImages
              && hub.Chips().SequenceEqual(["Reads images", "Calls tools", "Reasoning", "Up to 256K context", "27.3B parameters", "Card: vision"]) && ModelDeclaration.SourceLabel("hub") == "Declared by its Hugging Face entry",
            "a Hugging Face entry declares before download: 27.3B parameters, Up to 256K context, tools and reasoning from its template, image input from its pipeline tag: " + string.Join(" · ", hub.Chips()));
        var plain = ModelDeclaration.FromHub("""{"id":"a/b","pipeline_tag":"any-to-any","tags":["audio","speech"]}""");
        check(plain.Audio == true && plain.ReadsImages && plain.ToolCalls == null && plain.Parameters == null, "any-to-any with audio tags reads audio too; with no gguf block nothing else is declared");

        // ---- card tags --------------------------------------------------------------------------------------------
        string[] tags = ["gguf", "transformers", "conversational", "endpoints_compatible", "imatrix", "quantized", "en", "zh", "license:apache-2.0", "region:us",
                         "base_model:Qwen/Qwen2.5-VL-7B", "base_model:quantized:Qwen/Qwen2.5-VL-7B", "image-text-to-text", "ocr", "documents", "pdf", "tables"];
        var shown = ModelDeclaration.MeaningfulTags("image-text-to-text", tags).ToArray();
        check(shown.SequenceEqual(["ocr", "documents", "pdf"]) && ModelDeclaration.CardLine(shown) == "Card: OCR, documents, PDF",
            "card tags skip format, language, licence, region and base-model tags and show up to three: " + string.Join(", ", shown));
        check(ModelDeclaration.Specialty("image-text-to-text", ["ocr"]) == "OCR" && ModelDeclaration.Specialty("text-generation", ["code"]) == null && ModelDeclaration.Specialty("automatic-speech-recognition", []) == "Automatic speech recognition",
            "a card that declares OCR or speech is a non-coding specialty; a text-generation card is not");

        // ---- download folders: always scanned ------------------------------------------------------------------------
        var home = Path.Combine(root, "abilities-home"); Directory.CreateDirectory(home);
        var storage = Path.Combine(root, "abilities-models");
        Guid ready = Guid.NewGuid(), paused = Guid.NewGuid(), legacy = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(storage, "db-cowboy-" + legacy.ToString("N")));
        File.WriteAllText(Path.Combine(home, "model-downloads.json"), JsonSerializer.Serialize(new object[]
        {
            new { Id = ready, Repository = "acme/vision-ocr-GGUF", State = "Ready in library", StorageRoot = storage, Format = "GGUF", PipelineTag = "image-text-to-text", Tags = tags },
            new { Id = paused, Repository = "acme/half-GGUF", State = "Paused", StorageRoot = storage, Format = "GGUF" },
            new { Id = legacy, Repository = "acme/old-GGUF", State = "Ready in library", StorageRoot = storage, Format = "GGUF" }
        }));
        var completed = ModelDownloadFolders.Completed(home);
        check(completed.Length == 2 && completed[0].Folder == Path.Combine(storage, "mason-" + ready.ToString("N")) && completed[1].Folder == Path.Combine(storage, "db-cowboy-" + legacy.ToString("N"))
              && completed[0].PipelineTag == "image-text-to-text" && completed[0].Tags.Contains("ocr") && completed[1].Tags.Length == 0,
            "finished downloads are read from model-downloads.json on disk (with their card tags; older records have none), paused ones are not, and a legacy folder keeps its name");
        check(ModelDownloadFolders.Owner(completed, Path.Combine(completed[0].Folder, "model-Q4_K_M.gguf"))?.Repository == "acme/vision-ocr-GGUF" && ModelDownloadFolders.Owner(completed, Path.Combine(storage, "elsewhere.gguf")) == null,
            "a model file is matched to the download whose folder holds it");
        check(ModelDownloadFolders.Completed(Path.Combine(root, "no-such-home")).Length == 0, "no download record means nothing extra to scan, not an error");

        // ---- B3 records from a fake session, merged across two writers ----------------------------------------------
        var session = new CodeSession { ContextTokens = 32768, PromptTokens = 18000, Ending = new CodeRunEnding(CodeRunEnding.Done, 1), State = "Completed" };
        session.Turns.Add(new CodeTurn { Role = "user", Text = "Make the page." });
        session.Activities.Add(new() { Tool = "read_file", State = "Completed" });
        session.Activities.Add(new() { Tool = "edit_file", State = "Failed" });
        session.Activities.Add(new() { Tool = "edit_file", State = "Completed" });
        session.Activities.Add(new() { Tool = "run_command", State = "Completed" });
        session.Activities.Add(new() { Tool = "check_page", State = "Completed" });
        session.Activities.Add(new() { Tool = "model_response", State = "Failed" });
        session.Activities.Add(new() { Tool = "browse_page", State = "Completed", Arguments = "{\"path\":\"index.html\",\"task\":\"Play a round.\"}" });
        session.Activities.Add(new() { Tool = "browse_page", State = "Failed", Arguments = "{\"path\":\"index.html\",\"task\":\"Play a round.\"}" });
        var run = ModelRecords.FromRun(session, 0, peakPromptTokens: 21400, caughtKinds: [CodeCaught.Loop, CodeCaught.Loop, CodeCaught.ScriptError]);
        check(run.Outcome == "completed" && run.Tools["edit"] == (1, 1) && run.Tools["read"] == (1, 0) && run.Tools["page"] == (1, 0) && !run.Tools.ContainsKey("other")
              && run.ComputerSteps == 2 && run.ComputerWorked == 1 && run.PeakPromptTokens == 21400 && run.Caught[CodeCaught.Loop] == 2 && !run.RanOutOfRoom,
            "a run's record counts tool families (not Mason's own steps), computer-use steps, the peak prompt and the ledger kinds");
        var key = ModelRecords.Key(@"C:\models\Qwen2.5-Coder-7B-Instruct-Q4_K_M.gguf", "", "");
        check(key == "qwen2.5-coder-7b-instruct-q4_k_m.gguf" && ModelRecords.Key(null, "http://127.0.0.1:8080/", "qwen") == "http://127.0.0.1:8080|qwen",
            "records are keyed by the lowercased GGUF file name, or endpoint|model id for a connection");
        var records = Path.Combine(root, "abilities-records");
        ModelRecords.Update(records, key, "Qwen2.5 Coder 7B", run);
        var crowded = session.Activities.Concat(Enumerable.Range(0, 4).Select(_ => new CodeActivity { Tool = "context_compaction", State = "Completed" })).ToList();
        var full = new CodeSession { ContextTokens = 32768, PromptTokens = 31000, Ending = new CodeRunEnding(CodeRunEnding.Failed, 0), State = "Failed", Activities = crowded };
        full.Turns.Add(new CodeTurn { Role = "user", Text = "Again." });
        var second = ModelRecords.FromRun(full, session.Activities.Count);
        check(second.Compactions == 4 && second.RanOutOfRoom && second.Outcome == "failed" && ModelRecords.RanOutOfRoom(0, "Coding context is full and automatic compaction is off."),
            "more than three compactions, or the context-full stop, is a run that ran out of room");
        // The app and the CLI write at the same time: every update survives because each re-reads under the lock.
        Parallel.For(0, 8, _ => ModelRecords.Update(records, key, "Qwen2.5 Coder 7B", second));
        var record = ModelRecords.Find(records, key)!;
        check(record.Jobs.Coding.Runs == 9 && record.Jobs.Coding.Completed == 1 && record.Jobs.Coding.Failed == 8 && record.Tools["edit"].Ok == 1 && record.Caught[CodeCaught.Loop] == 2
              && record.At(32768) is { Runs: 9, PeakPromptTokens: 31000, RanOutOfRoom: 8, Compactions: 32 },
            "eight concurrent writers and one more merge into one record: 9 runs, 1 completed, 8 ran out of room at 32K");
        var text = File.ReadAllText(Path.Combine(records, ModelRecords.FileName));
        check(text.Contains("\"version\": 1") && text.Contains("\"computerUse\"") && text.Contains("\"peakPromptTokens\"") && text.Contains("\"32768\"")
              && !Directory.GetFiles(records, "*.tmp").Any(),
            "model-records.json uses the shared field names (version, computerUse, peakPromptTokens) and leaves no temp file");
        ModelRecords.RecordStart(records, key, "Qwen2.5 Coder 7B", 65536, false, "Out of memory while allocating the context cache.");
        ModelRecords.RecordStart(records, key, "Qwen2.5 Coder 7B", 16384, true, memoryGiB: 6.04);
        record = ModelRecords.Find(records, key)!;
        check(ContextAdvice.Recorded(record.At(65536)) == "didn't start: Out of memory while allocating the context cache." && ContextAdvice.Recorded(record.At(16384)) == "started · not run yet · 6.0 GiB measured",
            "server starts are recorded per size: a failure keeps its error, a start keeps the memory measured after load");

        // ---- B4 bars --------------------------------------------------------------------------------------------------
        var bars = ModelRecords.Bars(new ModelRecord { Jobs = { Coding = { Runs = 2 } }, Tools = { ["edit"] = new() { Ok = 3, Failed = 1 } }, Caught = { ["loop"] = 3 } });
        check(bars[0] == ("Edits applied", .75, "3 of 4") && bars[1] == ("Commands passed", null, "none yet") && bars[4].Text == "1.5" && ModelRecords.RecordTitle(record) == "Track record here · from your last 9 runs"
              && ModelRecords.EmptyRecord == "No runs yet. This fills in as you use the model.",
            "bars show applied of tried, a tool never used reads \"none yet\" with no bar, and the title counts the runs");

        // ---- B5 context suggestion ---------------------------------------------------------------------------------------
        int[] sizes = [4096, 8192, 16384, 32768, 65536];
        int floor = ContextSizes.CodingFloor(); string estimate = "8.0–9.1 GiB estimated";
        (int, BestFitKind) Fit(Func<int, bool> fits, ModelRecord? r = null) => ContextSizes.BestFit(sizes, fits, t => ContextSizes.Enough(t, r, 16384), 16384);
        check(Fit(t => t <= 32768) == (32768, BestFitKind.Coding), "32K is the best fit when it fits");
        check(Fit(t => t <= 16384) == (16384, BestFitKind.Coding), "else the largest size that is enough for coding and fits");
        check(Fit(t => t <= 8192) == (8192, BestFitKind.Fits), "with no size that is enough for coding, the largest that fits");
        check(Fit(_ => false) == (16384, BestFitKind.Overflows), "with nothing known to fit, the coding floor");
        var small = new ModelRecord { Contexts = { ["8192"] = new() { Runs = 2, RanOutOfRoom = 0 } } };
        check(Fit(t => t <= 8192, small) == (8192, BestFitKind.Coding) && ContextAdvice.Note(8192, small, null).StartsWith("worked in 2 runs") && ContextAdvice.Note(floor / 2, null, "3.1–3.6 GiB estimated") == "short chats only" && ContextAdvice.Usable(floor, null),
            "below the coding floor is for short chats only unless the record shows runs finishing there");
        check(ContextAdvice.Note(floor, null, null) == "memory measured when started" && ContextAdvice.Note(floor, null, estimate) == estimate
              && ContextAdvice.Note(32768, record, "8.0–9.1 GiB estimated") == "worked in 1 run · peak 31.0K · ran out of room in 8 runs",
            "each size shows its record first, then a real estimate, then \"memory measured when started\"");
        var worked = new ModelRecord { Contexts = { ["32768"] = new() { Runs = 3, PeakPromptTokens = 21400, MemoryGiB = 18.0 } } };
        check(ContextAdvice.Recorded(worked.At(32768)) == "worked in 3 runs · peak 21.4K · 18.0 GiB measured", "a size that worked reads \"worked in 3 runs · peak 21.4K · 18.0 GiB measured\"");
        // The library and the CLI picker: a 32K that the estimate calls tight is suggested once it has worked here.
        var sample = new GpuSample(DateTimeOffset.Now, [new GpuReading("0", "NVIDIA GeForce RTX 4070", 10, 12288, 12288 - 8.2 * 1024, 8.2 * 1024)], [], null, null);
        var seven = new ModelMemoryProfile(4.36 * 1073741824, 57344, .75 * 1073741824, 32768, "test");
        var busy = new GpuSample(DateTimeOffset.Now, [new GpuReading("0", "Busy", 10, 12288, 12288, 0)], [], null, null);
        (int Tokens, BestFitKind Kind) BestOf(ModelMemoryProfile p, GpuSample s, ModelRecord? r = null) { var whole = new LaunchPreset(0, true, new()); return ModelsCard.Best(ModelsCard.Tiles(p, p, s, t => ModelsCard.Past(r, null, whole, t)), r); }
        check(BestOf(seven, busy, worked).Kind == BestFitKind.Overflows && ModelsCard.Place(seven, busy, 32768) is { OverGiB: > 0, Setup.Gpu: true } && PcMemory.From(busy, 32).UsableGiB == 0,
            "A past run cannot override zero available GPU memory for either picks or context");
        check(BestOf(seven, sample).Tokens == 16384 && BestOf(seven, sample, worked).Tokens == 32768,
            "the record beats the estimate: 32K is the best fit after it worked here, though the estimate calls it tight");
        var tiny = new ModelMemoryProfile(1e9, 1000, 1e8, 2048, "test");
        check(BestOf(tiny, sample) == (2048, floor > 2048 ? BestFitKind.Fits : BestFitKind.Coding) && (floor <= 2048 || ModelsCard.CodingLine(2048, null).Text == "Small for coding. Short chats only."), "a model that holds less than the coding floor says it is small for coding: " + BestOf(tiny, sample));

        // ---- live-test fixes: checks wording, names, cache cards ------------------------------------------
        check(ModelNames.FromFile("gemma-4-26B-A4B-it-UD-Q4_K_M.gguf") == "gemma-4-26B-A4B-it · UD-Q4_K_M" && ModelNames.FromFile("Qwen2.5-Coder-7B-Instruct-Q4_K_M-00001-of-00002.gguf") == "Qwen2.5-Coder-7B-Instruct · Q4_K_M"
              && ModelNames.FromFile("ocria-1.BF16.gguf") == "ocria-1 · BF16" && ModelNames.FromFile("tiny-model.gguf") == "tiny-model",
            "a downloaded model has one clean name from its file, the model then its quantization, not the repository and the file repeated");
        var cachePath = @"C:\Users\me\.cache\huggingface\hub\models--OCRia--OCRia-1-GGUF\snapshots\0123abcd\ocria-1-Q8_0.gguf";
        check(ModelCards.RepoFromPath(cachePath) == "OCRia/OCRia-1-GGUF" && ModelCards.RepoFromPath(@"D:\models\ocria-1-Q8_0.gguf") == null,
            "a Hugging Face cache path gives the exact repository id from its models--ORG--NAME folder");
        var cardHome = Path.Combine(root, "abilities-cards");
        var hubCalls = new FakeHub("""{"id":"OCRia/OCRia-1-GGUF","pipeline_tag":"image-text-to-text","tags":["gguf","ocr","documents","en","license:mit","base_model:OCRia/OCRia-1"]}""");
        using (var http = new HttpClient(hubCalls))
        {
            ModelCards.FetchMissing(http, cardHome, ["OCRia/OCRia-1-GGUF"], CancellationToken.None, "https://hub.test/").GetAwaiter().GetResult();
            ModelCards.FetchMissing(http, cardHome, ["OCRia/OCRia-1-GGUF"], CancellationToken.None, "https://hub.test/").GetAwaiter().GetResult();
        }
        var cached = ModelCards.Find(cardHome, "OCRia/OCRia-1-GGUF");
        var ocrCard = cached == null ? null : ModelDeclaration.FromCard(cached.PipelineTag, cached.Tags);
        check(hubCalls.Calls == 1 && hubCalls.LastPath == "/api/models/OCRia/OCRia-1-GGUF" && ocrCard != null && ModelDeclaration.CardLine(ocrCard.CardTags) == "Card: OCR, documents"
              && ModelDeclaration.Specialty(ocrCard.PipelineTag, ocrCard.CardTags) == "OCR" && ocrCard.ReadsImages,
            "the cache model's card is fetched once and kept: OCRia-1 shows Card: OCR, documents and is an OCR specialty, not counted as ready for coding");

        // ---- startup freeze, Agent use, vendor tags -------------------------------------------------------------------------------
        var cachedFile = Path.Combine(root, "abilities-cache.gguf");
        File.WriteAllBytes(cachedFile, new byte[64]);
        var cacheHome = Path.Combine(root, "abilities-cache-home");
        int opened = 0;
        ModelDeclaration? ReadOnce(string path) { opened++; using var _ = File.OpenRead(path); return ModelDeclaration.FromFiles("qwen2", 32768, null, false, "{% if tools %}{% endif %}"); }
        var first = ModelFileDeclarations.Get(cacheHome, cachedFile, ReadOnce);
        var again = ModelFileDeclarations.Get(cacheHome, cachedFile, ReadOnce);
        ModelFileDeclarations.ForgetMemory();
        var afterRestart = ModelFileDeclarations.Get(cacheHome, cachedFile, ReadOnce);
        check(opened == 1 && first?.ToolCalls == true && again == first && afterRestart?.ToolCalls == true && afterRestart.TrainContext == 32768,
            "a model file's declaration is read once per file version: the second call and the next launch use the cache, not the file");
        File.AppendAllText(cachedFile, "changed");
        ModelFileDeclarations.Get(cacheHome, cachedFile, ReadOnce);
        check(opened == 2, "a changed file (size or time) is read again");
        string[] gemmaTags = ["gguf", "gemma", "google", "gemma4", "unsloth", "base_model:google/gemma-4-26B-A4B-it", "base_model:quantized:google/gemma-4-26B-A4B-it", "image-text-to-text", "license:gemma"];
        check(!ModelDeclaration.MeaningfulTags("image-text-to-text", gemmaTags, "unsloth/gemma-4-26B-A4B-it-GGUF").Any()
              && ModelDeclaration.FromCard("image-text-to-text", gemmaTags, "unsloth/gemma-4-26B-A4B-it-GGUF").Chips().All(c => !c.StartsWith("Card:")),
            "vendor and model-family tags (google, gemma) are not abilities; with nothing meaningful left there is no Card chip");
        check(ModelDeclaration.MeaningfulTags("image-text-to-text", ["ocr", "documents", "qwen", "base_model:Qwen/Qwen2.5-VL-7B-Instruct"], "OCRia/OCRia-1-GGUF").SequenceEqual(["ocr", "documents"]),
            "a family name from the base model (qwen) is skipped, while OCR stays though the model is called OCRia");

        // ---- C2 words ---------------------------------------------------------------------------------------------------------
        check(CodeRunStrip.CaughtLine([CodeCaught.Loop, CodeCaught.ScriptError, CodeCaught.Loop]) == "Mason caught 3: 2 loops stopped, 1 JavaScript error" && CodeRunStrip.CaughtLine([]) == null,
            "the end of a run says \"Mason caught 3: 2 loops stopped, 1 JavaScript error\", and nothing when nothing was caught");
        var strip = new CodeSession { PromptTokens = 12000, ContextTokens = 32768 };
        strip.Turns.Add(new CodeTurn { Role = "assistant", PerformanceSummary = "41.7 tok/s generation · 120 tokens" });
        check(CodeRunStrip.Parts(strip, 2).SequenceEqual(["Mason caught 2", "41.7 tok/s", "12K / 32K"]) && CodeRunStrip.Parts(new CodeSession(), 0).Length == 0,
            "the live strip reads Mason caught N · tok/s (only when the server reported it) · used / window");
    }
}


/// <summary>A Hugging Face stand-in that answers every request with one card and counts the requests.</summary>
sealed class FakeHub(string body) : HttpMessageHandler
{
    public int Calls; public string LastPath = "";
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++; LastPath = request.RequestUri!.AbsolutePath;
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
