import Foundation
import XCTest
@testable import MasonCore

/// Newer versions of models that are here (docs/design/model-pages.md §7): when Mason says there is one, and that an update
/// fetches only what changed and changes places with the old version whole. Hugging Face is a stand-in on this computer.
final class ModelUpdateTests: XCTestCase {
    private static let id = "maker/Fox-35B-GGUF"
    private static let one = "UD-IQ1_S/Fox-35B-UD-IQ1_S-00001-of-00002.gguf", two = "UD-IQ1_S/Fox-35B-UD-IQ1_S-00002-of-00002.gguf", eye = "mmproj-F16.gguf"
    private static let first = bytes(1, 600_000), second = bytes(2, 900_000), reader = bytes(3, 50_000), newer = bytes(4, 640_000), same = bytes(5, 600_000)
    private static func bytes(_ seed: UInt64, _ count: Int) -> Data {
        var state = seed &* 0x9E37_79B9_7F4A_7C15 | 1
        return Data((0..<count).map { _ in state ^= state << 13; state ^= state >> 7; state ^= state << 17; return UInt8(truncatingIfNeeded: state) })
    }

    /// Hugging Face with the files of one repository. It can wait with an answer, or break one off halfway.
    private final class Web: @unchecked Sendable {
        private let lock = NSLock()
        private var held = false, breaks: Set<String> = [], kept: [String: Data]
        private(set) var server: AskedServer!
        init(_ files: [String: Data]) throws {
            kept = files
            server = try AskedServer { [unowned self] asked in
                while lock.withLock({ held }) { Thread.sleep(forTimeInterval: 0.01) }
                let name = Web.name(asked.path), (file, breaking) = lock.withLock { (kept[name], breaks.remove(name) != nil) }
                guard let file else { return .init(404, "") }
                var from = 0, answer = AskedServer.Answer(200, Data(), headers: ["ETag": "\"v1\""])
                if let range = asked.headers["range"] {
                    from = Int(range.dropFirst("bytes=".count).dropLast()) ?? 0
                    answer.status = 206; answer.headers["Content-Range"] = "bytes \(from)-\(file.count - 1)/\(file.count)"
                }
                answer.body = file.subdata(in: from..<(breaking ? file.count / 2 : file.count)); answer.length = file.count - from
                return answer
            }
        }
        /// The path in the repository: what comes after the commit.
        static func name(_ path: String) -> String { path.components(separatedBy: "/").dropFirst(5).joined(separator: "/").removingPercentEncoding ?? "" }
        var asked: [String] { server.requests.map { Web.name($0.path) } }
        func hold(_ on: Bool) { lock.withLock { held = on } }
        func breakOff(_ name: String) { lock.withLock { _ = breaks.insert(name) } }
        func publish(_ files: [String: Data]) { lock.withLock { kept.merge(files) { $1 } } }
    }

    private var base: URL!, webs: [Web] = []
    private var home: URL { base.appendingPathComponent("home") }
    private var models: URL { home.appendingPathComponent("Models") }
    private var place: URL { models.appendingPathComponent("maker--Fox-35B-GGUF") }
    private var waiting: URL { models.appendingPathComponent(ModelSwap.folder) }

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("model-updates-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        setenv("MASON_DATA_HOME", home.path, 1)
    }
    override func tearDown() {
        unsetenv("MASON_DATA_HOME")
        for web in webs { web.hold(false); web.server.stop() }
        try? FileManager.default.removeItem(at: base)
    }

    private func repository(_ revision: Character, _ files: [(String, Data)]) -> HubRepository {
        let builds = Hub.builds(siblings: files.map { name, data in
            ["rfilename": name, "lfs": ["sha256": DownloadResumeTests.sha(data), "size": NSNumber(value: data.count)] as [String: Any]]
        })
        return HubRepository(id: Self.id, revision: String(repeating: revision, count: 40), license: "mit", gated: false, builds: builds, task: "image-text-to-text", tags: ["gguf"])
    }
    private var was: HubRepository { repository("a", [(Self.one, Self.first), (Self.two, Self.second), (Self.eye, Self.reader)]) }
    private var now: HubRepository { repository("b", [(Self.one, Self.newer), (Self.two, Self.second), (Self.eye, Self.reader)]) }
    private func weights(_ repository: HubRepository) -> HubBuild { repository.builds.first { !$0.isProjector }! }

    private func web(_ files: [String: Data]) throws -> Web { let web = try Web(files); webs.append(web); return web }
    private func get(_ build: HubBuild, _ repository: HubRepository, _ web: Web) async throws -> URL {
        try await Hub.download(build, from: repository, site: URL(string: web.server.url)!, allowLoopbackHTTP: true, folder: models) { _, _ in }
    }

    /// A data folder with the version from before, downloaded by Mason. Hugging Face has the newer one.
    private func here() async throws -> (web: Web, model: LocalModel) {
        try? FileManager.default.removeItem(at: home)
        let web = try web([Self.one: Self.first, Self.two: Self.second, Self.eye: Self.reader])
        for build in was.builds { _ = try await get(build, was, web) }
        web.publish([Self.one: Self.newer])
        let model = try XCTUnwrap(scan().first)
        XCTAssertEqual(model.bytes, 1_500_000)
        XCTAssertNotNil(model.reader)
        return (web, model)
    }
    private func scan() -> [LocalModel] { ModelLibrary.scan([("Mason downloads", models)]).filter(\.startable) }
    private func records() -> [DownloadRecord] { DownloadRecords.load() }
    private func read(_ file: String) -> Data? { try? Data(contentsOf: place.appendingPathComponent((file as NSString).lastPathComponent)) }
    private func update(_ model: LocalModel, _ repository: HubRepository, among: [LocalModel]? = nil) -> ModelUpdate? {
        ModelUpdates.newer(model, repository: Self.id, builds: repository.builds, records: records(), models: among ?? [model])
    }
    private func run(_ coming: ComingUpdate, _ web: Web, note: @escaping (String?) -> Void = { _ in }, progress: @escaping (Int64, Int64) -> Void = { _, _ in }) async throws -> URL {
        try await ModelSwap.run(coming, site: URL(string: web.server.url)!, allowLoopbackHTTP: true, sleep: { _ in throw CancellationError() }, note: note, progress: progress)
    }
    private func until(_ done: () -> Bool) async throws {
        for _ in 0..<1500 { if done() { return }; try await Task.sleep(nanoseconds: 10_000_000) }
        XCTFail("It didn't happen in time.")
    }

    // MARK: when there is a newer version

    func testOnlyAnotherFileOfTheSameBuildIsNewer() async throws {
        let (_, model) = try await here()
        let found = try XCTUnwrap(update(model, now))
        XCTAssertEqual(found.fetch, 640_000, "only the part that is another file now is fetched")
        XCTAssertEqual(found.button, "Update, " + ModelsWords.gb(640_000))
        XCTAssertTrue(found.hint.hasPrefix("Only what changed is downloaded."))
        XCTAssertNil(update(model, was), "a build that didn't change has none")
        XCTAssertEqual(update(model, repository("c", [(Self.one, Self.same), (Self.two, Self.second), (Self.eye, Self.reader)]))?.fetch, 600_000, "a file of the same size with another hash is newer too")
        XCTAssertNil(update(model, repository("c", [("UD-Q4_K_M/Fox-35B-UD-Q4_K_M.gguf", Self.newer)])), "another build of the repository isn't a newer version of this one")
        let joined = update(model, repository("c", [("UD-IQ1_S/Fox-35B-UD-IQ1_S.gguf", Self.newer)]))
        XCTAssertEqual(joined?.fetch, 640_000, "the same build in one file instead of two is a newer version")
        XCTAssertEqual(joined?.hint, "It takes the place of the one you have.")
        XCTAssertNil(update(model, repository("c", [(Self.one, Self.first), (Self.two, Self.second), (Self.eye, Self.reader), ("mmproj-BF16.gguf", Self.newer)])), "a file that was added beside it is no newer version")
        XCTAssertEqual(update(model, repository("c", [(Self.one, Self.first), (Self.two, Self.second), (Self.eye, Self.same)]))?.files.map(\.file), [Self.eye], "another picture reader under the same name is")
    }

    func testARecordFromBeforeKnowsOnlyTheSize() async throws {
        let (_, model) = try await here()
        let old = records().map { DownloadRecord(repository: $0.repository, file: $0.file, path: $0.path, task: $0.task, tags: $0.tags, completed: $0.completed) }
        XCTAssertTrue(records().allSatisfy { $0.sha256 != nil }, "a download keeps its hash from now on")
        DownloadRecords.change(adding: old)
        XCTAssertNil(update(model, repository("c", [(Self.one, Self.same), (Self.two, Self.second), (Self.eye, Self.reader)])))
        XCTAssertEqual(update(model, now)?.fetch, 640_000)
        // What is called unchanged by its size alone is looked at during the update.
        let latest = repository("d", [(Self.one, Self.newer), (Self.two, Self.bytes(8, 900_000)), (Self.eye, Self.reader)])
        let web = try web([Self.one: Self.newer, Self.two: Self.bytes(8, 900_000)])
        let found = try XCTUnwrap(update(model, latest))
        XCTAssertEqual(found.fetch, 640_000)
        _ = try await run(ModelSwap.begin(found, of: latest), web)
        XCTAssertEqual(read(Self.two), Self.bytes(8, 900_000))
    }

    func testNothingIsSaidOfWhatIsHereAlreadyOrOfUnknownOrigin() async throws {
        let (_, model) = try await here()
        // The same build in the Hugging Face cache: its files are links to what they hold.
        func cached(_ revision: String, _ files: [(String, Data)]) throws -> LocalModel {
            let cache = base.appendingPathComponent("hub/models--maker--Fox-35B-GGUF"), snapshot = cache.appendingPathComponent("snapshots/" + revision)
            try FileManager.default.createDirectory(at: cache.appendingPathComponent("blobs"), withIntermediateDirectories: true)
            for (name, data) in files {
                let file = snapshot.appendingPathComponent(name), hash = DownloadResumeTests.sha(data)
                try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
                try data.write(to: cache.appendingPathComponent("blobs/" + hash))
                try FileManager.default.createSymbolicLink(atPath: file.path, withDestinationPath: "../../../blobs/" + hash)
            }
            return LocalModel(name: "Fox-35B-UD-IQ1_S-00001-of-00002", path: snapshot.appendingPathComponent(files[0].0).path, bytes: files.reduce(0) { $0 + Int64($1.1.count) }, source: "Hugging Face cache")
        }
        let latest = try cached("new", [(Self.one, Self.newer), (Self.two, Self.second)])
        XCTAssertNil(update(model, now, among: [model, latest]), "nothing is said while the newer version is here already")
        let old = try cached("old", [(Self.one, Self.first), (Self.two, Self.second)])
        let found = try XCTUnwrap(update(old, now, among: [old]))
        XCTAssertNil(found.place)
        XCTAssertEqual(found.fetch, 1_540_000, "a file in the cache gets a download of its own")
        XCTAssertEqual(found.button, "Get it, " + ModelsWords.gb(1_540_000))
        XCTAssertThrowsError(try ModelSwap.begin(found, of: now), "and never has its place taken")
        XCTAssertNil(update(old, was, among: [old]))
        XCTAssertNotNil(update(old, repository("c", [(Self.one, Self.same), (Self.two, Self.second)]), among: [old]), "the name of what a link leads to tells files of one size apart")
        // A file somebody put there says nothing about where it came from.
        let mine = base.appendingPathComponent("mine/" + (Self.one as NSString).lastPathComponent)
        try FileManager.default.createDirectory(at: mine.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Self.first.write(to: mine)
        let own = LocalModel(name: "Fox", path: mine.path, bytes: 1_500_000, source: "mine")
        XCTAssertNil(update(own, now, among: [own]))
        XCTAssertNil(ModelUpdates.repository(of: own, records()))
    }

    // MARK: asking

    func testItAsksOnceADayAndSharesTheList() async throws {
        let (_, model) = try await here(), latest = now, earlier = was
        let day = Date(timeIntervalSince1970: 1_798_700_400), hour: TimeInterval = 3600
        let asked = Counter(), models = [model, LocalModel(name: "own", path: base.appendingPathComponent("own.gguf").path, bytes: 2_000_000, source: "mine")]
        let answer: (String) async throws -> HubRepository = { _ in asked.add(); return latest }
        let app = ModelUpdates()
        XCTAssertTrue(app.nothing(models, now: day).hasPrefix("Hugging Face didn’t answer"), "nothing is called up to date before Hugging Face said so")
        XCTAssertTrue(app.nothing([models[1]], now: day).hasPrefix("None of these models came from Hugging Face"))
        XCTAssertTrue(app.all(models).isEmpty)
        var any = await app.check(models, now: day, inspect: answer)
        XCTAssertTrue(any)
        XCTAssertEqual(asked.count, 1, "files nobody knows the origin of aren't asked about")
        XCTAssertEqual(app.all(models).mapValues(\.fetch), [model.path: 640_000])
        any = await app.check(models, now: day + 23 * hour, inspect: answer)
        XCTAssertFalse(any); XCTAssertEqual(asked.count, 1)
        await app.check(models, now: day + 25 * hour, inspect: answer)
        XCTAssertEqual(asked.count, 2, "once a day")
        // The terminal has what the app read, and the app what the terminal read.
        let terminal = ModelUpdates()
        await terminal.check(models, now: day + 26 * hour, inspect: answer)
        XCTAssertEqual(asked.count, 2); XCTAssertEqual(terminal.all(models).count, 1)
        try await Task.sleep(nanoseconds: 20_000_000)
        terminal.learn(earlier, at: day + 27 * hour)
        await app.check(models, now: day + 28 * hour, inspect: answer)
        XCTAssertEqual(asked.count, 2); XCTAssertTrue(app.all(models).isEmpty)
        XCTAssertEqual(app.nothing(models, now: day + 28 * hour), "Your models are up to date.")
        // No answer is silent, and isn't asked for again at once.
        let silent: (String) async throws -> HubRepository = { _ in asked.add(); throw MasonError("no network") }
        await app.check(models, now: day + 60 * hour, inspect: silent); await app.check(models, now: day + 60.5 * hour, inspect: silent)
        XCTAssertEqual(asked.count, 3)
        XCTAssertTrue(app.nothing(models, now: day + 60.5 * hour).hasPrefix("Hugging Face didn’t answer"))
        any = await app.check(models, now: day + 61.1 * hour, inspect: answer)
        XCTAssertTrue(any); XCTAssertEqual(asked.count, 4, "an hour later it is")
        // A repository that is gone has no newer version, and is an answer.
        let gone: (String) async throws -> HubRepository = { _ in asked.add(); throw HubGone() }
        await app.check(models, now: day + 90 * hour, inspect: gone); await app.check(models, now: day + 92 * hour, inspect: gone)
        XCTAssertEqual(asked.count, 5); XCTAssertTrue(app.all(models).isEmpty)
        // A time to come was written by a clock that was wrong.
        await app.check(models, now: day, inspect: answer)
        XCTAssertEqual(asked.count, 6)
        // Switched off, nothing is asked and nothing is said.
        try UpdateCheck.setEnabled(false)
        app.learn(latest, at: day + 93 * hour)
        await app.check(models, now: day + 200 * hour, inspect: answer)
        XCTAssertEqual(asked.count, 6); XCTAssertTrue(app.all(models).isEmpty)
        XCTAssertEqual(app.nothing(models), "Update checks are off. /update on switches them back on.")
        try UpdateCheck.setEnabled(true)
        // A list that can't be read is asked for again.
        try "{ not json".write(to: home.appendingPathComponent("model-updates.json"), atomically: true, encoding: .utf8)
        await ModelUpdates().check(models, now: day + 300 * hour, inspect: answer)
        XCTAssertEqual(asked.count, 7)
        let saved = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: home.appendingPathComponent("model-updates.json"))) as? [String: Any])
        let list = ((saved["Repositories"] as? [String: Any])?[Self.id] as? [String: Any])?["Files"] as? [[String: Any]]
        XCTAssertEqual(saved["Version"] as? Int, 1)
        XCTAssertEqual(list?.compactMap { $0["Path"] as? String }.sorted(), [Self.one, Self.two, Self.eye].sorted())
        XCTAssertEqual(Set(list?.first?.keys.map { $0 } ?? []), ["Path", "Size", "Hash", "Lfs"])
    }

    func testAtMostFourAreAskedAtOnce() async throws {
        let files: [(DownloadRecord, LocalModel)] = try (0..<9).map { number in
            let file = models.appendingPathComponent("maker--M\(number)-GGUF/M\(number)-Q4_K_M.gguf")
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data("x".utf8).write(to: file)
            return (DownloadRecord(repository: "maker/M\(number)-GGUF", file: file.lastPathComponent, path: file.path, task: "", tags: []), LocalModel(name: "M\(number)", path: file.path, bytes: 2_000_000, source: "Mason downloads"))
        }
        DownloadRecords.change(adding: files.map(\.0))
        let asked = Counter(), latest = now
        await ModelUpdates().check(files.map(\.1)) { _ in
            asked.add(); defer { asked.leave() }
            try await Task.sleep(nanoseconds: 20_000_000)
            return latest
        }
        XCTAssertEqual(asked.count, 9); XCTAssertEqual(asked.most, 4)
    }

    /// An earlier download folder is not the one a model's repository can be told from, but the download's record knows it.
    func testAModelInAnEarlierDownloadFolderKeepsItsRepository() async throws {
        let (_, model) = try await here(), other = base.appendingPathComponent("elsewhere")
        try FileManager.default.createDirectory(at: other, withIntermediateDirectories: true)
        try LibraryPlaces.change("downloads", other.path)
        XCTAssertNil(model.repository)
        XCTAssertEqual(ModelUpdates.repository(of: model, records()), Self.id)
        XCTAssertTrue(ModelUpdates.same(try XCTUnwrap(update(model, now)?.place), model.path), "and it is updated where it is")
    }

    // MARK: an update

    func testItFetchesWhatChangedAndTakesTheOldOnesPlace() async throws {
        let (web, model) = try await here(), notes = place.appendingPathComponent("my notes.txt"), mark = web.asked.count
        try "mine".write(to: notes, atomically: true, encoding: .utf8)
        let found = try XCTUnwrap(update(model, now)), coming = try ModelSwap.begin(found, of: now), seen = Box2<[Int64]>([])
        XCTAssertEqual(coming.name, "Fox-35B IQ1_S")
        web.hold(true)
        let task = Task { try await self.run(coming, web, progress: { _, total in seen.value.append(total) }) }
        try await until { web.asked.count > mark }
        XCTAssertEqual(read(Self.one), Self.first, "while it is fetched the version that is here stays whole")
        XCTAssertNotNil(ModelSwap.coming(model, in: ModelSwap.list()))
        XCTAssertEqual(scan().map(\.path), [model.path], "what is on its way is no model of its own")
        web.hold(false)
        let file = try await task.value
        XCTAssertEqual(Set(seen.value), [640_000], "only the changed bytes count")
        XCTAssertEqual(Array(web.asked.dropFirst(mark)), [Self.one], "only the changed part is asked for")
        XCTAssertEqual(file.path, place.appendingPathComponent((Self.one as NSString).lastPathComponent).path)
        XCTAssertEqual(read(Self.one), Self.newer); XCTAssertEqual(read(Self.two), Self.second); XCTAssertEqual(read(Self.eye), Self.reader)
        XCTAssertFalse(FileManager.default.fileExists(atPath: waiting.path), "nothing is left beside it")
        XCTAssertEqual(try String(contentsOf: notes, encoding: .utf8), "mine", "a file of yours in that folder stays")
        XCTAssertEqual(records().count, 3); XCTAssertTrue(ModelSwap.list().isEmpty)
        let after = try XCTUnwrap(scan().first)
        XCTAssertEqual(after.bytes, 1_540_000)
        XCTAssertNil(update(after, now), "and then it is up to date")
        // The one after that takes the same place.
        let last = repository("d", [(Self.one, Self.same), (Self.two, Self.second), (Self.eye, Self.reader)])
        web.publish([Self.one: Self.same])
        _ = try await run(ModelSwap.begin(XCTUnwrap(update(after, last)), of: last), web)
        XCTAssertEqual(read(Self.one), Self.same); XCTAssertEqual(records().count, 3)
    }

    func testAnotherSplitRemovesTheOldPartsAndKeepsTheUsersFiles() async throws {
        let (web, model) = try await here(), joined = "UD-IQ1_S/Fox-35B-UD-IQ1_S.gguf", own = Self.bytes(9, 640_000)
        let latest = repository("c", [(joined, Self.newer), (Self.eye, Self.reader)])
        web.publish([joined: Self.newer])
        let mine = place.appendingPathComponent("Fox-35B-UD-IQ1_S.gguf")
        try own.write(to: mine)
        let found = try XCTUnwrap(update(model, latest))
        let file = try await run(ModelSwap.begin(found, of: latest), web)
        XCTAssertEqual(file.lastPathComponent, "Fox-35B-UD-IQ1_S.gguf")
        XCTAssertEqual(try Data(contentsOf: file), Self.newer)
        XCTAssertNil(read(Self.one)); XCTAssertNil(read(Self.two))
        XCTAssertEqual(read(Self.eye), Self.reader)
        XCTAssertEqual(try Data(contentsOf: mine.appendingPathExtension("before-update")), own, "your own file with the name of a new one stays beside it")
        XCTAssertEqual(records().map(\.file).sorted(), [Self.eye, joined].sorted())
    }

    func testCancelledOrDeletedItLeavesTheModelAlone() async throws {
        let (web, model) = try await here(), mark = web.asked.count
        let coming = try ModelSwap.begin(XCTUnwrap(update(model, now)), of: now)
        web.hold(true)
        var task = Task { try await self.run(coming, web) }
        try await until { web.asked.count > mark }
        task.cancel()
        do { _ = try await task.value; XCTFail("It went on.") } catch { XCTAssertTrue(error is CancellationError) }
        XCTAssertEqual(ModelSwap.list().count, 1, "stopped, it can go on")
        ModelSwap.discard(coming)
        XCTAssertTrue(ModelSwap.list().isEmpty); XCTAssertFalse(FileManager.default.fileExists(atPath: waiting.path))
        XCTAssertEqual(read(Self.one), Self.first); XCTAssertEqual(read(Self.two), Self.second)
        XCTAssertNotNil(update(model, now))
        // Deleting the model ends its update: it doesn't come back.
        let again = try ModelSwap.begin(XCTUnwrap(update(model, now)), of: now)
        task = Task { try await self.run(again, web) }
        try await until { web.asked.count > mark + 1 }
        for part in [Self.one, Self.two] { try FileManager.default.removeItem(at: place.appendingPathComponent((part as NSString).lastPathComponent)) }
        web.hold(false)
        do { _ = try await task.value; XCTFail("It came back.") } catch {}
        XCTAssertNil(read(Self.one)); XCTAssertNil(read(Self.two))
        XCTAssertTrue(ModelSwap.list().isEmpty); XCTAssertFalse(FileManager.default.fileExists(atPath: waiting.path))
    }

    func testABreakKeepsWhatCameAndGoesOn() async throws {
        let (web, model) = try await here(), coming = try ModelSwap.begin(XCTUnwrap(update(model, now)), of: now)
        web.breakOff(Self.one)
        do { _ = try await run(coming, web); XCTFail("It didn't break.") } catch {}
        XCTAssertEqual(read(Self.one), Self.first)
        let waits = try XCTUnwrap(ModelSwap.list().first)
        XCTAssertEqual(waits.received, 320_000); XCTAssertEqual(waits.total, 640_000)
        // Asked for again with the same files at another commit, it goes on too.
        XCTAssertEqual(try ModelSwap.begin(XCTUnwrap(update(model, now)), of: repository("e", [(Self.one, Self.newer), (Self.two, Self.second), (Self.eye, Self.reader)])).revision, now.revision)
        _ = try await run(waits, web)
        XCTAssertEqual(web.server.requests.last?.headers["range"], "bytes=320000-")
        XCTAssertEqual(read(Self.one), Self.newer)
        // With other files it starts over.
        let after = try XCTUnwrap(scan().first), third = repository("f", [(Self.one, Self.same), (Self.two, Self.second)]), fourth = repository("9", [(Self.one, Self.first), (Self.two, Self.second)])
        web.publish([Self.one: Self.same]); web.breakOff(Self.one)
        do { _ = try await run(ModelSwap.begin(XCTUnwrap(update(after, third)), of: third), web); XCTFail("It didn't break.") } catch {}
        XCTAssertEqual(ModelSwap.list().first?.received, 300_000)
        XCTAssertEqual(try ModelSwap.begin(XCTUnwrap(update(after, fourth)), of: fourth).received, 0)
    }

    func testADamagedPartIsFetchedTooAndCounts() async throws {
        let (web, model) = try await here(), mark = web.asked.count, said = Box2<[String?]>([]), seen = Box2<(Int64, Int64)>((0, 0))
        try Self.bytes(9, 900_000).write(to: place.appendingPathComponent((Self.two as NSString).lastPathComponent))
        _ = try await run(ModelSwap.begin(XCTUnwrap(update(model, now)), of: now), web, note: { said.value.append($0) }, progress: { seen.value = ($0, $1) })
        XCTAssertEqual(read(Self.one), Self.newer); XCTAssertEqual(read(Self.two), Self.second)
        XCTAssertEqual(Array(web.asked.dropFirst(mark)), [Self.one, Self.two])
        XCTAssertEqual(seen.value.1, 1_540_000)
        XCTAssertTrue(said.value.contains(ModelSwap.checking)); XCTAssertEqual(said.value.last, .some(nil))
    }

    func testAFileThatDoesNotMatchNeverTakesAPlace() async throws {
        let (web, model) = try await here()
        web.publish([Self.one: Self.bytes(6, 640_000)])
        do { _ = try await run(ModelSwap.begin(XCTUnwrap(update(model, now)), of: now), web); XCTFail("It was taken.") } catch { XCTAssertTrue("\(error)".contains("didn't match"), "\(error)") }
        XCTAssertEqual(read(Self.one), Self.first); XCTAssertEqual(read(Self.two), Self.second)
    }

    /// Closed while the files change places: some are in, some aren't. The next look at the folder finishes it.
    func testClosedHalfwayItIsFinishedAtTheNextStart() async throws {
        let halves = [(Self.one, Self.newer), (Self.two, Self.same), (Self.eye, Self.bytes(7, 50_000))]
        for done in 0...3 {
            let (_, model) = try await here(), latest = repository("b", halves)
            var coming = try ModelSwap.begin(XCTUnwrap(update(model, latest)), of: latest)
            XCTAssertEqual(coming.files.count, 3)
            for part in coming.files {
                try FileManager.default.createDirectory(at: coming.waiting(part).deletingLastPathComponent(), withIntermediateDirectories: true)
                try halves.first { $0.0 == part.file }!.1.write(to: coming.waiting(part))
            }
            // As the files are when Mason is closed after `done` of them.
            coming.switching = true
            let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601
            try encoder.encode(coming).write(to: coming.note)
            for part in coming.files.prefix(done) {
                try FileManager.default.removeItem(at: coming.place(part))
                try FileManager.default.moveItem(at: coming.waiting(part), to: coming.place(part))
            }
            ModelSwap.discard(coming)
            XCTAssertTrue(FileManager.default.fileExists(atPath: coming.note.path), "what is changing places can't be cancelled any more")
            let after = try XCTUnwrap(scan().first)
            for (name, data) in halves { XCTAssertEqual(read(name), data, "after \(done) of 3: \(name)") }
            XCTAssertEqual(after.bytes, 1_240_000)
            XCTAssertNil(update(after, latest)); XCTAssertFalse(FileManager.default.fileExists(atPath: waiting.path))
        }
    }

    // MARK: getting a build whose earlier version is here

    func testGettingABuildThatIsHereInAnEarlierVersionIsAnUpdate() async throws {
        let (_, model) = try await here()
        let found = try XCTUnwrap(ModelSwap.replacing(weights(now), reader: now.projectorForDownload, of: now))
        XCTAssertTrue(ModelUpdates.same(try XCTUnwrap(found.place), model.path)); XCTAssertEqual(found.fetch, 640_000)
        // What an ordinary download of it had already is used.
        let part = weights(now).files[0], target = PartialDownloads.target(part.file, repository: Self.id)
        try Self.newer.prefix(200_000).write(to: PartialDownloads.partial(target))
        PartialDownloads.write(PartialDownload(part, of: now), target)
        XCTAssertEqual(try ModelSwap.begin(found, of: now).received, 200_000)
        XCTAssertTrue(PartialDownloads.list().isEmpty)
        XCTAssertNil(ModelSwap.replacing(weights(was), reader: was.projectorForDownload, of: was), "the same version is no update")
        let other = repository("c", [("UD-Q4_K_M/Fox-35B-UD-Q4_K_M.gguf", Self.newer)])
        XCTAssertNil(ModelSwap.replacing(weights(other), reader: nil, of: other))
        // A reader that isn't here comes along.
        try FileManager.default.removeItem(at: place.appendingPathComponent(Self.eye))
        XCTAssertEqual(ModelSwap.replacing(weights(now), reader: now.projectorForDownload, of: now)?.fetch, 690_000)
    }

    /// A repository that holds several models says the size of one of them. The others are still the files that are here.
    func testASmallModelBesideALargeOneIsFoundAgain() async throws {
        let answer: [String: Any] = ["sha": String(repeating: "b", count: 40), "gguf": ["total": NSNumber(value: 7_241_732_096 as Int64), "architecture": "llama"] as [String: Any],
                                     "siblings": [["rfilename": "tiny/stories15M-Q4_0.gguf", "lfs": ["sha256": DownloadResumeTests.sha(Self.first), "size": NSNumber(value: 600_000)] as [String: Any]] as [String: Any]]]
        let shown = try await Hub.inspect(Self.id) { _ in answer }, all = try await Hub.inspect(Self.id, every: true) { _ in answer }
        XCTAssertTrue(shown.builds.isEmpty, "it is no build to offer")
        XCTAssertEqual(all.builds.map(\.file), ["tiny/stories15M-Q4_0.gguf"])
        // Discover shows the first and passes on the second.
        let arrived = Box2<[String]>([])
        _ = try await Hub.inspect(Self.id, arrived: { arrived.value = $0.builds.map(\.file) }) { _ in answer }
        XCTAssertEqual(arrived.value, ["tiny/stories15M-Q4_0.gguf"])
    }

    /// Discover keeps what it read for a day and longer. Only what comes from Hugging Face counts as asked now, and only for a
    /// repository a model here came from.
    func testWhatDiscoverReadsCountsOnceAndOnlyWhenItIsNew() async throws {
        let hub = DiscoverTests.FakeHub(), updates = ModelUpdates(), arrived = Box2<[String]>([])
        let reader = DiscoverReader(home: home, web: hub.read, engine: { nil })
        reader.again = 0
        reader.filesArrived = { if updates.learnAgain($0) { arrived.value.append($0.id) } }
        _ = try await reader.day()
        XCTAssertTrue(arrived.value.isEmpty, "no model here came from it")
        let known = HubRepository(id: "U/nova-30b-gguf", revision: String(repeating: "a", count: 40), license: "", gated: false, builds: [])
        updates.learn(known, at: Date(timeIntervalSinceNow: -7200))
        _ = try await reader.model("u/Nova-30B-GGUF")
        XCTAssertTrue(arrived.value.isEmpty, "what was kept is as old as it was")
        _ = try await reader.build("u/Nova-30B-GGUF")
        XCTAssertEqual(arrived.value, ["u/Nova-30B-GGUF"])
    }

    func testTheSettingSaysWhatIsAsked() {
        XCTAssertEqual(UpdateCheck.settingNote, "Once a day, Mason asks GitHub for the latest release and, while Models is open, Hugging Face for newer versions of your downloaded models. It downloads an app update only when you choose Update, or on its own when Install updates automatically is on. Nothing about you or your projects is sent.")
    }
}

/// How often something was asked, and how many were at it at once.
private final class Counter: @unchecked Sendable {
    private let lock = NSLock()
    private var all = 0, now = 0, top = 0
    func add() { lock.withLock { all += 1; now += 1; top = max(top, now) } }
    func leave() { lock.withLock { now -= 1 } }
    var count: Int { lock.withLock { all } }
    var most: Int { lock.withLock { top } }
}
