import WebKit
import MasonCore

/// Keeps a web view to this computer: rules hold back what a page loads (SitePreview.loopbackOnly), and a proxy what
/// WebKit does before it looks at them (LoopbackRelay). The rules are compiled once for every view, and a page waits for
/// them: what it asks for before they are in place would go out. When they can't be compiled the page stays away, and the
/// next one asked for tries again.
@MainActor
final class LoopbackGate {
    private static var rules: WKContentRuleList?
    private static var compiling = false
    private static var waiting: [LoopbackGate] = []
    /// One for every view, for as long as Mason runs.
    private static var relay: LoopbackRelay?

    private let content: WKUserContentController
    private let store = WKWebsiteDataStore.nonPersistent()
    private var proxied = false
    private var open = false
    private var held: (() -> Void)?

    /// The view that is made with this configuration keeps to this computer. It gets a store of its own for that.
    init(_ configuration: WKWebViewConfiguration) {
        content = configuration.userContentController
        configuration.websiteDataStore = store
        LoopbackRelay.switchOffCalls(in: configuration.preferences)
        ask()
    }

    private func ask() {
        if !proxied, let relay = Self.relay ?? (try? LoopbackRelay()) {
            Self.relay = relay
            store.proxyConfigurations = relay.proxies
            proxied = true
        }
        if let rules = Self.rules { pass(rules); return }
        if !Self.waiting.contains(where: { $0 === self }) { Self.waiting.append(self) }
        guard !Self.compiling else { return }
        Self.compiling = true
        WKContentRuleListStore.default().compileContentRuleList(forIdentifier: "mason-loopback-only", encodedContentRuleList: SitePreview.loopbackOnly) { rules, _ in
            Self.compiling = false
            Self.rules = rules
            let gates = Self.waiting
            Self.waiting = []
            if let rules { gates.forEach { $0.pass(rules) } }
        }
    }

    private func pass(_ rules: WKContentRuleList) {
        guard proxied else { return }
        content.add(rules)
        open = true
        held?()
        held = nil
    }

    /// Loads a page now, or as soon as the rules are in place; of several asked for meanwhile, the last.
    func load(_ page: @escaping () -> Void) {
        if open { page(); return }
        held = page
        ask()
    }
}
