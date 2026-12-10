import Foundation
import MasonCore

enum SearchCLI {
    /// /search in the coding `mason` and `mason chat`: the web search provider, shared with the apps through
    /// web-search.json (search-providers.md §5). `wait` shows the test search while it runs.
    static func run(_ rest: String, home: URL, wait: (String, @escaping () async -> WebSearchCheck.Outcome) async throws -> WebSearchCheck.Outcome) async throws {
        let words = rest.split(separator: " ").map(String.init)
        let verb = words.first?.lowercased() ?? ""
        func test(_ query: String) async throws {
            let outcome = try await wait("Searching with " + WebSearchSettings.load(home: home).provider.name) { await WebSearchCheck.run(query: query, home: home) }
            Term.line("  " + (outcome.ok ? Term.paint(Term.green, "✓ ") : Term.paint(Term.yellow, "! ")) + outcome.line)
        }
        switch verb {
        case "":
            Term.line("  " + WebSearchSettings.status(home: home))
            Term.line(Term.paint(Term.dim, "  /search use duckduckgo · /search use searxng \(WebSearchSettings.exampleAddress) · /search use brave · /search use tavily · /search test [query]"))
        case "help":
            for row in [("/search", "Which provider web_search uses"),
                        ("/search use duckduckgo", SearchProvider.duckduckgo.note),
                        ("/search use searxng ADDRESS", SearchProvider.searxng.note),
                        ("/search use brave", SearchProvider.brave.note + " Asks for the key without showing it."),
                        ("/search use tavily", SearchProvider.tavily.note + " Asks for the key without showing it."),
                        ("/search test [query]", "One search with the chosen provider")] {
                Term.line("  " + Term.paint(Term.bold, row.0) + "  " + Term.paint(Term.dim, row.1))
            }
            Term.line(Term.paint(Term.dim, "  " + WebSearchSettings.footer))
        case "use":
            let settings = try WebSearchSettings.use(Array(words.dropFirst()), home: home)
            let provider = settings.provider
            if provider.needsKey {
                let saved = WebSearchSettings.hasKey(provider, home: home)
                if Term.interactive {
                    Term.write("  \(provider.name) API key" + (saved ? " (Enter keeps the saved one)" : "") + ", not shown: ")
                    let typed = (Term.readHidden() ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                    if !typed.isEmpty { try WebSearchSettings.saveKey(typed, for: provider, home: home) }
                }
                if let link = provider.keyLink, !WebSearchSettings.hasKey(provider, home: home) {
                    Term.line("  \(provider.name) needs an API key. Run /search use \(provider.rawValue) again to add it.")
                    Term.line(Term.paint(Term.dim, "  " + link.title + ": " + link.url))
                }
            }
            Term.line("  " + WebSearchSettings.status(home: home))
            if !provider.needsKey || WebSearchSettings.hasKey(provider, home: home) { try await test(WebSearchSettings.testQuery) }
        case "test":
            let query = words.dropFirst().joined(separator: " ")
            try await test(query.isEmpty ? WebSearchSettings.testQuery : query)
        default:
            throw MasonError("Use /search, /search use duckduckgo|searxng ADDRESS|brave|tavily, or /search test [query].")
        }
    }
}
