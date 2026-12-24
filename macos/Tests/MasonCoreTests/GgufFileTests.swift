import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// docs/design/model-fit.md, sections 3, 6, 8 and 9: what one reading of a GGUF file says, on this Mac or on Hugging Face.
final class GgufFileTests: XCTestCase {
    var folder: URL!
    let mb = 1_048_576

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-gguf-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder) }

    /// A four-layer model with these tensors.
    func model(_ tensors: [GgufTensor], more: [(String, GgufHeader.Value)] = []) -> GgufHeader {
        var entries: [(String, GgufHeader.Value)] = [("general.architecture", .text("llama")), ("llama.block_count", .u32(4))]
        entries += [("llama.context_length", .u32(32768)), ("llama.embedding_length", .u32(64))]
        entries += [("llama.attention.head_count", .u32(4)), ("llama.attention.head_count_kv", .u32(4))]
        return GgufHeader(entries: entries + more, tensors: tensors)
    }
    /// Tables on the processor, layers that weigh 1, 2, 3 and 4 MB, and maybe an output table.
    func uneven(output: Bool) -> [GgufTensor] {
        var tensors = [GgufTensor("token_embd.weight", 5 * mb), GgufTensor("per_layer_token_embd.weight", 7 * mb)]
        for layer in 0..<4 { tensors.append(GgufTensor("blk.\(layer).ffn_up.weight", (layer + 1) * mb)) }
        tensors.append(GgufTensor("output_norm.weight", mb))
        if output { tensors.append(GgufTensor("output.weight", 6 * mb)) }
        return tensors
    }
    func write(_ name: String, _ data: Data) throws -> LocalModel {
        let file = folder.appendingPathComponent(name)
        try data.write(to: file)
        return LocalModel(name: file.deletingPathExtension().lastPathComponent, path: file.path, bytes: Int64(data.count), source: "test")
    }
    func megabytes(_ bytes: Double?) -> Double? { bytes.map { $0 / Double(mb) } }

    // MARK: the estimate

    func testTablesTheOutputCopyAndUnevenLayersAreCounted() throws {
        let own = ModelMemory.readGguf(URL(fileURLWithPath: try write("own.gguf", model(uneven(output: true)).file()).path))
        XCTAssertTrue(own.weightsKnown)
        XCTAssertEqual(megabytes(own.hostBytes), 12); XCTAssertEqual(own.tiedBytes, 0)
        XCTAssertEqual(megabytes(own.weightBytes), 29, "a Mac's memory is shared, so the tables count")
        XCTAssertEqual(own.layerBytes.map { $0 / Double(mb) }, [1, 2, 3, 4])

        let tied = ModelMemory.readGguf(URL(fileURLWithPath: try write("tied.gguf", model(uneven(output: false)).file()).path))
        XCTAssertEqual(megabytes(tied.tiedBytes), 5); XCTAssertEqual(megabytes(tied.weightBytes), 28, "with a copy of the token table")
        XCTAssertEqual(megabytes(tied.onProcessor.weightBytes), 23, "the processor needs no copy")
        // -ngl N is the output and the last N - 1 layers.
        XCTAssertEqual(megabytes(tied.chipBytes(layers: 1)), 6)
        XCTAssertEqual(megabytes(tied.chipBytes(layers: 3)), 13)
        XCTAssertTrue(CachePlan(layers: 3).detail(tied).contains("3/4 GPU layers with "), CachePlan(layers: 3).detail(tied))
    }

    func testKnownWeightsHaveASmallMargin() {
        let gib = ModelMemory.gib
        var profile = ModelMemoryProfile(weightBytes: 10 * gib, kvBytesPerToken: 0, workspaceBytes: 0, maxContext: 32768)
        let memory = MemoryReading(freeBytes: 100 * gib, totalBytes: 100 * gib, label: "Shared memory")
        XCTAssertEqual(ModelMemory.assess(profile, memory: memory, context: 4096).highGiB ?? 0, 11.2, accuracy: 0.001)
        profile.weightsKnown = true
        XCTAssertEqual(ModelMemory.assess(profile, memory: memory, context: 4096).highGiB ?? 0, 10.2, accuracy: 0.001)
    }

    func testPredictionLayersWeighNothingButAreCounted() throws {
        let header = model(uneven(output: true), more: [("llama.nextn_predict_layers", .u32(1))])
        let profile = ModelMemory.readGguf(URL(fileURLWithPath: try write("mtp.gguf", header.file()).path))
        XCTAssertEqual(profile.blocks, 4)
        XCTAssertEqual(profile.layerBytes.map { $0 / Double(mb) }, [1, 2, 3, 0])
        XCTAssertEqual(megabytes(profile.weightBytes), 25)
        XCTAssertEqual(megabytes(profile.chipBytes(layers: 2)), 7, "the output and the layer that isn't loaded")
    }

    func testAListThatCannotBeReadLeavesTheSize() throws {
        // The second offset goes back, which no file has.
        var bytes = model([GgufTensor("blk.0.a.weight", 64), GgufTensor("blk.1.a.weight", 64), GgufTensor("blk.2.a.weight", 64)]).bytes()
        let length = bytes.count
        bytes.replaceSubrange((length - 8)..<length, with: Data(count: 8))
        bytes.append(Data(count: 4096))
        let file = try write("odd.gguf", bytes), profile = ModelMemory.readGguf(URL(fileURLWithPath: file.path))
        XCTAssertFalse(profile.weightsKnown); XCTAssertEqual(profile.weightBytes, Double(bytes.count)); XCTAssertNil(file.incomplete)
    }

    func testEveryPartOfASplitFileIsAdded() throws {
        let first = try write("big-00001-of-00002.gguf", model([GgufTensor("token_embd.weight", 2 * mb), GgufTensor("blk.0.a.weight", mb)]).file())
        XCTAssertEqual(first.cannotRun, "Needs local files: 1 of 2 shards are present."); XCTAssertFalse(first.startable)
        let rest = GgufHeader(entries: [("split.no", .u32(1))], tensors: [GgufTensor("blk.1.a.weight", 3 * mb), GgufTensor("output.weight", 4 * mb)]).file()
        _ = try write("big-00002-of-00002.gguf", rest)
        let whole = LocalModel(name: first.name, path: first.path, bytes: first.bytes, source: "test")
        XCTAssertNil(whole.incomplete); XCTAssertTrue(whole.startable)
        let profile = ModelMemory.readGguf(URL(fileURLWithPath: first.path))
        XCTAssertEqual(megabytes(profile.weightBytes), 10); XCTAssertEqual(profile.tiedBytes, 0, "the output table is in the second part")
        // The second part is cut off.
        _ = try write("big-00002-of-00002.gguf", rest.prefix(rest.count - mb))
        let cut = LocalModel(name: first.name, path: first.path, bytes: first.bytes, source: "test")
        XCTAssertTrue(cut.incomplete?.hasPrefix("This file is incomplete") == true)
    }

    func testMissingPartsAreCountedAndACutPartIsIncomplete() throws {
        let part = model([GgufTensor("blk.0.a.weight", mb)]).file()
        let missing = try write("three-00001-of-00003.gguf", part)
        XCTAssertEqual(missing.verdict, "Needs local files: 1 of 3 shards are present."); XCTAssertFalse(missing.startable)
        let cut = try write("cut-00001-of-00003.gguf", part.prefix(part.count / 2))
        XCTAssertEqual(cut.verdict, GgufFile.incomplete); XCTAssertFalse(cut.startable)
    }

    func testPredictionLayersThatWereStrippedDoNotTakeOthersWithThem() throws {
        // Six layers of which two predict; the file only has the four real ones.
        var header = model(uneven(output: true), more: [("llama.nextn_predict_layers", .u32(2))])
        header.entries[1] = ("llama.block_count", .u32(6))
        let profile = ModelMemory.readGguf(URL(fileURLWithPath: try write("stripped.gguf", header.file()).path))
        XCTAssertEqual(profile.layerBytes.map { $0 / Double(mb) }, [1, 2, 3, 4, 0, 0])
        XCTAssertEqual(megabytes(profile.weightBytes), 29)
        XCTAssertEqual(megabytes(profile.chipBytes(layers: 4)), 11, "the output, two that aren't loaded and the last real one")
    }

    func testNumbersNoModelHasDoNotStopMason() throws {
        let huge = Double(UInt64.max)
        let entries: [(String, GgufHeader.Value)] = [("general.parameter_count", .u64(.max)), ("general.sampling.top_k", .u64(.max)), ("general.sampling.temp", .f32(.infinity))]
        let file = try write("huge.gguf", model(uneven(output: true), more: entries).file())
        XCTAssertNil(ModelAbilities.fromFile(file, home: folder).parameters)
        let top = try XCTUnwrap(Generation.fields.first { $0.key == "top_k" })
        let recommended = try XCTUnwrap(GgufFile.at(file.path)?.sampling)
        XCTAssertEqual(Generation.Defaults(file: recommended).shown(top), "Model default")
        for wrong in [huge, .infinity, .nan, -1] { XCTAssertEqual(Generation.Defaults(engine: ["top_k": wrong]).shown(top), "Model default") }
        XCTAssertEqual(Generation.Defaults(file: ["top_k": huge], engine: ["top_k": 40]).shown(top), "40 · server default")
        XCTAssertEqual(Generation.Defaults(file: ["top_k": 0]).shown(top), "0 · set by the model", "0 turns it off")
        XCTAssertFalse(Generation.shown(huge, top).isEmpty)

        let declared = ModelAbilities.parseHub(["gguf": ["total": NSNumber(value: huge), "context_length": NSNumber(value: huge)] as [String: Any]])
        XCTAssertNil(declared.parameters); XCTAssertEqual(declared.contextTrain, Int(Int32.max))
        XCTAssertEqual(Int64(bounded: .nan), 0); XCTAssertEqual(Int64(bounded: -5), 0); XCTAssertEqual(Int64(bounded: .infinity), 1 << 60)
        XCTAssertGreaterThan(PickSizing.needed(weights: 1 << 50, context: Int(Int32.max)), 0)
        let hash = String(repeating: "a", count: 64)
        func sibling(_ name: String, _ size: Int64) -> [String: Any] { ["rfilename": name, "lfs": ["sha256": hash, "size": NSNumber(value: size)] as [String: Any]] }
        XCTAssertTrue(Hub.builds(siblings: [sibling("a-00001-of-00000.gguf", 5), sibling("b.gguf", .max), sibling("c.gguf", -1)]).isEmpty)
    }

    func testOffsetsNoFileHasAreRefused() {
        func last(_ offset: UInt64) -> GgufTensors? {
            GgufTensors.from([GgufTensors.Entry(name: "blk.0.a.weight", elements: 1, type: 99, offset: offset)], data: 64, length: 1000)
        }
        XCTAssertNotNil(last(100)); XCTAssertNil(last(.max)); XCTAssertNil(last(1 << 51))
        let vast = GgufTensors.Entry(name: "blk.0.a.weight", elements: .infinity, type: 0, offset: 0)
        XCTAssertNil(GgufTensors.from([vast], data: 64, length: 1000))
        // The most parts there can be, each as large as is believed.
        XCTAssertNotNil(GgufTensors.sum(Array(repeating: last(1 << 50), count: 999)))
    }

    func testAReadThatFailedIsTriedAgain() throws {
        final class Broken: HeaderBytes {
            let length: Int64 = 1000
            func bytes(at offset: Int64, count: Int) throws -> [UInt8] { throw MasonError("The disk didn't answer.") }
        }
        let before = GgufFile.opening
        defer { GgufFile.opening = before }
        GgufFile.opening = { _ in Broken() }
        let file = try write("later.gguf", model(uneven(output: true)).file())
        XCTAssertEqual(ModelMemory.read(file).unknownReason, ModelMemory.unreadable); XCTAssertFalse(GgufFile.settled(file.path))
        XCTAssertEqual(ModelAbilities.fromFile(file, home: folder).unreadable, true)
        GgufFile.opening = before
        XCTAssertEqual(ModelMemory.read(file).layerBytes.count, 4); XCTAssertTrue(GgufFile.settled(file.path))
        XCTAssertNil(ModelAbilities.fromFile(file, home: folder).unreadable)
    }

    // MARK: a file that was cut off

    func testACutFileSaysSo() async throws {
        let whole = model([GgufTensor("blk.0.a.weight", 30 * mb)]).file()
        let half = try write("half.gguf", whole.prefix(15 * mb))
        let said = try XCTUnwrap(half.incomplete)
        let pattern = #"^This file is incomplete: [0-9.]+ of [0-9.]+ MB is here\. Download it again\.$"#
        XCTAssertNotNil(said.range(of: pattern, options: .regularExpression), said)
        XCTAssertEqual(half.verdict, said); XCTAssertEqual(half.cannotRun, said); XCTAssertFalse(half.startable)
        do { _ = try await ModelServer.start(half, runtime: "/none") { _ in }; XCTFail("it can't be loaded") } catch { XCTAssertEqual((error as? MasonError)?.description, said) }
        XCTAssertNil(try write("whole.gguf", whole).incomplete)
        // The numbers would read the same.
        XCTAssertEqual(try write("almost.gguf", whole.dropLast(1)).incomplete, GgufFile.incomplete)

        let header = model(uneven(output: true)).bytes()
        XCTAssertEqual(try write("list.gguf", header.prefix(header.count - 20)).incomplete, GgufFile.incomplete, "inside the list")
        XCTAssertEqual(try write("meta.gguf", header.prefix(60)).incomplete, GgufFile.incomplete, "inside the metadata")
        // Not a GGUF file at all: nothing says it was cut.
        XCTAssertNil(try write("other.gguf", Data(repeating: 7, count: 500)).incomplete)
    }

    func testALastTensorOfAnUnknownTypeIsCheckedByItsOffset() throws {
        let unknown = GgufTensor("blk.1.a.weight", type: 99, shape: [1_000_000], bytes: 100)
        let whole = model([GgufTensor("blk.0.a.weight", 4096), unknown]).file()
        XCTAssertNil(try write("new.gguf", whole).incomplete)
        XCTAssertNil(try write("newer.gguf", whole.dropLast(99)).incomplete)
        XCTAssertEqual(try write("cut.gguf", whole.dropLast(200)).incomplete, GgufFile.incomplete)
    }

    func testTheLastTensorsSizeAndTheAlignmentCount() throws {
        // Q4_K: 144 bytes for every 256 values.
        var header = model([GgufTensor("blk.0.a.weight", type: 12, shape: [256, 10], bytes: 1440)], more: [("general.alignment", .u32(4096))])
        header.alignment = 4096
        let whole = header.file()
        XCTAssertEqual(whole.count, 4096 + 1440)
        XCTAssertNil(try write("q4.gguf", whole).incomplete)
        XCTAssertNotNil(try write("q4cut.gguf", whole.dropLast(1)).incomplete)
    }

    // MARK: calling tools

    func testOnlyATemplateThatWritesToolsDeclaresThem() {
        let writes = [
            "{% for call in message.tool_calls %}{{ call.name }}{% endfor %}",
            "{{ message['tool_calls'] | tojson }}",
            "{%- set calls = message.get('tool_calls') -%}",
            "{{ messages[i - 1].tool_calls[0].name }}",
            "{% for t in tools %}{{ t }}{% endfor %}",
            "{% set list = tools %}",
            "{%- if tools %}{{- tools | tojson }}{%- endif %}",
            "{{ {'a': {'b': 1}} }}{{ tools }}",
            "{{ render(tools=tools) }}",
        ]
        for template in writes { XCTAssertEqual(ModelAbilities.template(template).tools, true, template) }
        let silent = [
            "{% if tools %}You have tools.{% endif %}",
            "{%- elif message.tool_calls %}x",
            "{% macro show(tools) %}x{% endmacro %}",
            "{% set tools = none %}",
            "{{ raise_exception('No tool_calls here: ' + message.tool_calls) }}",
            "{# {{ message.tool_calls }} #}",
            "tool_calls and tools in plain text",
            "{{ 'the tool_calls and tools' }}",
            "{% set has = message.tool_calls is defined %}",
            "{% set has = (message.tool_calls) is defined %}",
            "{{ 'x' if message.tool_calls }}",
            "{% set plain = not (message['tool_calls']) %}",
            "{% set both = a and messages[0].tool_calls %}",
            "{{ my_tools }}",
        ]
        for template in silent { XCTAssertNil(ModelAbilities.template(template).tools, template) }
        // A template that stops inside a tag, a quote or a comment is read as far as it goes.
        for cut in ["{", "{{", "{%", "{{ '", "{{ \"tools", "{{ 'a\\", "{#", "{# x", "{{ x }", "{{ x['tools'", "{{ .tools", "{{ )tools"] { _ = ModelAbilities.template(cut) }
        XCTAssertEqual(ModelAbilities.template("{{ tools").tools, true)
    }

    func testATemplateMadeToBeSlowIsReadAtOnce() {
        let many = 60_000
        let chain = "{{ x if not x" + String(repeating: ".tools", count: many) + " }}"
        let deep = "{{ x if not x" + String(repeating: "[0]", count: many) + ".tools }}"
        let nested = "{{ x if not " + String(repeating: "(", count: many) + "tools" + String(repeating: ")", count: many) + " }}"
        let open = "{{ x if not x" + String(repeating: ".get('tools'", count: many) + " }}"
        let started = Date()
        XCTAssertNil(ModelAbilities.template(chain).tools)
        XCTAssertNil(ModelAbilities.template(deep).tools)
        XCTAssertNil(ModelAbilities.template(nested).tools)
        _ = ModelAbilities.template(open)
        XCTAssertLessThan(Date().timeIntervalSince(started), 20)
    }

    // MARK: recommended settings

    func testAnEmptySettingShowsWhatIsUsed() throws {
        let entries: [(String, GgufHeader.Value)] = [("general.sampling.temp", .f32(0.005)), ("general.sampling.top_k", .i32(20)), ("general.sampling.penalty_repeat", .f32(1.1))]
        let file = try write("sampled.gguf", model(uneven(output: true), more: entries).file())
        let recommended = try XCTUnwrap(GgufFile.at(file.path)?.sampling)
        XCTAssertEqual(recommended.keys.sorted(), ["repeat_penalty", "temperature", "top_k"])
        let engine = Generation.Defaults.engine(["default_generation_settings": ["params": ["temperature": 0.004999999888241291, "top_k": 40, "top_p": 0.95, "seed": 4_294_967_295]]])
        func shown(_ key: String, _ defaults: Generation.Defaults) throws -> String {
            defaults.shown(try XCTUnwrap(Generation.fields.first { $0.key == key }))
        }
        XCTAssertEqual(try shown("temperature", .init(file: recommended)), "0.005 · set by the model")
        XCTAssertEqual(try shown("temperature", .init(file: recommended, engine: engine)), "0.005 · set by the model")
        XCTAssertEqual(try shown("top_k", .init(file: recommended, engine: engine)), "40 · server default", "the engine was started with another one")
        XCTAssertEqual(try shown("top_p", .init(file: recommended, engine: engine)), "0.95 · server default")
        XCTAssertEqual(try shown("min_p", .init(file: recommended, engine: engine)), "Model default")
        XCTAssertEqual(try shown("seed", .init(file: recommended, engine: engine)), "Model default")
    }

    // MARK: a file on Hugging Face

    func repository(_ builds: [HubBuild], task: String = "") -> HubRepository {
        HubRepository(id: "maker/Example-GGUF", revision: UUID().uuidString, license: "", gated: false, builds: builds, task: task)
    }

    func testAHeaderIsReadWithoutTheRestOfTheFile() async throws {
        let whole = model(uneven(output: true), more: [("tokenizer.chat_template", .text("{{ tools }}"))]).file()
        let server = try RangeFileServer(content: whole, mode: .slow)
        defer { server.stop() }
        let build = HubBuild(file: "Example Q4_K_M.gguf", bytes: Int64(whole.count), sha256: "")
        let projector = HubBuild(file: "mmproj-F16.gguf", bytes: Int64(2 * mb), sha256: "")
        let listed = repository([build, projector], task: "image-text-to-text")
        XCTAssertNil(HubFile.kept(build, in: listed))
        let file = try await HubFile.read(build, in: listed, site: server.site, allowLoopbackHTTP: true)
        XCTAssertEqual(file.declared.toolCalls, true); XCTAssertEqual(file.declared.vision, true)
        XCTAssertEqual(file.profile.layerBytes.count, 4); XCTAssertEqual(file.profile.projectorBytes, Double(2 * mb))
        XCTAssertEqual(HubFile.kept(build, in: listed), file, "kept while Mason is open")
        for _ in 0..<100 where server.seen.first?.sent == nil { try await Task.sleep(nanoseconds: 50_000_000) }
        let seen = try XCTUnwrap(server.seen.first)
        XCTAssertEqual(server.seen.count, 1); XCTAssertEqual(seen.range, "bytes=0-67108863")
        XCTAssertLessThan(try XCTUnwrap(seen.sent), whole.count / 2, "it stops when the list ends")

        // The card has nothing to load, and says where the figures come from.
        let memory = CardMemory.now(loaded: [])
        let setup = CardSetup.placed(file.profile, memory: memory.reading(stopping: []))
        let card = ModelCard(name: "Example", path: "x", setup: setup, running: nil, inUse: nil, memory: memory, profile: file.profile, repository: listed.id)
        XCTAssertEqual(card.stateLine, "On Hugging Face · maker"); XCTAssertTrue(card.buttons.isEmpty)
        XCTAssertEqual(card.remembers, "Worked out from the file on Hugging Face.")
    }

    func testReadingStopsAtTheLimitAndSaysWhenItFails() async throws {
        XCTAssertEqual(HubBytes.limit, 64 * 1024 * 1024)
        let whole = model(uneven(output: true), more: [("general.description", .text(String(repeating: "x", count: 200_000)))]).file()
        let server = try RangeFileServer(content: whole)
        defer { server.stop() }
        let capped = try HubBytes(server.site.appendingPathComponent("a.gguf"), allowLoopbackHTTP: true, cap: 100_000)
        let file = try await HubFile.header(capped)
        XCTAssertEqual(file.architecture, "llama"); XCTAssertNil(file.tensors); XCTAssertFalse(file.cut, "the limit is Mason's, not the end of the file")
        // Not a model.
        let other = try RangeFileServer(content: Data(repeating: 1, count: 5000))
        defer { other.stop() }
        let build = HubBuild(file: "a.gguf", bytes: 5000, sha256: ""), listed = repository([build])
        do { _ = try await HubFile.read(build, in: listed, site: other.site, allowLoopbackHTTP: true); XCTFail("it isn't a model") } catch {}
        XCTAssertNil(HubFile.kept(build, in: listed))
        XCTAssertThrowsError(try HubBytes(try XCTUnwrap(URL(string: "https://example.com/a.gguf"))))
    }

    func testNothingPastTheLimitIsReadWhenItAllComesAtOnce() throws {
        let url = try XCTUnwrap(URL(string: "https://huggingface.co/a/b/resolve/c/d.gguf"))
        let source = try HubBytes(url, cap: 1000), session = URLSession(configuration: .ephemeral)
        defer { session.invalidateAndCancel() }
        source.urlSession(session, dataTask: session.dataTask(with: url), didReceive: Data(repeating: 7, count: 5000))
        XCTAssertEqual(try source.bytes(at: 0, count: 24).count, 1000)
        XCTAssertThrowsError(try source.bytes(at: 990, count: 20))
    }

    func testAHeaderThatKeepsComingSlowlyIsGivenUp() async throws {
        let long = model(uneven(output: true), more: [("general.description", .text(String(repeating: "x", count: 4 * mb)))]).file()
        let server = try RangeFileServer(content: long, mode: .slow)
        defer { server.stop() }
        XCTAssertEqual(HubBytes.patience, 90)
        let source = try HubBytes(server.site.appendingPathComponent("a.gguf"), allowLoopbackHTTP: true), started = Date()
        do { _ = try await HubFile.header(source, within: 0.5); XCTFail("it takes twelve seconds") } catch {}
        XCTAssertLessThan(Date().timeIntervalSince(started), 8)
    }

    func testATokenGoesToHuggingFaceOnly() throws {
        func sent(_ url: String) throws -> URLRequest { HubBytes.request(try XCTUnwrap(URL(string: url)), token: "t", cap: 100) }
        let hub = try sent("https://huggingface.co/a/b/resolve/c/d.gguf")
        XCTAssertEqual(hub.value(forHTTPHeaderField: "Authorization"), "Bearer t")
        XCTAssertEqual(hub.value(forHTTPHeaderField: "Range"), "bytes=0-99"); XCTAssertEqual(hub.value(forHTTPHeaderField: "User-Agent"), "MasonAgent")
        for url in ["https://cdn.hf.co/x", "http://huggingface.co/x", "https://huggingface.co.example.com/x"] {
            XCTAssertNil(try sent(url).value(forHTTPHeaderField: "Authorization"), url)
        }
    }

    func testOneHeaderRatesTheOtherBuilds() throws {
        let data = model(uneven(output: false)).file(), at = try write("sample.gguf", data)
        let header = try XCTUnwrap(GgufFile.at(at.path)), tensors = try XCTUnwrap(header.tensors)
        let size: Int64 = Int64(24 * mb)
        let build = HubBuild(file: "Q4_K_M.gguf", bytes: size, sha256: "")
        let file = HubFile(header: header, tensors: tensors, build: build, projector: nil)
        XCTAssertEqual(file.profile(for: build), file.profile)
        // Metal keeps a second copy of the token table for the output; the processor, an Intel Mac's engine, needs none.
        let copies = MacMemory.read().processor ? 0.0 : 1.0
        // Twice the size: the tables stay 12 MB, and the other 12 MB become 36.
        let large = file.profile(for: HubBuild(file: "Q8_0.gguf", bytes: size * 2, sha256: ""))
        XCTAssertEqual(megabytes(large.hostBytes), 12)
        XCTAssertEqual(large.layerBytes.map { $0 / Double(mb) }, [3, 6, 9, 12])
        XCTAssertEqual(megabytes(large.tiedBytes), 15 * copies)
        XCTAssertEqual(megabytes(large.weightBytes), 45 + 15 * copies)
        XCTAssertEqual(large.kvBytesPerToken, file.profile.kvBytesPerToken, "the context costs the same")
        // Half the size: everything halves.
        let small = file.profile(for: HubBuild(file: "Q2_K.gguf", bytes: size / 2, sha256: ""))
        XCTAssertEqual(megabytes(small.hostBytes), 6); XCTAssertEqual(megabytes(small.weightBytes), 11.5 + 2.5 * copies)
    }

    func testHelpersOfAnotherModelAreNotSampled() {
        for name in ["mtp-Example-Q8_0.gguf", "MTP/Example-Q8_0.gguf", "Example-draft-Q8_0.gguf", "Example-DFlash-Q8_0.gguf"] {
            XCTAssertTrue(HubBuild(file: name, bytes: 1, sha256: "").helpsAnother, name)
        }
        XCTAssertFalse(HubBuild(file: "Example-Q8_0.gguf", bytes: 1, sha256: "").helpsAnother)
        // Nothing fits: the card still opens on a model that runs on its own.
        let gb: Int64 = 1_073_741_824
        let builds = [HubBuild(file: "mtp-Example-Q8_0.gguf", bytes: gb, sha256: ""), HubBuild(file: "Example-Q8_0.gguf", bytes: 90 * gb, sha256: "")]
        XCTAssertEqual(HubRow(repository(builds), graphics: 8 * gb, memory: 16 * gb).build?.file, "Example-Q8_0.gguf")
    }
}
