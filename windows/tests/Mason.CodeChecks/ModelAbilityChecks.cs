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
            "262,144 tokens read Up to 262K; each group is labelled with its source, and a name guess says so");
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
              && hub.Chips().SequenceEqual(["Reads images", "Calls tools", "Reasoning", "Up to 262K context", "27.3B parameters", "Card: vision"]) && ModelDeclaration.SourceLabel("hub") == "Declared by its Hugging Face entry",
            "a Hugging Face entry declares before download: 27.3B parameters, Up to 262K context, tools and reasoning from its template, image input from its pipeline tag: " + string.Join(" · ", hub.Chips()));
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
        session.Activities.Add(new() { Tool = "visual_check", State = "Completed", Result = """{"verdict":"yes","reason":"matches"}""" });
        session.Activities.Add(new() { Tool = "visual_check", State = "Completed", Result = "No model that reads images is set, so the page was not looked at." });
        session.Activities.Add(new() { Tool = "computer_use", State = "Completed" });
        session.Activities.Add(new() { Tool = "computer_use", State = "Failed" });
        var run = ModelRecords.FromRun(session, 0, peakPromptTokens: 21400, caughtKinds: [CodeCaught.Loop, CodeCaught.Loop, CodeCaught.ScriptError]);
        check(run.Outcome == "completed" && run.Tools["edit"] == (1, 1) && run.Tools["read"] == (1, 0) && run.Tools["page"] == (1, 0) && !run.Tools.ContainsKey("other") && run.VisualLooks == 1 && run.VisualYes == 1
              && run.ComputerSteps == 2 && run.ComputerWorked == 1 && run.PeakPromptTokens == 21400 && run.Caught[CodeCaught.Loop] == 2 && !run.RanOutOfRoom,
            "a run's record counts tool families (not Mason's own steps), visual verdicts (a skipped look is not one), computer-use steps, the peak prompt and the ledger kinds");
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
        check(text.Contains("\"version\": 1") && text.Contains("\"needsVerification\"") && text.Contains("\"computerUse\"") && text.Contains("\"peakPromptTokens\"") && text.Contains("\"32768\"")
              && !Directory.GetFiles(records, "*.tmp").Any(),
            "model-records.json uses the shared field names (version, needsVerification, computerUse, peakPromptTokens) and leaves no temp file");
        ModelRecords.RecordStart(records, key, "Qwen2.5 Coder 7B", 65536, false, "Out of memory while allocating the context cache.");
        ModelRecords.RecordStart(records, key, "Qwen2.5 Coder 7B", 16384, true, memoryGiB: 6.04);
        record = ModelRecords.Find(records, key)!;
        check(ContextAdvice.Recorded(record.At(65536)) == "didn't start: Out of memory while allocating the context cache." && ContextAdvice.Recorded(record.At(16384)) == "started · not run yet · 6.0 GiB measured",
            "server starts are recorded per size: a failure keeps its error, a start keeps the memory measured after load");

        // ---- B2 jobs and B4 bars ---------------------------------------------------------------------------------------
        var jobs = ModelRecords.Jobs(qwen, null);
        check(jobs[0].State == ModelRecords.NotTried && jobs[1].State == "Not declared" && jobs[2].State == "Not declared" && ModelRecords.Jobs(empty, null)[0].State == "Works through Mason's action format",
            "with no record, a declared job is \"Declared · not tried yet\", an undeclared one \"Not declared\", and coding without declared tool calls works through the action format");
        var tried = ModelRecords.Jobs(inkling, record);
        check(tried[0].State == "Completed 1 of 9 runs" && tried[1].State == "Looked at 1 page" && tried[2].State == "1 of 2 steps worked",
            "once a job has a record it shows the record, never \"not tried yet\" again");
        var bars = ModelRecords.Bars(new ModelRecord { Jobs = { Coding = { Runs = 2 } }, Tools = { ["edit"] = new() { Ok = 3, Failed = 1 } }, Caught = { ["loop"] = 3 } });
        check(bars[0] == ("Edits applied", .75, "3 of 4") && bars[1] == ("Commands passed", null, "none yet") && bars[4].Text == "1.5" && ModelRecords.RecordTitle(record) == "Track record here · from your last 9 runs"
              && ModelRecords.EmptyRecord == "No runs yet. This fills in as you use the model.",
            "bars show applied of tried, a tool never used reads \"none yet\" with no bar, and the title counts the runs");

        // ---- B5 context suggestion ---------------------------------------------------------------------------------------
        int[] sizes = [4096, 8192, 16384, 32768, 65536];
        check(ContextAdvice.Suggest(sizes, t => t <= 32768) == (32768, true), "32K is suggested when it fits");
        check(ContextAdvice.Suggest(sizes, t => t <= 16384) == (16384, true), "else the largest size of at least 16K that fits");
        check(ContextAdvice.Suggest(sizes, t => t <= 8192) == (null, false), "nothing is suggested from sizes below 16K that merely fit");
        check(ContextAdvice.Suggest(sizes, _ => null) == (16384, false), "with no memory reading the agent minimum is suggested, to be measured when started");
        var small = new ModelRecord { Contexts = { ["8192"] = new() { Runs = 2, RanOutOfRoom = 0 } } };
        check(ContextAdvice.Suggest(sizes, t => t <= 8192, small) == (8192, true) && ContextAdvice.Note(8192, small, null).StartsWith("worked in 2 runs") && ContextAdvice.Note(4096, small, "3.1–3.6 GiB estimated") == "too small for the agent",
            "below 16K is too small for the agent unless the record shows a run there that did not run out of room");
        check(ContextAdvice.Note(65536, null, null) == "memory measured when started" && ContextAdvice.Note(32768, null, "8.0–9.1 GiB estimated") == "8.0–9.1 GiB estimated"
              && ContextAdvice.Note(32768, record, "8.0–9.1 GiB estimated") == "worked in 1 run · peak 31.0K · ran out of room in 8 runs",
            "each size shows its record first, then a real estimate, then \"memory measured when started\"");
        var worked = new ModelRecord { Contexts = { ["32768"] = new() { Runs = 3, PeakPromptTokens = 21400, MemoryGiB = 18.0 } } };
        check(ContextAdvice.Recorded(worked.At(32768)) == "worked in 3 runs · peak 21.4K · 18.0 GiB measured", "a size that worked reads \"worked in 3 runs · peak 21.4K · 18.0 GiB measured\"");
        // The library and the CLI picker: a 32K that the estimate calls tight is suggested once it has worked here.
        var sample = new GpuSample(DateTimeOffset.Now, [new GpuReading("0", "NVIDIA GeForce RTX 4070", 10, 12288, 12288 - 8.2 * 1024, 8.2 * 1024)], [], null, null);
        var seven = new ModelMemoryProfile(4.36 * 1073741824, 57344, .75 * 1073741824, 32768, "test");
        check(ModelMemory.Recommend(seven, sample).Context == 16384 && ModelMemory.Recommend(seven, sample, worked) is (true, 32768, _),
            "the record beats the estimate: 32K is suggested after it worked here, though the estimate calls it tight");
        var tiny = new ModelMemoryProfile(1e9, 1000, 1e8, 8192, "test");
        check(ModelMemory.Recommend(tiny, sample).Text.EndsWith("too small for the agent"), "a model that holds less than 16K says it is too small for the agent: " + ModelMemory.Recommend(tiny, sample).Text);

        // ---- live-test fixes: the image-model list, checks wording, names, cache cards ------------------------------------------
        var gemmaFile = ModelDeclaration.Merge(null, ModelDeclaration.FromFiles("gemma4", 262144, null, companionVision: true));
        var candidates = new List<(string Name, string Key, bool ReadsImages, bool Local)>
        {
            ("LFM3-Omni-2B-BF16", "http://127.0.0.1:8080|lfm3", true, false),
            ("Qwen2.5 Coder 7B", "qwen2.5-coder-7b-instruct-q4_k_m.gguf", false, true),
            ("gemma-4-26B-A4B-it · UD-Q4_K_M", "gemma-4-26b-a4b-it-ud-q4_k_m.gguf", gemmaFile?.ReadsImages == true, true),
            ("Inkling 2 Mini", "inkling-2-mini-q8_0.gguf", true, true),
            ("Inkling 2 Mini (running)", "inkling-2-mini-q8_0.gguf", true, false)
        };
        var lookedRecords = new Dictionary<string, ModelRecord> { ["inkling-2-mini-q8_0.gguf"] = new() { Jobs = { Visual = { Looks = 4 } } } };
        var choices = ModelRecords.ImageChoices(candidates, lookedRecords, "visual");
        check(choices.Select(c => c.Name).SequenceEqual(["LFM3-Omni-2B-BF16", "Inkling 2 Mini (running)", "gemma-4-26B-A4B-it · UD-Q4_K_M"])
              && choices.Single(c => c.Name.StartsWith("gemma")) is { Local: true, Record: "not tried for this yet", Index: 2 } && choices[1].Record == "Looked at 4 pages",
            "the image-model list has every model that declares image input, local library files with no saved connection included; a file that already runs as a connection is listed once, as the connection");
        check(ModelRecords.JobRecord(null, "computerUse") == "not tried for this yet" && ModelRecords.JobRecord(new ModelRecord { Jobs = { ComputerUse = { Steps = 14, Worked = 12 } } }, "computerUse") == "12 of 14 steps worked",
            "each choice shows its record for the job, or \"not tried for this yet\"");
        check(CodeRunStrip.ChecksHeadline(23, 0, 0, running: true) == "23 checks planned · run when the work is done"
              && CodeRunStrip.ChecksHeadline(23, 0, 0, running: false) == "23 checks not run · the request stopped before checking"
              && CodeRunStrip.ChecksHeadline(4, 2, 2, running: true) == "2 of 4 checks passed · 2 still to run" && CodeRunStrip.ChecksHeadline(4, 4, 3, running: false) == "3 of 4 checks passed",
            "checks not run yet are \"planned\" while the run goes on, and \"not run · stopped\" only after it ended without running them");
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
        check(ModelDeclaration.UseLabel("Coding agent · vision", "OCR", true) == "OCR · reads images" && ModelDeclaration.UseLabel("Coding agent · vision", null, true) == "Coding agent · vision"
              && ModelDeclaration.UseLabel("Coding agent", "Speech recognition", false) == "Speech recognition",
            "the Agent use column follows the card's specialty, like the readiness rail: OCRia-1 reads \"OCR · reads images\"");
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
