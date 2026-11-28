import XCTest
@testable import MasonCore

/// B1b: what a model declares is shown at once, from its Hugging Face entry before download and from its GGUF header
/// before it starts; llama.cpp confirms once it runs.
final class DeclaredNowTests: XCTestCase {
    func testTheTemplateRuleReadsToolsAndReasoning() {
        XCTAssertEqual(ModelAbilities.template("{% if tools %}{{ tools | tojson }}{% endif %}").tools, true)
        XCTAssertEqual(ModelAbilities.template("{% for call in message.tool_calls %}").tools, true)
        XCTAssertEqual(ModelAbilities.template("<tool_call>{{ x }}</tool_call>").tools, true)
        XCTAssertEqual(ModelAbilities.template("{{ bos_token }}{% for m in messages %}{{ m.content }}{% endfor %}").tools, false)
        XCTAssertEqual(ModelAbilities.template("{% if enable_thinking %}").reasoning, true)
        XCTAssertEqual(ModelAbilities.template("{{ reasoning_effort }}").reasoning, true)
        XCTAssertEqual(ModelAbilities.template("<think>\n</think>").reasoning, true)
        XCTAssertEqual(ModelAbilities.template("{{ m.content }}").reasoning, false)
        var declared = DeclaredAbilities(source: "file")
        declared.reasoning = true
        XCTAssertEqual(ModelAbilities.chips(declared), ["Reasoning"], "levels are only listed when llama.cpp reports them")
    }

    static let hubEntry = #"""
    {"id":"Qwen/Qwen3.6-27B-GGUF","pipeline_tag":"image-text-to-text","tags":["gguf","qwen35","ocr","documents","license:apache-2.0","en","conversational"],
     "gguf":{"total":27320697856,"architecture":"qwen35","context_length":262144,"chat_template":"{%- if tools %}{{- tools | tojson }}{%- endif %}{%- if enable_thinking %}<think>{%- endif %}"}}
    """#

    func testAHubEntryDeclaresBeforeDownload() throws {
        let object = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(Self.hubEntry.utf8)) as? [String: Any])
        let declared = ModelAbilities.parseHub(object)
        XCTAssertEqual(declared.parameters, 27_320_697_856)
        XCTAssertEqual(declared.architecture, "qwen35")
        XCTAssertEqual(declared.contextTrain, 262_144)
        XCTAssertEqual(declared.toolCalls, true)
        XCTAssertEqual(declared.reasoning, true)
        XCTAssertEqual(declared.vision, true)
        let group = ModelAbilities.hubGroup(declared)
        XCTAssertEqual(group.source, "Declared by its Hugging Face entry")
        XCTAssertEqual(group.chips, ["Reads images", "Calls tools", "Reasoning", "Up to 262K context", "27.3B parameters", "Card: OCR, documents"])
        let bare = ModelAbilities.parseHub(["id": "a/b", "pipeline_tag": "text-generation", "tags": ["gguf"]])
        XCTAssertEqual(ModelAbilities.hubGroup(bare).chips, ["Not declared"])
        let any = ModelAbilities.parseHub(["pipeline_tag": "any-to-any", "tags": ["audio-text-to-text"]])
        XCTAssertEqual(any.audio, true)
    }

    /// A small GGUF header: the given key-value pairs and one tensor, no tensor data.
    static func gguf(_ pairs: [(String, Any)]) -> Data {
        var data = Data("GGUF".utf8)
        func u32(_ v: UInt32) { withUnsafeBytes(of: v.littleEndian) { data.append(contentsOf: $0) } }
        func u64(_ v: UInt64) { withUnsafeBytes(of: v.littleEndian) { data.append(contentsOf: $0) } }
        func text(_ s: String) { u64(UInt64(s.utf8.count)); data.append(contentsOf: Array(s.utf8)) }
        u32(3); u64(1); u64(UInt64(pairs.count))
        for (key, value) in pairs {
            text(key)
            switch value {
            case let s as String: u32(8); text(s)
            case let n as UInt32: u32(4); u32(n)
            case let n as UInt64: u32(10); u64(n)
            default: XCTFail("unsupported value")
            }
        }
        data.append(Data(repeating: 0, count: 4096))
        return data
    }

    func testAModelFileDeclaresToolsBeforeItStartsAndLlamaCppConfirms() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-declared-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        // A long template, as real ones are, well past the 1 KiB other texts are kept to.
        let template = String(repeating: "{# padding #}", count: 400) + "{%- if tools %}<tools>{{ tools | tojson }}</tools>{%- endif %}"
        let file = folder.appendingPathComponent("qwen2.5-coder-7b-instruct-q4_k_m.gguf")
        try Self.gguf([("general.architecture", "qwen2"), ("qwen2.context_length", UInt32(32768)), ("general.parameter_count", UInt64(7_615_616_512)),
                       ("tokenizer.chat_template", template)]).write(to: file)
        let model = LocalModel(name: "qwen2.5-coder-7b-instruct-q4_k_m", path: file.path, bytes: 5_000_000, source: "test")
        let declared = ModelAbilities.fromFile(model, home: folder)
        XCTAssertEqual(declared.toolCalls, true)
        XCTAssertEqual(declared.reasoning, false)
        XCTAssertEqual(declared.contextTrain, 32768)
        XCTAssertEqual(declared.parameters, 7_615_616_512)
        let before = ModelAbilities.groups(server: nil, file: declared)
        XCTAssertEqual(before.first, AbilityGroup(source: "Declared by the model file", chips: ["Calls tools", "Up to 32K context", "7.6B parameters"]))
        XCTAssertEqual(ModelJobs.states(readsImages: false, toolCalls: declared.toolCalls, record: nil)[0].state, "Declared · not tried yet")
        // Once it runs, llama.cpp's answer wins where it differs from the template.
        let server = try XCTUnwrap(ModelAbilities.parseLlamaCpp(props: Data(#"{"modalities":{"vision":false},"chat_template_caps":{"supports_tool_calls":false}}"#.utf8), models: nil))
        let after = ModelAbilities.groups(server: server, file: declared)
        XCTAssertEqual(after.first?.source, "Declared by the model file and llama.cpp")
        XCTAssertEqual(after.first?.chips, ["Up to 32K context", "7.6B parameters"])
    }
}
