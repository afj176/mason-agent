import XCTest
@testable import MasonCore

/// No model, no send (small-model-harness.md §7): which line the composer shows and whether Send works.
final class ComposerGateTests: XCTestCase {
    let own = ModelEndpoint(url: "http://127.0.0.1:18311/", model: "qwen")
    let lmStudio = ModelEndpoint(url: "http://127.0.0.1:1234/", model: "qwen")
    let path = "/models/Qwen.gguf"
    let names = ["/models/Qwen.gguf": "Qwen"]

    func decide(chip: ModelChipState = .none, inUse: Bool = false, scanned: Bool = true, last: ModelEndpoint? = nil,
                lastPath: String? = nil, failed: String? = nil, names: [String: String]? = nil) -> ComposerGate {
        ComposerGate.decide(chip: chip, endpointInUse: inUse, scanned: scanned, lastEndpoint: last, lastModelPath: lastPath,
                            failedPath: failed, names: names ?? self.names)
    }

    func testRunningOrLoadingIsNotGated() {
        XCTAssertEqual(decide(chip: .ready(model: "Qwen", source: "local"), inUse: true, last: own, lastPath: path), .ready)
        XCTAssertEqual(decide(chip: .loading(model: "Qwen", percent: 40), last: own, lastPath: path), .loading)
        XCTAssertEqual(decide(chip: .warmingUp(model: "Qwen"), last: own, lastPath: path), .loading)
        XCTAssertFalse(ComposerGate.ready.blocksSend)
        XCTAssertFalse(ComposerGate.loading.blocksSend)
        XCTAssertNil(ComposerGate.loading.line)
    }

    func testStoppedModelMasonKnows() {
        let gate = decide(last: own, lastPath: path)
        XCTAssertEqual(gate, .stopped(model: "Qwen", path: path))
        XCTAssertTrue(gate.blocksSend)
        XCTAssertEqual(gate.line, "No model is running.")
        XCTAssertEqual(ComposerGate.load("Qwen"), "Load Qwen")
    }

    func testStoppedModelWhoseFileIsGone() {
        let gate = decide(last: own, lastPath: path, names: [:])
        XCTAssertEqual(gate, .stoppedUnknown)
        XCTAssertTrue(gate.blocksSend)
        XCTAssertEqual(gate.line, "No model is running.")
        XCTAssertEqual(decide(last: own), .stoppedUnknown)
    }

    func testNoModelChosen() {
        let gate = decide()
        XCTAssertEqual(gate, .none)
        XCTAssertTrue(gate.blocksSend)
        XCTAssertEqual(gate.line, "Choose a model to start.")
        XCTAssertEqual(ComposerGate.openModels, "Open Models")
    }

    func testModelStartedLastWithNoEndpointRememberedIsStopped() {
        XCTAssertEqual(decide(lastPath: path), .stopped(model: "Qwen", path: path))
    }

    func testServerTheUserRunsIsNeverGated() {
        XCTAssertEqual(decide(last: lmStudio, lastPath: path), .ready)
        XCTAssertEqual(decide(last: ModelEndpoint(url: "http://192.168.1.5:18311/", model: "qwen")), .ready)
    }

    func testFailedLoadOffersThatModel() {
        let other = "/models/Gemma.gguf"
        XCTAssertEqual(decide(chip: .failed(model: "Gemma", reason: "r"), last: lmStudio, lastPath: path, failed: other,
                              names: [path: "Qwen", other: "Gemma"]), .stopped(model: "Gemma", path: other))
    }

    func testNothingIsGatedBeforeTheFirstScan() {
        XCTAssertEqual(decide(scanned: false), .ready)
        XCTAssertEqual(decide(scanned: false, last: own, lastPath: path), .ready)
    }

    func testOwnServerPorts() {
        XCTAssertTrue(ModelServer.isOwn(own))
        XCTAssertTrue(ModelServer.isOwn(ModelEndpoint(url: "http://localhost:18329", model: "m")))
        XCTAssertFalse(ModelServer.isOwn(ModelEndpoint(url: "http://127.0.0.1:18330/", model: "m")))
        XCTAssertFalse(ModelServer.isOwn(lmStudio))
    }
}
