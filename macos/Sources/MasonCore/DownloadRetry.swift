import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

// How a model download goes on after a break (docs/design/review-fixes.md §21). It never deletes what it has. "Too many
// requests" waits as long as the server says; a dropped connection is tried again after 1, 2, 4, 8 and 16 seconds, and the
// count starts over when bytes arrive. After that it stops, and Retry goes on from the same place.

/// What broke a download off, when asking again can help.
enum DownloadBreak: Equatable {
    /// The bytes stopped coming, or nobody could be reached.
    case lost
    /// Hugging Face's answer says nothing about the file: it didn't come in time, the server has trouble, or an address it
    /// gave has run out.
    case silent
    /// Hugging Face asked to wait, and for how long when it said so.
    case busy(TimeInterval?)

    /// An answer that isn't the file. Nil when it is about the file or the person's access, so asking again won't help.
    /// `stored`: it came from the host that keeps the files, not from Hugging Face itself.
    init?(_ response: HTTPURLResponse, stored: Bool) {
        let status = response.statusCode, wait = DownloadRetry.asked(response)
        if status == 429 || (status == 503 && wait != nil) { self = .busy(wait); return }
        // A refusal by the host that keeps the files is about the address, which runs out; Hugging Face gives a new one.
        guard status >= 500 || status == 408 || ((status == 401 || status == 403) && stored) else { return nil }
        self = .silent
    }

    var what: String {
        switch self {
        case .lost: return "Connection lost."
        case .silent: return "Hugging Face didn’t answer."
        case .busy: return "Hugging Face asked Mason to wait."
        }
    }
}

struct DownloadRetry {
    static let waits = [1, 2, 4, 8, 16]
    static let full = "The disk is full. Free some space, then retry."
    static let changed = "The file changed on Hugging Face. Starting over."
    static let notContinued = "Hugging Face sent the file from the beginning. Starting over."
    static let tooOften = "The file had to start over too often. Retry when the connection is steady."
    static let unusable = "The download folder can't be used right now. Check that it is still there and that you may write to it, then retry."

    private var tries = 0

    /// Bytes arrived, so the connection works.
    mutating func arrived() { tries = 0 }

    /// How many seconds to wait before asking again. Nil when only the person can help.
    mutating func next(_ why: DownloadBreak) -> Int? {
        var named: TimeInterval?
        if case .busy(let wait) = why { named = wait }
        // A server that names a time is waited for however often it does; the series is the least that is waited.
        if named == nil, tries >= DownloadRetry.waits.count { return nil }
        let wait = DownloadRetry.waits[min(tries, DownloadRetry.waits.count - 1)]
        tries += 1
        return max(wait, Int(named ?? 0))
    }

    /// "Connection lost. Trying again in 8 seconds."
    static func line(_ why: DownloadBreak, _ seconds: Int) -> String { why.what + " Trying again " + (seconds > 0 ? "in " + time(seconds) : "now") + "." }

    /// What a download says that stopped after its last try.
    static func kept(_ why: DownloadBreak) -> String { why.what + " What is here so far is kept." }

    /// Mason has no place for a Hugging Face account on this computer, so the page is where the terms are and the file comes from.
    static func refused(_ repository: String) -> String {
        "Access required. Accept the terms at https://huggingface.co/\(repository) and download the file there, then add its folder to Mason."
    }

    private static func time(_ seconds: Int) -> String {
        let (count, unit) = seconds < 120 ? (seconds, "second") : seconds < 7200 ? ((seconds + 59) / 60, "minute") : ((seconds + 3599) / 3600, "hour")
        return "\(count) \(unit)" + (count == 1 ? "" : "s")
    }

    /// How long an answer asks to wait: Retry-After in seconds or as a date, by the server's own clock, else when Hugging
    /// Face's RateLimit header says the count starts again ("resolvers";r=0;t=120).
    static func asked(_ response: HTTPURLResponse) -> TimeInterval? {
        func header(_ name: String) -> String? { response.value(forHTTPHeaderField: name)?.trimmingCharacters(in: .whitespaces) }
        var wait: TimeInterval?
        if let after = header("Retry-After") {
            wait = Int(after).map(TimeInterval.init) ?? date(after).map { $0.timeIntervalSince(header("Date").flatMap(date) ?? Date()) }
        }
        if wait == nil, let limits = header("RateLimit"), let reset = limits.range(of: #";\s*t=\d{1,6}"#, options: .regularExpression) {
            wait = Int(limits[reset].filter(\.isNumber)).map(TimeInterval.init)
        }
        return wait.map { min(max($0.rounded(.up), 1), 86_400) }
    }

    private static func date(_ text: String) -> Date? {
        let reader = DateFormatter()
        reader.locale = Locale(identifier: "en_US_POSIX"); reader.timeZone = TimeZone(identifier: "GMT"); reader.dateFormat = "EEE, dd MMM yyyy HH:mm:ss zzz"
        return reader.date(from: text)
    }

    // MARK: this Mac's disk

    /// The disk, or this person's share of it, has no room left.
    static func isFull(_ error: Error) -> Bool {
        let error = error as NSError
        if error.domain == NSPOSIXErrorDomain { return error.code == Int(ENOSPC) || error.code == Int(EDQUOT) }
        if error.domain == NSCocoaErrorDomain, error.code == CocoaError.Code.fileWriteOutOfSpace.rawValue { return true }
        return (error.userInfo[NSUnderlyingErrorKey] as? Error).map(isFull) ?? false
    }

    /// A full disk has no room for Mason's own small files either, such as a conversation. The last bit of the file that
    /// filled it makes some; it is fetched again with the rest.
    static func makeRoom(_ file: URL) {
        guard let handle = try? FileHandle(forUpdating: file) else { return }
        defer { try? handle.close() }
        guard let size = try? handle.seekToEnd() else { return }
        try? handle.truncate(atOffset: size > 262_144 ? size - 262_144 : 0)
    }

    /// Work on the disk: what goes wrong there is said in plain words.
    static func onDisk<T>(_ work: () throws -> T) throws -> T {
        do { return try work() }
        catch let error as MasonError { throw error }
        catch { throw MasonError(isFull(error) ? full : unusable) }
    }
}

/// The sentence under a download that says why nothing arrives. It goes when bytes arrive; the one about starting over stays
/// long enough to be read.
final class DownloadNote: @unchecked Sendable {
    private let lock = NSLock()
    private let tell: (String?) -> Void
    private var until: Date?
    init(_ tell: @escaping (String?) -> Void) { self.tell = tell }

    func say(_ text: String, stays: Bool = false) {
        lock.lock(); until = stays ? Date().addingTimeInterval(10) : .distantPast; lock.unlock()
        tell(text)
    }
    func arrived() { clear { $0 <= Date() } }
    /// The file is here, or the download stopped.
    func end() { clear { _ in true } }

    private func clear(_ over: (Date) -> Bool) {
        lock.lock(); let gone = until.map(over) ?? false; if gone { until = nil }; lock.unlock()
        if gone { tell(nil) }
    }
}

/// How far a download is, how fast it goes and what it says, for the line that shows it. The speed is that of the connection
/// there is now: a wait starts the measure again.
public final class DownloadMeter: @unchecked Sendable {
    private let lock = NSLock()
    private var bytes: Int64, from: Int64, since = Date(), said: String?, all: Int64

    /// `received`: what was here already, which doesn't count toward the speed.
    public init(received: Int64, total: Int64 = 0) { bytes = received; from = received; all = total }

    /// `total` is given where it can grow: an update finds that a file which was to stay is damaged.
    public func moved(to now: Int64, of total: Int64? = nil) {
        lock.lock(); defer { lock.unlock() }
        if now < bytes { from = now; since = Date() }
        bytes = now; all = total ?? all
    }
    public var total: Int64 { lock.lock(); defer { lock.unlock() }; return all }
    /// Nil when bytes arrive again.
    public func say(_ note: String?) {
        lock.lock(); defer { lock.unlock() }
        said = note; from = bytes; since = Date()
    }
    public var received: Int64 { lock.lock(); defer { lock.unlock() }; return bytes }
    public var note: String? { lock.lock(); defer { lock.unlock() }; return said }
    public var bytesPerSecond: Double? {
        lock.lock(); defer { lock.unlock() }
        let seconds = Date().timeIntervalSince(since)
        return seconds > 1 && bytes > from ? Double(bytes - from) / seconds : nil
    }
}
