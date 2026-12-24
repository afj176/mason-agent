import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// What a Git call may do beyond looking.
enum GitUse {
    /// Mason's own look at the repository: none of its programs runs and nothing is fetched.
    case look
    /// Adding files for a commit the user asked for. The filters run, as with the user's own "git add": without them a
    /// Git LFS file would be committed whole and an encrypted file in plain text.
    case add
    /// A commit the user asked for: the hooks they set up for all their repositories run, and it is signed when they sign
    /// their commits, by a program of their own choice.
    case commit
    /// A push the user asked for: it may reach the network, with their own way to sign in.
    case push
}

/// Every Git call Mason makes for itself (docs/design/review-fixes.md §4). A folder can bring a .git/config that names
/// programs: hooks, a file monitor, filters, a diff or text conversion program, one that signs or signs in. None of them
/// runs in these calls, and submodules are not entered. The repository chooses the names of its filters and of the hooks
/// in its configuration, so those are switched off through the environment (GIT_CONFIG_KEY_n), where a name may hold any
/// character; "-c" would cut a name at its first "=". Git's housekeeping after a commit is left to the user's own next
/// Git call: it can start a program of the repository's too (gc.recentObjectsHook).
struct OwnGit {
    /// What one call printed: bytes, because a file's content is not always text.
    struct Answer {
        let code: Int32
        let output: Data
        let errors: String
        var text: String { String(decoding: output, as: UTF8.self) }
    }
    private struct Setting {
        let scope: String, key: String, value: String
        /// Not known to be the user's or this computer's. A Git before 2.26 can't say whose a setting is.
        var isRepositorys: Bool { !["system", "global", "command"].contains(scope) }
    }

    let root: URL
    private let program: String
    private let environment: [String: String]
    private var settings: [Setting] = []

    /// Finds Git and reads which programs the configuration names (the repository's, the user's and the system's, with what
    /// they include). Reading them runs nothing.
    init(_ root: URL) async throws {
        var given = await LoginPath.shared.readyEnvironment()
        // Where the repository is and what Git reads there is not for whoever started Mason to say.
        for name in ["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_CONFIG_PARAMETERS"] { given[name] = nil }
        self.root = root; environment = given
        guard let found = OwnGit.find("git", path: given["PATH"], outside: root) else { throw MasonError("Git is not installed, or not on PATH.") }
        program = found
        let probe = "mason.environment", asked = #"^(mason|filter|hook|gpg|credential)\.|^core\.(hookspath|sshcommand|askpass)$"#
        func read(_ options: [String]) async throws -> Answer {
            try await OwnGit.start(found, ["--no-pager", "config"] + options + ["--null", "--get-regexp", asked], in: root, environment: OwnGit.with([(probe, "1")], in: given), seconds: 30)
        }
        var said = try await read(["--show-scope"]), hasScopes = true
        if ![0, 1].contains(said.code) { said = try await read([]); hasScopes = false }
        guard [0, 1].contains(said.code) else { throw MasonError("git config failed: " + said.errors.trimmingCharacters(in: .whitespacesAndNewlines)) }
        var fields = said.text.components(separatedBy: "\0").dropLast()
        while let scope = hasScopes ? fields.popFirst() : "", let setting = fields.popFirst() {
            // A name can hold a "=", but never a line break.
            let end = setting.firstIndex(of: "\n") ?? setting.endIndex
            settings.append(Setting(scope: scope, key: String(setting[..<end]), value: String(setting[end...].dropFirst())))
        }
        // A Git too old to read settings from the environment would run these programs, so it is not asked at all.
        guard settings.contains(where: { $0.key == probe }) || programs.isEmpty else {
            throw MasonError("This repository uses Git filters or hooks, and Mason needs Git 2.31 or newer to work with those.")
        }
    }

    // MARK: calls

    func run(_ arguments: [String], input: Data = Data(), index: String? = nil, use: GitUse = .look, seconds: TimeInterval = 90) async throws -> Answer {
        var given = OwnGit.with(named(use), in: environment)
        if let index { given["GIT_INDEX_FILE"] = index }
        // Nobody could answer.
        given["GIT_EDITOR"] = ":"; given["GIT_SEQUENCE_EDITOR"] = ":"; given["GIT_TERMINAL_PROMPT"] = "0"
        // A clone that left objects behind would fetch a missing one, with the programs its configuration names.
        if use != .push { given["GIT_NO_LAZY_FETCH"] = "1" }
        // The user's own hooks may reach the network; Git itself does not for a commit.
        if use != .commit { given["GIT_ALLOW_PROTOCOL"] = use == .push ? "https:ssh" : "none" }
        var options = ["--no-pager", "--no-optional-locks", "--literal-pathspecs"]
        for (key, value) in plain(use) { options += ["-c", "\(key)=\(value)"] }
        return try await OwnGit.start(program, options + arguments, in: root, environment: given, input: input, seconds: seconds)
    }

    /// The same, or an error with Git's words when it failed. `options` stand before the command.
    @discardableResult
    func ask(_ arguments: [String], options: [String] = [], input: Data = Data(), index: String? = nil, use: GitUse = .look) async throws -> Answer {
        let said = try await run(options + arguments, input: input, index: index, use: use)
        guard said.code == 0 else { throw MasonError("git \(arguments.first ?? "") failed: " + said.errors.trimmingCharacters(in: .whitespacesAndNewlines)) }
        return said
    }
    /// The answer without the line break at its end.
    func line(_ arguments: [String], options: [String] = [], index: String? = nil, use: GitUse = .look) async throws -> String {
        try await ask(arguments, options: options, index: index, use: use).text.trimmingCharacters(in: .whitespacesAndNewlines)
    }
    /// The names in an answer that -z ends with a NUL each, so every one comes as it is.
    func names(_ arguments: [String], options: [String] = [], index: String? = nil) async throws -> [String] {
        try await ask(arguments, options: options, index: index).text.components(separatedBy: "\0").filter { !$0.isEmpty }
    }
    /// The current commit; nil before the first one.
    func head() async throws -> String? {
        let said = try await run(["rev-parse", "--verify", "--quiet", "HEAD"])
        return said.code == 0 ? said.text.trimmingCharacters(in: .whitespacesAndNewlines) : nil
    }

    /// Another program that calls Git itself, such as gh: its Git calls run none of the repository's programs either. Nil
    /// when it is not installed.
    func other(_ name: String, _ arguments: [String], seconds: TimeInterval) async throws -> Answer? {
        guard let found = OwnGit.find(name, path: environment["PATH"], outside: root) else { return nil }
        return try await OwnGit.start(found, arguments, in: root, environment: OwnGit.with(plain(.look) + named(.look), in: environment), seconds: seconds)
    }

    /// Paths as Git reads them with --pathspec-from-file=- --pathspec-file-nul: any number of them, and any name.
    static let fromInput = ["--pathspec-from-file=-", "--pathspec-file-nul"]
    static func list(_ paths: [String]) -> Data { Data(paths.map { $0 + "\0" }.joined().utf8) }

    /// Puts files into an index as they are now, by default the user's own. One that is not there any more is taken out. A file
    /// that Git lists although an ignore rule covers it was added on purpose, so it is added again.
    func stage(_ paths: [String], index: String? = nil, use: GitUse) async throws {
        let there = paths.filter { OwnGit.isFile(root.appendingPathComponent($0)) }, gone = Set(paths).subtracting(there).sorted()
        // First what is gone: a folder may be in the file's place by now.
        try await remove(gone, index: index, use: use)
        if !there.isEmpty { try await ask(["add", "--force"] + OwnGit.fromInput, input: OwnGit.list(there), index: index, use: use) }
    }
    /// Takes files out of an index, whatever the folder has under their names. "git rm" reads no list of names in a folder
    /// inside the repository.
    func remove(_ paths: [String], index: String? = nil, use: GitUse) async throws {
        if !paths.isEmpty { try await ask(["update-index", "--force-remove", "-z", "--stdin"], input: OwnGit.list(paths), index: index, use: use) }
    }

    /// Whether a file, or a link, is there: a folder in a file's place is not the file.
    static func isFile(_ url: URL) -> Bool { let found = kind(url); return found == .typeRegular || found == .typeSymbolicLink }
    static func isRegular(_ url: URL) -> Bool { kind(url) == .typeRegular }
    static func kind(_ url: URL) -> FileAttributeType? { (try? FileManager.default.attributesOfItem(atPath: url.path))?[.type] as? FileAttributeType }

    // MARK: what is switched off

    /// The filters and hooks set up in the configuration, by section and name: "filter.lfs".
    var programs: [String] {
        var seen = Set<String>()
        return settings.compactMap { setting -> String? in
            guard setting.key.hasPrefix("filter.") || setting.key.hasPrefix("hook."), let last = setting.key.lastIndex(of: "."), last != setting.key.firstIndex(of: ".") else { return nil }
            return String(setting.key[..<last])
        }.filter { seen.insert($0).inserted }
    }

    /// Settings with names Mason knows, for the command line.
    private func plain(_ use: GitUse) -> [(String, String)] {
        let hooks = use == .commit ? ownHooks : nil
        var all: [(String, String)] = [("core.hooksPath", hooks ?? "/dev/null"), ("core.fsmonitor", "false"), ("core.quotePath", "false"), ("submodule.recurse", "false"),
                   ("push.recurseSubmodules", "no"), ("maintenance.auto", "false"), ("gc.auto", "0")]
        if use == .commit || use == .push { all += signing } else { all.append(("commit.gpgSign", "false")) }
        if use == .push { for (key, usual) in [("core.sshcommand", "ssh"), ("core.askpass", "")] where settings.contains(where: { $0.key == key && $0.isRepositorys }) { all.append((key, own(key) ?? usual)) } }
        return all
    }

    /// Settings under a name the configuration chose, for the environment. In a commit the user asked for, only what the
    /// repository itself sets up is off.
    private func named(_ use: GitUse) -> [(String, String)] {
        var all: [(String, String)] = []
        for name in programs where use != .commit || settings.contains(where: { $0.isRepositorys && $0.key.hasPrefix(name + ".") }) {
            if name.hasPrefix("hook.") { all.append((name + ".enabled", "false")) }
            else if use != .add { all += [(name + ".clean", ""), (name + ".smudge", ""), (name + ".process", ""), (name + ".required", "false")] }
        }
        // An empty helper empties the list that Git asks for a password; the user's own follow again.
        let helpers = settings.filter { $0.key.hasPrefix("credential.") && $0.key.hasSuffix(".helper") }
        if use == .push, helpers.contains(where: \.isRepositorys) { all += [("credential.helper", "")] + helpers.filter { !$0.isRepositorys }.map { ($0.key, $0.value) } }
        return all
    }

    /// What the user's or this computer's own settings say.
    private func own(_ key: String) -> String? { settings.last { $0.key == key && !$0.isRepositorys }?.value }

    /// The folder of the hooks the user set up for all their repositories, unless it leads into this one.
    private var ownHooks: String? {
        guard let given = own("core.hookspath"), given.hasPrefix("/") || given.hasPrefix("~/") else { return nil }
        let folder = realPath((given as NSString).expandingTildeInPath), repository = realPath((OwnGit.top(root) ?? root).path)
        return folder == repository || folder.hasPrefix(repository + "/") ? nil : given
    }

    /// The programs that sign. Whether to sign and with which key can be the repository's choice, but a program its
    /// configuration names does not run: the user's own does, or Git's when they set none.
    private var signing: [(String, String)] {
        let usual = ["gpg.openpgp.program": "gpg", "gpg.x509.program": "gpgsm", "gpg.ssh.program": "ssh-keygen"]
        var own: [String: String] = [:], replaced = Set<String>()
        for setting in settings {
            // Git's older name for the same setting.
            let key = setting.key == "gpg.program" ? "gpg.openpgp.program" : setting.key
            guard key.hasPrefix("gpg."), key.hasSuffix(".program") || key.hasSuffix(".defaultkeycommand") else { continue }
            if setting.isRepositorys { replaced.insert(key) } else { own[key] = setting.value }
        }
        return replaced.sorted().map { ($0, own[$0] ?? usual[$0] ?? "") }
    }

    // MARK: starting

    /// A program by its name on PATH, never one that came with the project (`OwnPrograms`).
    private static func find(_ name: String, path: String?, outside root: URL) -> String? {
        OwnPrograms.find(name, in: (path ?? "").split(separator: ":").map(String.init), notFrom: ProjectFolders([root.path]))
    }

    /// Settings for Git in an environment. The ones the user's own environment gives this way stay; these come after them,
    /// so they win.
    static func with(_ settings: [(String, String)], in given: [String: String]) -> [String: String] {
        var environment = given, count = max(0, given["GIT_CONFIG_COUNT"].flatMap { Int($0) } ?? 0)
        for (key, value) in settings {
            environment["GIT_CONFIG_KEY_\(count)"] = key; environment["GIT_CONFIG_VALUE_\(count)"] = value
            count += 1
        }
        environment["GIT_CONFIG_COUNT"] = String(count)
        return environment
    }

    /// What it reads and prints goes through files of its own, so nothing waits on a pipe and nothing it leaves behind can
    /// hold one open.
    private static func start(_ program: String, _ arguments: [String], in folder: URL, environment: [String: String], input: Data = Data(), seconds: TimeInterval) async throws -> Answer {
        try Task.checkCancellation()
        let scratch = FileManager.default.temporaryDirectory.appendingPathComponent("mason-git-" + UUID().uuidString), name = (program as NSString).lastPathComponent
        try FileManager.default.createDirectory(at: scratch, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        defer { try? FileManager.default.removeItem(at: scratch) }
        let asked = scratch.appendingPathComponent("in"), said = scratch.appendingPathComponent("out"), wrong = scratch.appendingPathComponent("err")
        for (file, content) in [(asked, input), (said, Data()), (wrong, Data())] { try content.write(to: file) }
        let process = Process(), ended = AsyncSignal(), late = AsyncSignal()
        process.executableURL = URL(fileURLWithPath: program)
        process.arguments = arguments
        process.environment = environment
        process.currentDirectoryURL = folder
        let files = [try FileHandle(forReadingFrom: asked), try FileHandle(forWritingTo: said), try FileHandle(forWritingTo: wrong)]
        // A program may hold only so many files open, and these would stay open long after Git has ended.
        defer { for file in files { try? file.close() } }
        process.standardInput = files[0]; process.standardOutput = files[1]; process.standardError = files[2]
        process.terminationHandler = { _ in ended.fire() }
        do { try OwnGit.hearingSignals { try process.run() } } catch { throw MasonError("\(name) could not start: \(error.localizedDescription)") }
        let running = process.processIdentifier
        let stop: @Sendable () -> Void = {
            guard !ended.hasFired else { return }
            // First asked to end, so that Git takes its lock files with it. Nobody would find a hook of the user's any more once
            // the Git that started it is gone, so it is looked for before that.
            let tree = ProcessTree(root: running)
            tree.scan()
            kill(running, SIGTERM)
            DispatchQueue.global().asyncAfter(deadline: .now() + 3) { if !ended.hasFired { tree.killAll(); kill(running, SIGKILL) } }
        }
        let deadline = Task {
            try? await Task.sleep(nanoseconds: UInt64(seconds * 1_000_000_000))
            if !Task.isCancelled { late.fire(); stop() }
        }
        await withTaskCancellationHandler { await ended.wait() } onCancel: { stop() }
        deadline.cancel()
        try Task.checkCancellation()
        guard !late.hasFired else { throw MasonError("\(name) did not answer in time.") }
        return Answer(code: process.terminationStatus, output: try Data(contentsOf: said), errors: String(decoding: (try? Data(contentsOf: wrong)) ?? Data(), as: UTF8.self))
    }

    /// The threads this runs on hold signals back, and a program started from one would never hear that it should end.
    private static func hearingSignals(_ body: () throws -> Void) rethrows {
        var none = sigset_t(), before = sigset_t()
        sigemptyset(&none)
        pthread_sigmask(SIG_SETMASK, &none, &before)
        defer { pthread_sigmask(SIG_SETMASK, &before, nil) }
        try body()
    }
}
