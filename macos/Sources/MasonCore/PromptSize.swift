import Foundation

/// How large the next prompt will be, so that shortening starts when it reaches three quarters of the loaded context
/// (docs/design/review-fixes.md §9). The server counted the last prompt, with its tool definitions and pictures; what came
/// after it is estimated from its length. When a server does not count, all of it is.
enum PromptSize {
    /// About how many characters a token stands for, in prose and code.
    static let perToken = 4
    /// About what a picture takes. How much it is depends on the model.
    static let picture = 1_000

    /// `dense` reckons with the most tokens that code, figures and lists usually take for their length.
    static func tokens<S: Sequence>(_ messages: S, dense: Bool = false) -> Int where S.Element == ChatMessage {
        var sum = 0
        for message in messages {
            var letters = message.content.utf8.count + (message.reasoning?.utf8.count ?? 0)
            for call in message.toolCalls ?? [] { letters += call.name.utf8.count + call.arguments.utf8.count }
            sum += dense ? letters * 2 / 5 : letters / perToken
            if let images = message.images { sum += images.count * picture }
        }
        return sum
    }

    /// About what the next prompt of a session takes: the server's last count and what came after it. Without a count, as
    /// after a summary, everything that is sent is estimated, the tools too. How far the last count reached stays known then.
    /// When it is not, no server counts here and puts the estimate right, so it is taken at three characters a token.
    static func next(_ session: Session, tools: [ToolSpec] = []) -> Int {
        let count = session.messages.count
        if let counted = session.promptTokens {
            var from = count
            if let known = session.countedMessages { from = known }
            // A session an earlier version saved does not say how far the count reached: it was made before the last answer.
            else if let answer = session.messages.lastIndex(where: { $0.role == "assistant" }) { from = answer }
            if from <= count { return counted + tokens(session.messages[from...]) }
        }
        let all = tokens(session.messages) + toolTokens(tools)
        let counts = session.promptTokens != nil || session.countedMessages != nil
        return counts ? all : all * 4 / 3
    }

    /// Takes in what the server counted for the prompt it just answered. When it did not count, an older count says nothing.
    static func count(_ tokens: Int?, _ session: inout Session) {
        session.promptTokens = tokens
        session.countedMessages = tokens == nil ? nil : session.messages.count
    }

    /// About what the tool definitions take.
    static func toolTokens(_ tools: [ToolSpec]) -> Int {
        var letters = 0
        for tool in tools {
            letters += tool.name.utf8.count + tool.description.utf8.count
            if let parameters = try? JSONSerialization.data(withJSONObject: tool.parameters) { letters += parameters.count }
        }
        return letters / perToken
    }

    /// What the next prompt takes while a session is being shortened. The last count tells how many tokens this session
    /// takes for its length.
    struct Measure {
        private let rate: Double, tools: Int, since: Int

        init(_ session: Session, tools: [ToolSpec]) {
            let count = session.messages.count
            var counted = count, takes = 0
            if let tokens = session.promptTokens { counted = min(session.countedMessages ?? count, count); takes = tokens }
            // Without a count all of it is what `next` takes it for.
            else { takes = PromptSize.next(session, tools: tools) }
            self.tools = PromptSize.toolTokens(tools)
            let guess = max(1, PromptSize.tokens(session.messages[..<counted]) + self.tools)
            rate = Double(takes) / Double(guess)
            since = count - counted
        }

        /// What came after the count is reckoned as dense, so that the prompt fits.
        func next(_ messages: [ChatMessage]) -> Int {
            let newer = messages.suffix(since)
            let most = Double(PromptSize.tokens(newer, dense: true))
            return Int(older(messages) + max(Double(PromptSize.tokens(newer)) * rate, most))
        }
        /// The same with what came after the count reckoned like the rest: for what the model must not miss as long as it may
        /// fit. The server turns the prompt down when it does not, and says what it takes.
        func usual(_ messages: [ChatMessage]) -> Int {
            Int(older(messages) + Double(PromptSize.tokens(messages.suffix(since))) * rate)
        }
        private func older(_ messages: [ChatMessage]) -> Double {
            Double(PromptSize.tokens(messages.dropLast(since)) + tools) * rate
        }
    }

    // MARK: a server that turned a prompt down

    /// What a server said when a prompt was larger than its context, as far as it named the sizes.
    struct Refusal: Equatable { var prompt: Int?; var window: Int? }

    /// Reads such an answer; nil for any other error. llama.cpp names both sizes, most others say them in words.
    static func refusal(_ error: Error) -> Refusal? {
        guard let error = error as? MasonError else { return nil }
        // Most servers answer with an error of HTTP; some start the reply and say it there.
        if let status = error.httpStatus {
            if status < 400 || status == 429 { return nil }
        } else if !error.description.hasPrefix(ServerWords.start) { return nil }
        let answer = error.answer ?? error.description, said = answer.lowercased()
        guard ["context", "maximum model length", "maximum allowed length", "max_seq_len"].contains(where: said.contains) else { return nil }
        guard ["exceed", "maximum", "overflow", "too long", "too large", "longer than", "greater than", "length of only"].contains(where: said.contains) else { return nil }
        var refusal = Refusal()
        if let object = (try? JSONSerialization.jsonObject(with: Data(answer.utf8))) as? [String: Any] {
            var fields = object
            if let inner = object["error"] as? [String: Any] { fields = inner }
            refusal.prompt = (fields["n_prompt_tokens"] as? NSNumber)?.intValue
            if let prompt = refusal.prompt, prompt < 1 { refusal.prompt = nil }
            refusal.window = (fields["n_ctx"] as? NSNumber)?.intValue
        }
        let sized = #"(context (size|length|window)|model length|allowed length|max_seq_len)[^0-9]{0,40}[0-9][0-9,]*"#
        if refusal.window == nil, let named = said.range(of: sized, options: .regularExpression) {
            refusal.window = Int(said[named].filter(\.isNumber))
        }
        if let window = refusal.window, window < 256 { refusal.window = nil }
        // The prompt is the largest number of tokens it names beside the context's.
        if refusal.prompt == nil, let window = refusal.window, let sizes = try? NSRegularExpression(pattern: "([0-9][0-9,]*) (input |prompt )?tokens") {
            for size in sizes.matches(in: said, range: NSRange(said.startIndex..., in: said)) {
                guard let named = Range(size.range(at: 1), in: said), let tokens = Int(said[named].filter(\.isNumber)) else { continue }
                if tokens > max(window, refusal.prompt ?? 0) { refusal.prompt = tokens }
            }
        }
        return refusal
    }

    /// Takes in what a refusal says: the size of the context and of the prompt that did not fit it. Without the server's
    /// numbers the context is taken to hold what it last took, or half of what it refused.
    static func learn(_ refusal: Refusal, _ session: inout Session, window: Int?, tools: [ToolSpec] = []) -> Int {
        let asked = refusal.prompt ?? next(session, tools: tools)
        var known = max(1, asked / 2)
        if let named = refusal.window ?? window { known = named }
        else if let took = session.promptTokens { known = max(known, took) }
        session.contextWindow = known
        session.promptTokens = max(asked, known)
        session.countedMessages = session.messages.count
        return known
    }
}
