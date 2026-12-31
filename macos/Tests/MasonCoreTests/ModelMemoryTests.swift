import XCTest
@testable import MasonCore

/// A tensor for a small GGUF file: 8-bit whole numbers unless it says otherwise.
struct GgufTensor {
    var name: String
    var type: UInt32 = 24
    var shape: [UInt64]
    /// What it takes in the file.
    var bytes: Int
    init(_ name: String, _ bytes: Int) { self.name = name; shape = [UInt64(bytes)]; self.bytes = bytes }
    init(_ name: String, type: UInt32, shape: [UInt64], bytes: Int) { self.name = name; self.type = type; self.shape = shape; self.bytes = bytes }
}

/// Writes GGUF files the way llama.cpp lays them out, so the reader is tested against real bytes.
struct GgufHeader {
    enum Value {
        case u32(UInt32), u64(UInt64), i32(Int32), f32(Float), f64(Double), bool(Bool), text(String), texts([String]), ints([Int32])
    }
    var entries: [(String, Value)]
    var magic: UInt32 = 0x4655_4747
    var version: UInt32 = 3
    var tensors = [GgufTensor("blk.0.attn_q.weight", 1024)]
    var alignment = 32

    func padded(_ size: Int) -> Int { (size + alignment - 1) / alignment * alignment }

    /// The whole file: the header, then every tensor's data, each starting on the alignment.
    func file() -> Data {
        var data = bytes()
        data.append(Data(count: padded(data.count) - data.count))
        for (index, tensor) in tensors.enumerated() {
            data.append(Data(count: index + 1 < tensors.count ? padded(tensor.bytes) : tensor.bytes))
        }
        return data
    }

    /// The metadata and the list of tensors, without their data.
    func bytes() -> Data {
        var data = Data()
        func u32(_ v: UInt32) { withUnsafeBytes(of: v.littleEndian) { data.append(contentsOf: $0) } }
        func u64(_ v: UInt64) { withUnsafeBytes(of: v.littleEndian) { data.append(contentsOf: $0) } }
        func text(_ s: String) { u64(UInt64(s.utf8.count)); data.append(contentsOf: Array(s.utf8)) }
        u32(magic); u32(version); u64(UInt64(tensors.count)); u64(UInt64(entries.count))
        for (key, value) in entries {
            text(key)
            switch value {
            case .u32(let v): u32(4); u32(v)
            case .u64(let v): u32(10); u64(v)
            case .i32(let v): u32(5); u32(UInt32(bitPattern: v))
            case .f32(let v): u32(6); u32(v.bitPattern)
            case .f64(let v): u32(12); u64(v.bitPattern)
            case .bool(let v): u32(7); data.append(v ? 1 : 0)
            case .text(let v): u32(8); text(v)
            case .texts(let list): u32(9); u32(8); u64(UInt64(list.count)); list.forEach(text)
            case .ints(let list): u32(9); u32(5); u64(UInt64(list.count)); list.forEach { u32(UInt32(bitPattern: $0)) }
            }
        }
        var offset = 0
        for tensor in tensors {
            text(tensor.name); u32(UInt32(tensor.shape.count))
            tensor.shape.forEach(u64)
            u32(tensor.type); u64(UInt64(offset))
            offset += padded(tensor.bytes)
        }
        return data
    }
}

final class ModelMemoryTests: XCTestCase {
    var folder: URL!
    let gib = 1_073_741_824.0

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-memory-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder) }

    /// A GGUF file with the header and one layer of `padding` bytes.
    @discardableResult
    func write(_ name: String, _ header: GgufHeader, padding: Int = 4096) throws -> URL {
        let file = folder.appendingPathComponent(name)
        var whole = header
        whole.tensors = [GgufTensor("blk.0.attn_q.weight", padding)]
        try whole.file().write(to: file)
        return file
    }
    func size(_ file: URL) -> Double { Double((try? FileManager.default.attributesOfItem(atPath: file.path))?[.size] as? NSNumber ?? 0) }

    func testAdaptiveCacheAndMemory() throws {
        let p = "alternating."
        let file = try write("alternate.gguf", GgufHeader(entries: [
            ("general.architecture", .text("alternating")), (p+"block_count", .u32(24)), (p+"expert_count", .u32(32)),
            (p+"attention.sliding_window", .u32(1024)), (p+"attention.key_length", .u32(128)),
            (p+"attention.head_count_kv", .u32(8)),
            (p+"attention.sliding_window_pattern", .ints((1...24).map { $0 % 6 == 0 ? 0 : 1 }))
        ]))
        let original = ModelMemory.readGguf(file)
        XCTAssertEqual(original.kvBytesPerToken, 16384)
        XCTAssertEqual(original.windowBytes, 160 * 1048576)
        XCTAssertTrue(original.experts)
        let plan = CachePlan(kv: "q8_0", layers: 12)
        XCTAssertTrue(plan.valid(original.blocks))
        XCTAssertFalse(CachePlan(layers: 25).valid(original.blocks))
        let tuned = plan.configured(original)
        XCTAssertEqual(tuned.kvBytesPerToken, 8704)
        XCTAssertEqual(tuned.weightBytes, original.weightBytes, "Metal shares memory")
        let path = file.appendingPathExtension("history")
        FitObservation.save(path, tokens: 16384, gib: 6)
        XCTAssertNil(FitObservation.range(FitObservation.read(path), 16384, 6, 8))
        FitObservation.save(path, tokens: 16384, gib: 6.1)
        XCTAssertLessThan(try XCTUnwrap(FitObservation.range(FitObservation.read(path), 16384, 6, 8)).1, 7)
        XCTAssertNil(FitObservation.range(FitObservation.read(path), 32768, 6, 8))
        FitObservation.save(path, tokens: 16384, gib: 8)
        XCTAssertNil(FitObservation.range(FitObservation.read(path), 16384, 6, 8))
    }

    func testLoopedWindowCache() throws {
        let p = "inkling2_loop."
        let file = try write("loop.gguf", GgufHeader(entries: [
            ("general.architecture", .text("inkling2_loop")), (p+"block_count", .u32(24)),
            (p+"loop.start", .u32(6)), (p+"loop.end", .u32(18)), (p+"loop.count", .u32(3)),
            (p+"attention.sliding_window", .u32(1024)), (p+"attention.key_length", .u32(128)),
            (p+"attention.head_count_kv", .ints(Array(repeating: 8, count: 24))),
            (p+"attention.sliding_window_pattern", .ints((1...24).map { $0 % 6 == 0 ? 0 : 1 }))
        ]))
        let profile = ModelMemory.readGguf(file)
        XCTAssertEqual(profile.kvBytesPerToken, 32768)
        XCTAssertEqual(profile.workspaceBytes, 1.25 * ModelMemory.gib + 320 * 1048576)
    }

    func llama(context: UInt32 = 32768, architecture: String = "llama", extra: [(String, GgufHeader.Value)] = []) -> GgufHeader {
        GgufHeader(entries: [
            ("general.architecture", .text(architecture)),
            ("general.size_label", .text("7.6B")),
            ("tokenizer.ggml.tokens", .texts((0..<2000).map { "token\($0)" })),
            ("tokenizer.ggml.token_type", .ints(Array(repeating: 1, count: 2000))),
            ("\(architecture).block_count", .u32(32)),
            ("\(architecture).attention.head_count", .u32(32)),
            ("\(architecture).attention.head_count_kv", .u32(8)),
            ("\(architecture).embedding_length", .u32(4096)),
            ("\(architecture).context_length", .u32(context)),
            ("\(architecture).rope.freq_base", .f32(1_000_000)),
            ("general.flag", .bool(true)),
            ("general.ratio", .f64(0.5)),
        ] + extra)
    }

    // MARK: GGUF

    func testDraftDependsOnTargetLayersRegardlessOfFileOrArchitectureName() throws {
        let common: [(String, GgufHeader.Value)] = [
            ("general.architecture", .text("example")), ("general.type", .text("model")),
            ("tokenizer.chat_template", .text("{{ message.tool_calls }}"))
        ]
        try write("renamed.gguf", GgufHeader(entries: common + [("example.target_layers", .ints([1, 5, 9]))]), padding: 1_100_000)
        try write("main-MTP.gguf", GgufHeader(entries: common + [("example.nextn_predict_layers", .u32(1))]), padding: 1_100_000)
        try write("mmproj-F16.gguf", GgufHeader(entries: []), padding: 1_100_000)
        let files = ModelLibrary.scan([("Test", folder)])
        let draft = try XCTUnwrap(files.first { $0.name == "renamed" })
        XCTAssertEqual(draft.role, .draft)
        XCTAssertFalse(draft.startable)
        XCTAssertEqual(draft.cannotRun, LocalModel.draftExplanation)
        XCTAssertEqual(files.first { $0.name == "main-MTP" }?.role, .vision)
    }

    func testGgufKvPerTokenFromHeads() throws {
        let file = try write("model-Q4_K_M.gguf", llama(), padding: 2 * 1024 * 1024)
        let profile = ModelMemory.readGguf(file)
        XCTAssertNil(profile.unknownReason)
        XCTAssertEqual(profile.architecture, "llama")
        XCTAssertEqual(profile.sizeLabel, "7.6B")
        // 32 layers × 8 KV heads × (128 + 128) × 2 bytes: head size is the embedding over the heads.
        XCTAssertEqual(profile.kvBytesPerToken, 32 * 8 * 256 * 2)
        XCTAssertEqual(profile.weightBytes, 2 * 1024 * 1024, "what its tensors weigh, not the size of the file")
        XCTAssertEqual(profile.workspaceBytes, 0.75 * gib + ModelMemory.batchBytes(), "the compute buffer for 1,024-token micro-batches is counted")
        XCTAssertEqual(ModelMemory.batchBytes(), 0.5 * gib)
        XCTAssertEqual(profile.workspacePerToken, 0)
        XCTAssertEqual(profile.maxContext, 32768)
        XCTAssertTrue(profile.contextDeclared)
    }

    func testGgufExplicitKeyAndValueLengths() throws {
        let file = try write("m.gguf", llama(architecture: "qwen3", extra: [("qwen3.attention.key_length", .u32(128)), ("qwen3.attention.value_length", .u32(64))]))
        XCTAssertEqual(ModelMemory.readGguf(file).kvBytesPerToken, 32 * 8 * (128 + 64) * 2)
    }

    func testUnsupportedArchitectureIsUnknownButKeepsMaxContext() throws {
        let file = try write("inkling.gguf", GgufHeader(entries: [("general.architecture", .text("inkling2_loop")), ("inkling2_loop.context_length", .u32(40960))]), padding: 1_000_000)
        let profile = ModelMemory.readGguf(file)
        XCTAssertEqual(profile.unknownReason, "This GGUF architecture needs a runtime-specific memory estimate.")
        XCTAssertEqual(profile.maxContext, 40960)
        XCTAssertTrue(profile.contextDeclared)
        XCTAssertEqual(profile.weightBytes, 1_000_000)
        XCTAssertEqual(profile.architecture, "inkling2_loop")
    }

    func testUndeclaredContextAndBadHeaders() throws {
        var header = llama()
        header.entries.removeAll { $0.0 == "llama.context_length" }
        let undeclared = ModelMemory.readGguf(try write("undeclared.gguf", header))
        XCTAssertFalse(undeclared.contextDeclared)
        XCTAssertEqual(undeclared.maxContext, 4096)
        XCTAssertEqual(undeclared.capacity, 32768)
        XCTAssertEqual(ModelMemory.ladder(undeclared), [2048, 4096, 8192, 16384, 32768])

        var wrongMagic = llama(); wrongMagic.magic = 0x1234_5678
        let bad = ModelMemory.readGguf(try write("bad.gguf", wrongMagic))
        XCTAssertEqual(bad.unknownReason, ModelMemory.unreadable)
        XCTAssertEqual(bad.weightBytes, 0)
        var wrongVersion = llama(); wrongVersion.version = 1
        XCTAssertEqual(ModelMemory.readGguf(try write("v1.gguf", wrongVersion)).unknownReason, ModelMemory.unreadable)
        // A header cut short keeps what came before the cut; one cut before its architecture is unreadable.
        let whole = llama().bytes()
        let cut = folder.appendingPathComponent("cut.gguf")
        try whole.prefix(whole.count / 2).write(to: cut)
        XCTAssertEqual(ModelMemory.readGguf(cut).architecture, "llama")
        XCTAssertTrue(ModelMemory.readGguf(cut).isUnknown)
        try whole.prefix(40).write(to: cut)
        XCTAssertEqual(ModelMemory.readGguf(cut).unknownReason, ModelMemory.unreadable)

        var missing = llama()
        missing.entries.removeAll { $0.0 == "llama.block_count" }
        XCTAssertEqual(ModelMemory.readGguf(try write("missing.gguf", missing)).unknownReason, "GGUF attention metadata is insufficient for a fit estimate.")
    }

    func qwen35(layers: UInt32 = 40, mtp: UInt32 = 0, inner: UInt32 = 4096, extra: [(String, GgufHeader.Value)] = []) -> GgufHeader {
        var entries: [(String, GgufHeader.Value)] = [
            ("general.architecture", .text("qwen35")),
            ("qwen35.block_count", .u32(layers)),
            ("qwen35.context_length", .u32(262144)),
            ("qwen35.attention.head_count", .u32(16)),
            ("qwen35.attention.head_count_kv", .u32(2)),
            ("qwen35.attention.key_length", .u32(256)),
            ("qwen35.attention.value_length", .u32(256)),
            ("qwen35.full_attention_interval", .u32(4)),
            ("qwen35.ssm.state_size", .u32(128)),
            ("qwen35.ssm.inner_size", .u32(inner)),
            ("qwen35.ssm.group_count", .u32(16)),
            ("qwen35.ssm.conv_kernel", .u32(4)),
            ("qwen35.ssm.time_step_rank", .u32(32)),
        ]
        if mtp > 0 { entries.append(("qwen35.nextn_predict_layers", .u32(mtp))) }
        return GgufHeader(entries: entries + extra)
    }

    func testQwenHybridCountsOnlyAttentionLayersAndAddsRecurrentState() throws {
        let profile = ModelMemory.readGguf(try write("hybrid.gguf", qwen35()))
        XCTAssertNil(profile.unknownReason)
        // 40 layers, every 4th full attention: 10 attention layers keep a KV cache, 30 recurrent layers keep state.
        XCTAssertEqual(profile.kvBytesPerToken, 10 * 2 * (256 + 256) * 2)
        // Kept in steps: the macOS compiler times out type-checking the whole literal expression at once.
        let stateSize: Double = 128, inner: Double = 4096, groups: Double = 16, kernelTail: Double = 3
        let convolution: Double = kernelTail * (inner + 2 * groups * stateSize)
        let perLayer: Double = stateSize * inner + convolution
        let state: Double = 30 * perLayer * 8
        XCTAssertEqual(profile.workspaceBytes, 0.75 * gib + ModelMemory.batchBytes() + state)
        XCTAssertEqual(profile.maxContext, 262144)
        XCTAssertTrue(profile.basis.hasPrefix("Qwen hybrid: 10 full-attention + 30 recurrent layers"))

        // Prediction blocks sit outside the trunk and are budgeted as attention layers.
        let predicting = ModelMemory.readGguf(try write("mtp.gguf", qwen35(layers: 41, mtp: 1)))
        XCTAssertEqual(predicting.kvBytesPerToken, 11 * 2 * (256 + 256) * 2)

        let inconsistent = ModelMemory.readGguf(try write("odd.gguf", qwen35(inner: 4000)))
        XCTAssertEqual(inconsistent.unknownReason, "Qwen hybrid metadata is missing or outside the supported estimate.")
        XCTAssertEqual(inconsistent.maxContext, 262144)
        let custom = ModelMemory.readGguf(try write("custom.gguf", qwen35(extra: [("qwen35.attention.recurrent_layers", .ints([1, 2, 3]))])))
        XCTAssertEqual(custom.unknownReason, "Custom recurrent-layer maps need a dedicated estimate.")
    }

    func testSplitGgufWeighsEveryPart() throws {
        let first = try write("big-00001-of-00003.gguf", llama(), padding: 100_000)
        // The other parts have their own lists and little else.
        for (part, layer, bytes) in [(2, 1, 300_000), (3, 2, 500_000)] {
            let tensors = [GgufTensor("blk.\(layer).attn_q.weight", bytes)]
            let file = folder.appendingPathComponent("big-0000\(part)-of-00003.gguf")
            try GgufHeader(entries: [("split.no", .u32(UInt32(part - 1)))], tensors: tensors).file().write(to: file)
        }
        XCTAssertEqual(ModelMemory.parts(of: first).map(\.lastPathComponent), ["big-00001-of-00003.gguf", "big-00002-of-00003.gguf", "big-00003-of-00003.gguf"])
        XCTAssertEqual(ModelMemory.readGguf(first).weightBytes, 900_000)
        XCTAssertEqual(ModelMemory.readGguf(first).layerBytes.filter { $0 > 0 }, [100_000, 300_000, 500_000])
        let model = LocalModel(name: "big-00001-of-00003", path: first.path, bytes: 0, source: "test")
        XCTAssertEqual(model.trashItems.count, 3)
    }

    func testSafetensorsFolder() throws {
        let model = folder.appendingPathComponent("tiny")
        try FileManager.default.createDirectory(at: model, withIntermediateDirectories: true)
        let config: [String: Any] = ["model_type": "llama", "num_hidden_layers": 4, "num_attention_heads": 8, "num_key_value_heads": 2, "hidden_size": 512,
                                     "max_position_embeddings": 8192, "vocab_size": 1000, "intermediate_size": 1024]
        try JSONSerialization.data(withJSONObject: config).write(to: model.appendingPathComponent("config.json"))
        let header = try JSONSerialization.data(withJSONObject: ["w": ["dtype": "BF16", "shape": [256, 256], "data_offsets": [0, 131072]], "__metadata__": ["format": "pt"]])
        var file = Data()
        withUnsafeBytes(of: UInt64(header.count).littleEndian) { file.append(contentsOf: $0) }
        file.append(header); file.append(Data(count: 131072))
        try file.write(to: model.appendingPathComponent("model.safetensors"))
        let profile = ModelMemory.readSafetensors(model)
        XCTAssertNil(profile.unknownReason)
        XCTAssertEqual(profile.weightBytes, 256 * 256 * 2)
        XCTAssertEqual(profile.kvBytesPerToken, 2 * 4 * 2 * 64 * 2)
        XCTAssertEqual(profile.workspacePerToken, 512 * 12 + 1000 * 4)
        XCTAssertEqual(profile.maxContext, 8192)

        try JSONSerialization.data(withJSONObject: ["model_type": "mixtral"]).write(to: model.appendingPathComponent("config.json"))
        XCTAssertEqual(ModelMemory.readSafetensors(model).unknownReason, "Encoder-decoder and expert-model peaks need a runtime-specific estimate.")
    }

    // MARK: fit

    /// 4 GiB of weights, 128 KiB of KV cache per token (1 GiB at 8K) and 0.75 GiB of workspace.
    let profile = ModelMemoryProfile(weightBytes: 4 * 1_073_741_824.0, kvBytesPerToken: 131072, workspaceBytes: 0.75 * 1_073_741_824.0, maxContext: 32768, architecture: "qwen2")
    /// 8 GiB free of 16: 0.8 GiB is kept spare.
    let memory = MemoryReading(freeBytes: 8 * 1_073_741_824.0, totalBytes: 16 * 1_073_741_824.0, label: "Unified memory")

    func testAssessFitsTightAndTooLarge() {
        let fits = ModelMemory.assess(profile, memory: memory, context: 8192)
        XCTAssertEqual(fits.state, .likelyFits)
        XCTAssertEqual(fits.lowGiB!, 5.75, accuracy: 1e-9)
        XCTAssertEqual(fits.highGiB!, 4 * 1.12 + 1.15 + 0.75 * 1.5, accuracy: 1e-9)
        XCTAssertEqual(fits.spareGiB!, 0.8, accuracy: 1e-9)
        XCTAssertEqual(ModelMemory.card(fits, step: 8192, architecture: "qwen2", cpu: false, running: false).detail, "5.8–6.8 GiB at 8K · 0.8 GiB kept spare. An estimate, not a guarantee.")
        XCTAssertEqual(ModelMemory.accessibleName(fits, step: 8192), "8,192 context tokens, 5.8–6.8 GiB, Likely fits")
        XCTAssertEqual(ModelMemory.stepMemory(fits), "5.8 GiB")

        let tight = ModelMemory.assess(profile, memory: memory, context: 16384)
        XCTAssertEqual(tight.state, .tight)
        XCTAssertEqual(ModelMemory.card(tight, step: 16384, architecture: "qwen2", cpu: false, running: false).detail,
                       "6.8–7.9 GiB at 16K · other apps could push it over. Try a smaller context or close other apps.")

        let over = ModelMemory.assess(profile, memory: memory, context: 32768)
        XCTAssertEqual(over.state, .tooLarge)
        XCTAssertFalse(over.lowerBound)
        let overCard = ModelMemory.card(over, step: 32768, architecture: "qwen2", cpu: false, running: false)
        XCTAssertEqual(overCard.title, "Too big for this Mac's memory")
        XCTAssertEqual(overCard.detail, "8.8–10.2 GiB at 32K · more than the 8.0 GiB free.")

        // A context beyond the model's capacity is estimated at the capacity.
        XCTAssertEqual(ModelMemory.assess(profile, memory: memory, context: 65536).tokens, 32768)
        // The spare is 5% of the total once that is more than half a GiB.
        XCTAssertEqual(ModelMemory.assess(profile, memory: MemoryReading(freeBytes: 4 * gib, totalBytes: 8 * gib, label: "x"), context: 2048).spareGiB!, 0.5, accuracy: 1e-9)
    }

    func testUnknownEstimateIsLowerBoundOrUnverified() {
        let large = ModelMemoryProfile(weightBytes: 10 * gib, kvBytesPerToken: 0, workspaceBytes: 0, maxContext: 40960, unknownReason: ModelMemory.unsupportedArchitecture, architecture: "inkling2_loop")
        let fit = ModelMemory.assess(large, memory: memory, context: 4096)
        XCTAssertEqual(fit.state, .tooLarge)
        XCTAssertTrue(fit.lowerBound)
        XCTAssertNil(fit.lowGiB)
        XCTAssertEqual(ModelMemory.stepMemory(fit), "10.0+ GiB")
        XCTAssertEqual(ModelMemory.card(fit, step: 4096, architecture: "inkling2_loop", cpu: false, running: false).detail,
                       "The weights alone are 10.0 GiB and 8.0 GiB is free. Context memory for inkling2_loop is not estimated yet.")
        XCTAssertEqual(ModelMemory.recommend(large, memory: memory), ContextRecommendation(gpu: false, context: 2048, text: "Suggested: CPU · weights exceed free memory"))
        XCTAssertEqual(ModelMemory.summary(large, memory: memory, role: .coding), FitSummary(marks: [("✕", .tooLarge)], note: "weights alone exceed free memory"))

        let small = ModelMemoryProfile(weightBytes: 2 * gib, kvBytesPerToken: 0, workspaceBytes: 0, maxContext: 40960, unknownReason: ModelMemory.unsupportedArchitecture, architecture: "inkling2_loop")
        let unverified = ModelMemory.assess(small, memory: memory, context: 4096)
        XCTAssertEqual(unverified.state, .unverified)
        XCTAssertEqual(ModelMemory.card(unverified, step: 4096, architecture: "inkling2_loop", cpu: false, running: false).detail,
                       "The weights are 2.0 GiB. Context memory for inkling2_loop is not estimated, so fit is checked when it starts.")
        XCTAssertEqual(ModelMemory.recommend(small, memory: memory), ContextRecommendation(gpu: true, context: 2048, text: "Suggested starting point: GPU · 2K · fit unverified"))
        XCTAssertEqual(ModelMemory.summary(small, memory: memory, role: .coding).note, "fit unverified")
        XCTAssertEqual(ModelMemory.ladder(small), [2048, 4096, 8192, 16384, 32768, 40960])
    }

    func testWaitingWithoutAReading() {
        let fit = ModelMemory.assess(profile, memory: nil, context: 8192)
        XCTAssertEqual(fit.state, .waiting)
        XCTAssertEqual(ModelMemory.stepMemory(fit), "— GiB")
        XCTAssertEqual(ModelMemory.assess(profile, memory: MemoryReading(freeBytes: 0, totalBytes: 0, label: "x"), context: 8192).state, .waiting)
    }

    func testCardForCpuAndRunning() {
        let fit = ModelMemory.assess(profile, memory: memory, context: 8192)
        XCTAssertEqual(ModelMemory.card(fit, step: 8192, architecture: "qwen2", cpu: true, running: false).detail, "Runs from system RAM. Available RAM is not checked here, and CPU turns are much slower.")
        XCTAssertEqual(ModelMemory.card(fit, step: 8192, architecture: "qwen2", cpu: false, running: true).title, "Running · memory is already in use")
    }

    // MARK: ladder and recommendation

    func testLadderSteps() {
        func steps(_ max: Int) -> [Int] { ModelMemory.ladder(ModelMemoryProfile(weightBytes: 1, kvBytesPerToken: 1, workspaceBytes: 0, maxContext: max)) }
        XCTAssertEqual(steps(32768), [2048, 4096, 8192, 16384, 32768])
        XCTAssertEqual(steps(40960), [2048, 4096, 8192, 16384, 32768, 40960])
        XCTAssertEqual(steps(40960).map(ModelMemory.label), ["2K", "4K", "8K", "16K", "32K", "40K"])
        // Every size is there, however many: nothing is dropped.
        XCTAssertEqual(steps(131072), [2048, 4096, 8192, 16384, 32768, 65536, 131072])
        XCTAssertEqual(steps(262144), [2048, 4096, 8192, 16384, 32768, 65536, 131072, 262144])
        XCTAssertEqual(ModelMemory.label(131072), "128K")
        XCTAssertEqual(ModelMemory.label(128000), "128K")
        XCTAssertEqual(ModelMemory.label(32000), "32K")
        XCTAssertEqual(ModelMemory.label(16384), "16K")
        XCTAssertEqual(ModelMemory.label(2048), "2K")
        XCTAssertEqual(ModelMemory.label(512), "512")
        XCTAssertEqual(steps(128000), [2048, 4096, 8192, 16384, 32768, 65536, 128000])
        XCTAssertEqual(steps(128000).map(ModelMemory.label).last, "128K")
        XCTAssertEqual(steps(1024), [1024])
        XCTAssertEqual(steps(3000), [2048, 3000])
    }

    func testRecommend() {
        XCTAssertEqual(ModelMemory.recommend(profile, memory: memory), ContextRecommendation(gpu: true, context: 8192, text: "Suggested: 8K on GPU · largest likely fit"))
        // Room for everything: the suggestion goes up to the model's maximum, whatever it is.
        let roomy = MemoryReading(freeBytes: 64 * gib, totalBytes: 128 * gib, label: "Unified memory")
        var long = profile; long.maxContext = 131072
        XCTAssertEqual(ModelMemory.recommend(long, memory: roomy).context, 131072)
        long.maxContext = 262144
        XCTAssertEqual(ModelMemory.recommend(long, memory: MemoryReading(freeBytes: 400 * gib, totalBytes: 512 * gib, label: "Unified memory")).context, 262144)
        // Weights fit but even a small context is tight: the CPU, because the GPU has little headroom.
        let heavy = ModelMemoryProfile(weightBytes: 6 * gib, kvBytesPerToken: 131072, workspaceBytes: 0.75 * gib, maxContext: 32768)
        XCTAssertEqual(ModelMemory.assess(heavy, memory: memory, context: 512).state, .tight)
        XCTAssertEqual(ModelMemory.recommend(heavy, memory: memory), ContextRecommendation(gpu: false, context: 2048, text: "Suggested: CPU · GPU headroom is limited"))
        // Weights larger than free memory.
        let huge = ModelMemoryProfile(weightBytes: 9 * gib, kvBytesPerToken: 131072, workspaceBytes: 0.75 * gib, maxContext: 32768)
        XCTAssertEqual(ModelMemory.recommend(huge, memory: memory).text, "Suggested: CPU · weights exceed free memory")
        // No reading: a starting point whose fit is unverified.
        XCTAssertEqual(ModelMemory.recommend(profile, memory: nil), ContextRecommendation(gpu: true, context: 2048, text: "Suggested starting point: GPU · 2K · fit unverified"))
    }

    func testListSummary() {
        let summary = ModelMemory.summary(profile, memory: memory, role: .coding)
        XCTAssertEqual(summary.symbols, "●●●◐○")
        XCTAssertEqual(summary.note, "just fits at 16K", "8K fits with room to spare, but it is too small for coding")
        let heavy = ModelMemoryProfile(weightBytes: 6 * gib, kvBytesPerToken: 131072, workspaceBytes: 0.75 * gib, maxContext: 32768)
        XCTAssertEqual(ModelMemory.summary(heavy, memory: memory, role: .coding).note, "just fits at 8K", "the largest size that just fits, as the Files table says it")
        let huge = ModelMemoryProfile(weightBytes: 9 * gib, kvBytesPerToken: 131072, workspaceBytes: 0.75 * gib, maxContext: 32768)
        let none = ModelMemory.summary(huge, memory: memory, role: .coding)
        XCTAssertEqual(none.symbols, "✕")
        XCTAssertEqual(none.note, "needs \(ModelMemory.one(ModelMemory.assess(huge, memory: memory, context: 2048).lowGiB!))+ GiB · try CPU")
        XCTAssertEqual(ModelMemory.summary(profile, memory: memory, role: .embeddings).note, "Mason can't run it")
        XCTAssertEqual(ModelMemory.summary(profile, memory: memory, role: .projector).note, "vision companion")
        // A model that declares 8K gets three dots.
        var short = profile; short.maxContext = 8192
        XCTAssertEqual(ModelMemory.summary(short, memory: memory, role: .coding).symbols, "●●●")
    }

    // MARK: words

    func testParseContextQuantizationAndRepository() {
        XCTAssertEqual(ModelMemory.parseContext("16384"), 16384)
        XCTAssertEqual(ModelMemory.parseContext("16k"), 16384)
        XCTAssertEqual(ModelMemory.parseContext("16K"), 16384)
        XCTAssertNil(ModelMemory.parseContext("sixteen"))
        XCTAssertNil(ModelMemory.parseContext("k"))
        XCTAssertEqual(ModelMemory.parseContext("1m"), 1_048_576)
        XCTAssertEqual(ModelMemory.quantization("Qwen2.5-Coder-7B-Instruct-Q4_K_M"), "Q4_K_M")
        XCTAssertEqual(ModelMemory.quantization("granite-IQ4_XS-00001-of-00002"), "IQ4_XS")
        XCTAssertEqual(ModelMemory.quantization("model.bf16"), "BF16")
        XCTAssertEqual(ModelMemory.quantization("qwen2.5-coder-7b"), "")
        XCTAssertEqual(ModelMemory.grouped(32768), "32,768")
        XCTAssertEqual(ModelMemory.grouped(262144), "262,144")
        XCTAssertEqual(ModelMemory.grouped(512), "512")

        let cached = LocalModel(name: "qwen2.5-coder-7b-instruct-q4_k_m", path: "/Users/me/.cache/huggingface/hub/models--Qwen--Qwen2.5-Coder-7B-Instruct-GGUF/snapshots/abc/qwen2.5-coder-7b-instruct-q4_k_m.gguf", bytes: 1, source: "Hugging Face cache")
        XCTAssertEqual(cached.repository, "Qwen/Qwen2.5-Coder-7B-Instruct-GGUF")
        let downloaded = LocalModel(name: "m", path: ModelLibrary.downloadFolder.appendingPathComponent("bartowski--Some-GGUF/m.gguf").path, bytes: 1, source: "Mason downloads")
        XCTAssertEqual(downloaded.repository, "bartowski/Some-GGUF")
        XCTAssertNil(LocalModel(name: "m", path: "/tmp/models/m.gguf", bytes: 1, source: "Folder").repository)
        XCTAssertEqual(cached.quantization, "Q4_K_M")
    }

    func testExplanationMentionsCapacityAndBasis() {
        let text = ModelMemory.explanation(profile)
        XCTAssertTrue(text.hasPrefix("Model capacity: 32,768 tokens. "))
        var unknown = profile; unknown.unknownReason = ModelMemory.unsupportedArchitecture; unknown.contextDeclared = false
        XCTAssertTrue(ModelMemory.explanation(unknown).hasPrefix("Model capacity unavailable. This GGUF architecture needs a runtime-specific memory estimate. Based on"))
    }
}
