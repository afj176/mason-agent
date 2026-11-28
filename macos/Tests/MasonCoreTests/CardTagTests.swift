import XCTest
@testable import MasonCore

/// Card tags that only repeat who made a model or what it is called are not abilities; a card's specialty names the
/// model's role; a file's header is read once per file.
final class CardTagTests: XCTestCase {
    func testOrgAndModelNameTagsAreLeftOut() {
        let gemma = ModelAbilities.parseHub(["id": "google/gemma-3-4b-it", "pipeline_tag": "text-generation", "tags": ["gemma", "google", "gemma3", "gguf", "en"]])
        XCTAssertEqual(ModelAbilities.meaningfulTags(gemma), [])
        XCTAssertFalse(ModelAbilities.hubGroup(gemma).chips.contains { $0.hasPrefix("Card:") }, "no Card chip when nothing meaningful is left")
        let qwen = ModelAbilities.parseHub(["id": "Qwen/Qwen2.5-Coder-7B-Instruct-GGUF", "tags": ["qwen", "qwen2.5", "code", "chat"]])
        XCTAssertEqual(ModelAbilities.meaningfulTags(qwen), ["code", "chat"])
        let ocria = ModelAbilities.parseHub(["id": "acme/OCRia-1", "pipeline_tag": "image-text-to-text", "tags": ["acme", "ocr", "documents"]])
        XCTAssertEqual(ModelAbilities.meaningfulTags(ocria), ["OCR", "documents"], "a word that only starts the name (OCRia) is kept")
        var file = DeclaredAbilities(source: "file")
        file.modelName = "gemma-3-4b-it-Q4_K_M"; file.cardTags = ["gemma", "vision"]
        XCTAssertEqual(ModelAbilities.cardChips(file), ["Card: vision"])
    }

    func testAnOcrCardNamesTheRole() {
        let model = LocalModel(name: "ocria-1-q4_k_m", path: "/models/ocria-1-q4_k_m.gguf", bytes: 1, source: "test")
        var declared = DeclaredAbilities(source: "file")
        declared.cardTask = "image-text-to-text"; declared.cardTags = ["ocr"]
        XCTAssertEqual(ModelAbilities.roleLabel(model, declared: declared), "OCR · reads images")
        XCTAssertEqual(ModelAbilities.roleLabel(model, declared: nil), model.verdict)
    }

    func testAFileHeaderIsReadOncePerFileVersion() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-cardtags-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let file = folder.appendingPathComponent("tiny.gguf")
        try DeclaredNowTests.gguf([("general.architecture", "qwen2"), ("tokenizer.chat_template", "{% if tools %}{% endif %}")]).write(to: file)
        let model = LocalModel(name: "tiny", path: file.path, bytes: 1, source: "test")
        let before = ModelAbilities.headerCount
        XCTAssertEqual(ModelAbilities.fromFile(model, home: folder).toolCalls, true)
        XCTAssertEqual(ModelAbilities.fromFile(model, home: folder).toolCalls, true)
        XCTAssertEqual(ModelAbilities.headerCount, before + 1, "the second look comes from the cache")
        // A changed file is read again.
        try DeclaredNowTests.gguf([("general.architecture", "qwen2"), ("tokenizer.chat_template", "{{ m.content }} plus some more text")]).write(to: file)
        try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(60)], ofItemAtPath: file.path)
        XCTAssertEqual(ModelAbilities.fromFile(model, home: folder).toolCalls, false)
    }
}
