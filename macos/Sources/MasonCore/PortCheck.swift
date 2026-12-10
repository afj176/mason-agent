import Foundation
#if canImport(Darwin)
import Darwin
#elseif canImport(Glibc)
import Glibc
#endif

/// Whether anything listens on a port of this computer, asked with a plain TCP connect before any HTTP probe
/// (harness-speed.md §9): a closed port answers at once, so finding running models costs milliseconds.
public enum PortCheck {
    /// True when a TCP connection to 127.0.0.1:`port` is accepted within `timeout` seconds.
    public static func listening(_ port: Int, timeout: TimeInterval = 0.2) -> Bool {
        guard port > 0, port < 65536 else { return false }
        #if canImport(Darwin)
        let descriptor = socket(AF_INET, SOCK_STREAM, 0)
        #else
        let descriptor = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #endif
        guard descriptor >= 0 else { return true }  // Cannot tell: let the HTTP probe decide.
        defer { close(descriptor) }
        let flags = fcntl(descriptor, F_GETFL, 0)
        _ = fcntl(descriptor, F_SETFL, flags | O_NONBLOCK)
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = in_port_t(UInt16(port).bigEndian)
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let started = withUnsafePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { connect(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        if started == 0 { return true }
        guard errno == EINPROGRESS else { return false }
        var poller = pollfd(fd: descriptor, events: Int16(POLLOUT), revents: 0)
        guard poll(&poller, 1, Int32(timeout * 1000)) > 0 else { return false }
        var failure: Int32 = 0
        var length = socklen_t(MemoryLayout<Int32>.size)
        guard getsockopt(descriptor, SOL_SOCKET, SO_ERROR, &failure, &length) == 0 else { return false }
        return failure == 0
    }

    /// The port of a local endpoint URL, when it names this computer; nil for anything else.
    public static func localPort(_ url: String) -> Int? {
        guard let parts = URLComponents(string: url), let host = parts.host?.lowercased(), ["127.0.0.1", "localhost", "::1", "[::1]"].contains(host) else { return nil }
        return parts.port ?? (parts.scheme == "https" ? 443 : 80)
    }

    /// False only when the URL is on this computer over IPv4 and nothing listens on its port.
    public static func mayAnswer(_ url: String) -> Bool {
        guard let port = localPort(url), let host = URLComponents(string: url)?.host, host == "127.0.0.1" || host.lowercased() == "localhost" else { return true }
        return listening(port)
    }
}
