import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// Updates, llama.cpp notices and models that are ready for real (updates-models.md).
final class UpdatesModelsTests: XCTestCase {
    var folder: URL!

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-updates-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder) }

    static let sha = String(repeating: "ab", count: 32)

    // MARK: A. release files

    func asset(_ name: String, tag: String = "v2.14.0", host: String = "github.com", path: String? = nil, size: Int = 1000, digest: String? = "sha256:" + sha) -> String {
        let url = "https://\(host)" + (path ?? "/afj176/mason-agent/releases/download/\(tag)/\(name)")
        return #"{"name": "\#(name)", "size": \#(size), "browser_download_url": "\#(url)""# + (digest.map { #", "digest": "\#($0)""# } ?? "") + "}"
    }

    func testReleaseAssetsArePinnedSizeCappedAndCarryTheirDigest() throws {
        let assets = [
            asset("MasonAgent-2.14.0-macos.zip"),
            asset("MasonAgent-2.14.0-macos.pkg", digest: nil),
            asset("SHA256SUMS.txt", size: 300),
            asset("evil.zip", host: "example.com"),
            asset("other-tag.zip", path: "/afj176/mason-agent/releases/download/v2.13.0/other-tag.zip"),
            asset("fork.zip", path: "/someone/mason-agent/releases/download/v2.14.0/fork.zip"),
            asset("huge.zip", size: 700 * 1_048_576),
            asset("empty.zip", size: 0),
            asset("bad-digest.zip", digest: "sha256:xyz"),
        ].joined(separator: ",")
        let json = ###"{"tag_name": "v2.14.0", "html_url": "https://evil.example/releases", "body": "## Mason Agent 2.14.0\n\n- **Thread-first** layout, keep automatically.\n- more", "assets": [\###(assets)]}"###
        let release = try XCTUnwrap(UpdateCheck.parse(Data(json.utf8)))
        XCTAssertEqual(release.version, "2.14.0")
        XCTAssertEqual(release.assets.map(\.name), ["MasonAgent-2.14.0-macos.zip", "MasonAgent-2.14.0-macos.pkg", "SHA256SUMS.txt"])
        XCTAssertEqual(release.asset("MasonAgent-2.14.0-macos.zip")?.sha256, Self.sha)
        XCTAssertNil(release.asset("MasonAgent-2.14.0-macos.pkg")?.sha256)
        // A foreign What's new link is replaced by the release's own page, so the link always goes somewhere.
        XCTAssertEqual(release.url, "https://github.com/afj176/mason-agent/releases/tag/v2.14.0")
        XCTAssertEqual(release.notes, "Thread-first layout, keep automatically.")
        // Missing html_url: the same page.
        XCTAssertEqual(UpdateCheck.parse(Data(#"{"tag_name": "2.15"}"#.utf8))?.url, "https://github.com/afj176/mason-agent/releases/tag/v2.15")
        // Prereleases are not offered.
        XCTAssertNil(UpdateCheck.parse(Data(#"{"tag_name": "v3.0.0", "prerelease": true}"#.utf8)))
    }

    func testTheCacheKeepsNotesAssetsAndTheAutomaticSetting() async throws {
        let json = #"{"tag_name": "v2.14.0", "html_url": "https://github.com/afj176/mason-agent/releases/tag/v2.14.0", "body": "Faster reviews.", "assets": [\#(asset("MasonAgent-2.14.0-macos.zip"))]}"#
        let cache = await UpdateCheck.refresh(home: folder, force: true) { _ in Data(json.utf8) }
        XCTAssertFalse(cache.autoInstall, "off by default")
        let release = try XCTUnwrap(UpdateCheck.available(UpdateCheck.load(home: folder), current: "2.13.4"))
        XCTAssertEqual(release.notes, "Faster reviews.")
        XCTAssertEqual(release.assets.count, 1)
        try UpdateCheck.setAutoInstall(true, home: folder)
        XCTAssertTrue(UpdateCheck.load(home: folder).autoInstall)
        XCTAssertFalse(UpdateCheck.settingNote.lowercased().contains("never download"))
    }

    func testVersionsReadAsOneTwoOrThreeNumbers() {
        XCTAssertEqual(UpdateCheck.parts("3"), [3, 0, 0])
        XCTAssertEqual(UpdateCheck.parts("v2.9"), [2, 9, 0])
        XCTAssertEqual(UpdateCheck.parts("2.10.1"), [2, 10, 1])
        XCTAssertNil(UpdateCheck.parts("2.10.1.4"))
        XCTAssertNil(UpdateCheck.parts("2.x"))
        XCTAssertTrue(UpdateCheck.isNewer("3", than: "2.99.99"))
        XCTAssertEqual(UpdateCheck.compare("2.14", "2.14.0"), 0)
    }

    func testChecksumsFromTheDigestAndSha256SumsMustBothAgree() throws {
        let zip = UpdateCheck.Asset(name: "MasonAgent-2.14.0-macos.zip", size: 10, url: "https://github.com/x", sha256: Self.sha)
        let sums = AppUpdate.sums("\(Self.sha)  MasonAgent-2.14.0-macos.zip\n\(String(repeating: "cd", count: 32)) *MasonAgent-2.14.0-macos.pkg\njunk line\n")
        XCTAssertEqual(sums.count, 2)
        XCTAssertEqual(sums["MasonAgent-2.14.0-macos.pkg"], String(repeating: "cd", count: 32))
        XCTAssertNoThrow(try AppUpdate.verify(zip, sha256: Self.sha.uppercased(), sums: sums))
        XCTAssertThrowsError(try AppUpdate.verify(zip, sha256: String(repeating: "00", count: 32), sums: nil))
        // The digest matches but SHA256SUMS.txt says otherwise.
        XCTAssertThrowsError(try AppUpdate.verify(zip, sha256: Self.sha, sums: ["MasonAgent-2.14.0-macos.zip": String(repeating: "ef", count: 32)]))
        // SHA256SUMS.txt that does not list the file.
        XCTAssertThrowsError(try AppUpdate.verify(zip, sha256: Self.sha, sums: [:]))
        // Nothing published: refused.
        let bare = UpdateCheck.Asset(name: "a.pkg", size: 1, url: "https://github.com/x", sha256: nil)
        XCTAssertThrowsError(try AppUpdate.verify(bare, sha256: Self.sha, sums: nil)) { error in
            XCTAssertEqual((error as? MasonError)?.description, "This release gives no way to check a.pkg, so it was not installed.")
        }
    }

    /// A fetch that writes `bytes` as the download and returns their real SHA-256.
    func fakeDownload(_ files: [String: Data], calls: FetchCounter) -> AppUpdate.Download {
        { url, file, _, progress in
            calls.add()
            let bytes = files[url.lastPathComponent] ?? Data()
            try bytes.write(to: file)
            progress(Int64(bytes.count), Int64(bytes.count))
            var hash = Sha256(); hash.update(bytes)
            return hash.hex()
        }
    }

    func testPrepareDownloadsVerifiesAndKeepsOnlyAMatchingFile() async throws {
        let package = Data("installer".utf8)
        var hash = Sha256(); hash.update(package)
        let good = hash.hex()
        let base = "https://github.com/afj176/mason-agent/releases/download/v2.14.0/"
        let release = UpdateCheck.Release(version: "2.14.0", url: UpdateCheck.page("2.14.0"), assets: [
            UpdateCheck.Asset(name: "MasonAgent-2.14.0-macos.pkg", size: Int64(package.count), url: base + "MasonAgent-2.14.0-macos.pkg", sha256: good),
            UpdateCheck.Asset(name: "SHA256SUMS.txt", size: 100, url: base + "SHA256SUMS.txt", sha256: nil),
        ])
        let calls = FetchCounter()
        let sums = Data("\(good)  MasonAgent-2.14.0-macos.pkg\n".utf8)
        // No app to replace (a command line outside the app): the installer package.
        let prepared = try await AppUpdate.prepare(release, home: folder, app: nil, fetch: fakeDownload(["MasonAgent-2.14.0-macos.pkg": package, "SHA256SUMS.txt": sums], calls: calls)) { _, _ in }
        XCTAssertEqual(prepared.method, .openPackage)
        XCTAssertEqual(try Data(contentsOf: prepared.file), package)
        XCTAssertEqual(calls.value, 2)

        // A tampered download is discarded.
        let tampered = try? await AppUpdate.prepare(release, home: folder.appendingPathComponent("other"), app: nil,
                                                    fetch: fakeDownload(["MasonAgent-2.14.0-macos.pkg": Data("evil".utf8), "SHA256SUMS.txt": sums], calls: calls)) { _, _ in }
        XCTAssertNil(tampered)
        let left = (try? FileManager.default.contentsOfDirectory(atPath: folder.appendingPathComponent("other/updates/2.14.0").path)) ?? []
        XCTAssertFalse(left.contains { $0.hasSuffix(".pkg") || $0.hasSuffix(".partial") }, "\(left)")
    }

    func testTheAppIsReplacedOnlyWhenItsFolderIsWritable() throws {
        let app = folder.appendingPathComponent("Mason Agent.app")
        try FileManager.default.createDirectory(at: app.appendingPathComponent("Contents/Resources/bin"), withIntermediateDirectories: true)
        try Data("<?xml version=\"1.0\"?><plist version=\"1.0\"><dict><key>CFBundleShortVersionString</key><string>2.13.4</string></dict></plist>".utf8)
            .write(to: app.appendingPathComponent("Contents/Info.plist"))
        let tool = app.appendingPathComponent("Contents/Resources/bin/mason")
        try Data().write(to: tool)
        XCTAssertEqual(AppUpdate.enclosingApp(tool)?.lastPathComponent, "Mason Agent.app")
        XCTAssertNil(AppUpdate.enclosingApp(folder.appendingPathComponent("mason")))
        XCTAssertEqual(AppUpdate.bundleVersion(app), "2.13.4")
        XCTAssertEqual(AppUpdate.method(app: app), .replaceApp)
        XCTAssertEqual(AppUpdate.method(app: nil), .openPackage)
        // The card's words.
        XCTAssertEqual(AppUpdate.availableTitle("2.14.0"), "Mason 2.14.0 is out")
        XCTAssertEqual(AppUpdate.downloadingTitle("2.14.0"), "Downloading 2.14.0")
        XCTAssertEqual(AppUpdate.progressText(38_000_000, 61_000_000), "38 of 61 MB")
        XCTAssertEqual(AppUpdate.readyBody, "Verified. Mason restarts and reopens this session.")
        // The session to reopen after a restart is read once.
        let id = UUID()
        AppUpdate.rememberSession(id, home: folder)
        XCTAssertEqual(AppUpdate.sessionToReopen(home: folder), id)
        XCTAssertNil(AppUpdate.sessionToReopen(home: folder))
    }

    func testTheSwapPutsTheNewAppInPlaceAndKeepsTheOldOneAside() throws {
        let app = folder.appendingPathComponent("Applications/Mason Agent.app"), staged = folder.appendingPathComponent("updates/2.14.0/unpacked/Mason Agent.app")
        for (bundle, version) in [(app, "old"), (staged, "new")] {
            try FileManager.default.createDirectory(at: bundle.appendingPathComponent("Contents"), withIntermediateDirectories: true)
            try Data(version.utf8).write(to: bundle.appendingPathComponent("Contents/version"))
        }
        let said = try AppUpdate.installNow(AppUpdate.Prepared(version: "2.14.0", method: .replaceApp, file: staged, app: app), waitFor: nil, relaunch: false, home: folder)
        XCTAssertTrue(said.hasPrefix("Installed Mason 2.14.0."), said)
        XCTAssertEqual(String(decoding: try Data(contentsOf: app.appendingPathComponent("Contents/version")), as: UTF8.self), "new")
        let kept = try FileManager.default.contentsOfDirectory(atPath: AppUpdate.folder(folder).path).filter { $0.hasPrefix("replaced-") }
        XCTAssertEqual(kept.count, 1)
        XCTAssertEqual(String(decoding: try Data(contentsOf: AppUpdate.folder(folder).appendingPathComponent(kept[0]).appendingPathComponent("Mason Agent.app/Contents/version")), as: UTF8.self), "old")
        // The next start tidies what the update left.
        AppUpdate.prune(home: folder, current: "2.14.0")
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: AppUpdate.folder(folder).path), [])
        // A failed move leaves the app as it was.
        XCTAssertThrowsError(try AppUpdate.installNow(AppUpdate.Prepared(version: "2.15.0", method: .replaceApp, file: folder.appendingPathComponent("missing.app"), app: app), waitFor: nil, relaunch: false, home: folder))
        XCTAssertEqual(String(decoding: try Data(contentsOf: app.appendingPathComponent("Contents/version")), as: UTF8.self), "new")
    }

    // MARK: B. llama.cpp builds

    func testManagedBuildsSortByBuildNumberNotAsText() throws {
        for build in ["b9999", "b10000", "b10000-2", "custom"] {
            let bin = folder.appendingPathComponent(build).appendingPathComponent("build/bin")
            try FileManager.default.createDirectory(at: bin, withIntermediateDirectories: true)
            let server = bin.appendingPathComponent("llama-server")
            try Data("#!/bin/sh\n".utf8).write(to: server)
            try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: server.path)
        }
        let order = LlamaRuntime.managedServers(in: folder).map { URL(fileURLWithPath: $0).pathComponents.dropLast(3).last ?? "" }
        XCTAssertEqual(order, ["b10000-2", "b10000", "b9999", "custom"])
        func installed(_ tag: String) -> String? {
            LlamaRuntime.installed(for: .init(tag: tag, asset: "", url: folder, size: 0, sha256: nil), in: folder)
        }
        XCTAssertEqual(installed("b10000"), LlamaRuntime.managedServers(in: folder).first)
        XCTAssertEqual(installed("b9999"), installed("b10000"))
        XCTAssertNil(installed("b10001"))
        XCTAssertEqual(LlamaRuntime.buildNumber("b7240"), 7240)
        XCTAssertEqual(LlamaRuntime.buildNumber("b7240-2"), 7240)
        XCTAssertNil(LlamaRuntime.buildNumber("custom"))
        XCTAssertNil(LlamaRuntime.buildNumber("b12x"))
        // A build already there is never replaced: the next install gets a fresh folder.
        XCTAssertEqual(LlamaRuntime.freshFolder(for: "b9999", in: folder).lastPathComponent, "b9999-2")
        XCTAssertEqual(LlamaRuntime.freshFolder(for: "b12000", in: folder).lastPathComponent, "b12000")
        // A chosen runtime wins over every managed build.
        let own = folder.appendingPathComponent("b9999/build/bin/llama-server").path
        XCTAssertEqual(LlamaRuntime.find(chosen: own), own)
    }

    func testLlamaReleasesSkipPrereleasesAndForeignAssets() {
        let suffix = "bin-macos-arm64.tar.gz"
        func entry(_ tag: String, prerelease: Bool = false, path: String? = nil) -> String {
            let name = "llama-\(tag)-\(suffix)"
            let url = "https://github.com" + (path ?? "/ggml-org/llama.cpp/releases/download/\(tag)/\(name)")
            return #"{"tag_name": "\#(tag)", "prerelease": \#(prerelease), "assets": [{"name": "\#(name)", "size": 5, "browser_download_url": "\#(url)", "digest": "sha256:\#(Self.sha)"}]}"#
        }
        let json = "[" + [entry("b7300", prerelease: true), entry("b7250", path: "/evil/llama.cpp/releases/download/b7250/llama-b7250-\(suffix)"), entry("b7240"), entry("b10001"), entry("b7102")].joined(separator: ",") + "]"
        let found = LlamaRuntime.releases(from: Data(json.utf8), suffix: suffix)
        XCTAssertEqual(found.map(\.tag), ["b10001", "b7240", "b7102"])
        XCTAssertEqual(found.first?.sha256, Self.sha)
        XCTAssertEqual(found.first?.page.absoluteString, "https://github.com/ggml-org/llama.cpp/releases/tag/b10001")
    }

    func testManualRuntimeCheckCachesVerifiedBuildEvenWithDailyChecksOff() async throws {
        try UpdateCheck.setEnabled(false, home: folder)
        let name = "llama-b7240-\(LlamaRuntime.assetSuffix)"
        let asset = asset(name, tag: "b7240", path: "/ggml-org/llama.cpp/releases/download/b7240/\(name)")
        let json = #"{"tag_name":"b7240","assets":[\#(asset)]}"#
        let release = try await RuntimeCheck.checkNow(home: folder) { _ in Data(json.utf8) }
        let cache = RuntimeCheck.load(home: folder)
        XCTAssertEqual(cache.latest, release)
        XCTAssertNotNil(cache.checkedAt)
        XCTAssertFalse(UpdateCheck.load(home: folder).enabled)
        let path = LlamaRuntime.managedFolder.appendingPathComponent("b7240-3/llama-server").path
        XCTAssertEqual(RuntimeCheck.status(.init(), runtime: path), .unknown)
        XCTAssertEqual(RuntimeCheck.status(cache, runtime: path), .current)
        XCTAssertNil(RuntimeCheck.notice(cache, runtime: path))
    }

    func testLlamaStableReleaseSelectsOnlyItsVerifiedNightly() async throws {
        let api = "https://api.github.com/repos/ggml-org/llama.cpp/releases"
        let downloads = "https://github.com/ggml-org/llama.cpp/releases/download"
        let pointer = "\(downloads)/v1.1.1/nightly-tag.txt"
        let stable = #"{"tag_name":"v1.1.1","prerelease":false,"assets":[{"name":"nightly-tag.txt","size":7,"digest":"sha256:309288df91dc128bd9512ef5e754a11c08f2adf3fc2b9dbd5da345f1a666b847","browser_download_url":"\#(pointer)"}]}"#
        let name = "llama-b12977-bin-macos-arm64.tar.gz"
        let url = "\(downloads)/b12977/\(name)"
        let nightly = #"{"tag_name":"b12977","prerelease":true,"draft":false,"assets":[{"name":"\#(name)","size":17066377,"browser_download_url":"\#(url)","digest":"sha256:\#(Self.sha)"}]}"#
        func resolve(_ version: String, _ tag: String, _ build: String) async throws -> LlamaRuntime.Release {
            let replies = ["\(api)/latest": version, pointer: tag, "\(api)/tags/b12977": build]
            return try await LlamaRuntime.latest(suffix: "bin-macos-arm64.tar.gz") { request in
                let response = try XCTUnwrap(replies[request.url!.absoluteString])
                return Data(response.utf8)
            }
        }
        let result = try await resolve(stable, "b12977\n", nightly)
        XCTAssertEqual(result.tag, "b12977")
        XCTAssertEqual(result.url.absoluteString, url)
        XCTAssertEqual(result.size, 17066377)
        XCTAssertEqual(result.sha256, Self.sha)
        for (version, tag, build) in [
            (stable, "b12978\n", nightly),
            (stable.replacingOccurrences(of: pointer, with: "https://example.com/nightly-tag.txt"), "b12977\n", nightly),
            (stable, "b12977\n", nightly.replacingOccurrences(of: "b12977", with: "b12978")),
            (stable, "b12977\n", nightly.replacingOccurrences(of: "false", with: "true")),
            (stable, "b12977\n", nightly.replacingOccurrences(of: Self.sha, with: "bad")),
            (stable, "b12977\n", nightly.replacingOccurrences(of: "arm64", with: "x64"))
        ] {
            do {
                _ = try await resolve(version, tag, build)
                XCTFail("An unverified llama.cpp build was accepted")
            } catch is MasonError {}
        }
    }

    /// A build that is too old for a model here: past the stable release, when that is no newer.
    func testABuildTooOldForAModelLooksPastTheStableRelease() async throws {
        let suffix = "bin-macos-arm64.tar.gz", api = "https://api.github.com/repos/ggml-org/llama.cpp/releases"
        func build(_ tag: String, prerelease: Bool = true, files: Bool = true) -> String {
            let name = "llama-\(tag)-\(suffix)"
            let asset = #"{"name":"\#(name)","size":9,"browser_download_url":"https://github.com/ggml-org/llama.cpp/releases/download/\#(tag)/\#(name)","digest":"sha256:\#(Self.sha)"}"#
            return #"{"tag_name":"\#(tag)","prerelease":\#(prerelease),"assets":[\#(files ? asset : "")]}"#
        }
        let replies = ["\(api)/latest": build("b12977", prerelease: false), "\(api)?per_page=10": "[" + build("b13002", files: false) + "," + build("b13001") + "]"]
        func latest(_ beyond: Int) async throws -> String {
            try await LlamaRuntime.latest(suffix: suffix, beyond: beyond) { Data(try XCTUnwrap(replies[$0.url!.absoluteString]).utf8) }.tag
        }
        for (beyond, tag) in [(0, "b12977"), (12900, "b12977"), (12977, "b13001"), (13001, "b12977")] {
            let found = try await latest(beyond)
            XCTAssertEqual(found, tag, "beyond \(beyond)")
        }
        XCTAssertThrowsError(try LlamaRuntime.requireNewer(.init(tag: "b12977", asset: "a", url: LlamaRuntime.releasesPage, size: 1, sha256: nil), than: 13001))
    }

    func testWhatABuildIsTooOldForIsRememberedUntilItIsReplaced() throws {
        let runtime = folder.appendingPathComponent("llama-server")
        try Data("x".utf8).write(to: runtime)
        var cache = RuntimeCheck.Cache(); cache.checkedAt = Date()
        RuntimeCheck.save(cache, home: folder)
        RuntimeCheck.saveLack("/m/a.gguf", home: folder, runtime: runtime.path)
        RuntimeCheck.saveLack("/m/b.gguf", home: folder, runtime: runtime.path)
        XCTAssertNil(RuntimeCheck.load(home: folder).checkedAt, "asked again at once")
        XCTAssertEqual(RuntimeCheck.lacks(home: folder, runtime: runtime.path), ["/m/a.gguf", "/m/b.gguf"])
        XCTAssertEqual(RuntimeCheck.lacks(home: folder, runtime: "/other/llama-server"), [])
        XCTAssertEqual(RuntimeCheck.beyond(home: folder, runtime: runtime.path), 0, "only Mason's own build")
        try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(3600)], ofItemAtPath: runtime.path)
        XCTAssertEqual(RuntimeCheck.lacks(home: folder, runtime: runtime.path), [])
    }

    func testAModelStartsWithoutAReaderItsEngineCannotUse() async throws {
        #if os(macOS)
        let python = "/usr/bin/python3"
        #else
        let python = "/usr/bin/env python3"
        #endif
        // A stand-in llama-server: with --mmproj it says what llama.cpp says and hangs or stops; without, it answers.
        let server = folder.appendingPathComponent("engine/llama-server"), mode = folder.appendingPathComponent("mode"), seen = folder.appendingPathComponent("args")
        try FileManager.default.createDirectory(at: server.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Data("""
        #!\(python)
        import sys, time, json, socket
        from http.server import BaseHTTPRequestHandler, HTTPServer
        args = sys.argv[1:]
        if "--help" in args: sys.exit(0)
        open("\(seen.path)", "a").write(" ".join(args) + "\\n")
        mode = open("\(mode.path)").read()
        if "--mmproj" in args and mode != "ok":
            if mode == "new":
                print("E mtmd: error: load_hparams: unknown projector type: muse-glimmer-1.5", flush=True); time.sleep(60)
            print("E srv load_model: failed to load multimodal model, 'x'\\nE srv: exiting due to model loading error", flush=True); sys.exit(1)
        port, alias = int(args[args.index("--port") + 1]), args[args.index("--alias") + 1]
        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *a): pass
            def send(self, value):
                body = json.dumps(value).encode()
                self.send_response(200); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
            def do_GET(self): self.send({"data": [{"id": alias}]} if self.path == "/v1/models" else {"status": "ok"})
            def do_POST(self):
                self.rfile.read(int(self.headers.get("Content-Length", 0)))
                self.send({"choices": [{"message": {"role": "assistant", "content": "ok"}, "finish_reason": "stop"}]})
        # HTTPServer looks up the name of its address, which takes half a minute on some Macs.
        socket.getfqdn = lambda *name: "localhost"
        HTTPServer(("127.0.0.1", port), Handler).serve_forever()
        """.utf8).write(to: server)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: server.path)
        let weights = folder.appendingPathComponent("seer/Seer-7B-Q4_K_M.gguf"), reader = folder.appendingPathComponent("seer/mmproj-Seer-7B-F16.gguf")
        try FileManager.default.createDirectory(at: weights.deletingLastPathComponent(), withIntermediateDirectories: true)
        try (GgufHeader(entries: [("general.architecture", .text("llama")), ("tokenizer.chat_template", .text("{{ messages }}"))]).file() + Data(count: 1_100_000)).write(to: weights)
        try GgufHeader(entries: [("general.architecture", .text("clip"))]).file().write(to: reader)
        let model = try XCTUnwrap(ModelLibrary.scan([(name: "Test", url: weights.deletingLastPathComponent())]).first { $0.path.hasSuffix("Q4_K_M.gguf") })
        XCTAssertEqual(model.role, .vision)
        func start(_ how: String) async throws -> (note: String?, tries: Int) {
            try how.write(to: mode, atomically: true, encoding: .utf8)
            try? FileManager.default.removeItem(at: seen)
            let started = try await ModelServer.start(model, runtime: server.path, context: 4096, progress: { _ in })
            defer { started.stop() }
            return (started.readerNote, try String(contentsOf: seen, encoding: .utf8).split(separator: "\n").count)
        }
        let record = RuntimeCheck.file(DataHome.url), kept = try? Data(contentsOf: record)
        defer { if let kept { try? kept.write(to: record) } else { try? FileManager.default.removeItem(at: record) } }
        let began = Date()
        var result = try await start("new")
        XCTAssertEqual(result.note, "Images are off: this llama.cpp can't read them for this model yet.")
        XCTAssertEqual(result.tries, 2)
        XCTAssertLessThan(Date().timeIntervalSince(began), 30, "stopped as soon as it said so")
        XCTAssertEqual(RuntimeCheck.lacks(runtime: server.path), [model.path])
        result = try await start("new")
        XCTAssertEqual(result.tries, 1, "not tried again on this engine")
        try? FileManager.default.removeItem(at: record)
        result = try await start("broken")
        XCTAssertEqual(result.note, "Images are off: the image reader beside this model didn't load.")
        XCTAssertEqual(RuntimeCheck.lacks(runtime: server.path), [])
        result = try await start("ok")
        XCTAssertNil(result.note)
        XCTAssertFalse(ReaderWords.failed(in: "failed to allocate buffer\nfailed to load multimodal model, 'x'"))
        XCTAssertEqual(ReaderWords.off(tooNew: true, sees: false), "Sound is off: this llama.cpp can't read it for this model yet.")
    }

    func testTheRuntimeNoticeIsOnlyForAKnownManagedBuild() {
        let managed = LlamaRuntime.managedFolder.appendingPathComponent("b7102/build/bin/llama-server").path
        var cache = RuntimeCheck.Cache()
        cache.latest = LlamaRuntime.Release(tag: "b7240", asset: "a", url: LlamaRuntime.releasesPage, size: 1, sha256: nil)
        XCTAssertEqual(RuntimeCheck.notice(cache, runtime: managed)?.tag, "b7240")
        XCTAssertNil(RuntimeCheck.notice(cache, runtime: LlamaRuntime.managedFolder.appendingPathComponent("b7240/llama-server").path))
        XCTAssertNil(RuntimeCheck.notice(cache, runtime: LlamaRuntime.managedFolder.appendingPathComponent("custom/llama-server").path), "an unknown build is never outdated")
        XCTAssertNil(RuntimeCheck.notice(cache, runtime: "/opt/homebrew/bin/llama-server"), "only Mason's own build")
        XCTAssertEqual(RuntimeCheck.title(cache.latest!), "llama.cpp b7240 is out")
        XCTAssertEqual(RuntimeCheck.cliLine(cache.latest!, current: "b7102"), "llama.cpp b7240 is out (you have b7102) · /models runtime")
        XCTAssertEqual(RuntimeCheck.reloadQuestion("Qwen3", tag: "b7240"), "Reload Qwen3 on b7240?")
    }

    // MARK: C. architecture gating

    func testTheArchitectureIsReadFromTheGgufHeader() throws {
        let header = GgufHeader(entries: [
            ("general.name", .text("Next")),
            ("tokenizer.ggml.tokens", .texts(["a", "b", "c"])),
            ("general.flags", .ints([1, 2, 3])),
            ("general.architecture", .text("qwen3next")),
        ])
        let file = folder.appendingPathComponent("m.gguf")
        try header.file().write(to: file)
        XCTAssertEqual(GgufArchitecture.architecture(at: file.path), "qwen3next")
        let none = folder.appendingPathComponent("none.gguf")
        try GgufHeader(entries: [("general.name", .text("x"))]).file().write(to: none)
        XCTAssertNil(GgufArchitecture.architecture(at: none.path))
        let junk = folder.appendingPathComponent("junk.gguf")
        try Data("not a gguf at all".utf8).write(to: junk)
        XCTAssertNil(GgufArchitecture.architecture(at: junk.path))
    }

    func testTheLibraryScanDecidesWhetherABuildCanLoadAModel() throws {
        var bytes = Data("\0llama\0qwen2\0gemma3\0".utf8)
        // A long name split as an 8-byte immediate and the rest close behind it.
        bytes += Data("qwen3nex".utf8) + Data([0x48, 0xb8, 0x00]) + Data("t\0".utf8)
        let names = LibraryNames(bytes)
        XCTAssertTrue(names.valid)
        XCTAssertTrue(names.contains("gemma3"))
        XCTAssertTrue(names.contains("qwen3next"))
        XCTAssertFalse(names.contains("qwen35"))
        XCTAssertFalse(LibraryNames(Data("gemma3".utf8)).valid)

        let managed = LlamaRuntime.managedFolder.appendingPathComponent("b7102/build/bin/llama-server").path
        XCTAssertEqual(RuntimeGate.state(architecture: "gemma3", runtime: managed, names: names, build: "b7102"), .selectable)
        XCTAssertEqual(RuntimeGate.state(architecture: "qwen35", runtime: managed, names: names, build: "b7102"), .needsRuntime("Needs a newer llama.cpp · you have b7102"))
        XCTAssertEqual(RuntimeGate.state(architecture: "qwen35", runtime: "/opt/tools/llama/llama-server", names: names, build: "b7000"),
                       .ownRuntimeTooOld("Needs a newer llama.cpp than the one at /opt/tools/llama"))
        XCTAssertEqual(RuntimeGate.state(architecture: nil, runtime: managed, names: names, build: nil), .selectable, "an unreadable file is not blocked")
        XCTAssertEqual(RuntimeGate.state(architecture: "qwen35", runtime: managed, names: nil, build: nil), .selectable, "an unreadable library blocks nothing")

        // The library beside llama-server is the one scanned.
        let bin = folder.appendingPathComponent("bin")
        try FileManager.default.createDirectory(at: bin, withIntermediateDirectories: true)
        try Data().write(to: bin.appendingPathComponent("llama-server"))
        try bytes.write(to: bin.appendingPathComponent("libllama.dylib"))
        XCTAssertEqual(LlamaRuntime.libraryFile(for: bin.appendingPathComponent("llama-server").path).lastPathComponent, "libllama.dylib")
        XCTAssertEqual(LlamaRuntime.architectures(for: bin.appendingPathComponent("llama-server").path)?.contains("gemma3"), true)
    }

    func testLoadFailuresAreSaidInPlainWords() {
        let unknown = ModelReadiness.failure(log: "llama_model_load: error loading model: error loading model architecture: unknown model architecture: 'qwen35'\nmain: exiting", managed: true, neededBytes: nil, freeBytes: nil)
        XCTAssertEqual((unknown as? RuntimeTooOld)?.architecture, "qwen35")
        XCTAssertEqual((unknown as? RuntimeTooOld)?.description, "This llama.cpp can't run qwen35 models yet. Update llama.cpp and try again.")
        let memory = ModelReadiness.failure(log: "ggml_metal: failed to allocate buffer\n", managed: true, neededBytes: 21 * 1_073_741_824, freeBytes: 16 * 1_073_741_824)
        XCTAssertEqual((memory as? MasonError)?.description, "Not enough memory: needs 21 GB, 16 GB free")
        let other = ModelReadiness.failure(log: "line one\nsomething broke here\n\n", managed: false, neededBytes: nil, freeBytes: nil)
        XCTAssertEqual((other as? MasonError)?.description, "llama.cpp stopped while loading: something broke here")
        XCTAssertEqual(ModelReadiness.percent("llama_model_load: loading 62%"), 62)
        XCTAssertEqual(ModelReadiness.percent("load progress = 0.25"), 25)
        XCTAssertNil(ModelReadiness.percent("....."))
    }

    // MARK: D. ready for real

    func testTheChipSaysWhatTheModelIsDoing() {
        XCTAssertEqual(ModelChipState.loading(model: "Qwen", percent: 62).text, "Loading Qwen · 62%")
        XCTAssertEqual(ModelChipState.loading(model: "Qwen", percent: nil).text, "Loading Qwen")
        XCTAssertEqual(ModelChipState.warmingUp(model: "Qwen").text, "Warming up Qwen")
        XCTAssertEqual(ModelChipState.ready(model: "Qwen", source: "local").text, "Qwen · local")
        XCTAssertEqual(ModelChipState.failed(model: "Qwen", reason: "r").text, "Couldn't load Qwen")
        XCTAssertEqual(ModelChipState.failed(model: "Qwen", reason: "r").reason, "r")
        XCTAssertEqual(ModelChipState.warmingUp(model: "Qwen").dot, .amber)
        XCTAssertTrue(ModelChipState.loading(model: "Qwen", percent: nil).isLoading)
        XCTAssertFalse(ModelChipState.ready(model: "Qwen", source: "local").isLoading)
        XCTAssertEqual(ModelStartStage.allCases.map(\.rawValue), ["inspect", "load", "check", "warm up", "ready"])
    }

    func testReadinessWaitsForHealthAndAWarmUpReply() async throws {
        // Listed while still loading, then /health 503 twice, then 200; the warm-up gets 503 once, then a reply.
        let server = try FakeModelServer { path, count, _ in
            switch path {
            case "/v1/models": return (200, #"{"data": [{"id": "mason-test"}]}"#)
            case "/health": return count <= 2 ? (503, #"{"error": {"message": "Loading model"}}"#) : (200, #"{"status": "ok"}"#)
            case "/v1/chat/completions": return count == 1 ? (503, #"{"error": {"message": "Loading model"}}"#) : (200, #"{"choices": [{"message": {"content": "OK"}}]}"#)
            default: return (404, "{}")
            }
        }
        defer { server.stop() }
        let endpoint = ModelEndpoint(url: "http://127.0.0.1:\(server.port)/", model: "mason-test")
        var stages: [ModelStartStage] = []
        try await ModelReadiness.wait(endpoint, deadline: Date().addingTimeInterval(20), interval: 0.05, stage: { stages.append($0) })
        XCTAssertEqual(stages, [.check, .warmUp])
        XCTAssertEqual(server.count("/health"), 3)
        XCTAssertEqual(server.count("/v1/chat/completions"), 2)
        let body = try XCTUnwrap(server.lastBody("/v1/chat/completions"))
        let sent = try XCTUnwrap(JSONSerialization.jsonObject(with: body) as? [String: Any])
        XCTAssertEqual(sent["max_tokens"] as? Int, 8)
        XCTAssertEqual(((sent["messages"] as? [[String: Any]])?.first?["content"]) as? String, "Reply with OK.")
        XCTAssertEqual(sent["model"] as? String, "mason-test")
    }

    func testAnOlderBuildWithoutHealthGoesOnAndAStoppedServerFails() async throws {
        let server = try FakeModelServer { path, _, _ in
            switch path {
            case "/v1/models": return (200, #"{"data": [{"id": "m"}]}"#)
            case "/v1/chat/completions": return (200, #"{"choices": []}"#)
            default: return (404, "{}")
            }
        }
        defer { server.stop() }
        let endpoint = ModelEndpoint(url: "http://127.0.0.1:\(server.port)/", model: "m")
        try await ModelReadiness.wait(endpoint, deadline: Date().addingTimeInterval(10), interval: 0.05)
        XCTAssertEqual(server.count("/health"), 1)
        do {
            try await ModelReadiness.wait(endpoint, deadline: Date().addingTimeInterval(10), interval: 0.05, stopped: { "llama-server stopped" })
            XCTFail("a stopped server is not ready")
        } catch { XCTAssertEqual((error as? MasonError)?.description, "llama-server stopped") }
        // A port held by anything is not offered to a new server.
        XCTAssertFalse(Ports.canBind(server.port))
    }

    func testChatRequestsRetryWhileTheServerSaysLoadingModel() async throws {
        let stream = "data: {\"choices\": [{\"delta\": {\"content\": \"Hi\"}}]}\n\ndata: [DONE]\n\n"
        let server = try FakeModelServer { path, count, _ in
            guard path == "/v1/chat/completions" else { return (404, "{}") }
            return count <= 2 ? (503, #"{"error": {"code": 503, "message": "Loading model"}}"#) : (200, stream)
        }
        defer { server.stop() }
        OpenAIClient.loadingPause = 50_000_000
        defer { OpenAIClient.loadingPause = 2_000_000_000 }
        let client = try OpenAIClient(ModelEndpoint(url: "http://127.0.0.1:\(server.port)/", model: "m"))
        let reply = try await client.complete(messages: [ChatMessage(role: "user", content: "hello")], tools: []) { _ in }
        XCTAssertEqual(reply.text, "Hi")
        XCTAssertEqual(server.count("/v1/chat/completions"), 3)
    }
}

/// A small HTTP server on 127.0.0.1 that answers each request from `route(path, nth time for this path, body)`.
final class FakeModelServer: @unchecked Sendable {
    let port: Int
    private let listener: Int32
    private let route: (String, Int, Data) -> (Int, String)
    private let lock = NSLock()
    private var counts: [String: Int] = [:]
    private var bodies: [String: Data] = [:]
    private var stopped = false

    init(route: @escaping (String, Int, Data) -> (Int, String)) throws {
        self.route = route
        #if canImport(Darwin)
        let descriptor = socket(AF_INET, SOCK_STREAM, 0)
        #else
        let descriptor = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #endif
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = 0
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let bound = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let named = withUnsafeMutablePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(descriptor, $0, &length) } }
        guard descriptor >= 0, bound == 0, named == 0, listen(descriptor, 16) == 0 else { throw MasonError("The fake server could not start.") }
        listener = descriptor
        port = Int(UInt16(bigEndian: address.sin_port))
        Thread { [self] in serve() }.start()
    }

    func count(_ path: String) -> Int { lock.lock(); defer { lock.unlock() }; return counts[path] ?? 0 }
    func lastBody(_ path: String) -> Data? { lock.lock(); defer { lock.unlock() }; return bodies[path] }

    func stop() {
        lock.lock(); stopped = true; lock.unlock()
        #if canImport(Darwin)
        shutdown(listener, SHUT_RDWR)
        #else
        shutdown(listener, Int32(SHUT_RDWR))
        #endif
        close(listener)
    }

    private func serve() {
        while true {
            let client = accept(listener, nil, nil)
            if client < 0 { return }
            lock.lock(); let over = stopped; lock.unlock()
            if over { close(client); return }
            Thread { [self] in handle(client); close(client) }.start()
        }
    }

    private func handle(_ client: Int32) {
        var received = Data()
        var buffer = [UInt8](repeating: 0, count: 65536)
        var headerEnd: Range<Data.Index>?
        var expected = 0
        while true {
            let read = recv(client, &buffer, buffer.count, 0)
            if read <= 0 { break }
            received.append(contentsOf: buffer[0..<read])
            if headerEnd == nil, let end = received.range(of: Data("\r\n\r\n".utf8)) {
                headerEnd = end
                let head = String(decoding: received[..<end.lowerBound], as: UTF8.self).lowercased()
                if let line = head.split(separator: "\r\n").first(where: { $0.hasPrefix("content-length:") }) { expected = Int(line.dropFirst(15).trimmingCharacters(in: .whitespaces)) ?? 0 }
            }
            if let end = headerEnd, received.count - end.upperBound >= expected { break }
        }
        guard let end = headerEnd else { return }
        let requestLine = String(decoding: received[..<end.lowerBound], as: UTF8.self).split(separator: "\r\n").first ?? ""
        let path = requestLine.split(separator: " ").dropFirst().first.map(String.init) ?? "/"
        let body = Data(received[end.upperBound...])
        lock.lock(); counts[path, default: 0] += 1; let nth = counts[path]!; bodies[path] = body; lock.unlock()
        let (status, text) = route(path, nth, body)
        let type = text.hasPrefix("data:") ? "text/event-stream" : "application/json"
        let reply = "HTTP/1.1 \(status) \(status == 200 ? "OK" : "Error")\r\nContent-Type: \(type)\r\nContent-Length: \(text.utf8.count)\r\nConnection: close\r\n\r\n\(text)"
        let bytes = Array(reply.utf8)
        var sent = 0
        while sent < bytes.count {
            let wrote = bytes[sent...].withUnsafeBufferPointer { send(client, $0.baseAddress, $0.count, 0) }
            if wrote <= 0 { break }
            sent += wrote
        }
    }
}
