import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// What a download does when something goes wrong (docs/design/review-fixes.md §21): it keeps what it has, waits and goes on
/// by itself, and says so. Hugging Face is a stand-in on this computer, and no second really passes.
final class DownloadBreakTests: XCTestCase {
    /// What the stand-in does instead of its normal answer: a status, a connection cut at `until`, another ETag, the whole
    /// file although a part was asked for, or nothing at all.
    struct Odd {
        var status = 0, headers: [String: String] = [:], until: Int?, tag = "\"v1\"", whole = false, gone = false
    }

    /// Hugging Face sends on to the host that keeps the files; that one honours Range and If-Range. The script gets whether
    /// the files' host is asked, and the how-manieth time.
    final class Hub2 {
        private(set) var hub: AskedServer!, files: AskedServer!
        init(_ content: Data, _ script: @escaping (_ stored: Bool, _ number: Int) -> Odd?) throws {
            let numbers = Box2((hub: 0, files: 0)), lock = NSLock()
            let files = try AskedServer { asked in
                lock.lock(); numbers.value.files += 1; let number = numbers.value.files; lock.unlock()
                let odd = script(true, number) ?? Odd()
                if odd.gone { var none = AskedServer.Answer(); none.gone = true; return none }
                if odd.status > 0 { return AskedServer.Answer(odd.status, "", headers: odd.headers) }
                var from = 0, answer = AskedServer.Answer(200, Data(), headers: ["ETag": odd.tag])
                if let range = asked.headers["range"], !odd.whole, asked.headers["if-range"] == nil || asked.headers["if-range"] == odd.tag {
                    from = Int(range.dropFirst("bytes=".count).dropLast()) ?? 0
                    answer.status = 206; answer.headers["Content-Range"] = "bytes \(from)-\(content.count - 1)/\(content.count)"
                }
                answer.body = content.subdata(in: from..<max(from, odd.until ?? content.count)); answer.length = content.count - from
                return answer
            }
            self.files = files
            hub = try AskedServer { _ in
                lock.lock(); numbers.value.hub += 1; let number = numbers.value.hub; lock.unlock()
                if let odd = script(false, number) {
                    if odd.gone { var none = AskedServer.Answer(); none.gone = true; return none }
                    return AskedServer.Answer(odd.status, "", headers: odd.headers)
                }
                return AskedServer.Answer(302, "", headers: ["Location": files.url + "/blob/model"])
            }
        }
        var ranges: [String?] { files.requests.map { $0.headers["range"] } }
        func stop() { hub.stop(); files.stop() }
    }

    var content = DownloadResumeTests.bytes(300_000)
    var build: HubBuild { HubBuild(file: "tiny-Q4_K_M.gguf", bytes: Int64(content.count), sha256: DownloadResumeTests.sha(content)) }
    var folder: URL!

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-breaks-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        setenv("MASON_DATA_HOME", folder.appendingPathComponent("home").path, 1)
    }
    override func tearDownWithError() throws {
        unsetenv("MASON_DATA_HOME")
        try? FileManager.default.removeItem(at: folder)
    }

    func run(_ server: Hub2, in models: URL, sleep: @escaping (UInt64) async throws -> Void = { _ in try Task.checkCancellation() }, note: @escaping (String?) -> Void = { _ in }) async throws -> URL {
        let repository = HubRepository(id: "tester/Tiny-GGUF", revision: String(repeating: "a", count: 40), license: "", gated: false, builds: [build])
        return try await Hub.download(build, from: repository, site: URL(string: server.hub.url)!, allowLoopbackHTTP: true, folder: models, sleep: sleep, note: note) { _, _ in }
    }

    struct End { var whole = false, problem = "", said: [String?] = [], ranges: [String?] = [], kept: Int64 = 0, retried: [String?] = [] }

    /// Downloads under a script. When it stopped, the server answers normally again and Retry is pressed.
    func get(in place: URL? = nil, before retry: () -> Void = {}, _ script: @escaping (_ stored: Bool, _ number: Int) -> Odd?) async throws -> End {
        let models = place ?? folder.appendingPathComponent("Models-" + UUID().uuidString), target = PartialDownloads.target(build.file, repository: "tester/Tiny-GGUF", folder: models)
        let said = Box2<[String?]>([]), server = try Hub2(content, script)
        defer { server.stop() }
        var end = End()
        do { end.whole = try Data(contentsOf: try await run(server, in: models, note: { said.value.append($0) })) == content } catch { end.problem = "\(error)" }
        end.said = said.value; end.ranges = server.ranges; end.kept = PartialDownloads.received(target)
        guard !end.problem.isEmpty else { return end }
        retry()
        let well = try Hub2(content) { _, _ in nil }
        defer { well.stop() }
        let file = try await run(well, in: models)
        XCTAssertEqual(try Data(contentsOf: file), content, "Retry finishes it")
        end.retried = well.ranges
        return end
    }

    func testAConnectionThatDropsTwiceGoesOnFromWhereItStopped() async throws {
        let end = try await get { stored, number in stored && number < 3 ? Odd(until: number * 100_000) : nil }
        XCTAssertTrue(end.whole, end.problem)
        XCTAssertEqual(end.ranges, [nil, "bytes=100000-", "bytes=200000-"])
        let wait: [String?] = ["Connection lost. Trying again in 1 second.", "Connection lost. Trying again now.", nil]
        XCTAssertEqual(end.said, wait + wait, "bytes arrived in between, so the second wait is one second again")
    }

    func testWithoutAConnectionItStopsAfterTheWaitsAndKeepsWhatItHas() async throws {
        let end = try await get { stored, number in stored ? Odd(until: 100_000) : number > 1 ? Odd(gone: true) : nil }
        XCTAssertEqual(end.problem, "Connection lost. What is here so far is kept.")
        XCTAssertEqual(end.kept, 100_000)
        XCTAssertEqual(end.ranges.count, 1)
        // Where the number goes up a new wait begins.
        let lines = end.said.compactMap { $0 }.filter { $0.contains(" in ") }, left = lines.map { Int($0.filter(\.isNumber)) ?? 0 }
        XCTAssertEqual(left.indices.filter { $0 == 0 || left[$0] > left[$0 - 1] }.map { lines[$0] },
                       ["1 second", "2 seconds", "4 seconds", "8 seconds", "16 seconds"].map { "Connection lost. Trying again in \($0)." })
        XCTAssertTrue(lines.contains("Connection lost. Trying again in 7 seconds."), "the seconds are counted down")
        XCTAssertEqual(end.retried, ["bytes=100000-"], "Retry goes on from the same place")
    }

    func testTooManyRequestsWaitsAsLongAsTheServerSays() async throws {
        for (headers, words) in [(["Retry-After": "30"], "30 seconds"), (["Date": "Tue, 22 Dec 2026 10:00:00 GMT", "Retry-After": "Tue, 22 Dec 2026 10:05:00 GMT"], "5 minutes"),
                                 (["RateLimit": "\"resolvers\";r=0;t=90"], "90 seconds")] {
            let end = try await get { stored, number in stored && number == 1 ? Odd(until: 100_000) : !stored && number == 2 ? Odd(status: 429, headers: headers) : nil }
            XCTAssertTrue(end.whole, end.problem)
            XCTAssertEqual(end.ranges, [nil, "bytes=100000-"], "\(headers)")
            XCTAssertTrue(end.said.contains("Hugging Face asked Mason to wait. Trying again in \(words)."), "\(end.said.prefix(4))")
        }
        let end = try await get { stored, number in stored ? Odd(until: 100_000) : number > 1 ? Odd(status: 429) : nil }
        XCTAssertEqual(end.problem, "Hugging Face asked Mason to wait. What is here so far is kept.", "without a time: the usual waits")
        XCTAssertEqual(end.kept, 100_000)
    }

    func testAServerInTroubleIsAskedAgain() async throws {
        let end = try await get { stored, number in stored && number == 1 ? Odd(until: 100_000) : stored && number == 2 ? Odd(status: 503) : nil }
        XCTAssertTrue(end.whole, end.problem)
        XCTAssertEqual(end.ranges, [nil, "bytes=100000-", "bytes=100000-"])
        XCTAssertTrue(end.said.contains("Hugging Face didn’t answer. Trying again in 2 seconds."), "\(end.said)")
    }

    func testARefusalSaysWhatToDoAndKeepsThePart() async throws {
        for status in [401, 403] {
            let end = try await get { stored, number in stored ? Odd(until: 100_000) : number > 1 ? Odd(status: status) : nil }
            XCTAssertEqual(end.problem, "Access required. Accept the terms at https://huggingface.co/tester/Tiny-GGUF and download the file there, then add its folder to Mason.")
            XCTAssertEqual(end.kept, 100_000)
        }
        // The host that keeps the files refuses an address that ran out: Hugging Face gives a new one.
        let end = try await get { stored, number in stored && number == 1 ? Odd(until: 100_000) : stored && number == 2 ? Odd(status: 403) : nil }
        XCTAssertTrue(end.whole, end.problem)
        XCTAssertEqual(end.ranges, [nil, "bytes=100000-", "bytes=100000-"])
    }

    func testAChangedFileStartsOverAndSaysSo() async throws {
        let changed = "The file changed on Hugging Face. Starting over."
        var end = try await get { stored, number in stored && number == 1 ? Odd(until: 100_000) : stored && number == 2 ? Odd(status: 416) : nil }
        XCTAssertTrue(end.whole, end.problem)
        XCTAssertEqual(end.ranges, [nil, "bytes=100000-", nil], "the server has no bytes there")
        XCTAssertTrue(end.said.contains(changed), "\(end.said)")
        end = try await get { stored, number in stored ? number == 1 ? Odd(until: 100_000) : Odd(tag: "\"v2\"") : nil }
        XCTAssertTrue(end.whole, end.problem)
        XCTAssertEqual(end.ranges, [nil, "bytes=100000-"], "another ETag")
        XCTAssertTrue(end.said.contains(changed), "\(end.said)")
        XCTAssertEqual(end.said.last, .some(nil), "the words go when the file is here")
        // A server that can't go on, over a connection that keeps dropping, would fetch the same bytes for ever.
        end = try await get { stored, _ in stored ? Odd(until: 100_000, whole: true) : nil }
        XCTAssertEqual(end.problem, "The file had to start over too often. Retry when the connection is steady.")
        XCTAssertTrue(end.said.contains("Hugging Face sent the file from the beginning. Starting over."), "\(end.said)")
        XCTAssertEqual(end.ranges.count, 5)
    }

    func testPauseWorksDuringAWait() async throws {
        let server = try Hub2(content) { stored, number in stored ? Odd(until: 100_000) : number > 1 ? Odd(gone: true) : nil }
        defer { server.stop() }
        let waiting = expectation(description: "it waits"), told = Box2(false), models = folder.appendingPathComponent("Models")
        let running = Task { try await self.run(server, in: models, sleep: { _ in try await Task.sleep(nanoseconds: 60_000_000_000) }, note: { _ in if !told.value { told.value = true; waiting.fulfill() } }) }
        await fulfillment(of: [waiting], timeout: 20)
        running.cancel()
        do { _ = try await running.value; XCTFail("a paused download does not finish") } catch { XCTAssertTrue(error is CancellationError, "\(error)") }
        XCTAssertEqual(PartialDownloads.list(folder: models).map(\.received), [100_000], "the part stays")
    }

    func testAFullDisk() async throws {
        let full = NSError(domain: NSPOSIXErrorDomain, code: Int(ENOSPC)), cocoa = NSError(domain: NSCocoaErrorDomain, code: 640)
        for error in [full, cocoa, NSError(domain: NSCocoaErrorDomain, code: 512, userInfo: [NSUnderlyingErrorKey: full])] { XCTAssertTrue(DownloadRetry.isFull(error), "\(error)") }
        XCTAssertFalse(DownloadRetry.isFull(NSError(domain: NSPOSIXErrorDomain, code: Int(EACCES))))
        #if os(Linux)
        // A small disk in memory, filled up until less than the file fits.
        let disk = URL(fileURLWithPath: "/dev/shm/mason-breaks-" + UUID().uuidString), filler = disk.appendingPathComponent("filler")
        guard let free = (try FileManager.default.attributesOfFileSystem(forPath: "/dev/shm")[.systemFreeSize] as? NSNumber)?.intValue, free < 256 << 20 else { throw XCTSkip("this computer has no small disk") }
        try FileManager.default.createDirectory(at: disk, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: disk) }
        content = DownloadResumeTests.bytes(600_000)
        try Data(count: free - 460_000).write(to: filler)
        let end = try await get(in: disk.appendingPathComponent("Models"), before: { try? FileManager.default.removeItem(at: filler) }) { _, _ in nil }
        XCTAssertEqual(end.problem, "The disk is full. Free some space, then retry.")
        XCTAssertGreaterThan(end.kept, 0)
        XCTAssertLessThan(end.kept, 210_000, "the end of the file made room for Mason's own small files")
        XCTAssertEqual(end.retried, ["bytes=\(end.kept)-"], "Retry after making room goes on from there")
        #endif
    }

    func testTheLineSaysWhyNothingArrives() {
        let meter = DownloadMeter(received: 3 << 30)
        meter.moved(to: 4 << 30)
        XCTAssertNil(meter.note)
        meter.say(DownloadRetry.line(.lost, 8))
        XCTAssertEqual([meter.received, 4 << 30], [4 << 30, meter.received])
        XCTAssertNil(meter.bytesPerSecond, "a wait has no speed")
        var download = DiscoverDownload(name: "Tiny", received: meter.received, total: 8 << 30, bytesPerSecond: meter.bytesPerSecond, note: meter.note)
        XCTAssertTrue(DiscoverLines { $0 }.progress(download, 10).hasSuffix("50%, Connection lost. Trying again in 8 seconds."))
        download.note = nil
        XCTAssertEqual(download.line, "4.0 of 8.0 GB")
        XCTAssertEqual([1, 119, 121, 7200].map { DownloadRetry.line(.busy(nil), $0) }.map { String($0.dropFirst("Hugging Face asked Mason to wait. Trying again in ".count)) }, ["1 second.", "119 seconds.", "3 minutes.", "2 hours."])
    }
}
