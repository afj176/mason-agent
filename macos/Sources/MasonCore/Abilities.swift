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
    /// From the Hugging Face card saved when Mason downloaded the model.
    public var cardTask: String?
    public var cardTags: [String]?
    /// The model's repository (org/name) and file name, so card tags that only repeat them are left out.
    public var repository: String?
    public var modelName: String?
    public init(source: String) { self.source = source }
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
    public static let guessedFromName = "guessed from the file name"

    // MARK: reading declarations

    /// What a Jinja chat template declares: tool calls when it refers to tools, reasoning when it has a thinking switch.
    public static func template(_ text: String) -> (tools: Bool, reasoning: Bool) {
        let tools = text.range(of: #"\btools\b|tool_calls|tool_call"#, options: .regularExpression) != nil
        let reasoning = text.range(of: #"enable_thinking|reasoning_effort|\bthinking\b|<think>"#, options: .regularExpression) != nil
        return (tools, reasoning)
    }

    /// A Hugging Face model entry with gguf, pipeline_tag and tags expanded, before anything is downloaded.
    public static func parseHub(_ object: [String: Any]) -> DeclaredAbilities {
        var declared = DeclaredAbilities(source: "Hugging Face")
        let tags = object["tags"] as? [String] ?? []
        if let gguf = object["gguf"] as? [String: Any] {
            if let total = (gguf["total"] as? NSNumber)?.int64Value, total > 0 { declared.parameters = total }
            if let context = (gguf["context_length"] as? NSNumber)?.intValue, context > 0 { declared.contextTrain = context }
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
        if let models, let list = try? JSONSerialization.jsonObject(with: models) as? [String: Any],
           let first = (list["data"] as? [[String: Any]])?.first, let meta = first["meta"] as? [String: Any] {
            declared.contextTrain = (meta["n_ctx_train"] as? NSNumber)?.intValue
            declared.parameters = (meta["n_params"] as? NSNumber)?.int64Value
        }
        return declared
    }

    /// Ollama's `POST /api/show`: a list of capabilities and the model's own metadata.
    public static func parseOllama(_ data: Data) -> DeclaredAbilities? {
        guard let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any], let capabilities = object["capabilities"] as? [String] else { return nil }
        var declared = DeclaredAbilities(source: "Ollama")
        declared.vision = capabilities.contains("vision")
        declared.toolCalls = capabilities.contains("tools")
        if capabilities.contains("thinking") { declared.reasoningLevels = ["on"] }
        if let info = object["model_info"] as? [String: Any] {
            declared.parameters = (info["general.parameter_count"] as? NSNumber)?.int64Value
            declared.architecture = info["general.architecture"] as? String
            if let architecture = declared.architecture { declared.contextTrain = (info[architecture + ".context_length"] as? NSNumber)?.intValue }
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
        declared.contextTrain = (item["max_context_length"] as? NSNumber)?.intValue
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
        if !model.transformers {
            let folder = URL(fileURLWithPath: model.path).deletingLastPathComponent()
            let siblings = (try? FileManager.default.contentsOfDirectory(atPath: folder.path)) ?? []
            if model.role != .projector, siblings.contains(where: { $0.lowercased().hasPrefix("mmproj") && $0.lowercased().hasSuffix(".gguf") }) {
                declared.vision = true; declared.companion = true
            }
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
        var declared = DeclaredAbilities(source: "file")
        let profile = ModelMemory.read(model)
        if !profile.architecture.isEmpty { declared.architecture = profile.architecture }
        if profile.contextDeclared { declared.contextTrain = profile.maxContext }
        if let count = profile.parameterCount, count > 0 { declared.parameters = Int64(count) }
        // The template says whether the model takes tools and reasons, before it is ever started.
        if let text = profile.chatTemplate {
            let said = template(text)
            declared.toolCalls = said.tools
            declared.reasoning = said.reasoning
        }
        headerLock.lock(); headers[stamp] = declared; headerLock.unlock()
        return declared
    }
    static let headerLock = NSLock()
    static var headers: [String: DeclaredAbilities] = [:]
    /// How many file headers are cached, for tests.
    static var headerCount: Int { headerLock.lock(); defer { headerLock.unlock() }; return headers.count }

    /// What a model is for, as a list row says it: the card's specialty when it declares one ("OCR · reads images"),
    /// otherwise the model's own role.
    public static func roleLabel(_ model: LocalModel, declared: DeclaredAbilities?) -> String {
        if let specialty = specialty(declared) {
            return specialty + (readsImages(server: nil, file: declared) ? " · reads images" : "")
        }
        return model.verdict
    }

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
        guard let endpoint = Roles.endpoint(of: model), let found = await fromServer(endpoint) else { return cached(key, home: home) }
        remember(found, key: key, home: home)
        return found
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
        return chips.isEmpty ? [notDeclared] : chips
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
            merged.reasoningLevels = server.reasoningLevels ?? merged.reasoningLevels
            if let levels = server.reasoningLevels { merged.reasoning = !levels.filter { !["none", "off"].contains($0.lowercased()) }.isEmpty }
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
        if file?.vision == true { return true }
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

// MARK: jobs

/// A job a model can take and where it stands with it.
public struct ModelJob: Equatable {
    public var name: String
    public var state: String
    /// False when the model cannot take the job at all.
    public var possible: Bool
}

public enum ModelJobs {
    public static let notTried = "Declared · not tried yet"
    public static let actionFormat = "Works through Mason's action format"

    /// Coding agent, Visual checks and Computer use, each with its record, or what is declared when there is none.
    public static func states(readsImages: Bool, toolCalls: Bool?, record: ModelRecord?) -> [ModelJob] {
        let coding = record?.jobs.coding, visual = record?.jobs.visual, computer = record?.jobs.computerUse
        let codingState: String
        if let coding, coding.runs > 0 { codingState = "Completed \(coding.completed) of \(coding.runs) run\(coding.runs == 1 ? "" : "s")" }
        else { codingState = toolCalls == true ? notTried : actionFormat }
        let visualState: String
        if let visual, visual.looks > 0 { visualState = "Looked at \(visual.looks) page\(visual.looks == 1 ? "" : "s")" }
        else { visualState = readsImages ? notTried : ModelAbilities.notDeclared }
        let computerState: String
        if let computer, computer.steps > 0 { computerState = "\(computer.worked) of \(computer.steps) step\(computer.steps == 1 ? "" : "s") worked" }
        else { computerState = readsImages ? notTried : ModelAbilities.notDeclared }
        return [
            ModelJob(name: "Coding agent", state: codingState, possible: true),
            ModelJob(name: "Visual checks", state: visualState, possible: readsImages || (visual?.looks ?? 0) > 0),
            ModelJob(name: "Computer use", state: computerState, possible: readsImages || (computer?.steps ?? 0) > 0),
        ]
    }

    /// What a model's record says about looking at pages or operating windows, for a list of models to choose from.
    public static func imageRecord(_ record: ModelRecord?) -> String {
        var parts: [String] = []
        if let looks = record?.jobs.visual.looks, looks > 0 { parts.append("Looked at \(looks) page\(looks == 1 ? "" : "s")") }
        if let computer = record?.jobs.computerUse, computer.steps > 0 { parts.append("\(computer.worked) of \(computer.steps) steps worked") }
        return parts.isEmpty ? "not tried for this yet" : parts.joined(separator: " · ")
    }

    /// Why computer use and visual checks will not work with this model, or nil when it reads images.
    public static func needsImages(model: String, readsImages: Bool) -> String? {
        readsImages ? nil : "\(model) doesn't read images (its model file says text only). Computer use and visual checks need a model that does."
    }
}

// MARK: readiness

/// One job of the agent and the model best placed to do it here.
public struct ReadinessRow: Equatable {
    public var job: String
    /// The best model by its record, then by what it declares; nil when none can do the job.
    public var best: String?
    public var detail: String
    /// What is missing, such as "No model that reads images".
    public var missing: String?
}

public enum AgentReadiness {
    public static let noImages = "No model that reads images"
    public static let noCoding = "No model for coding"

    /// Coding, visual checks and computer use, each with the best model on this computer; then the models whose card
    /// declares another specialty, under it, so they are not counted as ready for coding.
    public static func rows(_ models: [LocalModel], home: URL = DataHome.url) -> [ReadinessRow] {
        struct Known { let model: LocalModel; let server: DeclaredAbilities?; let file: DeclaredAbilities; let record: ModelRecord? }
        let known = models.filter(\.startable).map { model -> Known in
            let key = ModelRecords.key(file: model.path)
            return Known(model: model, server: ModelAbilities.cached(key, home: home).flatMap { $0.source == "file" ? nil : $0 },
                         file: ModelAbilities.fromFile(model, home: home), record: ModelRecords.record(key, home: home))
        }
        let coders = known.filter { ModelAbilities.specialty($0.file) == nil }
        let seeing = known.filter { ModelAbilities.readsImages(server: $0.server, file: $0.file) }
        func rate(_ done: Int, _ of: Int) -> Double { of == 0 ? -1 : Double(done) / Double(of) }
        var rows: [ReadinessRow] = []
        let coding = coders.max { a, b in
            let left = (rate(a.record?.jobs.coding.completed ?? 0, a.record?.jobs.coding.runs ?? 0), (a.server?.toolCalls ?? a.file.toolCalls) == true ? 1 : 0)
            let right = (rate(b.record?.jobs.coding.completed ?? 0, b.record?.jobs.coding.runs ?? 0), (b.server?.toolCalls ?? b.file.toolCalls) == true ? 1 : 0)
            return left < right
        }
        if let coding {
            let state = ModelJobs.states(readsImages: false, toolCalls: coding.server?.toolCalls ?? coding.file.toolCalls, record: coding.record)[0].state
            rows.append(ReadinessRow(job: "Coding agent", best: coding.model.name, detail: state, missing: nil))
        } else { rows.append(ReadinessRow(job: "Coding agent", best: nil, detail: "", missing: noCoding)) }
        for (job, index) in [("Visual checks", 1), ("Computer use", 2)] {
            let best = seeing.max { a, b in
                let score: (Known) -> Double = { index == 1 ? Double($0.record?.jobs.visual.looks ?? 0) : rate($0.record?.jobs.computerUse.worked ?? 0, $0.record?.jobs.computerUse.steps ?? 0) }
                return score(a) < score(b)
            }
            if let best {
                rows.append(ReadinessRow(job: job, best: best.model.name, detail: ModelJobs.states(readsImages: true, toolCalls: best.server?.toolCalls, record: best.record)[index].state, missing: nil))
            } else { rows.append(ReadinessRow(job: job, best: nil, detail: "", missing: noImages)) }
        }
        for item in known { if let specialty = ModelAbilities.specialty(item.file) { rows.append(ReadinessRow(job: specialty, best: item.model.name, detail: ModelAbilities.byCard, missing: nil)) } }
        return rows
    }
}
