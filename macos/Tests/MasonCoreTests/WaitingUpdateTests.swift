import XCTest
@testable import MasonCore

/// A downloaded update is put in place once, and fetched once (docs/design/updates-models.md, A).
final class WaitingUpdateTests: XCTestCase {
    var folder: URL!
    let package = Data("installer".utf8)

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-waiting-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder) }

    private func hex(_ data: Data) -> String { var hash = Sha256(); hash.update(data); return hash.hex() }
    private func release(_ data: Data, digest: Bool = true, sums: Bool = true) -> UpdateCheck.Release {
        let name = AppUpdate.packageName("9.1.0")
        var assets = [UpdateCheck.Asset(name: name, size: Int64(data.count), url: "https://github.com/x/" + name, sha256: digest ? hex(data) : nil)]
        if sums { assets.append(UpdateCheck.Asset(name: AppUpdate.sumsName, size: 100, url: "https://github.com/x/" + AppUpdate.sumsName, sha256: nil)) }
        return UpdateCheck.Release(version: "9.1.0", url: "https://github.com/x", assets: assets)
    }
    private final class Fetched: @unchecked Sendable { let lock = NSLock(); private var names: [String] = []; func add(_ name: String) { lock.lock(); names.append(name); lock.unlock() }; var all: [String] { lock.lock(); defer { lock.unlock() }; return names } }
    private func prepare(_ release: UpdateCheck.Release, serving data: Data) async throws -> (AppUpdate.Prepared, [String]) {
        let fetched = Fetched(), sums = Data("\(hex(data))  \(AppUpdate.packageName("9.1.0"))\n".utf8)
        let prepared = try await AppUpdate.prepare(release, home: folder, app: nil, fetch: { url, file, _, _ in
            fetched.add(url.lastPathComponent)
            let bytes = url.lastPathComponent == AppUpdate.sumsName ? sums : data
            try bytes.write(to: file)
            var hash = Sha256(); hash.update(bytes); return hash.hex()
        }) { _, _ in }
        return (prepared, fetched.all)
    }

    func testAVerifiedDownloadIsNotFetchedAgain() async throws {
        let package = AppUpdate.packageName("9.1.0")
        for (digest, sums) in [(true, true), (true, false), (false, true)] {
            let release = release(self.package, digest: digest, sums: sums)
            try? FileManager.default.removeItem(at: AppUpdate.folder(folder))
            let (first, fetched) = try await prepare(release, serving: self.package)
            XCTAssertEqual(fetched, sums ? [AppUpdate.sumsName, package] : [package])
            // Mason starts again: what is there is checked and used.
            let (second, again) = try await prepare(release, serving: self.package)
            XCTAssertEqual(second, first)
            XCTAssertEqual(again, [], "digest \(digest), list \(sums)")
            XCTAssertEqual(try Data(contentsOf: second.file), self.package)
        }
    }

    func testADownloadThatIsNoLongerTheReleasesIsFetchedAgain() async throws {
        let (first, _) = try await prepare(release(package), serving: package)
        // The file was damaged on disk.
        try Data("half".utf8).write(to: first.file)
        let (mended, again) = try await prepare(release(package), serving: package)
        XCTAssertEqual(again.count, 2)
        XCTAssertEqual(try Data(contentsOf: mended.file), package)
        // The release was published again with another file.
        let other = Data("another installer".utf8)
        let (newer, fetched) = try await prepare(release(other), serving: other)
        XCTAssertEqual(fetched.count, 2)
        XCTAssertEqual(try Data(contentsOf: newer.file), other)
        // The list that came with it is gone.
        try FileManager.default.removeItem(at: newer.file.deletingLastPathComponent().appendingPathComponent(AppUpdate.sumsName))
        let (_, listed) = try await prepare(release(other), serving: other)
        XCTAssertEqual(listed.count, 2)
    }

    func testAnUpdateIsPutInPlaceOnce() async throws {
        let (prepared, _) = try await prepare(release(package), serving: package)
        var waiting = AppUpdate.Waiting()
        waiting.chooseQuitting()
        XCTAssertFalse(waiting.whenQuitting, "nothing waits yet")
        waiting.ready(prepared)
        XCTAssertNil(waiting.take(quitting: true), "quitting installs nothing unless that was chosen")
        XCTAssertEqual(waiting.update, prepared)
        // When I quit, then Restart now after all: the swap runs once, not again as Mason quits for it.
        waiting.chooseQuitting()
        XCTAssertTrue(waiting.whenQuitting)
        XCTAssertEqual(waiting.take(quitting: false), prepared)
        XCTAssertNil(waiting.take(quitting: true)); XCTAssertNil(waiting.take(quitting: false))
        XCTAssertFalse(waiting.whenQuitting)
        // When I quit, and Mason quits.
        waiting.ready(prepared); waiting.chooseQuitting()
        XCTAssertEqual(waiting.take(quitting: true), prepared)
        XCTAssertNil(waiting.take(quitting: true))
        // A newer download asks again.
        waiting.ready(prepared); waiting.chooseQuitting(); waiting.ready(prepared)
        XCTAssertFalse(waiting.whenQuitting)
        XCTAssertEqual(AppUpdate.quittingBody("9.1.0"), "Verified. Mason 9.1.0 installs when you quit.")
    }
}
