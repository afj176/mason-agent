import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

// Rendering design frames (design-tools.md §3, §4.6, §6): view_design for the model, pictures for `mason`, and the
// one exporter the Design tab, the card and `/design export` share. The same headless browser as browse_page, with no
// profile and no network beyond this computer.

/// What view_design saw in a frame.
public struct DesignView: Equatable {
    public var path: String
    public var width: Int
    public var height: Int
    public var console: [String] = []
    /// "{selector} is {N}px wider than the frame", outermost first.
    public var overflow: [String] = []
    /// Addresses the frame tried to load from outside this computer.
    public var blocked: [String] = []
    /// The frame's text, for a model that does not read images.
    public var text = ""
    /// What it shows: the element looked at (the region, else the page) with its size and place first, then what can be
    /// seen inside it, drawn decoration marked `(decoration)` (run-fixes.md §5).
    public var shows: [String] = []
    /// The region's selector when it matched nothing, so the whole frame was looked at.
    public var regionMissing: String?
    public var picture: Data?
    /// Set when no browser was found, so only the frame's source was read.
    public var noBrowser = false
    /// Colours and fonts the frame uses that the design system does not have: `#ff4d9d (2 elements)`, `font Comic Sans`
    /// (design-live.md §4).
    public var offSystem: [String] = []
    /// `Link to checkout.html: no such frame` for each link to a frame that is not there (design-live.md §8).
    public var missingLinks: [String] = []

    /// The result text the model reads (§9.2).
    public var report: String {
        var lines = ["\(path) · \(width)×\(height)"]
        if let regionMissing { lines.append(DesignRender.noMatch(regionMissing)) }
        lines.append(console.isEmpty ? "Console: none" : "Console:\n" + console.map { "  " + $0 }.joined(separator: "\n"))
        lines.append(overflow.isEmpty ? "Overflow: none" : "Overflow:\n" + overflow.map { "  " + $0 }.joined(separator: "\n"))
        if !offSystem.isEmpty { lines.append(DesignWords.offSystem(offSystem)) }
        lines += missingLinks
        for url in blocked { lines.append("Blocked: \(url) (frames load only local files)") }
        if noBrowser { lines.append(DesignRender.noBrowser) }
        if !shows.isEmpty { lines.append("What it shows:\n" + shows.map { "  " + $0 }.joined(separator: "\n")) }
        return lines.joined(separator: "\n")
    }
}

public enum DesignRender {
    public static let noBrowser = "No Chrome, Chromium, Edge or Brave was found on this computer, so the frame could not be drawn: only its source was checked. Install one, or set MASON_BROWSER to its program."

    /// `No element matches .hero__machine. Looked at the whole frame.`
    public static func noMatch(_ selector: String) -> String { "No element matches \(selector). Looked at the whole frame." }

    /// view_design's definition (§9.2).
    public static let description = "Render a design frame from design/ in a sandboxed browser and look at it: returns a picture (if you read images) or a description, plus console errors and anything that overflows the frame. Use it on every frame you write before you finish."

    static func spec() -> ToolSpec {
        let string: [String: Any] = ["type": "string"]
        return ToolSpec(name: "view_design", description: description, parameters: [
            "type": "object", "additionalProperties": false, "required": ["path"],
            "properties": [
                "path": string.merging(["description": "A frame under design/, such as design/home.html."]) { $1 },
                "size": string.merging(["description": "Optional: WxH, such as 390x844. Default: the frame's own size."]) { $1 },
                "region": string.merging(["description": "Optional: a CSS selector to crop the picture to."]) { $1 },
                "verdict": string.merging(["description": "Optional: what you concluded from the last look at this frame: ok, or the issues you still see, one per line. Omit if unknown. Never describe what you plan to check."]) { $1 },
            ] as [String: Any],
        ])
    }

    /// "390x844" → (390, 844).
    public static func size(_ text: String?) -> (Int, Int)? {
        guard let text, let match = Rx.first(#"^\s*(\d{2,5})\s*[x×X]\s*(\d{2,5})\s*$"#, in: text), let width = Int(match[1]), let height = Int(match[2]),
              (16...8000).contains(width), (16...8000).contains(height) else { return nil }
        return (width, height)
    }

    /// Addresses in a frame's source that leave this computer: src, href, url(), @import and fetch.
    public static func external(_ source: String) -> [String] {
        var found: [String] = []
        let patterns = [#"(?:src|href|poster|data|action)\s*=\s*["'](https?:)?(//[^"'\s>]+)"#, #"url\(\s*["']?(https?:)?(//[^"')\s]+)"#,
                        #"@import\s+["'](https?:)?(//[^"']+)"#, #"(?:fetch|XMLHttpRequest[^;]*open)\s*\([^)]*?["'](https?:)(//[^"']+)"#]
        for pattern in patterns {
            for match in Rx.matches(pattern, in: source, options: [.caseInsensitive]) {
                let url = (match[1].isEmpty ? "https:" : match[1]) + match[2]
                // xmlns and the like are names, not loads.
                if url.hasPrefix("http://www.w3.org/") || url.hasPrefix("https://www.w3.org/") { continue }
                if Rx.first(#"^https?://(127\.0\.0\.1|localhost|\[::1\])([:/]|$)"#, in: url) != nil { continue }
                if !found.contains(url) { found.append(url) }
            }
        }
        return found
    }

    /// Addresses that leave this computer in a frame and in the project stylesheets it loads, followed through <link>
    /// and @import (run-fixes.md §5): what the frame's own files load counts as the frame's.
    public static func external(_ workspace: Workspace, path: String, source: String) -> [String] {
        var found = external(source), seen: Set<String> = [path], queue: [(path: String, text: String)] = [(path, source)]
        while let next = queue.first, seen.count < 24 {
            queue.removeFirst()
            let folder = (next.path as NSString).deletingLastPathComponent
            var references = Rx.matches(#"<link\b[^>]*\bhref\s*=\s*["']([^"']+\.css(?:\?[^"']*)?)["']"#, in: next.text, options: [.caseInsensitive]).map { $0[1] }
            references += Rx.matches(#"@import\s+(?:url\(\s*)?["']?([^"')\s;]+)"#, in: next.text, options: [.caseInsensitive]).map { $0[1] }
            for reference in references {
                guard let file = DesignExport.local(reference, from: folder, workspace: workspace), seen.insert(file).inserted, let text = try? workspace.read(file) else { continue }
                for url in external(text) where !found.contains(url) { found.append(url) }
                queue.append((file, text))
            }
        }
        return found
    }

    /// Renders a frame and reports on it. Without a browser, the source is still checked for network loads.
    public static func view(_ workspace: Workspace, path given: String, size: String? = nil, region: String? = nil, picture: Bool = true) async throws -> DesignView {
        let root = DesignState.root(workspace)
        let path = DesignState.normalize(workspace.alias(given) ?? given)
        guard DesignState.isFramePath(path, root: root) else { throw MasonError("view_design renders a frame: an .html or .svg file under design/, such as design/home.html.") }
        guard workspace.exists(path) else { throw MasonError("\(path) does not exist yet. Write it first.") }
        let source = try workspace.read(path)
        let frame = DesignState.frame(path, text: source, root: root)
        if let size, DesignRender.size(size) == nil { throw MasonError("size is WxH, such as 390x844.") }
        let (width, height) = DesignRender.size(size) ?? (frame.width, frame.height)
        var view = DesignView(path: path, width: width, height: height)
        view.blocked = external(workspace, path: path, source: source)
        view.missingLinks = DesignLinks.missing(source, from: path, workspace: workspace)
        let tokens = DesignState.load(workspace).tokens
        guard let browser = BrowserCheck.findBrowser() else {
            view.noBrowser = true
            view.offSystem = DesignSystemCheck.offSystem(source: source, tokens: tokens)
            return view
        }
        let server = try BrowserCheck.Server(workspace: workspace)
        defer { server.stop() }
        var query = URLComponents()
        query.queryItems = [URLQueryItem(name: "page", value: "/" + path), URLQueryItem(name: "w", value: String(width)), URLQueryItem(name: "h", value: String(height)),
                            URLQueryItem(name: "region", value: region ?? "")]
        let encoded = (query.percentEncodedQuery ?? "").replacingOccurrences(of: "+", with: "%2B")
        let (dom, _) = try await BrowserCheck.dumpPage(browser: browser, address: "http://127.0.0.1:\(server.port)/__mason/design-view?" + encoded)
        guard let start = dom.range(of: "MASON:"), let end = dom.range(of: ":MASON", range: start.upperBound..<dom.endIndex),
              let json = Data(base64Encoded: String(dom[start.upperBound..<end.lowerBound])), let object = try? JSONSerialization.jsonObject(with: json) as? [String: Any] else {
            throw MasonError("The browser gave no result for \(path). It may have been stopped, or it could not load the frame.")
        }
        view.console = ((object["console"] as? [String] ?? []) + (object["errors"] as? [String] ?? []).map { "error: " + $0 }).reduce(into: [String]()) { if !$0.contains($1) { $0.append($1) } }
        view.overflow = object["overflow"] as? [String] ?? []
        for url in object["external"] as? [String] ?? [] where !view.blocked.contains(url) { view.blocked.append(url) }
        view.text = object["text"] as? String ?? ""
        view.shows = object["shows"] as? [String] ?? []
        // Colours and fonts outside the design system, counted by the elements that use them (design-live.md §4).
        func counts(_ key: String) -> [String: Int] { (object[key] as? [String: Any] ?? [:]).mapValues { ($0 as? NSNumber)?.intValue ?? 1 } }
        view.offSystem = DesignSystemCheck.offSystem(colors: counts("colors"), fonts: counts("fonts"), tokens: tokens)
        // A region that matches nothing is said once, and the whole frame is looked at (run-fixes.md §5).
        if let region, !region.isEmpty, object["region"] == nil { view.regionMissing = region }
        guard picture else { return view }
        var address = "http://127.0.0.1:\(server.port)/" + path
        var shot = (width, height)
        if let box = object["region"] as? [String: Any], let x = box["x"] as? Double, let y = box["y"] as? Double, let w = box["w"] as? Double, let h = box["h"] as? Double, w >= 1, h >= 1 {
            var crop = URLComponents()
            crop.queryItems = [URLQueryItem(name: "page", value: "/" + path), URLQueryItem(name: "x", value: String(Int(bounded: x))), URLQueryItem(name: "y", value: String(Int(bounded: y))),
                               URLQueryItem(name: "fw", value: String(width)), URLQueryItem(name: "fh", value: String(height))]
            address = "http://127.0.0.1:\(server.port)/__mason/design-crop?" + (crop.percentEncodedQuery ?? "")
            shot = (Int(bounded: w.rounded(.up)), Int(bounded: h.rounded(.up)))
        }
        view.picture = await screenshot(browser: browser, address: address, width: shot.0, height: shot.1, scale: 1)
        return view
    }

    /// A picture of an address at a window size and scale, or nil when the browser made none. A headless browser on
    /// macOS sometimes hangs before it takes the picture, so a stuck one is stopped early and tried again with a clean
    /// profile. The last try gets longer, for a page that is only slow.
    static func screenshot(browser: String, address: String, width: Int, height: Int, scale: Int) async -> Data? {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-design-" + UUID().uuidString)
        defer { BrowserCheck.removeIfPresent(folder) }
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let picture = folder.appendingPathComponent("frame.png")
        for (attempt, seconds) in [15.0, 15, 15, 40].enumerated() where !Task.isCancelled {
            let profile = folder.appendingPathComponent("profile-\(attempt)")
            await run(browser: browser, arguments: frameArguments(profile: profile, width: width, height: height, scale: scale, realTime: attempt % 2 > 0) + ["--screenshot=" + picture.path, address], seconds: seconds) { wholePNG(picture) }
            if let data = try? Data(contentsOf: picture), !data.isEmpty { return data }
        }
        return nil
    }

    /// Whether a PNG has been written to its end.
    static func wholePNG(_ file: URL) -> Bool {
        guard let data = try? Data(contentsOf: file), data.count > 24 else { return false }
        return data.suffix(8) == Data([0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82])
    }

    static func frameArguments(profile: URL, width: Int, height: Int, scale: Int, realTime: Bool = false) -> [String] {
        var arguments = BrowserCheck.browserArguments(profile: profile).filter { !$0.hasPrefix("--window-size=") }
        if realTime { arguments = arguments.filter { !$0.hasPrefix("--virtual-time-budget=") } + ["--timeout=8000"] }
        return arguments + ["--window-size=\(max(1, width)),\(max(1, height))", "--force-device-scale-factor=\(scale)", "--hide-scrollbars"]
    }

    /// One browser run that writes a file, stopped when the file is `done` or after `seconds`.
    static func run(browser: String, arguments: [String], seconds: Double = 40, done: () -> Bool = { false }) async {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: browser)
        process.arguments = arguments
        process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice; process.standardInput = FileHandle.nullDevice
        guard (try? process.run()) != nil else { return }
        let deadline = Date().addingTimeInterval(seconds)
        while process.isRunning, Date() < deadline, !Task.isCancelled, !done() { try? await Task.sleep(nanoseconds: 100_000_000) }
        if process.isRunning {
            process.terminate()
            try? await Task.sleep(nanoseconds: 500_000_000)
            if process.isRunning { kill(process.processIdentifier, SIGKILL) }
        }
    }

    /// A picture of a frame at its own size, for `mason`'s Drew line and the PNG export.
    public static func picture(_ workspace: Workspace, frame: DesignFrame, scale: Int = 1) async throws -> Data {
        guard let browser = BrowserCheck.findBrowser() else { throw MasonError(noBrowser) }
        let server = try BrowserCheck.Server(workspace: workspace)
        defer { server.stop() }
        let address = "http://127.0.0.1:\(server.port)/" + frame.path.split(separator: "/").map { $0.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? String($0) }.joined(separator: "/")
        guard let data = await screenshot(browser: browser, address: address, width: frame.width, height: frame.height, scale: scale) else {
            throw MasonError("The browser did not make a picture of \(frame.path).")
        }
        return data
    }

    /// A PNG's width and height, from its header.
    public static func pngSize(_ data: Data) -> (Int, Int)? {
        let bytes = [UInt8](data.prefix(24))
        guard bytes.count == 24, bytes[0] == 0x89, bytes[1] == 0x50, bytes[12] == 0x49, bytes[13] == 0x48 else { return nil }
        func word(_ at: Int) -> Int { Int(bytes[at]) << 24 | Int(bytes[at + 1]) << 16 | Int(bytes[at + 2]) << 8 | Int(bytes[at + 3]) }
        return (word(16), word(20))
    }

    // MARK: pages the frame server answers

    /// The page view_design loads: the frame in a box of its size, then what it logged, what overflows, where the region
    /// is and what it shows (run-fixes.md §5). An element counts as past the frame only by the part of it that can be
    /// seen: its box is cut by every ancestor with overflow hidden, clip, auto or scroll and by clip-path: inset(), and
    /// hidden, transparent or empty boxes never count. Only loads that leave the frame's origin are listed as blocked.
    static let viewHarness = """
        <!doctype html><meta charset="utf-8"><title>Mason design</title><style>html,body{margin:0;background:#fff}</style>
        <iframe id="f" style="border:0;display:block"></iframe><pre id="mason-result"></pre>
        <script>
        (async function () {
          var q = new URLSearchParams(location.search), w = Number(q.get('w')) || 1440, h = Number(q.get('h')) || 900, region = q.get('region') || '';
          var out = { console: [], errors: [], overflow: [], external: [], text: '', shows: [] }, f = document.getElementById('f');
          f.style.width = w + 'px'; f.style.height = h + 'px';
          function done() { document.getElementById('mason-result').textContent = 'MASON:' + btoa(unescape(encodeURIComponent(JSON.stringify(out)))) + ':MASON'; }
          function sleep(ms) { return new Promise(function (r) { setTimeout(r, ms); }); }
          function name(e) {
            var parts = [];
            while (e && e.nodeType === 1 && e.tagName.toLowerCase() !== 'html') {
              if (e.id) { parts.unshift('#' + e.id); break; }
              var part = e.tagName.toLowerCase(), p = e.parentElement;
              var cls = typeof e.className === 'string' ? e.className.trim().split(/\\s+/).filter(Boolean)[0] : '';
              if (cls) part += '.' + cls;
              else if (p) { var same = Array.prototype.filter.call(p.children, function (c) { return c.tagName === e.tagName; }); if (same.length > 1) part += ':nth-of-type(' + (same.indexOf(e) + 1) + ')'; }
              parts.unshift(part); e = p;
              if (parts.length >= 4) break;
            }
            return parts.join(' > ');
          }
          function length(v, whole) { v = String(v || '0').trim(); var n = parseFloat(v) || 0; return /%$/.test(v) ? whole * n / 100 : n; }
          // clip-path: inset(top right bottom left) on a box, as a box; null for any other clip-path.
          function inset(cp, r) {
            var m = /^inset\\(([^)]*)\\)/.exec(cp || ''); if (!m) return null;
            var v = m[1].split(/\\s+round\\s+/)[0].trim().split(/\\s+/);
            var t = v[0], ri = v[1] || t, b = v[2] || t, l = v[3] || ri;
            return { left: r.left + length(l, r.width), right: r.right - length(ri, r.width), top: r.top + length(t, r.height), bottom: r.bottom - length(b, r.height) };
          }
          function cut(box, by, x, y) {
            if (x) { box.left = Math.max(box.left, by.left); box.right = Math.min(box.right, by.right); }
            if (y) { box.top = Math.max(box.top, by.top); box.bottom = Math.min(box.bottom, by.bottom); }
          }
          // The part of an element that can be seen, or null when none can.
          function visible(e, win) {
            var st = win.getComputedStyle(e);
            if (st.display === 'none' || st.visibility === 'hidden' || st.visibility === 'collapse') return null;
            var r = e.getBoundingClientRect();
            if (!(r.width > 0 && r.height > 0)) return null;
            var box = { left: r.left, top: r.top, right: r.right, bottom: r.bottom }, clips = /^(hidden|clip|auto|scroll)$/;
            for (var a = e; a && a.nodeType === 1; a = a.parentElement) {
              var s = win.getComputedStyle(a);
              if (s.display === 'none' || Number(s.opacity) === 0) return null;
              var ar = a.getBoundingClientRect();
              if (a !== e) cut(box, ar, clips.test(s.overflowX), clips.test(s.overflowY));
              var c = inset(s.clipPath, ar); if (c) cut(box, c, true, true);
              if (box.right - box.left < 0.5 || box.bottom - box.top < 0.5) return null;
            }
            return box;
          }
          // One line of "What it shows": the element, its size and place, and its own text.
          function line(e, box, win, depth) {
            var tag = e.tagName.toLowerCase(), own = '';
            for (var c = e.firstChild; c; c = c.nextSibling) if (c.nodeType === 3) own += c.textContent;
            own = own.replace(/\\s+/g, ' ').trim();
            if (!own && (tag === 'img' || tag === 'svg')) own = e.getAttribute('alt') || e.getAttribute('aria-label') || '';
            var deco = e.closest('[aria-hidden="true"]') ? ' (decoration)' : '';
            var pad = new Array(Math.min(depth, 6) + 1).join('  ');
            return pad + name(e) + ' · ' + Math.round(box.right - box.left) + '×' + Math.round(box.bottom - box.top) + ' at ' + Math.round(box.left) + ',' + Math.round(box.top) + deco + (own ? ' · "' + own.slice(0, 80) + '"' : '');
          }
          // What a box shows: the element itself first, then what is inside it that can be seen and carries text, a
          // picture, a fill or a border, drawn decoration included.
          function shows(root, win) {
            var list = [], first = visible(root, win);
            if (first) list.push(line(root, first, win, 0));
            var walker = root.ownerDocument.createTreeWalker(root, 1), depthOf = function (e) { var d = 0; for (var a = e; a && a !== root; a = a.parentElement) d++; return d; };
            for (var e = walker.nextNode(); e && list.length < 60; e = walker.nextNode()) {
              var tag = e.tagName.toLowerCase(); if (tag === 'script' || tag === 'style' || tag === 'head' || tag === 'meta' || tag === 'link') continue;
              var box = visible(e, win); if (!box) continue;
              var st = win.getComputedStyle(e), text = false;
              for (var c = e.firstChild; c; c = c.nextSibling) if (c.nodeType === 3 && c.textContent.trim()) text = true;
              var drawn = /^(img|svg|canvas|video|picture|input|button|select|textarea)$/.test(tag) || st.backgroundImage !== 'none'
                || (st.backgroundColor && !/rgba\\(0, 0, 0, 0\\)|transparent/.test(st.backgroundColor)) || parseFloat(st.borderTopWidth) > 0 || parseFloat(st.borderLeftWidth) > 0;
              if (text || drawn || e.getAttribute('aria-hidden') === 'true') list.push(line(e, box, win, depthOf(e)));
            }
            return list;
          }
          try {
            await new Promise(function (r) { f.onload = r; f.src = q.get('page'); });
            await sleep(700);
            var win = f.contentWindow, doc = f.contentDocument;
            out.console = (win.__masonConsole || []).filter(function (l) { return /^(error|warn)/.test(l); }).slice(0, 30);
            out.errors = (win.__masonErrors || []).slice(0, 20);
            var seen = [], all = doc.documentElement.querySelectorAll('*');
            for (var i = 0; i < all.length && out.overflow.length < 12; i++) {
              var e = all[i];
              if (e === doc.body || e === doc.documentElement) continue;
              if (seen.some(function (s) { return s.contains(e); })) continue;
              var v = visible(e, win);
              if (!v || !(v.right > w + 0.5)) continue;
              seen.push(e); out.overflow.push(name(e) + ' is ' + Math.round(v.right - w) + 'px wider than the frame');
            }
            // Loads from the frame's own origin are its own files; only what leaves it is blocked.
            var origin = new URL(f.src, location.href).origin;
            (win.performance.getEntriesByType('resource') || []).forEach(function (x) {
              if (/^(data|blob|about):/.test(x.name)) return;
              try { if (new URL(x.name).origin === origin) return; } catch (error) {}
              if (out.external.indexOf(x.name) < 0) out.external.push(x.name);
            });
            var target = null;
            if (region) {
              try { target = doc.querySelector(region); } catch (error) { target = null; }
              if (target) { var b = target.getBoundingClientRect(); out.region = { x: b.left + (win.scrollX || 0), y: b.top + (win.scrollY || 0), w: b.width, h: b.height }; }
              else out.regionMissing = true;
            }
            // The colours and fonts the frame's visible elements use, counted per element (design-live.md §4). Text in the
            // browser's own black is the default, not a choice; a transparent fill is no colour.
            out.colors = {}; out.fonts = {};
            var every = doc.body ? doc.body.querySelectorAll('*') : [];
            for (var k = 0; k < every.length && k < 3000; k++) {
              var el = every[k], tg = el.tagName.toLowerCase(); if (/^(script|style|meta|link|head)$/.test(tg)) continue;
              if (!visible(el, win)) continue;
              var cs = win.getComputedStyle(el), own = false;
              for (var n = el.firstChild; n; n = n.nextSibling) if (n.nodeType === 3 && n.textContent.trim()) own = true;
              var used = {};
              if (own && cs.color !== 'rgb(0, 0, 0)') used[cs.color] = true;
              if (cs.backgroundColor && !/rgba\\(0, 0, 0, 0\\)|transparent/.test(cs.backgroundColor)) used[cs.backgroundColor] = true;
              if (parseFloat(cs.borderTopWidth) > 0 && cs.borderTopStyle !== 'none') used[cs.borderTopColor] = true;
              for (var u in used) out.colors[u] = (out.colors[u] || 0) + 1;
              if (own) out.fonts[cs.fontFamily] = (out.fonts[cs.fontFamily] || 0) + 1;
            }
            out.shows = shows(target || doc.body || doc.documentElement, win);
            out.text = String(((target || doc.body) && (target || doc.body).innerText) || doc.documentElement.textContent || '').replace(/\\s+\\n/g, '\\n').slice(0, 3000);
          } catch (error) { out.errors.push('The frame could not be read: ' + String(error && error.message || error)); }
          done();
        })();
        </script>
        """

    /// The page a region's picture is taken of: the frame at its size, moved so the region is at the top left.
    static let cropHarness = """
        <!doctype html><meta charset="utf-8"><style>html,body{margin:0;overflow:hidden;background:#fff}</style>
        <div id="c" style="position:relative;overflow:hidden;width:100vw;height:100vh"><iframe id="f" style="border:0;position:absolute"></iframe></div>
        <script>
        var q = new URLSearchParams(location.search), f = document.getElementById('f');
        f.style.width = (Number(q.get('fw')) || 1440) + 'px'; f.style.height = (Number(q.get('fh')) || 900) + 'px';
        f.style.left = -(Number(q.get('x')) || 0) + 'px'; f.style.top = -(Number(q.get('y')) || 0) + 'px';
        f.src = q.get('page');
        </script>
        """

    /// The frame server's own pages, or nil for a project file.
    static func page(_ path: String) -> String? {
        switch path {
        case "/__mason/design-view": return viewHarness
        case "/__mason/design-crop": return cropHarness
        case "/__mason/design-compare": return DesignCompare.harness
        default: return nil
        }
    }

    // MARK: the capture step of browse_page (§9.2)

    /// Run in the page for {"action":"capture","selector":…}: the element's HTML with its computed styles inlined, and
    /// the pictures it uses as data to save.
    static let captureScript = """
        async function __masonCapture(doc, selector) {
          var root = doc.querySelector(selector); if (!root) throw new Error('nothing on the page matches');
          var win = doc.defaultView, blank = doc.createElement('iframe'); blank.style.cssText = 'position:absolute;width:0;height:0;border:0;visibility:hidden';
          doc.body.appendChild(blank); var plain = blank.contentDocument, defaults = {};
          function base(tag) { if (!defaults[tag]) { var e = plain.createElement(tag); plain.body.appendChild(e); var s = blank.contentWindow.getComputedStyle(e), o = {}; for (var i = 0; i < s.length; i++) o[s[i]] = s.getPropertyValue(s[i]); defaults[tag] = o; } return defaults[tag]; }
          var pictures = [], elements = 0;
          function picture(url) { if (!url || /^data:/.test(url)) return url; var i = pictures.indexOf(url); if (i < 0) { pictures.push(url); i = pictures.length - 1; } return '__MASON_PICTURE_' + i + '__'; }
          function copy(source) {
            if (source.nodeType === 3) return doc.createTextNode(source.textContent);
            if (source.nodeType !== 1) return null;
            elements++;
            var clone = source.cloneNode(false), style = win.getComputedStyle(source), plainStyle = base(source.tagName.toLowerCase()), keep = [];
            for (var i = 0; i < style.length; i++) { var k = style[i], v = style.getPropertyValue(k); if (plainStyle[k] !== v) keep.push(k + ':' + v.replace(/url\\(["']?([^"')]+)["']?\\)/g, function (m, u) { return 'url(' + picture(new URL(u, doc.baseURI).href) + ')'; })); }
            clone.removeAttribute('class'); clone.setAttribute('style', keep.join(';'));
            if (clone.tagName === 'IMG' && source.currentSrc) { clone.setAttribute('src', picture(source.currentSrc)); clone.removeAttribute('srcset'); }
            for (var c = source.firstChild; c; c = c.nextSibling) { var made = copy(c); if (made) clone.appendChild(made); }
            return clone;
          }
          var made = copy(root); blank.remove();
          var saved = [];
          for (var p = 0; p < pictures.length && p < 24; p++) {
            try { var reply = await fetch(pictures[p]); var blob = await reply.blob(); saved.push(await new Promise(function (done) { var r = new FileReader(); r.onload = function () { done({ url: pictures[p], data: String(r.result) }); }; r.readAsDataURL(blob); })); }
            catch (e) { saved.push({ url: pictures[p], data: '' }); }
          }
          return { selector: selector, html: made.outerHTML, elements: elements, pictures: saved };
        }
        """

    /// Saves a capture's pictures under design/assets/ and points its HTML at them. Returns the HTML and how many were
    /// saved.
    public static func saveCapture(_ workspace: Workspace, html: String, pictures: [[String: String]], write: Bool) -> (html: String, saved: Int) {
        var text = html, saved = 0
        for (index, picture) in pictures.enumerated() {
            let marker = "__MASON_PICTURE_\(index)__"
            guard let url = picture["url"], let data = picture["data"], let comma = data.firstIndex(of: ","),
                  let bytes = Data(base64Encoded: String(data[data.index(after: comma)...])), !bytes.isEmpty else {
                text = text.replacingOccurrences(of: marker, with: picture["url"] ?? ""); continue
            }
            let mime = String(data[..<comma])
            let ext = mime.contains("svg") ? "svg" : mime.contains("jpeg") ? "jpg" : mime.contains("gif") ? "gif" : mime.contains("webp") ? "webp" : "png"
            var stem = ((URL(string: url)?.lastPathComponent ?? "picture") as NSString).deletingPathExtension.replacingOccurrences(of: #"[^A-Za-z0-9_-]"#, with: "-", options: .regularExpression)
            if stem.isEmpty { stem = "picture" }
            var name = "design/assets/\(stem).\(ext)", number = 2
            while write, let existing = try? workspace.data(name), existing != bytes { name = "design/assets/\(stem)-\(number).\(ext)"; number += 1 }
            if write { do { try workspace.write(name, data: bytes); saved += 1 } catch { continue } }
            text = text.replacingOccurrences(of: marker, with: write ? "assets/" + (name as NSString).lastPathComponent : url)
        }
        return (text, saved)
    }

    /// The capture step's result line (§9.2).
    public static func capturedLine(_ selector: String, elements: Int, pictures: Int) -> String {
        "Captured \(selector): \(elements) elements, \(pictures) pictures saved to design/assets/"
    }
}

// MARK: export (§4.6)

/// The one exporter: the Design tab's Export menu, the card and `/design export` all write the same files.
public enum DesignExport {
    public enum Format: String, CaseIterable, Sendable { case png, png2, pdf, svg, html }

    public struct Saved: Equatable {
        public var files: [URL]
        public var pages: Int?
        /// What the person is told was saved: the file, or the first of several.
        public var shown: String { files.first?.lastPathComponent ?? "" }
    }

    /// The file name a frame exports under: design/pitch/01-title.html → pitch-01-title.
    public static func stem(_ path: String) -> String {
        (DesignState.name(of: path) as NSString).deletingPathExtension.replacingOccurrences(of: "/", with: "-")
    }

    /// `png`, `pdf`, `svg` or `html`, as `/design export` names them; `png2` is the 2× picture.
    public static func format(_ word: String) -> Format? { Format(rawValue: word.lowercased().trimmingCharacters(in: .whitespaces)) }

    public static func export(_ workspace: Workspace, frames: [DesignFrame], format: Format, to folder: URL, pdfName: String? = nil) async throws -> Saved {
        guard !frames.isEmpty else { throw MasonError("There is no frame to export.") }
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        var written: [URL] = []
        // The name is chosen when the file is ready: an export takes a moment, and another may have taken the name by then.
        func save(_ data: Data, as name: String) throws {
            let target = free(name, in: folder)
            try data.write(to: target, options: .atomic)
            written.append(target)
        }
        switch format {
        case .svg:
            let svgs = frames.filter { $0.kind == .svg }
            guard !svgs.isEmpty else { throw MasonError("SVG exports SVG frames only; this is an HTML frame. Use png, pdf or html.") }
            for frame in svgs { try save(workspace.data(frame.path) ?? Data(), as: stem(frame.path) + ".svg") }
            return Saved(files: written)
        case .html:
            for frame in frames {
                let text = frame.kind == .svg ? try workspace.read(frame.path) : try standalone(workspace, path: frame.path)
                try save(Data(text.utf8), as: stem(frame.path) + (frame.kind == .svg ? ".svg" : ".html"))
            }
            return Saved(files: written)
        case .png, .png2:
            let scale = format == .png2 ? 2 : 1
            for frame in frames {
                try save(await DesignRender.picture(workspace, frame: frame, scale: scale), as: stem(frame.path) + (scale == 2 ? "@2x" : "") + ".png")
            }
            return Saved(files: written)
        case .pdf:
            guard let browser = BrowserCheck.findBrowser() else { throw MasonError(DesignRender.noBrowser) }
            // One page per frame or slide, each its own size: the frames as drawn, laid out for printing.
            var html = "<!doctype html><html><head><meta charset=\"utf-8\"><style>@page{margin:0}html,body{margin:0;padding:0}"
            var body = ""
            for (index, frame) in frames.enumerated() {
                let png = try await DesignRender.picture(workspace, frame: frame, scale: 2)
                html += "@page p\(index){size:\(frame.width)px \(frame.height)px}.p\(index){page:p\(index);width:\(frame.width)px;height:\(frame.height)px}"
                body += "<div class=\"p\(index)\"><img src=\"data:image/png;base64,\(png.base64EncodedString())\"></div>"
            }
            html += "div{break-after:page;overflow:hidden}div:last-child{break-after:auto}img{display:block;width:100%;height:100%}</style></head><body>" + body + "</body></html>"
            let scratch = FileManager.default.temporaryDirectory.appendingPathComponent("mason-print-" + UUID().uuidString)
            defer { BrowserCheck.removeIfPresent(scratch) }
            try FileManager.default.createDirectory(at: scratch, withIntermediateDirectories: true)
            let page = scratch.appendingPathComponent("print.html")
            try Data(html.utf8).write(to: page)
            let decks = Set(frames.compactMap(\.deck))
            let deckName = decks.count == 1 && frames.allSatisfy { $0.deck != nil } ? decks.first.map { DesignState.name(of: $0).replacingOccurrences(of: "/", with: "-") } : nil
            let name = pdfName ?? ((frames.count == 1 ? stem(frames[0].path) : deckName ?? "design") + ".pdf")
            let output = scratch.appendingPathComponent("out.pdf")
            await DesignRender.run(browser: browser, arguments: DesignRender.frameArguments(profile: scratch.appendingPathComponent("profile"), width: frames[0].width, height: frames[0].height, scale: 1)
                + ["--no-pdf-header-footer", "--print-to-pdf-no-header", "--print-to-pdf=" + output.path, page.absoluteString])
            guard let pdf = try? Data(contentsOf: output), !pdf.isEmpty else { throw MasonError("The browser did not make the PDF.") }
            try save(pdf, as: name)
            return Saved(files: written, pages: frames.count)
        }
    }

    /// The number of pages in a PDF the browser wrote.
    public static func pdfPages(_ data: Data) -> Int {
        Rx.matches(#"/Type\s*/Page(?![a-zA-Z])"#, in: String(decoding: data, as: UTF8.self)).count
    }

    /// A frame as one HTML file: its stylesheets, scripts, pictures and fonts inlined, so it has no references left.
    public static func standalone(_ workspace: Workspace, path: String) throws -> String {
        var html = try workspace.read(path)
        let folder = (path as NSString).deletingLastPathComponent
        // Stylesheets.
        html = replace(#"<link\b[^>]*rel\s*=\s*["']?stylesheet["']?[^>]*>"#, in: html) { tag in
            guard let href = attribute("href", in: tag), let file = local(href, from: folder, workspace: workspace), let css = try? workspace.read(file) else { return tag }
            return "<style>\n" + inlineCSS(css, from: (file as NSString).deletingLastPathComponent, workspace: workspace) + "\n</style>"
        }
        // Scripts with a source.
        html = replace(#"<script\b([^>]*)\bsrc\s*=\s*["']([^"']+)["']([^>]*)>\s*</script>"#, in: html) { tag in
            guard let src = attribute("src", in: tag), let file = local(src, from: folder, workspace: workspace), let script = try? workspace.read(file) else { return tag }
            let rest = tag.replacingOccurrences(of: #"\bsrc\s*=\s*["'][^"']+["']"#, with: "", options: .regularExpression).replacingOccurrences(of: #"\s*>\s*</script>$"#, with: ">", options: .regularExpression)
            return rest + script.replacingOccurrences(of: "</script", with: "<\\/script") + "</script>"
        }
        // Style blocks and style attributes.
        html = replace(#"(<style\b[^>]*>)([\s\S]*?)(</style>)"#, in: html) { block in
            guard let open = block.range(of: ">"), let close = block.range(of: "</style>", options: .backwards) else { return block }
            return String(block[..<open.upperBound]) + inlineCSS(String(block[open.upperBound..<close.lowerBound]), from: folder, workspace: workspace) + "</style>"
        }
        html = replace(#"\bstyle\s*=\s*"[^"]*url\([^"]*""#, in: html) { attr in inlineCSS(attr, from: folder, workspace: workspace) }
        // Pictures, media and icons.
        html = replace(#"\b(src|poster|href)\s*=\s*["']([^"'#]+)["']"#, in: html) { attr in
            guard let match = Rx.first(#"^(\w+)\s*=\s*["']([^"']+)["']$"#, in: attr), match[1].lowercased() != "href" || isAsset(match[2]),
                  let file = local(match[2], from: folder, workspace: workspace), let data = try? workspace.data(file) else { return attr }
            return match[1] + "=\"" + Documents.dataURL(data, path: file) + "\""
        }
        html = html.replacingOccurrences(of: #"\s+srcset\s*=\s*["'][^"']*["']"#, with: "", options: .regularExpression)
        return html
    }

    static func isAsset(_ href: String) -> Bool {
        let file = href.split(separator: "?").first.map(String.init) ?? href
        return ["png", "jpg", "jpeg", "gif", "webp", "svg", "ico", "woff", "woff2", "ttf", "otf"].contains((file as NSString).pathExtension.lowercased())
    }

    static func inlineCSS(_ css: String, from folder: String, workspace: Workspace) -> String {
        var text = replace(#"@import\s+(?:url\()?["']([^"']+)["']\)?[^;]*;"#, in: css) { rule in
            guard let target = Rx.first(#"["']([^"']+)["']"#, in: rule)?[1], let file = local(target, from: folder, workspace: workspace), let inner = try? workspace.read(file) else { return rule }
            return inlineCSS(inner, from: (file as NSString).deletingLastPathComponent, workspace: workspace)
        }
        text = replace(#"url\(\s*+["']?([^"')]{1,2048}+)["']?\s*\)"#, in: text) { found in
            guard let target = Rx.first(#"url\(\s*+["']?([^"')]{1,2048}+)["']?\s*\)"#, in: found)?[1], !target.hasPrefix("data:"),
                  let file = local(target, from: folder, workspace: workspace), let data = try? workspace.data(file) else { return found }
            return "url(\"" + Documents.dataURL(data, path: file) + "\")"
        }
        return text
    }

    /// A reference to a file of the project, resolved from the frame's folder; nil for anything else.
    static func local(_ reference: String, from folder: String, workspace: Workspace) -> String? {
        let clean = reference.split(separator: "?").first.map(String.init)?.split(separator: "#").first.map(String.init) ?? reference
        guard !clean.isEmpty, !clean.contains(":"), !clean.hasPrefix("//") else { return nil }
        let joined = clean.hasPrefix("/") ? String(clean.dropFirst()) : (folder.isEmpty ? clean : folder + "/" + clean)
        var parts: [String] = []
        for part in joined.split(separator: "/").map(String.init) {
            if part == "." || part.isEmpty { continue }
            if part == ".." { if parts.isEmpty { return nil }; parts.removeLast(); continue }
            parts.append(part)
        }
        let path = (parts.joined(separator: "/").removingPercentEncoding ?? parts.joined(separator: "/"))
        return workspace.exists(path) ? path : nil
    }

    static func attribute(_ name: String, in tag: String) -> String? {
        Rx.first("\\b" + name + #"\s*=\s*["']([^"']+)["']"#, in: tag, options: [.caseInsensitive])?[1]
    }

    static func replace(_ pattern: String, in text: String, with change: (String) -> String) -> String {
        guard let expression = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]) else { return text }
        var result = "", last = text.startIndex
        for match in expression.matches(in: text, range: NSRange(text.startIndex..., in: text)) {
            guard let range = Range(match.range, in: text) else { continue }
            result += text[last..<range.lowerBound]
            result += change(String(text[range]))
            last = range.upperBound
        }
        return result + text[last...]
    }

    /// References a standalone page still makes to other files: what the export check looks for.
    public static func references(_ html: String) -> [String] {
        // The length has an end, or each of many url( without a bracket behind would be looked for through the whole page.
        Rx.matches(#"(?:\b(?:src|href|poster)\s*=\s*["']([^"'#][^"']*)["']|url\(\s*+["']?([^"')]{1,2048}+)["']?\s*\))"#, in: html, options: [.caseInsensitive])
            .map { $0[1].isEmpty ? $0[2] : $0[1] }.filter { !$0.hasPrefix("data:") && !$0.hasPrefix("#") && !$0.hasPrefix("about:") && !$0.hasPrefix("javascript:") }
    }

    /// A name for a new file in a folder that does not overwrite one: home.png, home 2.png, home 3.png… A file of the
    /// project has a hyphen before the number (docs/design/review-fixes.md §25).
    public static func free(_ name: String, in folder: URL, mark: String = " ") -> URL {
        var target = folder.appendingPathComponent(name), number = 2
        let stem = (name as NSString).deletingPathExtension, ext = (name as NSString).pathExtension
        while FileManager.default.fileExists(atPath: target.path) { target = folder.appendingPathComponent(stem + mark + String(number) + (ext.isEmpty ? "" : "." + ext)); number += 1 }
        return target
    }
}
