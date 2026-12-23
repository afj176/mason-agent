import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// The folders the user trusts Mason to work in (docs/design/review-fixes.md §4). A project's own files can run programs
/// and steer the model, so Mason asks once per folder before it works there, as Codex and Claude Code do. The answers are
/// kept in trusted-folders.json in Mason's data folder, which the app and `mason` share. The same rules and words as
/// Windows (CodeTrust.cs) and Linux (trust.cpp).
public enum Trust {
    public static let fileName = "trusted-folders.json"
    public static let title = "Trust this folder?"
    public static let text = "Mason can edit files and run commands here, and follows the project's own instructions, workflows and hooks. Continue only if you made this project or trust where it came from."
    public static let accept = "Trust this folder", cancel = "Cancel", leave = "Leave"
    /// Said once by a run nobody was asked about, when it went on without parts of the project.
    public static let leftOut = "This folder isn't trusted yet, so its workflows, hooks and imports were left out. Open it in mason once, or add --trust."

    private struct Saved: Codable { var version: Int; var folders: [String]? }
    private static let lock = NSLock()
    /// Answers that could not be saved. They count until Mason closes.
    private static var unsaved: [(home: String, folder: String)] = []

    /// Whether the user trusts this folder: it or a folder it is in was trusted, or Mason made it for a project that is.
    public static func trusted(_ folder: String, home: URL = DataHome.url) -> Bool {
        let place = real(projectOf(folder, home: home))
        lock.lock()
        let answered = unsaved.contains { $0.home == real(home.path) && within($0.folder, place) }
        lock.unlock()
        return answered || load(home)?.contains { within($0, place) } == true
    }

    /// Keeps the user's yes. Returns a line to show when that did not go as usual, else nil.
    @discardableResult
    public static func trust(_ folder: String, home: URL = DataHome.url) -> String? {
        let place = real(projectOf(folder, home: home))
        var note: String?
        do {
            try locked(home) {
                var folders = load(home)
                if folders == nil {
                    // A list that can't be read may name folders trusted before: it is put aside, never written over (§26).
                    var kept = home.appendingPathComponent("trusted-folders.damaged.json"), number = 1
                    while FileManager.default.fileExists(atPath: kept.path) {
                        number += 1
                        kept = home.appendingPathComponent("trusted-folders.damaged-\(number).json")
                    }
                    try FileManager.default.moveItem(at: file(home), to: kept)
                    note = "Mason couldn't read its list of trusted folders and started a new one. The old list is kept as " + kept.path + "."
                    folders = []
                }
                guard let folders, !folders.contains(where: { within($0, place) }) else { return }
                try save(folders + [place], home)
            }
        } catch {
            lock.lock(); unsaved.append((real(home.path), place)); lock.unlock()
            return "Mason couldn't save that you trust this folder, so it asks again next time. " + ((error as? MasonError)?.description ?? error.localizedDescription)
        }
        return note
    }

    /// A copy Mason makes beside a project (a fork, a worktree) is trusted when the project is.
    public static func trustCopy(of project: String, _ copy: String, home: URL = DataHome.url) {
        if trusted(project, home: home) { trust(copy, home: home) }
    }

    /// A project removed from Mason is asked about again when it comes back.
    public static func forget(_ folder: String, home: URL = DataHome.url) {
        let place = real(folder), written = URL(fileURLWithPath: folder).standardizedFileURL.path
        func same(_ known: String) -> Bool { key(known) == key(place) || key(known) == key(written) }
        lock.lock(); unsaved.removeAll { $0.home == real(home.path) && same($0.folder) }; lock.unlock()
        guard load(home)?.contains(where: same) == true else { return }
        try? locked(home) {
            if let folders = load(home), folders.contains(where: same) { try save(folders.filter { !same($0) }, home) }
        }
    }

    /// The project a folder in Mason's own data folder was made for (a background run's copy), else the folder itself:
    /// the folder to ask about.
    public static func projectOf(_ folder: String, home: URL = DataHome.url) -> String {
        let place = real(folder), runs = real(home.path) + "/background-tasks"
        guard within(runs, place), place.count > runs.count + 1 else { return folder }
        // Mason's own record says where the copy came from; what is inside the copy could have been changed by a run.
        let id = String(place.dropFirst(runs.count + 1).prefix { $0 != "/" })
        guard let task = try? BackgroundTasks.task(id, home: home), let copy = task.runIn, within(real(copy), place) else { return folder }
        return task.workspace
    }

    /// Run when Mason starts, before it opens anything. The first time, the projects Mason already knows are trusted, so
    /// nobody is asked about a folder they have worked in; after that the file exists and this does nothing. `user` is the
    /// home folder.
    public static func firstStart(home: URL = DataHome.url, user: String = NSHomeDirectory()) {
        guard !FileManager.default.fileExists(atPath: file(home).path) else { return }
        // When it can't be written, Mason asks about each folder, and tries again at its next start.
        try? locked(home) {
            // The app and mason can start at the same time: the first one to get here writes the list.
            if !FileManager.default.fileExists(atPath: file(home).path) { try save(known(home, user: user), home) }
        }
    }

    /// The folders Mason already works in: its sessions' projects and its schedules'. The home folder and a drive's top
    /// folder are left out, because trusting those covers everything inside.
    private static func known(_ home: URL, user: String) -> [String] {
        var found: [String] = []
        let own = real(home.path), user = real(user)
        func add(_ folder: String) {
            guard folder.hasPrefix("/") else { return }
            let place = real(folder)
            if !within(place, user), !within(own, place), !isDrive(place), !found.contains(where: { key($0) == key(place) }) { found.append(place) }
        }
        // The index names each session's project; a session it doesn't list yet is read from its own file.
        struct Place: Decodable { var workspace: String; var project: String? }
        let sessions = home.appendingPathComponent("sessions"), decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        var listed: [String: String] = [:]
        if let data = try? Data(contentsOf: sessions.appendingPathComponent("sessions.index")) {
            for entry in (try? decoder.decode([SessionSummary].self, from: data)) ?? [] { listed[entry.id.uuidString] = entry.listedProject }
        }
        for session in (try? FileManager.default.contentsOfDirectory(at: sessions, includingPropertiesForKeys: nil)) ?? [] where session.pathExtension == "json" {
            if let project = listed[session.deletingPathExtension().lastPathComponent] { add(project); continue }
            if let data = try? Data(contentsOf: session), let place = try? decoder.decode(Place.self, from: data) { add(place.project ?? place.workspace) }
        }
        for schedule in Schedules.load(home: home) { add(schedule.workspace) }
        return found.sorted()
    }

    /// The top folder of a drive: the folder it is in belongs to another one.
    private static func isDrive(_ path: String) -> Bool {
        var folder = stat(), parent = stat()
        return stat(path, &folder) == 0 && stat(URL(fileURLWithPath: path).deletingLastPathComponent().path, &parent) == 0 && folder.st_dev != parent.st_dev
    }

    private static func file(_ home: URL) -> URL { home.appendingPathComponent(fileName) }

    /// The saved folders: none when nothing was saved yet, nil when the file is there and can't be read.
    private static func load(_ home: URL) -> [String]? {
        guard FileManager.default.fileExists(atPath: file(home).path) else { return [] }
        guard let data = try? Data(contentsOf: file(home)) else { return nil }
        // After a power cut a file can be there without its content: then there is nothing to lose.
        if data.allSatisfy({ [0, 9, 10, 13, 32].contains($0) }) { return [] }
        guard let saved = try? JSONDecoder().decode(Saved.self, from: data) else { return nil }
        return saved.folders?.filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
    }

    private static func save(_ folders: [String], _ home: URL) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        try encoder.encode(Saved(version: 1, folders: folders)).write(to: file(home), options: .atomic)
    }

    /// Runs `body` while no other Mason program changes the list. A disk without file locks goes without.
    private static func locked(_ home: URL, _ body: () throws -> Void) throws {
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        let descriptor = open(file(home).path + ".lock", O_RDWR | O_CREAT | O_CLOEXEC, 0o644)
        guard descriptor >= 0 else { throw MasonError(String(cString: strerror(errno)) + ".") }
        defer { _ = flock(descriptor, LOCK_UN); close(descriptor) }
        while flock(descriptor, LOCK_EX) != 0, errno == EINTR {}
        try body()
    }

    /// The folder with links followed; as written when it can't be opened now.
    static func real(_ folder: String) -> String { realPath(URL(fileURLWithPath: folder).standardizedFileURL.path) }

    /// A path as it is compared: macOS doesn't tell upper from lower case.
    static func key(_ path: String) -> String {
        #if os(macOS)
        return path.lowercased()
        #else
        return path
        #endif
    }

    /// True for the folder itself and everything in it.
    static func within(_ folder: String, _ path: String) -> Bool {
        let folder = key(folder), path = key(path)
        return path == folder || path.hasPrefix(folder.hasSuffix("/") ? folder : folder + "/")
    }
}
