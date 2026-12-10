import XCTest
@testable import MasonCore

/// Follow-ups from a live run: click checks that count, cards of Hugging Face cache models, planned checks.
final class LiveFollowUpTests: XCTestCase {
    var folder: URL!
    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-followup-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder) }

    func testAHuggingFaceCacheModelShowsItsCardAndIsNotReadyForCoding() throws {
        let file = folder.appendingPathComponent("hub/models--acme--OCRia-1/snapshots/abc/ocria-1-q4_k_m.gguf")
        let model = LocalModel(name: "ocria-1-q4_k_m", path: file.path, bytes: 2_000_000_000, source: "Hugging Face cache")
        XCTAssertEqual(model.repository, "acme/OCRia-1")
        XCTAssertNil(ModelAbilities.fromFile(model, home: folder).cardTags, "nothing until the card is fetched")
        let card = HubCards.parse(["pipeline_tag": "image-text-to-text", "tags": ["gguf", "ocr", "documents", "en", "license:mit"]])
        HubCards.store("acme/OCRia-1", task: card.task, tags: card.tags, home: folder)
        let declared = ModelAbilities.fromFile(model, home: folder)
        XCTAssertEqual(ModelAbilities.cardChips(declared), ["Reads images", "Card: OCR, documents"])
        XCTAssertEqual(ModelAbilities.specialty(declared), "OCR")
        let rows = AgentReadiness.rows([model], home: folder)
        XCTAssertEqual(rows.first { $0.job == "Coding agent" }?.missing, AgentReadiness.noCoding, "an OCR model is not ready for coding")
        XCTAssertEqual(rows.first { $0.job == "OCR" }?.best, "ocria-1-q4_k_m")
        XCTAssertEqual(rows.first { $0.job == "Visual checks" }?.best, "ocria-1-q4_k_m", "it is listed among the models that read images")
        // A repository whose card could not be read is saved empty and says nothing.
        HubCards.store("acme/Empty", task: "", tags: [], home: folder)
        XCTAssertNil(HubCards.cached("acme/Empty", home: folder))
    }

}
