import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// Reply tables without raw Markdown and with wrapped cells (rich-replies.md §2, §8); Discover's builds of a
/// repository (every quant, split builds grouped, prediction heads and picture readers not rows); the Downloads words.
final class TablesAndDownloadsTests: XCTestCase {
    // MARK: tables

    func testCellsLoseTheirInlineMarkers() {
        XCTAssertEqual(Tables.plain("**Temporary structures**"), "Temporary structures")
        XCTAssertEqual(Tables.plain("*italic* and _also_ with `code` and [a link](https://example.com)"), "italic and also with code and a link")
        XCTAssertEqual(Tables.plain("~~gone~~ snake_case_name 2 * 3"), "gone snake_case_name 2 * 3")
        XCTAssertEqual(Tables.plain(#"a \*literal\* star"#), "a *literal* star")
        let runs = Tables.runs("Use **bold** here")
        XCTAssertEqual(runs.map(\.text), ["Use ", "bold", " here"])
        XCTAssertEqual(runs.map(\.bold), [false, true, false])
        XCTAssertEqual(Tables.number("**1,204**"), 1204, "a bold number is still a number")
    }

    let structures = """
        | Approach | What it means |
        |---|---|
        | **Temporary structures** | Scaffolding that is put up for the work and taken down when the work is finished, so nothing stays behind |
        | *Permanent* | Stays |
        """

    func testCSVAndThePipedTableDropTheMarkers() throws {
        let table = try XCTUnwrap(Tables.find(in: structures).first)
        XCTAssertTrue(table.csv.contains("\nTemporary structures,\"Scaffolding"), table.csv)
        XCTAssertFalse(table.csv.contains("**"))
        XCTAssertFalse(table.csv.contains("*Permanent*"))
        let piped = ReplyPrint.table(table, tty: false)
        XCTAssertEqual(piped.count, 3, "piped output does not wrap")
        XCTAssertTrue(piped[1].hasPrefix("Temporary structures  Scaffolding"))
        XCTAssertFalse(piped.joined().contains("*"))
    }

    func testOnATerminalLongCellsWrapToTheWidthAndBoldStaysBold() throws {
        let table = try XCTUnwrap(Tables.find(in: structures).first)
        let lines = ReplyPrint.table(table, tty: true, width: 60, bold: { "<" + $0 + ">" })
        let plain = lines.map { $0.replacingOccurrences(of: "<", with: "").replacingOccurrences(of: ">", with: "") }
        XCTAssertTrue(plain.allSatisfy { $0.count <= 60 }, plain.joined(separator: "\n"))
        XCTAssertTrue(plain.allSatisfy { $0.count == plain[0].count }, "every line is as wide as the rules")
        XCTAssertGreaterThan(lines.count, 6, "the long cell takes several lines")
        XCTAssertTrue(lines[1].contains("<Approach>"), "the header is bold")
        XCTAssertTrue(lines.contains { $0.contains("<Temporary structures>") }, "bold text is bold, without its stars")
        XCTAssertFalse(plain.joined().contains("*"))
        XCTAssertTrue(plain.joined(separator: " ").contains("Scaffolding that"))

        // Numbers keep their width and stay right-aligned.
        let numbers = try XCTUnwrap(Tables.find(in: "| Item | Count |\n|---|---:|\n| A rather long description of the item that goes on | **1,204** |").first)
        let printed = ReplyPrint.table(numbers, tty: true, width: 40)
        XCTAssertTrue(printed.contains { $0.hasSuffix("│ 1,204 │") }, printed.joined(separator: "\n"))
        XCTAssertTrue(printed.allSatisfy { $0.count <= 40 })
    }

    // MARK: Discover's builds

    static func sibling(_ name: String, _ bytes: Int64) -> [String: Any] {
        ["rfilename": name, "size": NSNumber(value: bytes), "lfs": ["sha256": String(repeating: "b", count: 64), "size": NSNumber(value: bytes)] as [String: Any]]
    }

    /// The files of unsloth/Qwen3.8-27B-GGUF as Hugging Face listed them (2026-12-07): quants at the top level, BF16
    /// split in a folder, a prediction head in MTP/, two picture readers and an importance matrix.
    static let qwen: [[String: Any]] = [
        ["rfilename": ".gitattributes", "size": 4238],
        sibling("BF16/Qwen3.8-27B-BF16-00001-of-00002.gguf", 49_986_159_616),
        sibling("BF16/Qwen3.8-27B-BF16-00002-of-00002.gguf", 4_671_576_000),
        sibling("MTP/mtp-Qwen3.8-27B-Q4_0.gguf", 1_369_590_656),
        sibling("Qwen3.8-27B-Q4_0.gguf", 16_056_478_688), sibling("Qwen3.8-27B-Q4_1.gguf", 17_540_705_248),
        sibling("Qwen3.8-27B-Q8_0.gguf", 29_047_086_048), sibling("Qwen3.8-27B-UD-IQ1_M.gguf", 6_729_166_848),
        sibling("Qwen3.8-27B-UD-IQ1_S.gguf", 6_192_222_208), sibling("Qwen3.8-27B-UD-IQ2_S.gguf", 8_422_719_488),
        sibling("Qwen3.8-27B-UD-IQ2_XS.gguf", 7_625_883_648), sibling("Qwen3.8-27B-UD-IQ2_XXS.gguf", 7_206_043_648),
        sibling("Qwen3.8-27B-UD-IQ3_S.gguf", 12_040_883_104), sibling("Qwen3.8-27B-UD-IQ3_XXS.gguf", 10_934_860_704),
        sibling("Qwen3.8-27B-UD-IQ4_XS.gguf", 14_352_911_264), sibling("Qwen3.8-27B-UD-Q2_K_XL.gguf", 9_948_666_784),
        sibling("Qwen3.8-27B-UD-Q3_K_XL.gguf", 13_146_393_504), sibling("Qwen3.8-27B-UD-Q4_K_M.gguf", 16_564_259_744),
        sibling("Qwen3.8-27B-UD-Q4_K_S.gguf", 15_358_213_024), sibling("Qwen3.8-27B-UD-Q4_K_XL.gguf", 17_659_407_264),
        sibling("Qwen3.8-27B-UD-Q5_K_M.gguf", 19_870_878_624), sibling("Qwen3.8-27B-UD-Q5_K_S.gguf", 18_764_794_784),
        sibling("Qwen3.8-27B-UD-Q5_K_XL.gguf", 20_976_962_464), sibling("Qwen3.8-27B-UD-Q6_K.gguf", 21_980_441_504),
        sibling("Qwen3.8-27B-UD-Q6_K_L.gguf", 24_181_549_984), sibling("Qwen3.8-27B-UD-Q6_K_M.gguf", 23_087_180_704),
        sibling("Qwen3.8-27B-UD-Q6_K_XL.gguf", 25_299_061_664), sibling("Qwen3.8-27B-UD-Q8_K_L.gguf", 28_045_695_904),
        sibling("Qwen3.8-27B-UD-Q8_K_XL.gguf", 31_457_991_680),
        ["rfilename": "README.md", "size": 6945], ["rfilename": "config.json", "size": 3760],
        sibling("imatrix_unsloth.gguf", 13_642_656),
        sibling("mmproj-BF16.gguf", 931_146_432), sibling("mmproj-F16.gguf", 927_607_488),
    ]

    func testEveryQuantIsARowAndHeadsAreNot() throws {
        let builds = Hub.builds(siblings: Self.qwen)
        let models = builds.filter { !$0.isProjector }
        XCTAssertEqual(models.count, 26, "25 quants at the top level and the split BF16")
        XCTAssertEqual(builds.filter(\.isProjector).count, 2, "picture readers stay for the picture-reader line")
        XCTAssertFalse(builds.contains { $0.file.lowercased().contains("mtp") }, "a prediction head is not a build")
        XCTAssertFalse(builds.contains { $0.file.contains("imatrix") })
        XCTAssertEqual(Set(models.map(\.variant)).count, 26, "every row has its own name")
        XCTAssertTrue(models.map(\.variant).contains("UD-Q4_K_XL"))
        XCTAssertEqual(models.first { $0.variant == "UD-Q6_K_L" }?.quant, "Q6_K_L")

        let bf16 = try XCTUnwrap(models.first { $0.variant == "BF16" })
        XCTAssertEqual(bf16.bytes, 49_986_159_616 + 4_671_576_000, "a split build counts every part")
        XCTAssertEqual(bf16.file, "BF16/Qwen3.8-27B-BF16-00001-of-00002.gguf")
        XCTAssertEqual(bf16.files.map(\.file), ["BF16/Qwen3.8-27B-BF16-00001-of-00002.gguf", "BF16/Qwen3.8-27B-BF16-00002-of-00002.gguf"])
        XCTAssertEqual(models.first?.variant, "UD-IQ1_S", "smallest first")
        XCTAssertEqual(models.last?.variant, "BF16")

        // A split with a part missing cannot load, so it is not offered.
        XCTAssertTrue(Hub.builds(siblings: [Self.sibling("X-Q8_0-00001-of-00003.gguf", 10), Self.sibling("X-Q8_0-00002-of-00003.gguf", 10)]).isEmpty)
        // Names that are not quants keep the file name; F16 is not mistaken for BF16.
        XCTAssertEqual(HubBuild(file: "model-BF16.gguf", bytes: 1, sha256: "").quant, "BF16")
        XCTAssertEqual(HubBuild(file: "x.Q5_K_M.gguf", bytes: 1, sha256: "").quant, "Q5_K_M")
        XCTAssertEqual(HubBuild(file: "weights.gguf", bytes: 1, sha256: "").variant, "")
    }

    // MARK: Downloads words

    func testTheDownloadsButtonAndCells() {
        XCTAssertEqual(DownloadsWords.button(running: ("Qwen3.8-27B UD-Q4_K_XL", 0.42), paused: 1, attention: 0, ready: nil), "Downloading Qwen3.8-27B UD-Q4_K_XL · 42%")
        XCTAssertEqual(DownloadsWords.button(running: ("A", 0.5), more: 2, paused: 0, attention: 0, ready: nil), "Downloading A · 50% · +2 more")
        XCTAssertEqual(DownloadsWords.button(running: nil, paused: 2, attention: 0, ready: "A"), "Downloads · 2 paused")
        XCTAssertEqual(DownloadsWords.button(running: nil, paused: 2, attention: 1, ready: nil), "Downloads · 1 needs attention")
        XCTAssertEqual(DownloadsWords.button(running: nil, paused: 0, attention: 2, ready: nil), "Downloads · 2 need attention")
        XCTAssertEqual(DownloadsWords.button(running: nil, paused: 0, attention: 0, ready: "Qwen3.8-27B Q8_0"), "Ready · Qwen3.8-27B Q8_0")
        XCTAssertNil(DownloadsWords.button(running: nil, paused: 0, attention: 0, ready: nil), "hidden with no download")
        XCTAssertEqual(DownloadsWords.cell(.running(fraction: 0.42)), "Downloading · 42%")
        XCTAssertEqual(DownloadsWords.cell(.paused), "Paused")
        XCTAssertEqual(DownloadsWords.cell(.attention), "Needs attention")
        XCTAssertEqual(DownloadsWords.line(.paused, received: 3 << 30, total: 17 << 30), "Paused · 3.0 of 17.0 GB")
        XCTAssertEqual(DownloadsWords.line(.attention, received: 3 << 30, total: 17 << 30), "Needs attention · stopped at 3.0 of 17.0 GB")
    }
}

extension DownloadResumeTests {
    func testASplitBuildDownloadsEveryPartAndResumesAsOne() async throws {
        let content = Self.bytes(120_000)
        let one = HubBuild(file: "BF16/Tiny-BF16-00001-of-00002.gguf", bytes: Int64(content.count), sha256: Self.sha(content))
        let two = HubBuild(file: "BF16/Tiny-BF16-00002-of-00002.gguf", bytes: Int64(content.count), sha256: Self.sha(content))
        let whole = HubBuild(file: one.file, bytes: one.bytes + two.bytes, sha256: one.sha256, parts: [one, two])

        // Paused in the second part: the list counts the whole build and resumes it as one.
        try FileManager.default.createDirectory(at: target(one).deletingLastPathComponent(), withIntermediateDirectories: true)
        try content.write(to: target(one))
        try content.prefix(20_000).write(to: PartialDownloads.partial(target(two)))
        var state = PartialDownload(two, of: repository(whole), whole: whole)
        state.etag = "\"v1\""
        PartialDownloads.write(state, target(two))
        let paused = PartialDownloads.list(folder: models)
        XCTAssertEqual(paused.count, 1)
        XCTAssertEqual(paused[0].received, Int64(content.count + 20_000))
        XCTAssertEqual(paused[0].download.build, whole)

        let server = try RangeFileServer(content: content)
        defer { server.stop() }
        var last: (Int64, Int64) = (0, 0)
        let file = try await Hub.download(paused[0].download.build, from: paused[0].download.hubRepository, site: server.site, allowLoopbackHTTP: true, folder: models) { last = ($0, $1) }
        XCTAssertEqual(file.lastPathComponent, "Tiny-BF16-00001-of-00002.gguf")
        XCTAssertEqual(try Data(contentsOf: target(two)), content)
        XCTAssertEqual(server.seen.map(\.range), ["bytes=20000-"], "the finished part is not fetched again")
        XCTAssertGreaterThan(last.0, one.bytes, "progress counts the finished part")
        XCTAssertEqual(last.1, whole.bytes, "progress is over the whole build")
        XCTAssertTrue(PartialDownloads.list(folder: models).isEmpty)

        // Cancel on a split build deletes every part.
        PartialDownloads.discard(whole, repository: "tester/Tiny-GGUF", folder: models)
        XCTAssertFalse(FileManager.default.fileExists(atPath: target(one).path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: target(two).path))
    }
}
