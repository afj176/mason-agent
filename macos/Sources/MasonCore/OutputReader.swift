import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// Reads what a program prints as it arrives, in order, on a thread of its own. A program can leave another one running
/// that holds its output open, so once the program has ended the rest of the output is waited for only a moment
/// (docs/design/review-fixes.md §25).
final class OutputReader: @unchecked Sendable {
    private let lock = NSLock()
    private var until: Date?
    private let ended = AsyncSignal()

    /// Starts reading; call it once the program runs.
    init(_ pipe: Pipe, onData: @escaping @Sendable (Data) -> Void) {
        Thread.detachNewThread { [self] in
            let handle = pipe.fileHandleForReading
            var bytes = [UInt8](repeating: 0, count: 65536)
            while !over {
                var ready = pollfd(fd: handle.fileDescriptor, events: Int16(POLLIN), revents: 0)
                let waiting = poll(&ready, 1, 50)
                if waiting == 0 || (waiting < 0 && errno == EINTR) { continue }
                let count = waiting < 0 ? -1 : read(handle.fileDescriptor, &bytes, bytes.count)
                if count > 0 { onData(Data(bytes[0..<count])) } else if count == 0 || errno != EINTR { break }
            }
            try? handle.close()
            ended.fire()
        }
    }

    private var over: Bool { lock.lock(); defer { lock.unlock() }; return until.map { Date() >= $0 } ?? false }
    private func end(at date: Date) { lock.lock(); defer { lock.unlock() }; until = date }

    /// Returns when the output has ended, or `seconds` from now with what came until then.
    func finish(within seconds: TimeInterval) async {
        end(at: Date().addingTimeInterval(seconds))
        await ended.wait()
    }
}
