import Foundation

/// A Mac hands a program its arguments and its environment spelled like old Mac file names: "ü" arrives as a "u" with its dots
/// after it, and the letters of Korean and Japanese come apart the same way. A command would then write, or look for, another
/// text than was meant, and a password would be a wrong one (docs/design/review-fixes.md §25). Such a start goes by way of
/// /bin/bash, which gets it all in plain ASCII, puts it together again and becomes the program, so the process stays the one
/// that was started.
enum ExactArguments {
    static let shell = "/bin/bash"
    /// What could hang on this shell from outside stays out of it (-p), such as a file named by BASH_ENV. It gets the number of
    /// changed variables, their names, and the program with its arguments. A value stays in the environment, where other
    /// users don't see it: it may be a password.
    private static let options = ["-p", "-c", #"""
        mason=(); for mason_each do printf -v mason_each %b "$mason_each"; mason+=("${mason_each#.}"); done
        for ((mason_at = mason[0]; mason_at > 0; mason_at--)); do
          mason_each=${mason[mason_at]}; printf -v mason_text %b "${!mason_each}"; export "$mason_each=${mason_text#.}"
        done
        exec "${mason[@]:mason[0]+1}"
        """#, "mason-start"]

    /// Whether a text would arrive as another one.
    static func isChanged(_ text: String) -> Bool {
        !text.utf8.allSatisfy { $0 < 128 } && !text.decomposedStringWithCanonicalMapping.utf8.elementsEqual(text.utf8)
    }

    /// The shell's own arguments and environment for this start.
    static func throughShell(_ program: String, _ arguments: [String], environment: [String: String]) -> (arguments: [String], environment: [String: String]) {
        let changed = environment.filter { isChanged($0.value) && $0.key.range(of: "^[A-Za-z_][A-Za-z0-9_]*$", options: .regularExpression) != nil }
        return (options + ([String(changed.count)] + changed.keys + [program] + arguments).map(plain), environment.merging(changed.mapValues(plain)) { $1 })
    }

    /// Every byte beyond ASCII as a number, and a dot in front, so that none is empty.
    private static func plain(_ text: String) -> String {
        var written = [UInt8(ascii: ".")]
        for byte in text.utf8 {
            if byte == UInt8(ascii: "\\") { written += [byte, byte] }
            else if byte < 128 { written.append(byte) }
            else { written += Array("\\0\(String(byte, radix: 8))".utf8) }
        }
        return String(decoding: written, as: UTF8.self)
    }
}

extension Process {
    /// What to start, with exactly these arguments and this environment.
    func prepare(_ program: String, _ arguments: [String], environment: [String: String]) {
        executableURL = URL(fileURLWithPath: program); self.arguments = arguments; self.environment = environment
        #if canImport(Darwin)
        // One that can't be started fails as any other does.
        guard arguments.contains(where: ExactArguments.isChanged) || environment.values.contains(where: ExactArguments.isChanged),
              FileManager.default.isExecutableFile(atPath: program) else { return }
        throughShell(program, arguments, environment: environment)
        #endif
    }

    func throughShell(_ program: String, _ arguments: [String], environment: [String: String]) {
        executableURL = URL(fileURLWithPath: ExactArguments.shell)
        (self.arguments, self.environment) = ExactArguments.throughShell(program, arguments, environment: environment)
    }
}
