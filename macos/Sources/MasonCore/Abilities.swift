import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

// What a model can take, from what it or its server declares, and how it has done here, from Mason's own record of
// real runs. No list of model names decides either. The same words, keys and file shapes as Windows and Linux.

/// What a model declares it accepts. A declaration says what it takes, not how well it does it.
public struct DeclaredAbilities: Codable, Equatable {
    public var vision: Bool?
    public var audio: Bool?
    public var video: Bool?
    public var toolCalls: Bool?
    /// True when the chat template has a reasoning switch; the levels are only listed when llama.cpp reports them.
    public var reasoning: Bool?
    /// The reasoning levels the chat template takes, as the server lists them.
    public var reasoningLevels: [String]?
    /// The context the model was trained for.
    public var contextTrain: Int?
    public var parameters: Int64?
    public var architecture: String?
    /// Who declared it: "llama.cpp", "Ollama", "LM Studio", or "file" for a GGUF header read before the model started.
    public var source: String
    /// True when image input comes from a companion vision file in the model's folder.
    public var companion: Bool?
    /// True when the file couldn't be read, which is not the same as a file that says nothing.
    public var unreadable: Bool?
    /// From the Hugging Face card saved when Mason downloaded the model.
    public var cardTask: String?
    public var cardTags: [String]?
    /// The model's repository (org/name) and file name, so card tags that only repeat them are left out.
    public var repository: String?
    public var modelName: String?
    public init(source: String) { self.source = source }

    /// Whether the model thinks before it answers; nil when nothing says.
    public var thinks: Bool? {
        // llama.cpp sends an empty list for a model that thinks but has no levels to choose from (Gemma 4), so only a list
        // with something in it is an answer.
        if let reasoningLevels, !reasoningLevels.isEmpty { return reasoningLevels.contains { !["none", "off"].contains($0.lowercased()) } }
        return reasoning
    }
}

/// One group of ability chips with the words saying where they come from.
public struct AbilityGroup: Equatable {
    public var source: String
    public var chips: [String]
    public init(source: String, chips: [String]) { self.source = source; self.chips = chips }
}

public enum ModelAbilities {
    public static let notDeclared = "Not declared"
    public static let byFileAndServer = "Declared by the model file and llama.cpp"
    public static let byFile = "Declared by the model file"
    public static let byHub = "Declared by its Hugging Face entry"
    public static let byCard = "Declared by its model card"

    // MARK: reading declarations

    /// What a Jinja chat template declares: tool calls when it writes them out (ToolTemplate), reasoning when it has a
    /// thinking switch. `tools` is nil when it doesn't say.
    public static func template(_ text: String) -> (tools: Bool?, reasoning: Bool) {
        let reasoning = text.range(of: #"enable_thinking|reasoning_effort|\bthinking\b|<think>|reasoning_content|\[THINK\]"#, options: .regularExpression) != nil
        return (ToolTemplate.writesTools(text) ? true : nil, reasoning)
    }

    /// A Hugging Face model entry with gguf, pipeline_tag and tags expanded, before anything is downloaded.
    public static func parseHub(_ object: [String: Any]) -> DeclaredAbilities {
        var declared = DeclaredAbilities(source: "Hugging Face")
        let tags = object["tags"] as? [String] ?? []
        if let gguf = object["gguf"] as? [String: Any] {
            declared.parameters = parameterCount((gguf["total"] as? NSNumber)?.doubleValue)
            declared.contextTrain = contextLength(gguf["context_length"])
            declared.architecture = gguf["architecture"] as? String
            if let text = gguf["chat_template"] as? String, !text.isEmpty {
                let said = template(text)
                declared.toolCalls = said.tools
                declared.reasoning = said.reasoning
            }
        }
        declared.repository = object["id"] as? String
        if let task = object["pipeline_tag"] as? String {
            declared.cardTask = task
            if ["image-text-to-text", "video-text-to-text", "any-to-any"].contains(task) { declared.vision = true }
            if task == "video-text-to-text" { declared.video = true }
            if task == "any-to-any", tags.contains(where: { $0.lowercased().contains("audio") }) { declared.audio = true }
        }
        declared.cardTags = tags
        return declared
    }

    /// The chips for a Hugging Face entry: what it declares and "Card: …".
    public static func hubGroup(_ declared: DeclaredAbilities) -> AbilityGroup {
        var chips = chips(declared).filter { $0 != notDeclared }
        // The architecture tag (qwen35, llama) says how it is built, not what it is for.
        let tags = meaningfulTags(declared)
        if !tags.isEmpty { chips.append("Card: " + tags.joined(separator: ", ")) }
        return AbilityGroup(source: byHub, chips: chips.isEmpty ? [notDeclared] : chips)
    }

    /// A number of parameters that a model can have; nil for anything else a header or a server says.
    static func parameterCount(_ value: Double?) -> Int64? {
        guard let value, value >= 1, value < 1e15 else { return nil }
        return Int64(value)
    }
    /// A context size that a model can have, as large as the one read from a file may be.
    static func contextLength(_ value: Any?) -> Int? {
        guard let value = (value as? NSNumber)?.doubleValue, value >= 1 else { return nil }
        return Int(min(value, Double(Int32.max)))
    }

    /// llama.cpp's `GET /props` and `GET /v1/models`.
    public static func parseLlamaCpp(props: Data, models: Data?) -> DeclaredAbilities? {
        guard let object = try? JSONSerialization.jsonObject(with: props) as? [String: Any] else { return nil }
        var declared = DeclaredAbilities(source: "llama.cpp")
        if let modalities = object["modalities"] as? [String: Any] {
            declared.vision = modalities["vision"] as? Bool
            declared.audio = modalities["audio"] as? Bool
            declared.video = modalities["video"] as? Bool
        }
        if let caps = object["chat_template_caps"] as? [String: Any] {
            declared.toolCalls = caps["supports_tool_calls"] as? Bool
            if let levels = caps["reasoning_effort_levels"] as? [String] { declared.reasoningLevels = levels }
        }
        if let text = object["chat_template"] as? String, !text.isEmpty { declared.reasoning = template(text).reasoning }
        if let models, let list = try? JSONSerialization.jsonObject(with: models) as? [String: Any],
           let first = (list["data"] as? [[String: Any]])?.first, let meta = first["meta"] as? [String: Any] {
            declared.contextTrain = contextLength(meta["n_ctx_train"])
            declared.parameters = parameterCount((meta["n_params"] as? NSNumber)?.doubleValue)
        }
        return declared
    }

    /// Ollama's `POST /api/show`: a list of capabilities and the model's own metadata.
    public static func parseOllama(_ data: Data) -> DeclaredAbilities? {
        guard let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any], let capabilities = object["capabilities"] as? [String] else { return nil }
        var declared = DeclaredAbilities(source: "Ollama")
        declared.vision = capabilities.contains("vision")
        declared.toolCalls = capabilities.contains("tools")
        declared.reasoning = capabilities.contains("thinking")
        if declared.reasoning == true { declared.reasoningLevels = ["on"] }
        if let info = object["model_info"] as? [String: Any] {
            declared.parameters = parameterCount((info["general.parameter_count"] as? NSNumber)?.doubleValue)
            declared.architecture = info["general.architecture"] as? String
            if let architecture = declared.architecture { declared.contextTrain = contextLength(info[architecture + ".context_length"]) }
        }
        return declared
    }

    /// LM Studio's `GET /api/v0/models`: each model's type (vlm reads images) and capabilities.
    public static func parseLMStudio(_ data: Data, model: String) -> DeclaredAbilities? {
        guard let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any], let list = object["data"] as? [[String: Any]],
              let item = list.first(where: { ($0["id"] as? String) == model }) else { return nil }
        var declared = DeclaredAbilities(source: "LM Studio")
        if let type = item["type"] as? String { declared.vision = type == "vlm" }
        if let capabilities = item["capabilities"] as? [String] { declared.toolCalls = capabilities.contains("tool_use") }
        declared.contextTrain = contextLength(item["max_context_length"])
        declared.architecture = item["arch"] as? String
        return declared
    }

    static func fetch(_ url: URL, method: String = "GET", body: Data? = nil, key: String = "") async -> Data? {
        var request = URLRequest(url: url)
        request.timeoutInterval = 3
        request.httpMethod = method
        if let body { request.httpBody = body; request.setValue("application/json", forHTTPHeaderField: "Content-Type") }
        if !key.isEmpty { request.setValue("Bearer " + key, forHTTPHeaderField: "Authorization") }
        return await withCheckedContinuation { continuation in
            URLSession.shared.dataTask(with: request) { data, response, _ in
                continuation.resume(returning: (response as? HTTPURLResponse)?.statusCode == 200 ? data : nil)
            }.resume()
        }
    }

    /// What a running server declares about the model at `endpoint`: llama.cpp first, then Ollama and LM Studio.
    /// nil when the server declares nothing.
    public static func fromServer(_ endpoint: ModelEndpoint) async -> DeclaredAbilities? {
        guard let base = try? ModelEndpoint.validated(endpoint.url) else { return nil }
        if let props = await fetch(base.appendingPathComponent("props"), key: endpoint.key),
           let object = try? JSONSerialization.jsonObject(with: props) as? [String: Any], object["chat_template_caps"] != nil || object["modalities"] != nil {
            let models = await fetch(base.appendingPathComponent("v1/models"), key: endpoint.key)
            return parseLlamaCpp(props: props, models: models)
        }
        let ask = try? JSONSerialization.data(withJSONObject: ["model": endpoint.model])
        if let shown = await fetch(base.appendingPathComponent("api/show"), method: "POST", body: ask, key: endpoint.key), let declared = parseOllama(shown) { return declared }
        if let listed = await fetch(base.appendingPathComponent("api/v0/models"), key: endpoint.key), let declared = parseLMStudio(listed, model: endpoint.model) { return declared }
        return nil
    }

    /// What a model's files declare before it is started: its GGUF header, a companion vision file beside it, and the
    /// Hugging Face card saved when Mason downloaded it.
    public static func fromFile(_ model: LocalModel, home: URL = DataHome.url) -> DeclaredAbilities {
        var declared = header(model)
        declared.repository = model.repository
        declared.modelName = model.name
        // A projector beside the weights, or one folder up in a Hugging Face snapshot (run-fixes.md §4).
        if !model.transformers, model.role == .vision {
            let reads = model.projector.map(ModelMemory.companion) ?? (vision: true, audio: false)
            declared.vision = reads.vision; declared.companion = true
            if reads.audio { declared.audio = true }
            // The engine in use is too old for it: the model runs without.
            if reads.vision, RuntimeCheck.load(home: home).lacks?.contains(model.path) == true, RuntimeCheck.lacks(home: home, runtime: LlamaRuntime.find()).contains(model.path) {
                declared.vision = false; declared.companion = nil
            }
        }
        // The engine has read a file Mason couldn't: once it has run, its answer stands in for the file's.
        if declared.unreadable == true, let said = cached(ModelRecords.key(file: model.path), home: home), said.source != "file", said.toolCalls != nil || said.reasoning != nil {
            declared.unreadable = nil
            declared.toolCalls = said.toolCalls; declared.reasoning = said.reasoning; declared.reasoningLevels = said.reasoningLevels
            declared.contextTrain = said.contextTrain ?? declared.contextTrain
            declared.vision = declared.vision ?? said.vision; declared.audio = declared.audio ?? said.audio
        }
        // The card saved at download, else the card fetched once for a Hugging Face cache folder (models--org--name).
        if let card = DownloadRecords.card(for: model.path, home: home) ?? model.repository.flatMap({ HubCards.cached($0, home: home) }) {
            declared.cardTask = card.task.isEmpty ? nil : card.task
            declared.cardTags = card.tags
        }
        return declared
    }

    /// What a model file's header declares, read once per file: a file is read again only when its size or
    /// modification time changes. Reading a header can take a while for large files, so callers keep it off the main thread.
    static func header(_ model: LocalModel) -> DeclaredAbilities {
        let attributes = try? FileManager.default.attributesOfItem(atPath: URL(fileURLWithPath: model.path).resolvingSymlinksInPath().path)
        let stamp = "\(model.path)|\((attributes?[.size] as? NSNumber)?.int64Value ?? -1)|\((attributes?[.modificationDate] as? Date)?.timeIntervalSince1970 ?? 0)"
        headerLock.lock()
        if let known = headers[stamp] { headerLock.unlock(); return known }
        headerLock.unlock()
        let declared = declared(ModelMemory.read(model))
        // A file that couldn't be read just now is read again the next time.
        if model.transformers || GgufFile.settled(model.path) { headerLock.lock(); headers[stamp] = declared; headerLock.unlock() }
        return declared
    }
    /// What a file's own metadata declares, for one on this Mac and one on Hugging Face alike.
    static func declared(_ profile: ModelMemoryProfile) -> DeclaredAbilities {
        var declared = DeclaredAbilities(source: "file")
        if !profile.architecture.isEmpty { declared.architecture = profile.architecture }
        if profile.contextDeclared { declared.contextTrain = profile.maxContext }
        if let count = profile.parameterCount, count > 0 { declared.parameters = parameterCount(count) }
        // The template says whether the model takes tools and reasons, before it is ever started.
        if let text = profile.chatTemplate {
            let said = template(text)
            declared.toolCalls = said.tools
            declared.reasoning = said.reasoning
        } else if profile.unknownReason == ModelMemory.unreadable { declared.unreadable = true }
        return declared
    }
    static let headerLock = NSLock()
    static var headers: [String: DeclaredAbilities] = [:]
    /// How many file headers are cached, for tests.
    static var headerCount: Int { headerLock.lock(); defer { headerLock.unlock() }; return headers.count }

    // MARK: the cache

    static func cacheFile(_ home: URL) -> URL { home.appendingPathComponent("model-abilities.json") }

    public static func cached(_ key: String, home: URL = DataHome.url) -> DeclaredAbilities? {
        guard let data = try? Data(contentsOf: cacheFile(home)), let all = try? JSONDecoder().decode([String: DeclaredAbilities].self, from: data) else { return nil }
        return all[key]
    }

    public static func remember(_ declared: DeclaredAbilities, key: String, home: URL = DataHome.url) {
        var all = (try? Data(contentsOf: cacheFile(home))).flatMap { try? JSONDecoder().decode([String: DeclaredAbilities].self, from: $0) } ?? [:]
        all[key] = declared
        let encoder = JSONEncoder(); encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        if let data = try? encoder.encode(all) { try? data.write(to: cacheFile(home), options: .atomic) }
    }

    /// What the model behind `model` declares: the cached answer for its key, else its server's, which is then cached.
    public static func declared(for model: ChatModel, home: URL = DataHome.url) async -> DeclaredAbilities? {
        let key = ModelRecords.key(for: model, home: home)
        if let known = cached(key, home: home), known.source != "file" { return known }
        guard let endpoint = (model as? OpenAIClient)?.endpoint, let found = await fromServer(endpoint) else { return cached(key, home: home) }
        remember(found, key: key, home: home)
        return found
    }

    /// Whether the model declares that it thinks. A server's answer kept by an earlier version may not say; it is asked again.
    public static func thinks(_ model: ChatModel, home: URL = DataHome.url) async -> Bool {
        let key = ModelRecords.key(for: model, home: home)
        if let said = cached(key, home: home)?.thinks { return said }
        guard let endpoint = (model as? OpenAIClient)?.endpoint, let found = await fromServer(endpoint) else { return false }
        remember(found, key: key, home: home)
        return found.thinks == true
    }

    // MARK: words

    /// "Up to 262K context": thousands of tokens, or millions from a million up.
    public static func contextWords(_ tokens: Int) -> String {
        if tokens >= 1_000_000 {
            var millions = String(format: "%.1f", Double(tokens) / 1_000_000)
            if millions.hasSuffix(".0") { millions.removeLast(2) }
            return "Up to \(millions)M context"
        }
        return "Up to \(tokens / 1000)K context"
    }

    /// "27.3B parameters", "494M parameters".
    public static func parameterWords(_ count: Int64) -> String {
        if count >= 1_000_000_000 { return String(format: "%.1fB parameters", Double(count) / 1e9) }
        return "\(max(1, count / 1_000_000))M parameters"
    }

    /// The chips for what a model declares, or "Not declared" when it declares nothing.
    public static func chips(_ declared: DeclaredAbilities) -> [String] {
        var chips: [String] = []
        if declared.vision == true { chips.append(declared.companion == true ? "Reads images · with companion file" : "Reads images") }
        if declared.audio == true { chips.append("Reads audio") }
        if declared.video == true { chips.append("Reads video") }
        if declared.toolCalls == true { chips.append("Calls tools") }
        let levels = (declared.reasoningLevels ?? []).filter { !["none", "off"].contains($0.lowercased()) }
        if !levels.isEmpty { chips.append("Reasoning: " + levels.joined(separator: ", ")) }
        else if declared.reasoning == true { chips.append("Reasoning") }
        if let tokens = declared.contextTrain, tokens > 0 { chips.append(contextWords(tokens)) }
        if let count = declared.parameters, count > 0 { chips.append(parameterWords(count)) }
        return chips.isEmpty ? [declared.unreadable == true ? AbilityMarks.unreadable : notDeclared] : chips
    }

    /// Format and housekeeping tags a card carries that say nothing about what the model is for.
    static let plainTags: Set<String> = ["gguf", "transformers", "conversational", "endpoints_compatible", "imatrix", "quantized", "safetensors",
                                         "text-generation-inference", "autotrain_compatible", "llama-cpp", "gguf-my-repo", "mlx", "unsloth"]

    /// Up to three tags from a card that say what the model is for: OCR, documents. Format, language, licence,
    /// region and base-model tags are left out.
    /// The meaningful card tags of a declaration: not the architecture, the org, or a name the model's id already says.
    public static func meaningfulTags(_ declared: DeclaredAbilities) -> [String] {
        let tags = (declared.cardTags ?? []).filter { tag in
            let lower = tag.lowercased()
            return lower != declared.architecture?.lowercased() && !namedBy(lower, repository: declared.repository, name: declared.modelName)
        }
        return meaningfulTags(tags, task: declared.cardTask)
    }

    /// True when a tag only repeats who made the model or what it is called: the org ("google"), or a word of the
    /// model's id or file name, alone or followed by a version number ("gemma" in gemma-3-4b, "qwen" in Qwen2.5).
    static func namedBy(_ tag: String, repository: String?, name: String?) -> Bool {
        if let org = repository?.split(separator: "/").first, org.lowercased() == tag { return true }
        let words = [repository, name].compactMap { $0?.lowercased() }.flatMap { $0.split(whereSeparator: { !$0.isLetter && !$0.isNumber && $0 != "." }) }
        // Either way round: "qwen" names Qwen2.5, and "gemma3" names gemma-3.
        func versioned(_ long: Substring, of short: Substring) -> Bool {
            guard !short.isEmpty, short.first?.isLetter == true, long.hasPrefix(short) else { return false }
            return long.dropFirst(short.count).allSatisfy { $0.isNumber || $0 == "." }
        }
        let wanted = Substring(tag)
        return words.contains { versioned($0, of: wanted) || versioned(wanted, of: $0) }
    }

    public static func meaningfulTags(_ tags: [String], task: String?) -> [String] {
        var kept: [String] = []
        for tag in tags {
            let lower = tag.lowercased()
            if plainTags.contains(lower) || lower.contains(":") || lower == task?.lowercased() { continue }
            if lower.range(of: #"^[a-z]{2,3}$"#, options: .regularExpression) != nil, lower != "ocr" { continue }   // language codes
            if lower.range(of: #"^\d+-?bit$|^q\d|^[0-9.]+b$"#, options: .regularExpression) != nil { continue }
            let shown = lower == "ocr" ? "OCR" : tag
            if !kept.contains(shown) { kept.append(shown) }
            if kept.count == 3 { break }
        }
        return kept
    }

    /// The chips a card gives: what the card says the model takes, and "Card: OCR, documents".
    public static func cardChips(_ declared: DeclaredAbilities) -> [String] {
        var chips: [String] = []
        if let task = declared.cardTask, ["image-text-to-text", "image-to-text", "visual-question-answering", "any-to-any"].contains(task) { chips.append("Reads images") }
        // The architecture tag (qwen35, llama) says how it is built, not what it is for.
        let tags = meaningfulTags(declared)
        if !tags.isEmpty { chips.append("Card: " + tags.joined(separator: ", ")) }
        return chips
    }

    /// The groups a model's detail shows: what the file and server declare, then what its card declares.
    public static func groups(server: DeclaredAbilities?, file: DeclaredAbilities?) -> [AbilityGroup] {
        var merged = file ?? server ?? DeclaredAbilities(source: "file")
        if let server {
            // What the server says about the loaded model wins; the file fills in what it leaves open.
            merged.vision = server.vision ?? merged.vision
            merged.audio = server.audio ?? merged.audio
            merged.video = server.video ?? merged.video
            // llama.cpp confirms what the template said, and its answer wins where they differ.
            merged.toolCalls = server.toolCalls ?? merged.toolCalls
            if server.reasoningLevels?.isEmpty == false { merged.reasoningLevels = server.reasoningLevels }
            if let levels = server.reasoningLevels, !levels.isEmpty { merged.reasoning = !levels.filter { !["none", "off"].contains($0.lowercased()) }.isEmpty }
            merged.contextTrain = server.contextTrain ?? merged.contextTrain
            merged.parameters = server.parameters ?? merged.parameters
            if server.vision != nil { merged.companion = server.vision == true ? merged.companion : nil }
        }
        let source = server.map { $0.source == "llama.cpp" ? byFileAndServer : "Declared by " + $0.source } ?? byFile
        var groups = [AbilityGroup(source: source, chips: chips(merged))]
        let card = cardChips(file ?? DeclaredAbilities(source: "file"))
        if !card.isEmpty { groups.append(AbilityGroup(source: byCard, chips: card)) }
        return groups
    }

    /// True when a model declares image input, by its server, its files or its card.
    public static func readsImages(server: DeclaredAbilities?, file: DeclaredAbilities?) -> Bool {
        if let said = server?.vision { return said }
        if let said = file?.vision { return said }
        return file.map { !cardChips($0).filter { $0 == "Reads images" }.isEmpty } ?? false
    }

    /// The card's specialty when it is not coding (OCR, embeddings…): such a model is shown under it, not as ready for coding.
    public static func specialty(_ declared: DeclaredAbilities?) -> String? {
        guard let declared else { return nil }
        let tags = (declared.cardTags ?? []).map { $0.lowercased() }
        if tags.contains("ocr") { return "OCR" }
        if let task = declared.cardTask, ["feature-extraction", "sentence-similarity", "text-ranking", "automatic-speech-recognition", "text-to-speech", "text-to-image", "image-classification", "object-detection", "token-classification"].contains(task) {
            return task.replacingOccurrences(of: "-", with: " ").capitalizedFirst
        }
        return nil
    }
}

extension String {
    var capitalizedFirst: String { prefix(1).uppercased() + dropFirst() }
}

// MARK: pictures

public enum ImageWords {
    /// Why computer use and page checks will not see anything with this model, or nil when it reads images.
    public static func problem(model: String, readsImages: Bool) -> String? {
        readsImages ? nil : "\(model) can't read images, so it can't look at pages or windows. Pick a model that reads images for that."
    }
}
