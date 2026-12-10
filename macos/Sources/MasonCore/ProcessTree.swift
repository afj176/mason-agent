import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// Every process a command started, followed while it runs (docs/design/sandbox.md §8). A process that called
/// setsid or left its process group is still a descendant when it starts, so it is recorded then and killed at the
/// end with the rest, even after its parent has gone. Each process is kept with its start time, so a process id the
/// system has since given to another program is never killed.
final class ProcessTree: @unchecked Sendable {
    private let lock = NSLock()
    private var known: [pid_t: UInt64] = [:]
    private var watching = true
    let root: pid_t

    init(root: pid_t, every interval: TimeInterval = 0.1) {
        self.root = root
        if let started = ProcessTree.identity(root) { known[root] = started }
        Thread.detachNewThread { [self] in
            while locked({ watching }) {
                scan()
                // Once the command itself has ended, what it left behind ends too, so nothing holds its output open.
                if !ProcessTree.running(root) { killAll(); break }
                Thread.sleep(forTimeInterval: interval)
            }
        }
    }

    private func locked<T>(_ body: () -> T) -> T { lock.lock(); defer { lock.unlock() }; return body() }

    /// The processes recorded so far.
    var recorded: [pid_t] { locked { Array(known.keys) } }

    /// Records the children of every process already known, and theirs.
    func scan() {
        var queue = locked { Array(known.keys) }
        var found: [pid_t: UInt64] = [:]
        var seen = Set(queue)
        while let parent = queue.popLast() {
            for child in ProcessTree.children(of: parent) where !seen.contains(child) {
                seen.insert(child)
                guard let started = ProcessTree.identity(child) else { continue }
                found[child] = started
                queue.append(child)
            }
        }
        locked { for (pid, started) in found where known[pid] == nil { known[pid] = started } }
    }

    /// Stops watching and kills every recorded process that is still the one recorded.
    func killAll() {
        scan()
        let all = locked { watching = false; return known }
        for (pid, started) in all where pid > 1 && pid != getpid() && pid != root && ProcessTree.identity(pid) == started { kill(pid, SIGKILL) }
    }

    // MARK: the system's process table

    /// When a process started, as a number that differs for a reused process id; nil when it is gone.
    static func identity(_ pid: pid_t) -> UInt64? {
        #if os(macOS)
        var info = proc_bsdinfo()
        let size = Int32(MemoryLayout<proc_bsdinfo>.size)
        guard proc_pidinfo(pid, PROC_PIDTBSDINFO, 0, &info, size) == size else { return nil }
        return UInt64(info.pbi_start_tvsec) &* 1_000_000 &+ UInt64(info.pbi_start_tvusec)
        #else
        guard let fields = stat(pid), fields.count > 19 else { return nil }
        return UInt64(fields[19])
        #endif
    }

    /// Whether a process is still running: there, and not a zombie waiting to be reaped.
    static func running(_ pid: pid_t) -> Bool {
        #if os(macOS)
        var info = proc_bsdinfo()
        let size = Int32(MemoryLayout<proc_bsdinfo>.size)
        guard proc_pidinfo(pid, PROC_PIDTBSDINFO, 0, &info, size) == size else { return false }
        return info.pbi_status != 5 // SZOMB
        #else
        guard let state = stat(pid)?.first else { return false }
        return state != "Z" && state != "X"
        #endif
    }

    /// The direct children of a process.
    static func children(of parent: pid_t) -> [pid_t] {
        #if os(macOS)
        var buffer = [pid_t](repeating: 0, count: 256)
        let bytes = buffer.withUnsafeMutableBytes { proc_listpids(UInt32(PROC_PPID_ONLY), UInt32(parent), $0.baseAddress, Int32($0.count)) }
        guard bytes > 0 else { return [] }
        return Array(buffer.prefix(Int(bytes) / MemoryLayout<pid_t>.size)).filter { $0 > 0 }
        #else
        guard let entries = try? FileManager.default.contentsOfDirectory(atPath: "/proc") else { return [] }
        return entries.compactMap { pid_t($0) }.filter { pid in
            guard let fields = stat(pid), fields.count > 1 else { return false }
            return pid_t(fields[1]) == parent
        }
        #endif
    }

    #if !os(macOS)
    /// The fields of /proc/PID/stat after the program's name: state, parent, group, session, … start time at 19.
    static func stat(_ pid: pid_t) -> [String]? {
        guard let text = try? String(contentsOfFile: "/proc/\(pid)/stat", encoding: .utf8), let close = text.lastIndex(of: ")") else { return nil }
        return text[text.index(after: close)...].split(separator: " ").map(String.init)
    }
    #endif
}
