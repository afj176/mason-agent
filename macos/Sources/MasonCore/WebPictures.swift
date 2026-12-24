import Foundation

/// The pictures on the web a reply points at (docs/design/review-fixes.md §25). Asking a site for a picture tells it the
/// address, and a page the model read can have had it put anything there. So one is read only from a site Mason may read
/// without asking: any site with Full access, and otherwise one the user always allows, while the internet is on. Any
/// other shows its address as a link, and opening that is the user's choice.
public enum WebPictures {
    /// The address, for a picture that is on the web.
    public static func address(_ source: String) -> URL? {
        let start = source.prefix(8).lowercased()
        return start.hasPrefix("http://") || start.hasPrefix("https://") ? URL(string: source) : nil
    }

    /// Whether a site may be read for this session without a question.
    public static func allows(_ host: String, in session: Session, home: URL = DataHome.url) -> Bool {
        guard NetworkSettings.webAllowed(session, home: home),
              !ApprovalRules(home: home, workspace: session.listedProject).denies(tool: "network", subject: host) else { return false }
        return AccessLevel.of(session) == .full || NetworkSettings.alwaysAllowed(home: home, workspace: session.listedProject).contains(host)
    }

    /// The same for a chat, which has the web switched on or off for itself.
    public static func allows(_ host: String, in chat: ChatConversation, home: URL = DataHome.url) -> Bool {
        chat.switches.web && NetworkSettings.webAllowed(home: home) && NetworkSettings.chatHosts(home: home).contains(host)
    }

    /// The picture's data, or nil when it is not to be read or is no picture. It is read as web_fetch reads a page: over
    /// HTTPS from public hosts, without cookies, and a site it is sent on to needs to be allowed too.
    public static func read(_ address: URL, allows: @escaping (String) -> Bool, transport: WebTransport? = nil, resolve: ((String) -> [[UInt8]])? = nil) async -> Data? {
        let reader = WebReader(ask: allows, transport: transport, resolve: resolve)
        guard let response = try? await reader.get(address.absoluteString).response, (200..<300).contains(response.status),
              response.contentType.hasPrefix("image/"), response.body.count < WebReader.maxBytes else { return nil }
        return response.body
    }
}

extension DesignInline {
    /// The page an ```svg block is drawn in. Nothing of it reaches the web: the policy stands before anything of the
    /// reply's, and an element that could act outside the policy is given a name that means nothing. A picture that says
    /// no size fills the page, which has its shape: WebKit would give it none.
    public static func page(_ svg: String) -> String {
        let picture = svg.replacingOccurrences(of: #"<(?=(?:link|meta|base|iframe|object|embed|form)\b)"#, with: "<x-", options: [.regularExpression, .caseInsensitive])
        return "<!doctype html><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:\">"
            + "<style>html,body{margin:0;width:100%;height:100%}body{display:flex;align-items:center;justify-content:center;background:#fff}"
            + "svg{max-width:100%;max-height:100%}body>svg:not([width]){width:100%}body>svg:not([height]){height:100%}</style>" + picture
    }
}
