import Foundation

// What Mason asks Git about files (docs/design/review-fixes.md §4). The repository's filters are off in these calls, so
// Git takes a Git LFS file that it looks at again for a changed one: the repository only holds a pointer to it, a short
// text that names the same content. Mason compares the two itself.

/// The original that a Git LFS pointer stands for.
struct LfsPointer: Equatable {
    let hash: String
    let size: Int

    /// Nil when this is no pointer, or not one Mason can follow.
    init?(_ bytes: Data) {
        guard (1...1024).contains(bytes.count), let text = String(data: bytes, encoding: .utf8), text.hasPrefix("version https://git-lfs.github.com/spec/") else { return nil }
        let lines = text.split(separator: "\n")
        func value(_ name: String) -> String? { lines.first { $0.hasPrefix(name) }.map { $0.dropFirst(name.count).trimmingCharacters(in: .whitespaces) } }
        guard !lines.contains(where: { $0.hasPrefix("ext-") }), let hash = value("oid sha256:"), hash.count == 64, hash.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }),
              let size = value("size ").flatMap({ Int($0) }) else { return nil }
        self.hash = hash; self.size = size
    }

    /// Whether the file at `url` is that original.
    func isContent(of url: URL) -> Bool {
        guard let attributes = try? FileManager.default.attributesOfItem(atPath: url.path), (attributes[.size] as? NSNumber)?.intValue == size, let file = try? FileHandle(forReadingFrom: url) else { return false }
        defer { try? file.close() }
        var hasher = Sha256()
        while let part = try? file.read(upToCount: 1 << 20), !part.isEmpty { hasher.update(part) }
        return hasher.hex() == hash
    }
}

extension OwnGit {
    /// A file that is not as the last commit has it: Git's two letters for it, and the name it had before a rename.
    struct Open: Equatable {
        var code: String
        let path: String
        var from: String?
    }

    /// The files that are not as the last commit has them, new ones included, and the line that names the branch. Ignored
    /// files and what lies in submodules and other repositories are left out. With `asListed` it is the list Git shows by
    /// default: a new folder is one line, and a renamed file another. In a folder inside the repository, these are the
    /// files in that folder. Git begins their names at the repository's top, and here they begin at the folder.
    func open(asListed: Bool = false) async throws -> (branch: String, files: [Open]) {
        let how: [String] = asListed ? ["--renames", "--untracked-files=normal"] : ["--no-renames", "--untracked-files=all"]
        let slash = UInt8(ascii: "/"), above = try await prefix().utf8.filter { $0 == slash }.count
        func name(_ whole: Substring.UTF8View) -> String { whole.split(separator: slash, maxSplits: above, omittingEmptySubsequences: false).last.map { String(Substring($0)) } ?? "" }
        let said = try await ask(["status", "--porcelain=v1", "-z", "--branch", "--ignore-submodules=all"] + how + (above > 0 ? ["--", "."] : []))
        var branch = "", files: [Open] = [], fields = said.text.components(separatedBy: "\0")[...]
        while let field = fields.popFirst() {
            if field.hasPrefix("## ") { branch = field; continue }
            guard field.utf8.count > 3 else { continue }
            var file = Open(code: String(Substring(field.utf8.prefix(2))), path: name(field[...].utf8.dropFirst(3)))
            // A renamed file is followed by the name it had.
            if file.code.contains("R") || file.code.contains("C") { file.from = fields.popFirst().map { name($0[...].utf8) } }
            files.append(file)
        }
        if !asListed { files.removeAll { $0.path.hasSuffix("/") } }
        let same = try await unchanged(files.filter { $0.code.hasSuffix("M") }.map(\.path))
        return (branch, files.compactMap { file in
            guard same.contains(file.path) else { return file }
            var staged = file; staged.code = String(file.code.prefix(1)) + " "
            return staged.code == "  " ? nil : staged
        })
    }

    /// The same list in words: the branch, then a line for each file, as "git status --porcelain --branch" writes them.
    func listing() async throws -> String {
        let open = try await open(asListed: true), said = OutputBuffer(limit: Shell.outputLimit)
        var lines = open.branch + "\n"
        for file in open.files {
            let old = file.from.map { "\($0) -> " } ?? ""
            lines += "\(file.code) \(old)\(file.path)\n"
        }
        said.append(Data(lines.utf8))
        return said.snapshot().0
    }

    /// The files Git keeps although an ignore rule matches them, without the ones Mason never opens. None outside a repository.
    static func keptThoughIgnored(_ project: URL) async -> [String] {
        guard FileManager.default.fileExists(atPath: project.appendingPathComponent(".git").path), let git = try? await OwnGit(project) else { return [] }
        var kept: Set<String> = []
        for rules in ["--exclude-standard", "--exclude-per-directory=.masonignore"] {
            if let names = try? await git.names(["ls-files", "-z", "--cached", "--ignored", rules]) { kept.formUnion(names) }
        }
        return kept.filter { (path: String) -> Bool in !path.split(separator: "/").contains { Workspace.unlisted(String($0)) } }.sorted()
    }

    /// Of these files, the Git LFS ones that are the original of what Git has in its index.
    private func unchanged(_ paths: [String]) async throws -> Set<String> {
        Set(try await pointers(paths, in: ":0").filter { $0.value.isContent(of: root.appendingPathComponent($0.key)) }.keys)
    }

    /// Of these files, the ones that are Git LFS pointers in a commit (or, for ":0", in the index).
    func pointers(_ paths: [String], in revision: String) async throws -> [String: LfsPointer] {
        let filtered = try await filters(paths).keys.sorted(), kept = try await contents(filtered.map { (revision + ":./" + $0, $0) }, largest: 1024)
        var found: [String: LfsPointer] = [:]
        for (path, content) in zip(filtered, kept) { if let content, let pointer = LfsPointer(content) { found[path] = pointer } }
        return found
    }

    func isFiltered(_ path: String) async throws -> Bool { try await !filters([path]).isEmpty }

    /// The filter each of these files goes through, for the ones that have one.
    private func filters(_ paths: [String]) async throws -> [String: String] {
        let configured = Set(programs.filter { $0.hasPrefix("filter.") }.map { String($0.dropFirst("filter.".count)) })
        guard !configured.isEmpty, !paths.isEmpty else { return [:] }
        let fields = try await ask(["check-attr", "-z", "--stdin", "filter"], input: OwnGit.list(paths)).text.components(separatedBy: "\0")
        var found: [String: String] = [:]
        for at in stride(from: 0, to: fields.count - 2, by: 3) where configured.contains(fields[at + 2]) { found[fields[at]] = fields[at + 2] }
        return found
    }

    /// The contents of these objects, each with the path it is for; nil for one that Git does not have or that is larger.
    /// With `asCheckedOut` a text comes with the line endings that Git gives the file in the folder.
    func contents(_ asked: [(object: String, path: String)], largest: Int, asCheckedOut: Bool = false) async throws -> [Data?] {
        var found = [Data?](repeating: nil, count: asked.count)
        // One question a line, so a name with a line break in it can't be asked for.
        var wanted = asked.indices.filter { !asked[$0].object.contains("\n") && !asked[$0].path.contains("\n") }
        guard !wanted.isEmpty else { return found }
        func question(_ lines: [String]) -> Data { Data(lines.map { $0 + "\n" }.joined().utf8) }
        let known = try await ask(["cat-file", "--batch-check", "--buffer"], input: question(wanted.map { asked[$0].object })).text.components(separatedBy: "\n")
        var ids: [Int: String] = [:]
        for (index, line) in zip(wanted, known) {
            let words = line.split(separator: " ")
            if words.count == 3, words[1] == "blob", let size = Int(words[2]), size <= largest { ids[index] = String(words[0]) }
        }
        wanted.removeAll { ids[$0] == nil }
        guard !wanted.isEmpty else { return found }
        // Git gives the stored size even when it converts the content, so a line of its own marks where each one starts.
        let mark = "mason-" + UUID().uuidString, next = Data(("\n" + mark + "\n").utf8)
        let questions = wanted.map { (index: Int) -> String in asCheckedOut ? "\(ids[index]!) \(asked[index].path)" : ids[index]! }, filtering: [String] = asCheckedOut ? ["--filters"] : []
        let said = try await run(["cat-file", "--buffer", "--batch=" + mark] + filtering, input: question(questions))
        let output = Data("\n".utf8) + said.output
        guard said.code == 0, output.starts(with: next) else { return found }
        var start = next.count
        for (order, index) in wanted.enumerated() {
            let end = order + 1 < wanted.count ? output.range(of: next, in: start..<output.count)?.lowerBound : output.count - 1
            guard let end, end >= start else { return [Data?](repeating: nil, count: asked.count) }
            found[index] = output.subdata(in: start..<end)
            start = end + next.count
        }
        return found
    }

    /// What a commit or a tree holds under a name.
    struct Held: Equatable {
        let mode: String, id: String
        /// A file with content of its own: no link and no submodule.
        var isPlain: Bool { mode.hasPrefix("100") }
    }

    /// A file that is not the same in two trees, with what each of them holds; nil where there is none.
    struct Changed {
        let path: String
        let began: Held?, ended: Held?
        var isPlain: Bool { began?.isPlain != false && ended?.isPlain != false }
    }

    func changed(from began: String, to ended: String) async throws -> [Changed] {
        // ":100644 100755 ID ID M", then the name.
        let said = try await names(["diff-tree", "-r", "-z", "--raw", "--no-renames", began, ended])
        return stride(from: 0, to: said.count - 1, by: 2).compactMap { (at: Int) -> Changed? in
            let words = said[at].dropFirst().split(separator: " ").map(String.init)
            guard words.count == 5 else { return nil }
            func held(_ mode: String, _ id: String) -> Held? { mode == "000000" ? nil : Held(mode: mode, id: id) }
            return Changed(path: said[at + 1], began: held(words[0], words[2]), ended: held(words[1], words[3]))
        }
    }

    /// Whether a file is still what a commit holds under its name. Git compares them by the rules it stored the file by: the
    /// folder may keep its line endings another way. Whether the file may be run is another matter.
    func isStill(_ held: Held, at path: String) async throws -> Bool {
        let index = FileManager.default.temporaryDirectory.appendingPathComponent("mason-index-" + UUID().uuidString).path
        defer { for file in [index, index + ".lock"] { try? FileManager.default.removeItem(atPath: file) } }
        let said = try await run(["-c", "core.fileMode=false", "update-index", "--add", "--cacheinfo", held.mode + "," + held.id + "," + path, "--refresh"], index: index)
        return said.code == 0
    }

    /// These files as the last commit has them, with the line endings of the folder; one that it does not have is left out. A
    /// Git LFS file is its pointer there.
    func atHead(_ paths: [String]) async throws -> [String: Data] {
        var found: [String: Data] = [:]
        let kept = try await contents(paths.map { ("HEAD:" + $0, $0) }, largest: Snapshot.maxFileBytes, asCheckedOut: true)
        for (path, content) in zip(paths, kept) { found[path] = content }
        return found
    }

    // MARK: the folders of a repository

    /// The top of the checkout a folder is in: the nearest one, from that folder up, that holds a .git. Nil when there is none.
    static func top(_ folder: URL) -> URL? {
        var at = folder.path
        while true {
            let top = URL(fileURLWithPath: at), git = top.appendingPathComponent(".git")
            if kind(git) == .typeRegular || isFile(git.appendingPathComponent("HEAD")) { return top }
            guard at.count > 1 else { return nil }
            at = (at as NSString).deletingLastPathComponent
        }
    }
    /// The way from there to this folder, as Git begins names with it: "apps/web/", or "" at the top.
    func prefix() async throws -> String {
        OwnGit.top(root)?.path == root.path ? "" : String(try await ask(["rev-parse", "--show-prefix"]).text.dropLast())
    }

    /// The checkout's own Git folder. A linked worktree's .git is a file that names it.
    var folder: URL {
        let top = OwnGit.top(root) ?? root, git = top.appendingPathComponent(".git")
        guard let link = try? String(contentsOf: git, encoding: .utf8), link.hasPrefix("gitdir:") else { return git }
        return OwnGit.place(String(link.dropFirst("gitdir:".count)), from: top)
    }
    private static func place(_ written: String, from folder: URL) -> URL {
        let path = written.trimmingCharacters(in: .whitespacesAndNewlines)
        return (path.hasPrefix("/") ? URL(fileURLWithPath: path) : folder.appendingPathComponent(path)).standardizedFileURL
    }

    /// Where Git LFS keeps an original in this repository. The file is there only when it was downloaded or added here.
    func original(_ pointer: LfsPointer) -> URL {
        var shared = folder
        // A linked worktree's own folder names the one that all worktrees share.
        if let common = try? String(contentsOf: shared.appendingPathComponent("commondir"), encoding: .utf8) {
            shared = OwnGit.place(common, from: shared)
        }
        return ["lfs", "objects", String(pointer.hash.prefix(2)), String(pointer.hash.dropFirst(2).prefix(2)), pointer.hash].reduce(shared) { $0.appendingPathComponent($1) }
    }

    /// A new worktree is checked out with the filters off, so its Git LFS files are the pointers that the repository holds.
    /// The ones whose original is on this computer get it, from the store that all worktrees of a repository share.
    func fillPointers() async throws {
        guard programs.contains("filter.lfs") else { return }
        for path in try await names(["ls-files", "-z", "--", ":(attr:filter=lfs)"], options: ["--no-literal-pathspecs"]) {
            let file = root.appendingPathComponent(path)
            let size = ((try? FileManager.default.attributesOfItem(atPath: file.path))?[.size] as? NSNumber)?.intValue
            guard OwnGit.isRegular(file), let size, size <= 1024, let written = try? Data(contentsOf: file), let pointer = LfsPointer(written),
                  let content = try? Data(contentsOf: original(pointer), options: .mappedIfSafe) else { continue }
            try? content.write(to: file)
        }
    }

    /// Whether a merge, rebase, cherry-pick or revert was begun and not finished: the next commit would conclude it.
    var isMidMerge: Bool {
        ["MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-merge", "rebase-apply"].contains { FileManager.default.fileExists(atPath: folder.appendingPathComponent($0).path) }
    }

    /// Whether another Git program is changing what is staged, after two seconds at most for it to end.
    func isBusy() async throws -> Bool {
        let lock = folder.appendingPathComponent("index.lock").path
        for _ in 0..<20 where FileManager.default.fileExists(atPath: lock) { try await Task.sleep(nanoseconds: 100_000_000) }
        return FileManager.default.fileExists(atPath: lock)
    }
}
