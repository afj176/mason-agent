import SwiftUI
import MasonCore

/// Settings › Web search (search-providers.md §3, board A): four providers, the chosen one opened with its address or
/// key and Test. Saving happens on change; choosing a provider or saving its key or address runs Test once.
struct WebSearchSection: View {
    @State private var settings = WebSearchSettings()
    @State private var keyText = ""
    @State private var hasKey = false
    @State private var address = ""
    /// Why the choice, or the key it needs, can't be read.
    @State private var unread: String?
    @State private var testing = false
    /// The last Test: whether it found results, and its words.
    @State private var result: (ok: Bool, line: String)?
    @State private var run = 0

    var body: some View {
        Section("Web search") {
            Text(WebSearchSettings.intro)
                .font(.callout).foregroundStyle(Brand.muted)
            if let unread { UnreadFile(unread) }
            ForEach(SearchProvider.allCases) { provider in
                VStack(alignment: .leading, spacing: 8) {
                    providerRow(provider)
                    if provider == settings.provider, provider != .duckduckgo {
                        details(provider).padding(.leading, 26)
                    } else if provider == settings.provider {
                        testRow.padding(.leading, 26)
                    }
                }
            }
            Text(WebSearchSettings.footer)
                .font(.callout).foregroundStyle(Brand.muted)
        }
        .onAppear(perform: load)
        .onComingBack(perform: load)
    }

    func providerRow(_ provider: SearchProvider) -> some View {
        Button { choose(provider) } label: {
            HStack(alignment: .firstTextBaseline, spacing: 10) {
                Image(systemName: provider == settings.provider ? "largecircle.fill.circle" : "circle")
                    .foregroundStyle(provider == settings.provider ? Brand.accent : Brand.muted)
                VStack(alignment: .leading, spacing: 2) {
                    Text(provider.name).fontWeight(.semibold)
                    Text(provider.note).font(.callout).foregroundStyle(Brand.muted)
                }
                Spacer(minLength: 0)
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(provider == settings.provider ? [.isSelected] : [])
    }

    @ViewBuilder
    func details(_ provider: SearchProvider) -> some View {
        if provider == .searxng {
            HStack {
                TextField("Address", text: $address, prompt: Text(WebSearchSettings.exampleAddress))
                    .textFieldStyle(.roundedBorder)
                    .onSubmit(saveAddress)
                Button("Save") { saveAddress() }
                    .disabled(address.trimmingCharacters(in: .whitespaces) == settings.searxng)
            }
        } else {
            HStack {
                // The saved key is never shown: the field says only that one is saved.
                SecureField("API key", text: $keyText, prompt: Text(hasKey ? "Key saved" : "API key"))
                    .textFieldStyle(.roundedBorder)
                    .onSubmit { saveKey(provider) }
                Button("Save") { saveKey(provider) }
                    .disabled(keyText.trimmingCharacters(in: .whitespaces).isEmpty)
                Button("Remove key", role: .destructive) { removeKey(provider) }
                    .disabled(!hasKey)
            }
        }
        testRow
        if let link = provider.keyLink, let url = URL(string: link.url) {
            Link(link.title, destination: url).font(.callout)
        }
    }

    var testRow: some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Button("Test") { test() }.disabled(testing)
            if testing { ProgressView().controlSize(.small) }
            if let result, !testing {
                Image(systemName: result.ok ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                    .foregroundStyle(result.ok ? Brand.success : Brand.caution)
                Text(result.line)
                    .font(.callout)
                    .foregroundStyle(result.ok ? Brand.success : Brand.caution)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    func load() {
        settings = WebSearchSettings.load()
        unread = WebSearchSettings.problem()
        address = settings.searxng
        hasKey = WebSearchSettings.hasKey(settings.provider)
    }

    /// Saves the choice and runs Test once. One that can't be saved is not kept, and says why.
    func save() {
        do { try WebSearchSettings.save(settings) } catch {
            load()
            result = (false, error.localizedDescription)
            return
        }
        test()
    }

    /// The choice saves straight away, and Test runs once, even when the provider still needs a key or an address.
    func choose(_ provider: SearchProvider) {
        guard provider != settings.provider else { return }
        settings.provider = provider
        keyText = ""
        hasKey = WebSearchSettings.hasKey(provider)
        save()
        unread = WebSearchSettings.problem()
    }

    func saveAddress() {
        let typed = address.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let url = WebSearchSettings.address(typed) else {
            result = (false, "Give the SearXNG address as http://host:port, for example \(WebSearchSettings.exampleAddress).")
            return
        }
        settings.searxng = url.absoluteString
        address = settings.searxng
        save()
    }

    func saveKey(_ provider: SearchProvider) {
        let typed = keyText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !typed.isEmpty else { return }
        do {
            try WebSearchSettings.saveKey(typed, for: provider)
            keyText = ""
            hasKey = true
            test()
        } catch {
            result = (false, (error as? MasonError)?.description ?? "Mason could not save the key.")
        }
    }

    func removeKey(_ provider: SearchProvider) {
        keyText = ""
        do {
            try WebSearchSettings.removeKey(for: provider)
            hasKey = false
            result = nil
        } catch { result = (false, error.localizedDescription) }
    }

    /// One search for "mason agent"; a newer Test replaces an older one's answer.
    func test() {
        run += 1
        let mine = run
        let provider = settings.provider
        testing = true
        result = nil
        Task {
            let outcome = await WebSearchCheck.run()
            guard mine == run else { return }
            testing = false
            let saved = provider.needsKey ? " " + WebSearchSettings.keySaved : ""
            result = (outcome.ok, outcome.ok ? outcome.line + "." + saved : outcome.line)
        }
    }
}
