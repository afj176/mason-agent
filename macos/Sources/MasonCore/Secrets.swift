import Foundation

/// Hides passwords, keys and tokens in text that leaves this computer (docs/design/review-fixes.md §12): the value of a
/// key that names a secret, however it is written, private keys, passwords in addresses, and the shapes of well-known
/// tokens. The key and everything around the value stay. The text is read once from start to end, so a long session takes
/// no longer than its length. Windows CodeSecrets.cs and Linux core/secrets.cpp follow the same rules, and
/// shared/tests/sanitized-export.json checks all three.
public enum Secrets {
    public static let hidden = "<redacted>"

    public static func hide(_ text: String) -> String {
        var text = text
        return text.withUTF8 { bytes in
            var scanner = SecretScanner(bytes)
            guard let made = scanner.run() else { return String(decoding: bytes, as: UTF8.self) }
            return String(decoding: made, as: UTF8.self)
        }
    }

    /// Whether a field of this name holds a secret, for text whose fields are already apart.
    public static func named(_ name: String) -> Bool {
        var name = name
        return name.withUTF8 { bytes in
            guard bytes.count <= SecretScanner.longestKey else { return false }
            let kind = SecretScanner(bytes).kind(0, bytes.count)
            return kind == .secret || kind == .header
        }
    }

    /// The same with its value: DB_PASS and key may hold something else as well.
    public static func named(_ name: String, _ value: String) -> Bool {
        if named(name) { return true }
        var name = name, value = value
        let kind = name.withUTF8 { $0.count <= SecretScanner.longestKey ? SecretScanner($0).kind(0, $0.count) : .nothing }
        return kind != .nothing && value.withUTF8 { !$0.isEmpty && SecretScanner($0).isSecret(kind, 0, $0.count) }
    }

    /// {"name": "API_KEY", "value": "…"}: whether a field says that the value beside it is a secret.
    public static func namesSecret(_ field: String, _ text: String) -> Bool {
        var field = field, text = text
        return field.withUTF8 { SecretScanner($0).naming(0, $0.count) } && text.withUTF8 { SecretScanner($0).said(0, $0.count) } != .nothing
    }

    public static func isValue(_ field: String) -> Bool {
        var field = field
        return field.withUTF8 { SecretScanner($0).called(0, $0.count, "value") }
    }
}

/// One pass over a text's bytes.
struct SecretScanner {
    /// Longest name read as a key; anything longer is data.
    static let longestKey = 128
    /// Most backslashes before one quote: text quoted inside text, five times over.
    static let mostSlashes = 32
    /// Longest value read for a key that may name no secret at all.
    static let longestGuess = 256
    /// How far the end of a text in three quotes is looked for.
    static let longestBlock = 1 << 16

    /// What a key's name says about its value.
    enum Names {
        case nothing
        /// password, client_secret, API_KEY, accessToken…
        case secret
        /// Authorization and Cookie: the value is the rest of the line.
        case header
        /// pwd is a password in a connection string and a folder in a shell.
        case folder
        /// DB_PASS is a password and tests_pass a number.
        case count
        /// A key or token of some kind: only a value that looks random is a secret.
        case maybe
        /// A field called value: the field beside it says what it holds.
        case beside
    }

    /// A program with an option for a password that has another meaning everywhere else.
    enum Programs {
        case other, curl, sshpass, mysql
        /// The word mysql where it need not be the program, until an option says who logs in.
        case maybeMysql
    }

    /// A quote as it is written: " alone, \" inside a JSON text, \\\" inside one in another, or \u0022.
    struct Mark {
        var sign: UInt8
        var slashes: Int
        var code: Bool
        var length: Int { slashes + (code ? 5 : 1) }
        var text: [UInt8] { Array(repeating: SecretScanner.slash, count: slashes) + tail }
        /// The mark without its backslashes.
        var tail: [UInt8] { code ? (sign == SecretScanner.double ? SecretScanner.doubleCode : SecretScanner.singleCode) : [sign] }
    }

    struct Found { var from: Int; var to: Int; var with: [UInt8] }

    static let slash = UInt8(ascii: "\\"), double = UInt8(ascii: "\""), single = UInt8(ascii: "'"), back = UInt8(ascii: "`")
    static let space = UInt8(ascii: " "), tab = UInt8(ascii: "\t"), newline = UInt8(ascii: "\n"), carriage = UInt8(ascii: "\r")
    static let doubleCode = Array("u0022".utf8), singleCode = Array("u0027".utf8)
    static let hidden = Array(Secrets.hidden.utf8)
    static let begin = Array("-----BEGIN ".utf8), end = Array("-----END".utf8), rule = Array("-----".utf8), privateKey = Array("PRIVATE KEY".utf8)
    static let address = Array("://".utf8), scope = Array("::".utf8)
    static let secretWords = ["password", "passwd", "passphrase", "secret", "apikey", "accesskey", "privatekey", "accountkey", "authkey",
                              "signingkey", "encryptionkey", "masterkey", "subscriptionkey", "sharedkey", "servicekey"].map { Array($0.utf8) }
    static let maybeWords = ["key", "token", "auth", "credential"].map { Array($0.utf8) }
    static let noSecrets = ["null", "true", "false", "none", "nil", "undefined"].map { Array($0.utf8) }
    static let schemes = ["bearer", "basic", "token"].map { Array($0.utf8) }
    static let bearer = Array("bearer".utf8), login = Array("-u".utf8), loginLong = Array("--user".utf8)
    static let tokenEnd = Array("token".utf8), authorizationEnd = Array("authorization".utf8), cookieEnd = Array("cookie".utf8)
    static let folderEnd = Array("pwd".utf8), oldFolderEnd = Array("oldpwd".utf8), passEnd = Array("pass".utf8)
    static let sk = Array("sk-".utf8), gh = Array("gh".utf8), pat = Array("github_pat_".utf8), hf = Array("hf_".utf8), xox = Array("xox".utf8), akia = Array("akia".utf8)
    static let google = Array("AIza".utf8), webToken = Array("eyJ".utf8), asia = Array("ASIA".utf8)
    static let gitlab = Array("glpat-".utf8), npm = Array("npm_".utf8), slackApp = Array("xapp-".utf8), stripe = Array("sk_live_".utf8), stripeLimited = Array("rk_live_".utf8)
    /// The colon of Chinese and Japanese texts.
    static let wideColon = Array("\u{FF1A}".utf8)

    let text: UnsafeBufferPointer<UInt8>
    let count: Int

    init(_ text: UnsafeBufferPointer<UInt8>) { self.text = text; count = text.count }

    /// The text with every secret hidden; nil when it holds none.
    mutating func run() -> [UInt8]? {
        var made: [UInt8] = [], copied = 0, i = 0, changed = false
        func replace(_ from: Int, _ to: Int, _ with: [UInt8]) {
            if !changed { made.reserveCapacity(count); changed = true }
            made.append(contentsOf: text[copied..<from])
            made.append(contentsOf: with)
            copied = to
        }
        // Values that are known before the search gets to them, the nearest last.
        var ahead: [Found] = [], answered = -1, listed = 0, program = Programs.other
        while i < count {
            if let next = ahead.last, i >= next.from {
                ahead.removeLast()
                if i < next.to { replace(i, next.to, next.with); i = next.to }
                continue
            }
            let c = text[i]
            if c == UInt8(ascii: "-"), at(i, Self.begin) {
                let (from, to) = privateKeyLines(i)
                if to > from { replace(from, to, Self.hidden) }
                i = max(to, i + Self.begin.count)
                continue
            }
            if c == UInt8(ascii: ":"), i > 0, at(i, Self.address), letterOrDigit(text[i - 1]) {
                let (from, to) = addressPassword(i + 3)
                if to > from { replace(from, to, Self.hidden) }
                i = max(to, i + 3)
                continue
            }
            if !nameByte(c) {
                if isOne(c, of: "|;&") || c == Self.newline && !at(i - 1, "\\") && !at(i - 2, "\\\r") || c == Self.slash && lineBreak(i) != nil { program = .other }
                i += 1
                continue
            }
            var start = i
            while i < count, nameByte(text[i]) { i += 1 }
            while let (from, length) = token(start, i) {
                replace(from, from + length, Self.hidden)
                start = from + length
            }
            if i == start || i - start > Self.longestKey { continue }
            var found = option(start, i, &program)
            if found == nil { found = value(start, i) }
            if found == nil { found = pair(start, i, &ahead, &answered) }
            if let found {
                replace(found.from, found.to, found.with)
                i = found.to
            } else if start >= listed {
                // A list is read once, not again for a name inside it.
                listed = list(start, i, &ahead)
            }
        }
        guard changed else { return nil }
        made.append(contentsOf: text[copied..<count])
        return made
    }

    // MARK: letters

    @inline(__always) func digit(_ c: UInt8) -> Bool { c >= 48 && c <= 57 }
    @inline(__always) func small(_ c: UInt8) -> Bool { c >= 97 && c <= 122 }
    @inline(__always) func capital(_ c: UInt8) -> Bool { c >= 65 && c <= 90 }
    @inline(__always) func letter(_ c: UInt8) -> Bool { small(c) || capital(c) }
    @inline(__always) func letterOrDigit(_ c: UInt8) -> Bool { small(c) || digit(c) || capital(c) }
    @inline(__always) func nameByte(_ c: UInt8) -> Bool { letterOrDigit(c) || c == 95 || c == 45 || c == 46 }
    @inline(__always) func blank(_ c: UInt8) -> Bool { c == Self.space || c == Self.tab }
    @inline(__always) func white(_ c: UInt8) -> Bool { c == Self.space || (c >= 9 && c <= 13) }
    @inline(__always) func lower(_ c: UInt8) -> UInt8 { capital(c) ? c + 32 : c }
    @inline(__always) func isOne(_ c: UInt8, of marks: StaticString) -> Bool {
        marks.withUTF8Buffer { list in for mark in list where mark == c { return true }; return false }
    }

    func at(_ position: Int, _ word: [UInt8]) -> Bool {
        guard position >= 0, position + word.count <= count else { return false }
        for index in 0..<word.count where text[position + index] != word[index] { return false }
        return true
    }

    func at(_ position: Int, _ word: StaticString) -> Bool {
        word.withUTF8Buffer { word in
            guard position >= 0, position + word.count <= count else { return false }
            for index in 0..<word.count where text[position + index] != word[index] { return false }
            return true
        }
    }

    func word(_ from: Int, _ to: Int, _ word: StaticString) -> Bool {
        word.withUTF8Buffer { word in
            guard to - from == word.count, from >= 0, to <= count else { return false }
            for index in 0..<word.count where lower(text[from + index]) != word[index] { return false }
            return true
        }
    }

    /// Whether the text from `from` to `to` is this word, in small letters or capitals.
    func word(_ from: Int, _ to: Int, _ word: [UInt8]) -> Bool {
        guard to - from == word.count, from >= 0, to <= count else { return false }
        for index in 0..<word.count where lower(text[from + index]) != word[index] { return false }
        return true
    }

    // MARK: keys and tokens that are known by their shape

    /// The lines between BEGIN and END of a private key. A key cut off before its END is hidden as far as it goes.
    func privateKeyLines(_ position: Int) -> (Int, Int) {
        guard at(position, Self.begin) else { return (position, position) }
        let label = position + Self.begin.count
        guard let end = find(Self.rule, from: label, to: min(count, label + 48)), find(Self.privateKey, from: label, to: end) != nil else { return (position, position) }
        let from = end + 5
        if let next = find(Self.rule, from: from, to: count), at(next, Self.end) { return (from, next) }
        var to = from
        while to < count, letterOrDigit(text[to]) || isOne(text[to], of: "+/=\\:,") || white(text[to]) { to += 1 }
        return (from, to)
    }

    /// Where a private key ends as the value of something, with the line that closes it.
    func keyEnd(_ position: Int) -> Int {
        let (from, to) = privateKeyLines(position)
        guard to > from else { return position }
        let close = at(to, Self.end) ? find(Self.rule, from: to + Self.end.count, to: min(count, to + Self.end.count + 48)) : nil
        return close.map { $0 + Self.rule.count } ?? to
    }

    func find(_ word: [UInt8], from: Int, to: Int) -> Int? {
        var i = from
        while i + word.count <= to {
            if text[i] == word[0], at(i, word) { return i }
            i += 1
        }
        return nil
    }

    /// The password in scheme://user:password@host, or a key in the user's place.
    func addressPassword(_ position: Int) -> (Int, Int) {
        var colon = -1, sign = -1, i = position
        while i < count, !white(text[i]), !isOne(text[i], of: "/\\\"'`<>") {
            if text[i] == UInt8(ascii: ":"), colon < 0 { colon = i } else if text[i] == UInt8(ascii: "@") { sign = i }
            i += 1
        }
        if sign >= 0, keyAsUser(position, colon >= 0 && colon < sign ? colon : sign) { return (position, sign) }
        return colon >= 0 && sign > colon + 1 ? (colon + 1, sign) : (position, position)
    }

    func keyAsUser(_ from: Int, _ to: Int) -> Bool { to - from >= 16 && (looksMadeUp(from, to) || token(from, to) != nil) }

    /// A token known by its shape, at the start of a word or after a mark inside it.
    func token(_ start: Int, _ end: Int) -> (Int, Int)? {
        guard end - start > 10 else { return nil }
        let escaped = escape(start, end)
        var i = start
        while i + 10 < end {
            if i == start || !letterOrDigit(text[i - 1]) || i == start + escaped {
                let c = lower(text[i])
                var length = 0
                if isOne(c, of: "sgxahnr") {
                    length = shape(i, end)
                } else if c == UInt8(ascii: "e"), i == start || !isOne(text[i - 1], of: "-_") {  // e
                    // A web token's parts may hold - and _ themselves, so one starts a word or follows a dot.
                    length = webTokenLength(i, end)
                }
                if length > 0 { return (i, length) }
            }
            i += 1
        }
        return nil
    }

    func shape(_ position: Int, _ end: Int) -> Int {
        func run(_ from: Int, least: Int, dash: Bool, underscore: Bool) -> Int {
            var to = from
            while to < end, letterOrDigit(text[to]) || dash && text[to] == 45 || underscore && text[to] == 95 { to += 1 }
            return to - from >= least ? to - position : 0
        }
        func starts(_ prefix: [UInt8]) -> Bool { position + prefix.count <= end && word(position, position + prefix.count, prefix) }
        if starts(Self.sk) { return run(position + 3, least: 16, dash: true, underscore: true) }
        if starts(Self.stripe) || starts(Self.stripeLimited) { return run(position + 8, least: 16, dash: false, underscore: false) }
        if starts(Self.gh), position + 4 < end, text[position + 3] == 95, isOne(lower(text[position + 2]), of: "pousr") { return run(position + 4, least: 20, dash: false, underscore: false) }
        if starts(Self.pat) { return run(position + 11, least: 20, dash: false, underscore: true) }
        if starts(Self.gitlab) { return run(position + 6, least: 20, dash: true, underscore: true) }
        if starts(Self.hf) { return run(position + 3, least: 20, dash: false, underscore: false) }
        if starts(Self.npm) { return run(position + 4, least: 20, dash: false, underscore: false) }
        if starts(Self.xox), position + 5 < end, text[position + 4] == 45, isOne(lower(text[position + 3]), of: "abpr") { return run(position + 5, least: 10, dash: true, underscore: false) }
        // xapp-1-… is a token, xapp-symbolic-icons a package.
        if starts(Self.slackApp), position + 7 < end, digit(text[position + 5]), text[position + 6] == 45 { return run(position + 7, least: 10, dash: true, underscore: false) }
        if starts(Self.akia) { return run(position + 4, least: 16, dash: false, underscore: false) }
        // The words that start with Asia are not written in capitals with digits between them.
        if at(position, Self.asia) {
            let length = run(position + 4, least: 16, dash: false, underscore: false), id = text[position..<position + length]
            return !id.contains(where: small) && id.contains(where: digit) ? length : 0
        }
        if at(position, Self.google) { return run(position + 4, least: 35, dash: true, underscore: true) }
        return 0
    }

    /// header.payload.signature: the first two are JSON, which starts with eyJ in this writing.
    func webTokenLength(_ position: Int, _ end: Int) -> Int {
        var to = position, part = 1
        while true {
            if part < 3, !at(to, Self.webToken) { return 0 }
            while to < end, letterOrDigit(text[to]) || isOne(text[to], of: "-_") { to += 1 }
            if part == 3 || to >= end || text[to] != UInt8(ascii: ".") { return part > 1 ? to - position : 0 }
            to += 1; part += 1
        }
    }

    /// How many letters at the start of a word belong to an escape before it: the n of \n, the u0022 of \u0022, the 20 of %20.
    func escape(_ start: Int, _ end: Int) -> Int {
        guard start > 0 else { return 0 }
        if text[start - 1] == Self.slash {
            if isOne(text[start], of: "nrt") { return 1 }
            if text[start] == UInt8(ascii: "u"), end - start >= 5 { return 5 }
        }
        return text[start - 1] == UInt8(ascii: "%") && end - start >= 2 ? 2 : 0
    }

    // MARK: keys with a value

    func kind(_ start: Int, _ end: Int) -> Names {
        // DB_PASS2 and DB_PASS_2 say what DB_PASS says.
        var end = end
        while end > start, !letter(text[end - 1]) { end -= 1 }
        var name: [UInt8] = []
        name.reserveCapacity(end - start)
        for i in start..<end where letterOrDigit(text[i]) { name.append(lower(text[i])) }
        guard name.count >= 3 else { return .nothing }
        func holds(_ word: [UInt8]) -> Bool {
            guard name.count >= word.count else { return false }
            for i in 0...(name.count - word.count) where name[i] == word[0] {
                var same = true
                for index in 1..<word.count where name[i + index] != word[index] { same = false; break }
                if same { return true }
            }
            return false
        }
        func ends(_ word: [UInt8]) -> Bool { name.count >= word.count && Array(name.suffix(word.count)) == word }
        for word in Self.secretWords where holds(word) { return .secret }
        if ends(Self.tokenEnd) { return .secret }
        if ends(Self.authorizationEnd) || ends(Self.cookieEnd) { return .header }
        if ends(Self.folderEnd), !ends(Self.oldFolderEnd) { return .folder }
        if ends(Self.passEnd), end - start > 4, !letterOrDigit(text[end - 5]) || capital(text[end - 4]) && small(text[end - 5]) { return .count }
        for word in Self.maybeWords where holds(word) { return .maybe }
        return .nothing
    }

    /// The value written for the key between `start` and `end`, when the key names a secret and has one: name=value,
    /// name: value, "name": "value", --name value, set("name", "value"), <name>value</name>. `given` says what the value holds
    /// when another field does so.
    func value(_ start: Int, _ end: Int, given: Names = .nothing) -> Found? {
        func asked() -> Names { given != .nothing ? given : self.kind(start, end) }
        if let after = marked(end) { return apart(start, end, after, after: UInt8(ascii: ":")) }
        var position = end
        let keyMark = quote(position, value: false)
        if let keyMark {
            position += keyMark.length
            if position < count, text[position] == UInt8(ascii: "]") { position += 1 }
        }
        let blanks = position
        while position < count, blank(text[position]) { position += 1 }
        let spaced = position > blanks
        var separated = false, listed = false, line = false
        guard position < count else { return nil }
        let c = text[position], option = text[start] == UInt8(ascii: "-")
        // Bearer TOKEN says what it is without a key.
        if spaced, keyMark == nil, word(start + escape(start, end), end, Self.bearer) {
            var stop = position, digits = false
            while stop < count, letterOrDigit(text[stop]) || isOne(text[stop], of: "._~+/=-") { if digit(text[stop]) { digits = true }; stop += 1 }
            return digits && stop - position >= 16 ? Found(from: position, to: stop, with: Self.hidden) : nil
        }
        let wide = at(position, Self.wideColon), missing = at(position, "||=") || at(position, "??=")
        if isOne(c, of: ":=") || wide || missing || isOne(c, of: "?+") && at(position + 1, "=") {
            if at(position, Self.scope) || at(position, Self.address) { return nil }
            line = c == UInt8(ascii: ":") || wide || spaced
            if missing { position += 3 }
            var marks = missing ? 3 : 0
            while marks < 3, position < count {
                if at(position, Self.wideColon) { position += Self.wideColon.count } else if isOne(text[position], of: ":=>?+") { position += 1 } else { break }
                marks += 1
            }
            separated = true
        } else if keyMark == nil, let held = element(start, end, given) {
            return held
        } else if let literal = fallback(position), let mark = quote(literal, value: true) {
            // process.env.API_KEY || "…", getenv("API_KEY") ?? "…"
            let (from, to) = quoted(literal, mark)
            return likely(asked(), from, to) ? Found(from: from, to: to, with: Self.hidden) : nil
        } else if keyMark != nil, c == UInt8(ascii: ","), option || before(start) == UInt8(ascii: "(") {
            position += 1; listed = true
        } else if !spaced || keyMark != nil {
            return nil
        } else if !option || c == UInt8(ascii: "-") {
            // | API_KEY | … |, the API key is …, the API key is: …
            var next: Int? = c == UInt8(ascii: "|") ? position + 1 : word(position, position + 2, "is") ? position + 2 : nil
            if let colon = next, colon > position + 1, at(colon, ":") { next = behind(colon + 1) } else if let place = next, place >= count || !blank(text[place]) { next = nil }
            if let next { return apart(start, end, next, after: c) }
            return following(start, end, position)
        }
        var value = position
        while value < count, blank(text[value]) { value += 1 }
        guard value < count else { return nil }
        // A curl login: -u name:password.
        if word(start, end, Self.login) || word(start, end, Self.loginLong) { return loginPassword(value) }
        let kind = asked()
        guard kind != .nothing else { return nil }
        // A command that goes on in the next line.
        if text[value] == Self.slash, let more = nextLine(value + 1, 0) {
            value = more
            while value < count, blank(text[value]) { value += 1 }
            if value >= count || isOne(text[value], of: "-\n\r") { return nil }
        }
        // A long value may stand on the line below its key.
        if isOne(text[value], of: "\n\r\\") {
            let (under, slashes) = below(value)
            // Inside a quoted text a quote with fewer backslashes than the line breaks ends that text.
            if let under, let next = quote(under, value: true), next.sign != Self.double || next.slashes >= slashes {
                value = under
            } else {
                if let under, let (from, to) = alone(start, under, slashes), likely(kind, from, to) || kind == .secret && inner(start, from, to, slashes) { return Found(from: from, to: to, with: Self.hidden) }
                if text[value] != Self.slash { return nil }
            }
        }
        if separated, isOne(text[value], of: "|>!"), let (from, to) = block(start, value, kind) { return to > 0 ? Found(from: from, to: to, with: Self.hidden) : nil }
        // b"…", @"…", $"…": the letters belong to the text after them.
        var prefix = value
        while prefix < count, prefix - value < 2, letter(text[prefix]) || isOne(text[prefix], of: "@$") { prefix += 1 }
        if prefix > value, quote(prefix, value: true) != nil { value = prefix }
        if let mark = quote(value, value: true) {
            var (from, to) = quoted(value, mark)
            // A private key goes on below the line its quote opens in.
            if let key = find(Self.begin, from: from, to: to) { to = max(to, keyEnd(key)) }
            if kind == .maybe { (from, to) = oneWord((from, to)) }
            return to > from && isSecret(kind, from, to) ? Found(from: from, to: to, with: Self.hidden) : nil
        }
        if listed || !separated && kind != .secret { return nil }
        if isOne(text[value], of: "{[(<"), !at(value, Self.hidden) { return nil }
        // "Use --token to sign in": a short word after an option is a sentence going on.
        if !separated, shortWord(value) { return nil }
        return unquoted(start, value, kind, keyMark, line)
    }

    /// What a field called name or key says: API_KEY and Auth:ClientSecret name a secret, a text of several words names nothing.
    func said(_ from: Int, _ to: Int) -> Names {
        guard to - from <= Self.longestKey else { return .nothing }
        var word = to
        while word > from, nameByte(text[word - 1]) { word -= 1 }
        return (from..<word).contains { white(text[$0]) } ? .nothing : kind(word, to)
    }

    /// {"name": "API_KEY", "value": "…"}, <add key="Password" value="…"/>: a value whose name is what the field beside it says,
    /// in either order. A value that comes after its name goes to `ahead`.
    func pair(_ start: Int, _ end: Int, _ ahead: inout [Found], _ answered: inout Int) -> Found? {
        if called(start, end, "value") {
            guard start != answered, let found = value(start, end, given: .beside), let (name, nameEnd) = field(found.to, value: false), let position = valueStart(name, nameEnd) else { return nil }
            let (from, to) = given(position), says = said(from, to)
            return says != .nothing && isSecret(says, found.from, found.to) ? found : nil
        }
        guard naming(start, end), let position = valueStart(start, end) else { return nil }
        let (from, to) = given(position), kind = said(from, to)
        if let (next, nextEnd) = field(to, value: true) {
            answered = next
            if kind != .nothing, let found = value(next, nextEnd, given: kind) { keep(found, &ahead) }
        } else if inTag(start), let (first, last) = inside(to), at(last, "</"), likely(kind, first, last) {
            // <string name="api_key">…</string>
            keep(Found(from: first, to: last, with: Self.hidden), &ahead)
        }
        return nil
    }

    func keep(_ found: Found, _ ahead: inout [Found]) {
        var place = ahead.count
        while place > 0, ahead[place - 1].from < found.from { place -= 1 }
        ahead.insert(found, at: place)
    }

    /// Whether a name is this word or ends with it as a part of its own: value, ParameterValue, env.value.
    func called(_ start: Int, _ end: Int, _ word: StaticString) -> Bool {
        let part = end - word.withUTF8Buffer { $0.count }
        guard part >= start, self.word(part, end, word) else { return false }
        return part == start || part == start + escape(start, end) || !letterOrDigit(text[part - 1]) || capital(text[part]) && !capital(text[part - 1])
    }

    /// Whether a field's text is what another one is called.
    func naming(_ start: Int, _ end: Int) -> Bool { called(start, end, "name") || called(start, end, "key") }

    /// The field called value, or else the one that names it, that comes next in the same object or element.
    func field(_ position: Int, value: Bool) -> (Int, Int)? {
        var depth = 0, i = position
        while i < count, i - position < Self.longestGuess {
            let c = text[i]
            if isOne(c, of: "{[") { depth += 1 }
            if isOne(c, of: "}]") { depth -= 1 }
            if depth < 0 || c == UInt8(ascii: "<") && at(i + 1, "/") || c == UInt8(ascii: "/") && at(i + 1, ">") { return nil }
            // In code a value has nothing to do with a name some lines below it.
            if !value, isOne(c, of: ";()") { return nil }
            if !nameByte(c) { i += 1; continue }
            let start = i
            while i < count, nameByte(text[i]) { i += 1 }
            // A dash starts the next entry of a list.
            if c == UInt8(ascii: "-"), i - start == 1, lineStart(start) { return nil }
            if depth > 0 || valueStart(start, i) == nil { continue }
            let holds = called(start, i, "value")
            if holds || naming(start, i) { return holds == value ? (start, i) : nil }
        }
        return nil
    }

    /// Where the value of a key starts: after name=, name: or "name": and after <name>; nil when it has none.
    func valueStart(_ start: Int, _ end: Int) -> Int? {
        var position = end
        if let mark = quote(position, value: false) { position += mark.length } else if start > 0, text[start - 1] == UInt8(ascii: "<"), at(position, ">") { return position + 1 }
        while position < count, blank(text[position]) { position += 1 }
        guard position < count, isOne(text[position], of: ":="), !at(position, Self.scope), !at(position, Self.address) else { return nil }
        let first = position
        while position < count, position - first < Self.longestKey, isOne(text[position], of: ":=>") || blank(text[position]) { position += 1 }
        return position
    }

    /// The value that starts here: what the quotes hold, or the text up to the next mark. It is empty when another word follows.
    func given(_ position: Int) -> (Int, Int) {
        if let mark = quote(position, value: true) { return quoted(position, mark) }
        var to = position
        while to < count, to - position <= Self.longestKey, nameByte(text[to]) || isOne(text[to], of: ":/") { to += 1 }
        var next = to
        while next < count, blank(text[next]) { next += 1 }
        return (position, next > to && next < count && nameByte(text[next]) ? position : to)
    }

    /// "tokens": ["…", "…"], or one below the other after dashes: the texts of a list that can be what its key names. Returns how
    /// far the list was read.
    func list(_ start: Int, _ end: Int, _ ahead: inout [Found]) -> Int {
        guard let position = valueStart(start, end), position < count, isOne(text[position], of: "[\n\r\\") else { return 0 }
        let kind = kind(start, end), dashes = text[position] != UInt8(ascii: "[")
        guard kind != .nothing else { return 0 }
        var items: [Found] = [], i = dashes ? below(position).0 ?? 0 : position + 1, read = i
        while i > 0, i < count {
            if dashes {
                guard text[i] == UInt8(ascii: "-"), i + 1 < count, blank(text[i + 1]) else { break }
                i += 1
            }
            i = past(i)
            var from = i, to = i, next = i
            if let mark = quote(i, value: true) {
                (from, to) = quoted(i, mark)
                next = closed(to, mark)
            } else {
                while to < count, !white(text[to]), !isOne(text[to], of: ",][{\\\"'") { to += 1 }
                next = to
            }
            read = next
            if likely(kind, from, to) { items.append(Found(from: from, to: to, with: Self.hidden)) }
            if dashes { i = below(next).0 ?? 0; continue }
            i = past(next)
            guard next != from, i < count, text[i] == UInt8(ascii: ",") else { break }
            i += 1
        }
        for item in items.reversed() { keep(item, &ahead) }
        return read
    }

    /// The text of an element named for a secret: <password>…</password>, also with a prefix or attributes.
    func element(_ start: Int, _ end: Int, _ given: Names) -> Found? {
        var open = start
        if open > 0, text[open - 1] == UInt8(ascii: ":") {
            repeat { open -= 1 } while open > 0 && start - open <= Self.longestKey && nameByte(text[open - 1])
        }
        guard open > 0, text[open - 1] == UInt8(ascii: "<"), end < count, text[end] == UInt8(ascii: ">") || white(text[end]), let (from, to) = inside(end) else { return nil }
        let found = Found(from: from, to: to, with: Self.hidden), kind = given != .nothing ? given : self.kind(start, end)
        if given == .nothing, kind == .secret, open == start, text[end] == UInt8(ascii: ">") { return found }
        // With more in it than a name it may be a comparison or a type in code: a tag has one of the same name that closes it.
        guard kind != .nothing, at(to, "</"), to + 2 + end - open <= count, (0..<end - open).allSatisfy({ text[to + 2 + $0] == text[open + $0] }) else { return nil }
        return (given == .nothing ? isSecret(kind, from, to) : likely(kind, from, to)) ? found : nil
    }

    func inTag(_ position: Int) -> Bool {
        var i = position
        while i > 0, position - i < Self.longestGuess {
            if isOne(text[i - 1], of: "<>") { return text[i - 1] == UInt8(ascii: "<") }
            i -= 1
        }
        return false
    }

    /// The text after the tag that ends behind `position`, up to the next one.
    func inside(_ position: Int) -> (Int, Int)? {
        var close = position
        while close < count, close - position < Self.longestGuess, !isOne(text[close], of: "<>") { close += 1 }
        guard close < count, text[close] == UInt8(ascii: ">"), text[close - 1] != UInt8(ascii: "/") else { return nil }
        var to = close + 1
        while to < count, text[to] != UInt8(ascii: "<") { to += 1 }
        return to < count && to > close + 1 ? (close + 1, to) : nil
    }

    /// NAME || "…", NAME ?? "…", NAME or "…": where the text starts that is used when there is no NAME; nil without one.
    func fallback(_ position: Int) -> Int? {
        var i = position
        while i < count, i - position < 80, white(text[i]) || isOne(text[i], of: ")]") { i += 1 }
        guard i < count, isOne(text[i], of: "|?o"), at(i, "||") || at(i, "??") || at(i, "?:") || at(i, "or ") else { return nil }
        i += 2
        while i < count, i - position < 80, white(text[i]) { i += 1 }
        return quote(i, value: true) != nil ? i : nil
    }

    /// **Password:** …, **Password**: …, `API_KEY`: …: where the value of a name in bold or in a code span starts; nil for any
    /// other name.
    func marked(_ end: Int) -> Int? {
        var position = end
        while position < count, isOne(text[position], of: "*`") { position += 1 }
        guard position < count else { return nil }
        let colon = isOne(text[position], of: ":=") ? 1 : at(position, Self.wideColon) ? Self.wideColon.count : 0
        guard colon > 0, let after = behind(position + colon), after > end + colon else { return nil }
        return after
    }

    /// Past the end of bold letters behind a colon, when a space or a line break follows; nil otherwise.
    func behind(_ position: Int) -> Int? {
        let position = at(position, "**") ? position + 2 : position
        return position < count && (blank(text[position]) || isOne(text[position], of: "\n\r") || lineBreak(position) != nil) ? position : nil
    }

    /// A value in a text for people, where other words may follow the name as well: **Password:** …, | API_KEY | … |, the API key
    /// is …
    func apart(_ start: Int, _ end: Int, _ position: Int, after: UInt8) -> Found? {
        var position = position
        while position < count, blank(text[position]) { position += 1 }
        let kind = kind(start, end)
        guard position < count, kind != .nothing else { return nil }
        let (under, slashes) = after != UInt8(ascii: "|") && isOne(text[position], of: "\n\r\\") ? below(position) : (nil, 0)
        if let under { position = under }
        // One word behind the colon is the value, as it is for a name without marks around it.
        func fits(_ from: Int, _ to: Int) -> Bool {
            after == UInt8(ascii: ":") && under == nil ? to > from && !(from..<to).contains { blank(text[$0]) } && isSecret(kind, from, to) : likely(kind, from, to)
        }
        if let mark = quote(position, value: true) {
            let (from, to) = oneWord(quoted(position, mark))
            return fits(from, to) ? Found(from: from, to: to, with: Self.hidden) : nil
        }
        if let (from, to) = alone(start, position, slashes), fits(from, to) { return Found(from: from, to: to, with: Self.hidden) }
        guard under == nil, let found = following(start, end, position) else { return nil }
        var next = found.to
        while next < count, blank(text[next]) { next += 1 }
        let beyond = next < count ? text[next] : Self.newline
        // A value fills its cell of the table, and it is no key that has a value itself.
        return (after == UInt8(ascii: "|") ? isOne(beyond, of: "|\n\r\\\"") : !isOne(beyond, of: "=:")) ? found : nil
    }

    /// The one word in a code block, whose first line may name a language; any other text as it is.
    func oneWord(_ held: (Int, Int)) -> (Int, Int) {
        var first = held.0
        while first < held.1, letterOrDigit(text[first]) { first += 1 }
        guard let word = below(first).0 else { return held }
        var to = word
        while to < held.1, !white(text[to]), lineBreak(to) == nil { to += 1 }
        return to > word && past(to) >= held.1 ? (word, to) : held
    }

    /// The word that stands alone on the line that starts here.
    func alone(_ start: Int, _ position: Int, _ slashes: Int) -> (Int, Int)? {
        var position = position
        // A diff or a mail puts the same mark in front of both lines.
        if isOne(text[position], of: "+->#"), let (_, first) = column(start, slashes), first == text[position] {
            repeat { position += 1 } while position < count && blank(text[position])
        }
        var to = position
        while to < count, !white(text[to]), quote(to, value: true) == nil, lineBreak(to) == nil { to += 1 }
        var rest = to
        while rest < count, blank(text[rest]) { rest += 1 }
        if rest >= count || isOne(text[rest], of: "\n\r") || rest > to && text[rest] == UInt8(ascii: "#") || lineBreak(rest) != nil { return (position, to) }
        guard rest == to, let close = quote(to, value: true) else { return nil }
        return to + close.length >= count || !letterOrDigit(text[to + close.length]) ? (position, to) : nil
    }

    /// Whether a word is the value of a YAML key in the line above it: the key starts its line, the word stands further in than the
    /// key, and it is neither a key nor code.
    func inner(_ start: Int, _ from: Int, _ to: Int, _ slashes: Int) -> Bool {
        var i = from
        while i > 0, blank(text[i - 1]) { i -= 1 }
        guard let (column, _) = column(start, slashes), from - i > column, to > from, !isOne(text[from], of: "#-*&"), !isOne(text[to - 1], of: ":,;") else { return false }
        var letters = 0
        for index in from..<to {
            if isOne(text[index], of: "(){}[]<>|\\") { return false }
            if text[index] < 128 { letters += 1 }
        }
        return letters >= 6
    }

    /// Where the text goes on when it does so in a line below, nil when it goes on in this line, and how many backslashes the line
    /// breaks have.
    func below(_ position: Int) -> (Int?, Int) {
        var slashes = 0, lower = false, i = position
        while i < count, i - position < 80 {
            if white(text[i]) { if isOne(text[i], of: "\n\r") { lower = true }; i += 1; continue }
            var mark = i
            while mark < count, mark - i < Self.mostSlashes, text[mark] == Self.slash { mark += 1 }
            guard mark > i, mark < count, isOne(text[mark], of: "nrt") else { return (lower ? i : nil, slashes) }
            if text[mark] != UInt8(ascii: "t") { lower = true; slashes = mark - i }
            i = mark + 1
        }
        return (nil, slashes)
    }

    /// Past white space and line breaks.
    func past(_ position: Int) -> Int {
        var position = position
        while position < count {
            if white(text[position]) { position += 1 } else if let next = lineBreak(position) { position = next } else { break }
        }
        return position
    }

    /// setx NAME value, login ana password value: only spaces stand between them, as between the words of a sentence, so the
    /// value has to look like one.
    func following(_ start: Int, _ end: Int, _ value: Int) -> Found? {
        var from = value, to = value
        if let mark = quote(value, value: true) { (from, to) = quoted(value, mark) } else {
            while to < count, to - value <= Self.longestGuess, !white(text[to]), !isOne(text[to], of: "\\\"'`<>&;,|") { to += 1 }
            while to > value, isOne(text[to - 1], of: ".:)]}!?") { to -= 1 }
        }
        guard looksMadeUp(from, to) else { return nil }
        let kind = kind(start, end)
        return kind == .secret || kind == .folder || kind == .count || kind == .maybe && looksRandom(from, to) ? Found(from: from, to: to, with: Self.hidden) : nil
    }

    /// One word no sentence has: small letters, capitals and digits together, or letters and digits in turn all through it.
    func looksMadeUp(_ from: Int, _ to: Int) -> Bool {
        guard to - from >= 8, to - from <= Self.longestGuess else { return false }
        var seen = (small: false, capital: false, digit: false), folders = false, last = 0, changes = 0
        for i in from..<to {
            let c = text[i], kind: Int
            if digit(c) { kind = 1; seen.digit = true } else if small(c) { kind = 2; seen.small = true } else if capital(c) { kind = 3; seen.capital = true }
            else if c == UInt8(ascii: "/") { folders = true; continue }
            else if isOne(c, of: "_-+!@#$%^*~?") || c == UInt8(ascii: "=") && (i + 1 == to || text[i + 1] == UInt8(ascii: "=")) { continue } else { return false }
            if kind != last, last != 0 { changes += 1 }
            last = kind
        }
        guard seen.digit, seen.small || seen.capital else { return false }
        return seen.small && seen.capital && (!folders || to - from >= 20) || to - from >= 16 && changes * 4 >= to - from
    }

    /// Whether a word is the secret its name asks for, at a place where another word may stand as well: below its key, in a list,
    /// in an element. It has letters and digits, or looks random, and names no secret itself.
    func likely(_ kind: Names, _ from: Int, _ to: Int) -> Bool {
        guard to - from >= 6, kind != .nothing, !isOne(text[from], of: "#-*") else { return false }
        let random = looksRandom(from, to, marks: true)
        if random || kind == .maybe { return random }
        guard isSecret(kind, from, to) else { return false }
        var digits = false
        for i in from..<to {
            let c = text[i]
            if digit(c) { digits = true } else if !letter(c), !isOne(c, of: "_-+!@#$%^*~?&"), !(c == UInt8(ascii: "=") && (i + 1 == to || text[i + 1] == UInt8(ascii: "="))) { return false }
        }
        return digits && (looksMadeUp(from, to) || said(from, to) == .nothing)
    }

    func unquoted(_ start: Int, _ value: Int, _ kind: Names, _ key: Mark?, _ line: Bool) -> Found? {
        // Authorization and Cookie take the whole line; so does "name: value" and "name = value" on a line of its own.
        let whole = kind == .header || line && lineStart(start)
        // "name: value" inside quotes ends where they do.
        let inside = key == nil && (kind == .header || start > 0 && isOne(text[start - 1], of: "\"'`") || escape(start, count) == 5)
        var to = value
        while to < count {
            let c = text[to]
            if c == Self.newline || c == Self.carriage { break }
            if c == Self.slash, let past = lineBreak(to), whole || keyFollows(past) { break }
            if !whole || inside, quote(to, value: true) != nil { break }
            if !whole, white(c) || c == UInt8(ascii: "<") && to > value || isOne(c, of: "&;,|") && keyFollows(to + 1) { break }
            to = c == UInt8(ascii: "-") ? max(keyEnd(to), to + 1) : to + 1
            if to - value > Self.longestGuess, kind != .secret, kind != .header { return nil }
        }
        // os.environ["NAME"], open("file"): the text in the call is part of the value.
        if to < count, to > value, isOne(text[to - 1], of: "(["), let mark = quote(to, value: true) { to = closed(quoted(to, mark).1, mark) }
        // Basic and Token stand before the value, not for it.
        if !whole, to < count, text[to] == Self.space, Self.schemes.contains(where: { word(value, to, $0) }) {
            to += 1
            while to < count, !white(text[to]), quote(to, value: true) == nil { to += 1 }
        }
        while to > value, isOne(text[to - 1], of: ",;)}]") || white(text[to - 1]) { to -= 1 }
        guard to > value, isSecret(kind, value, to) else { return nil }
        // A number under a quoted key is JSON: the text put in its place needs quotes of its own.
        let number = key != nil && (value..<to).allSatisfy { digit(text[$0]) || isOne(text[$0], of: ".-+eE") }
        // process.env.API_KEY || "…": what stands in for a missing value is part of it.
        if !whole, let literal = fallback(to), let mark = quote(literal, value: true) { to = closed(quoted(literal, mark).1, mark) }
        if let key, number { return Found(from: value, to: to, with: key.text + Self.hidden + key.text) }
        return Found(from: value, to: to, with: Self.hidden)
    }

    func shortWord(_ position: Int) -> Bool {
        var i = position
        while i < count, small(text[i]) { i += 1 }
        return i > position && i - position < 8 && (i == count || white(text[i]) || isOne(text[i], of: ".,"))
    }

    /// The password in name:password, or all of it when the name is an API key.
    func loginPassword(_ position: Int) -> Found? {
        let from = position + (quote(position, value: true)?.length ?? 0)
        var colon = -1, to = from, digits = true
        while to < count, !white(text[to]), quote(to, value: true) == nil {
            if text[to] == UInt8(ascii: ":"), colon < 0 { colon = to } else if colon >= 0, !digit(text[to]) { digits = false }
            to += 1
        }
        guard colon > from else { return nil }
        if keyAsUser(from, colon) { return Found(from: from, to: to, with: Self.hidden) }
        return to > colon + 1 && !digits ? Found(from: colon + 1, to: to, with: Self.hidden) : nil
    }

    /// Whether a value can be the secret its key names. Words such as null and true never are.
    func isSecret(_ kind: Names, _ from: Int, _ to: Int) -> Bool {
        for none in Self.noSecrets where word(from, to, none) { return false }
        switch kind {
        case .folder: return !(isOne(text[from], of: "/\\~.") || to - from > 1 && letter(text[from]) && text[from + 1] == UInt8(ascii: ":"))
        case .count: return (from..<to).contains { !digit(text[$0]) }
        case .maybe: return looksRandom(from, to)
        default: return true
        }
    }

    /// curl -uana:…, mysql -p…, sshpass -p …: a password that only the program tells from the value of another option.
    func option(_ start: Int, _ end: Int, _ program: inout Programs) -> Found? {
        guard text[start] == UInt8(ascii: "-") else {
            let name = start + escape(start, end)
            guard name < end, isOne(text[name], of: "cCsSmM") else { return nil }
            let stop = end - start > 4 && at(end - 4, ".exe") ? end - 4 : end
            if word(name, stop, "curl") { program = .curl } else if word(name, stop, "sshpass") { program = .sshpass }
            else if word(name, name + 5, "mysql") || word(name, name + 7, "mariadb") { program = name > start || leads(name) ? .mysql : .maybeMysql }
            return nil
        }
        // An option starts a word of its command.
        guard program != .other, end >= start + 2, start == 0 || white(text[start - 1]) || isOne(text[start - 1], of: "\"'`") else { return nil }
        let which = text[start + 1]
        var from = start + 2
        if program == .curl { return which == UInt8(ascii: "u") && from < count && !white(text[from]) ? loginPassword(from) : nil }
        if program == .maybeMysql, isOne(which, of: "uh") || word(start, end, "--user") || word(start, end, "--host") { program = .mysql }
        // In mysql -password … the option is a name of its own.
        if which != UInt8(ascii: "p") || program == .maybeMysql || kind(start, end) != .nothing && kind(from, end) == .nothing { return nil }
        if program == .sshpass { while from < count, blank(text[from]) { from += 1 } }
        var to = from
        if let mark = quote(from, value: true) { (from, to) = quoted(from, mark) } else {
            while to < count, !white(text[to]), quote(to, value: true) == nil, lineBreak(to) == nil, !isOne(text[to], of: "|;&)<>") { to += 1 }
        }
        // -p3306:3306 is a port.
        return (from..<to).contains { letter(text[$0]) } ? Found(from: from, to: to, with: Self.hidden) : nil
    }

    /// Whether a program's name is the first word of its command.
    func leads(_ name: Int) -> Bool {
        var i = name
        while i > 0, name - i < Self.longestGuess, nameByte(text[i - 1]) || isOne(text[i - 1], of: "/\\:") { i -= 1 }
        while i > 0, name - i < Self.longestGuess, blank(text[i - 1]) { i -= 1 }
        return i == 0 || isOne(text[i - 1], of: "\n\r|;&(`$#>%\"'")
    }

    /// Long, with small letters, capitals and digits mixed all through it, as a generated key is. Marks are the ones a key may
    /// have beside - and _, such as the dots between its parts.
    func looksRandom(_ from: Int, _ to: Int, marks: Bool = false) -> Bool {
        guard to - from >= 16 else { return false }
        var seen = (small: false, capital: false, digit: false), last = 0, changes = 0
        for i in from..<to {
            let c = text[i], kind: Int
            if digit(c) { kind = 1; seen.digit = true } else if small(c) { kind = 2; seen.small = true } else if capital(c) { kind = 3; seen.capital = true }
            else if isOne(c, of: "_-+=") || marks && c > Self.space && c < 127 && !isOne(c, of: "\"'`()[]{}<>") { continue } else { return false }
            if kind != last, last != 0 { changes += 1 }
            last = kind
        }
        return seen.small && seen.capital && seen.digit && changes * 3 >= to - from
    }

    // MARK: quotes, also inside text that is itself quoted

    func quote(_ position: Int, value: Bool) -> Mark? {
        guard position < count else { return nil }
        let first = text[position]
        guard first == Self.slash || first == Self.double || first == Self.single || first == Self.back else { return nil }
        var sign = position
        while sign < count, sign - position < Self.mostSlashes, text[sign] == Self.slash { sign += 1 }
        let slashes = sign - position
        guard sign < count else { return nil }
        if text[sign] == Self.double || text[sign] == Self.single || value && slashes == 0 && text[sign] == Self.back { return Mark(sign: text[sign], slashes: slashes, code: false) }
        if slashes > 0, at(sign, Self.doubleCode) { return Mark(sign: Self.double, slashes: slashes, code: true) }
        if slashes > 0, at(sign, Self.singleCode) { return Mark(sign: Self.single, slashes: slashes, code: true) }
        return nil
    }

    /// What stands between the quote at `position` and the one that closes it, or the end of the line.
    func quoted(_ position: Int, _ mark: Mark) -> (Int, Int) {
        var from = position + mark.length
        // """text""" opens with three, and may run over several lines.
        if at(from, mark.text + mark.text) {
            from += mark.length * 2
            if let close = find(mark.text + mark.text + mark.text, from: from, to: min(count, from + Self.longestBlock)) { return (from, close) }
        }
        let tail = mark.tail
        var i = from
        while i < count, text[i] != Self.newline, text[i] != Self.carriage {
            guard text[i] == Self.slash || text[i] == mark.sign else { i += 1; continue }
            var sign = i
            while sign < count, text[sign] == Self.slash { sign += 1 }
            let slashes = sign - i, closes = at(sign, tail)
            // Each level of JSON doubles the backslashes, so the count says whether this quote ends the text or is in it.
            if closes, slashes < mark.slashes || (slashes - mark.slashes) % (2 * (mark.slashes + 1)) == 0 { return (from, i + max(0, slashes - mark.slashes)) }
            i = sign + (closes ? tail.count : slashes == 0 ? 1 : 0)
        }
        return (from, i)
    }

    /// Behind the quote that closes a text, or where the text ends when none does.
    func closed(_ to: Int, _ mark: Mark) -> Int { at(to, mark.text) ? to + mark.length : to }

    /// The lines below a YAML block value (key: | or key: >), as far as they stand further in than the key. `to` is 0 when
    /// none of them can be a secret; nil when this is no block.
    func block(_ start: Int, _ position: Int, _ kind: Names) -> (from: Int, to: Int)? {
        var i = position
        // !!binary |
        if text[i] == UInt8(ascii: "!") {
            while i < count, i - position < 32, !white(text[i]) { i += 1 }
            while i < count, blank(text[i]) { i += 1 }
        }
        guard i < count, isOne(text[i], of: "|>") else { return nil }
        i += 1
        var marks = 0
        while marks < 2, i < count, digit(text[i]) || isOne(text[i], of: "-+") { i += 1; marks += 1 }
        while i < count, blank(text[i]) { i += 1 }
        if i < count, text[i] == UInt8(ascii: "#") {
            let comment = i
            while i < count, i - comment < Self.longestGuess, !isOne(text[i], of: "\n\r\\") { i += 1 }
        }
        // Inside a quoted text a line ends with \n, with more backslashes the deeper it is quoted.
        var slashes = 0
        while i + slashes < count, slashes < Self.mostSlashes, text[i + slashes] == Self.slash { slashes += 1 }
        guard var line = nextLine(i, slashes), let (column, first) = column(start, slashes) else { return nil }
        let maybe = kind == .maybe || kind == .folder
        var from = 0, to = 0
        while true {
            var inside = line
            // A diff puts a mark in front of the line.
            if inside < count, isOne(text[inside], of: "+-") || isOne(text[inside], of: ">#") && text[inside] == first { inside += 1 }
            while inside < count, blank(text[inside]) { inside += 1 }
            var stop = inside, next: Int?
            while stop < count {
                next = nextLine(stop, slashes)
                if next != nil { break }
                var run = stop
                while run < count, text[run] == Self.slash { run += 1 }
                // The quote that ends the text around it has fewer backslashes than its line breaks.
                if run < count, text[run] == Self.double, run - stop < slashes { break }
                stop = min(run + 1, count)
            }
            if stop > inside {
                if inside - line <= column { break }
                if to == 0 { from = inside }
                // Whether a key that may name no secret has one shows in the first line.
                if to == 0, maybe, !isSecret(kind, from, stop) { return (0, 0) }
                to = stop
            }
            guard let next else { break }
            line = next
        }
        return to == 0 || !maybe && !isSecret(kind, from, to) ? (0, 0) : (from, to)
    }

    /// Where the next line starts when this one ends here, at a line break or, inside a quoted text, at \n with this many
    /// backslashes; nil when it goes on.
    func nextLine(_ position: Int, _ slashes: Int) -> Int? {
        guard position < count else { return nil }
        if slashes == 0 {
            if text[position] == Self.newline { return position + 1 }
            guard text[position] == Self.carriage else { return nil }
            return position + 1 < count && text[position + 1] == Self.newline ? position + 2 : position + 1
        }
        var i = position
        while i < count, i - position <= slashes, text[i] == Self.slash { i += 1 }
        guard i - position == slashes, i < count, isOne(text[i], of: "nr") else { return nil }
        let second = i + 1 + slashes
        let pair = text[i] == UInt8(ascii: "r") && second < count && text[second] == UInt8(ascii: "n") && (i + 1..<second).allSatisfy { text[$0] == Self.slash }
        return pair ? second + 1 : i + 1
    }

    /// How far in the key stands, and what its line starts with; nil when more than marks and spaces is before it.
    func column(_ start: Int, _ slashes: Int) -> (Int, UInt8)? {
        if escape(start, count) == 1 { return (0, 0) }
        var i = start, column = 0, first: UInt8 = 0
        while i > 0, start - i < Self.longestGuess {
            let c = text[i - 1]
            if blank(c) || isOne(c, of: "-+>#?") { i -= 1; first = c; column += 1; continue }
            guard c == Self.double || c == Self.single else { break }
            var run = i - 1
            while run > 0, text[run - 1] == Self.slash { run -= 1 }
            // The quote that opens the text around it, or one around the key itself.
            if i - 1 - run < slashes { return (column, first) }
            i = run
        }
        let opens = i == 0 || text[i - 1] == Self.newline || text[i - 1] == Self.carriage || isOne(text[i - 1], of: "nr") && i > 1 && text[i - 2] == Self.slash
        return opens ? (column, first) : nil
    }

    /// Where the text goes on after a line break written as \n or \r, at any depth of quoting.
    func lineBreak(_ position: Int) -> Int? {
        var i = position
        while i < count, i - position < Self.mostSlashes, text[i] == Self.slash { i += 1 }
        return i > position && i < count && isOne(text[i], of: "nr") ? i + 1 : nil
    }

    /// The byte before a quoted key's opening quote.
    func before(_ start: Int) -> UInt8 {
        var i = start - 1
        guard i >= 0, isOne(text[i], of: "\"'") else { return 0 }
        i -= 1
        while i >= 0, text[i] == Self.slash { i -= 1 }
        return i >= 0 ? text[i] : 0
    }

    /// Whether only marks and spaces stand between the start of the line and the key.
    func lineStart(_ start: Int) -> Bool {
        if escape(start, count) == 1 { return true }
        var i = start - 1, seen = 0
        while i >= 0, seen < 40, isOne(text[i], of: " \t-+>#\"'$\\") { i -= 1; seen += 1 }
        return i < 0 || text[i] == Self.newline || text[i] == Self.carriage || isOne(text[i], of: "nr") && i > 0 && text[i - 1] == Self.slash
    }

    /// Whether another key and its value start here, so the value before it ends.
    func keyFollows(_ position: Int) -> Bool {
        var i = position
        while i < count, i - position < 4, blank(text[i]) { i += 1 }
        if let open = quote(i, value: false) { i += open.length }
        let name = i
        while i < count, i - name < 64, nameByte(text[i]) || text[i] == Self.space && i > name { i += 1 }
        if i == name { return false }
        if let close = quote(i, value: false) { i += close.length }
        while i < count, blank(text[i]) { i += 1 }
        return i < count && isOne(text[i], of: "=:")
    }
}
