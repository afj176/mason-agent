#include "browser.hpp"

#include <algorithm>
#include <tuple>
#include <arpa/inet.h>
#include <atomic>
#include <chrono>
#include <csignal>
#include <cstdlib>
#include <fcntl.h>
#include <netinet/in.h>
#include <poll.h>
#include <regex>
#include <sys/socket.h>
#include <sys/wait.h>
#include <thread>
#include <unistd.h>

namespace mason::browser {

namespace {

// How long one browser may take to load a page and run its steps. A busy build machine can be far slower than a
// person's computer, so the test run sets MASON_BROWSER_SECONDS; nothing else does.
int browser_seconds() {
    if (const char* named = std::getenv("MASON_BROWSER_SECONDS"); named && *named) {
        const int seconds = std::atoi(named);
        if (seconds >= 10 && seconds <= 600) return seconds;
    }
    return 45;
}

// Added at the top of every HTML page the server sends, so errors are recorded from the first script on.
const char* const kRecorder =
    "<script>window.__masonErrors=[];addEventListener('error',function(e){__masonErrors.push(String(e.message||e)+(e.filename?' at '+e.filename.split('/').pop()+':'+e.lineno:''))});"
    "addEventListener('unhandledrejection',function(e){__masonErrors.push('Unhandled rejection: '+String(e.reason))});"
    "(function(c){console.error=function(){__masonErrors.push(Array.prototype.map.call(arguments,String).join(' '));c.apply(console,arguments)}})(console.error);"
    // The page's other console messages, for the result (docs/design/computer-use.md §6).
    "window.__masonConsole=[];['log','info','warn','debug'].forEach(function(k){var o=console[k];console[k]=function(){if(__masonConsole.length<40)__masonConsole.push(k+': '+Array.prototype.map.call(arguments,String).join(' ').slice(0,300));o.apply(console,arguments)}});"
    "window.alert=function(m){__masonErrors.push('The page opened a dialog: '+m)};window.confirm=function(){return true};window.prompt=function(){return ''};"
    // WebGL keeps its last frame so a canvas check can read it back, and Mason notes whether WebGL was available at all.
    // The same script as Windows' CodeBrowserVerification.CanvasReadback.
    "(()=>{const g=HTMLCanvasElement.prototype.getContext;HTMLCanvasElement.prototype.getContext=function(t,o){"
    "const gl=/^(?:webgl2?|experimental-webgl)$/.test(String(t));if(gl)o=Object.assign({},o,{preserveDrawingBuffer:true});"
    "const c=g.call(this,t,o);if(gl&&window.__masonWebgl!=='ok')window.__masonWebgl=c?'ok':'unavailable';return c;};})();</script>";

// The page that loads the project page in a frame, carries out the steps and writes the result into itself.
const char* const kHarness = R"html(<!doctype html><meta charset="utf-8"><title>Mason check</title>
<iframe id="f" style="width:1280px;height:800px;border:0"></iframe><pre id="mason-result"></pre>
<script>
(async function () {
  var q = new URLSearchParams(location.search), out = { steps: [], errors: [], title: '', text: '' }, f = document.getElementById('f');
  function done() { document.getElementById('mason-result').textContent = 'MASON:' + btoa(unescape(encodeURIComponent(JSON.stringify(out)))) + ':MASON'; }
  function sleep(ms) { return new Promise(function (r) { setTimeout(r, ms); }); }
  // Requests the page has in flight (fetch and XMLHttpRequest); a check after a click or fill waits for them.
  function track() { var w = f.contentWindow; if (!w || w.__masonPending !== undefined) return; w.__masonPending = 0; var of = w.fetch; if (of) w.fetch = function () { w.__masonPending++; return of.apply(this, arguments).finally(function () { w.__masonPending--; }); }; var X = w.XMLHttpRequest; if (X) { var os = X.prototype.send; X.prototype.send = function () { w.__masonPending++; this.addEventListener('loadend', function () { w.__masonPending--; }); return os.apply(this, arguments); }; } } async function settle() { var t = Date.now(); await sleep(50); while (((f.contentWindow || {}).__masonPending || 0) > 0 && Date.now() - t < 15000) await sleep(50); }
  try {
    var steps = JSON.parse(decodeURIComponent(escape(atob(q.get('steps') || 'W10='))));
    var captured = null;
    function unlabel(v) { var a = v.indexOf(':'), b = v.indexOf(String.fromCharCode(10)), i = a < 0 ? b : b < 0 ? a : Math.min(a, b); return i > 0 && i <= 64 && /^[A-Za-z -]+$/.test(v.slice(0, i)) ? v.slice(i + 1).trim() : v; }
    function cents(t) { var n = Number(String(t).replace(/[$, ]/g, '')); return isNaN(n) ? null : Math.round(n * 100); }
    function amount(v) { var t = unlabel(v).replace(/[ ]/g, ''); return /^-?[$]?-?[0-9][0-9,]*([.][0-9]+)?$/.test(t) ? cents(t) : null; }
    function hasId(v, prefix) { if (v.length === 0 || v.length > 200) return false; var id = prefix.length > 0 && v.indexOf(prefix) === 0 ? v : unlabel(v); return id.indexOf(prefix) === 0 && id.length > prefix.length; }
    if (steps.length && steps[0].action === 'viewport') { f.style.width = Number(steps[0].width) + 'px'; steps.shift(); }
    await new Promise(function (r) { f.onload = r; f.src = q.get('page'); }); track();
    await sleep(300);
    function doc() { return f.contentDocument; }
    function find(s) {
      if (s.selector) return doc().querySelector(s.selector);
      var want = String(s.text || '').trim().toLowerCase();
      var all = Array.prototype.slice.call(doc().querySelectorAll('button,a,input,select,textarea,label,summary,[role=button],[onclick],li,td,th,span,p,h1,h2,h3,h4,div'));
      function label(e) { return String(e.innerText || e.value || e.placeholder || e.getAttribute('aria-label') || '').trim().toLowerCase(); }
      return all.filter(function (e) { return label(e) === want; })[0] || all.filter(function (e) { return e.children.length === 0 && label(e).indexOf(want) >= 0; })[0] || null;
    }
    for (var i = 0; i < steps.length; i++) {
      var s = steps[i], r = { action: s.action, ok: false, detail: '' };
      try {
        var body = function () { return String(doc().body.innerText || ''); };
        if (s.action === 'click') { var e = find(s); if (!e) throw new Error('nothing on the page matches'); e.click(); await sleep(s.wait || 300); await settle(); r.ok = true; }
        else if (s.action === 'fill') {
          var t = find(s); if (!t) throw new Error('nothing on the page matches');
          if (t.tagName === 'LABEL' && t.control) t = t.control;
          t.focus(); t.value = String(s.value == null ? '' : s.value);
          t.dispatchEvent(new Event('input', { bubbles: true })); t.dispatchEvent(new Event('change', { bubbles: true })); r.ok = true;
        }
        else if (s.action === 'expect_text') { r.ok = body().indexOf(String(s.text)) >= 0; if (!r.ok) r.detail = 'the page does not show it'; }
        else if (s.action === 'expect_no_text') { r.ok = body().indexOf(String(s.text)) < 0; if (!r.ok) r.detail = 'the page shows it'; }
        else if (s.action === 'expect_heading') { var want = String(s.text).trim(); r.ok = Array.prototype.slice.call(doc().querySelectorAll('h1,h2,h3,h4,h5,h6,[role=heading]')).some(function (e) { return e.getClientRects().length > 0 && String(e.innerText || '').trim() === want; }); if (!r.ok) r.detail = 'no visible heading reads exactly that'; }
        else if (s.action === 'expect_canvas') {
          // Give requestAnimationFrame loops time to draw, then count the colours (to 5 bits a channel, at most 64) each visible canvas shows.
          // Virtual time runs ahead of real frames, so the wait also lasts until the page has had a few real frames.
          await sleep(1500);
          var cw = f.contentWindow, frames = 0;
          for (var tries = 0; frames < 3 && tries < 40; tries++) await Promise.race([new Promise(function (done) { cw.requestAnimationFrame(function () { frames++; done(); }); }), sleep(100)]);
          var cd = doc(), width = parseInt(f.style.width, 10) || 1280, canvases = [];
          Array.prototype.slice.call(cd.querySelectorAll('canvas')).forEach(function (c) {
            var rect = c.getBoundingClientRect(), st = cw.getComputedStyle(c);
            if (rect.width < 2 || rect.height < 2 || st.visibility === 'hidden' || st.display === 'none') return;
            var w = Math.min(c.width, 256), h = Math.min(c.height, 256); if (!w || !h) { canvases.push({ id: c.id || '', colors: 0 }); return; }
            var t = cd.createElement('canvas'); t.width = w; t.height = h; var g = t.getContext('2d');
            try { g.drawImage(c, 0, 0, w, h); } catch (e) { canvases.push({ id: c.id || '', colors: 0 }); return; }
            var px = g.getImageData(0, 0, w, h).data, seen = new Set(); for (var k = 0; k < px.length && seen.size < 64; k += 4) seen.add((px[k] >> 3) << 10 | (px[k + 1] >> 3) << 5 | (px[k + 2] >> 3));
            canvases.push({ id: c.id || '', colors: seen.size });
          });
          if ((cw.__masonWebgl || '') === 'unavailable') throw new Error('The page asked for WebGL and the check browser could not provide it, so the canvas could not be checked.');
          if (!canvases.length) throw new Error('No visible canvas at ' + width + 'px.');
          var best = canvases.reduce(function (a, b) { return b.colors > a.colors ? b : a; });
          var name = best.id ? 'canvas #' + best.id : 'the canvas';
          if (best.colors < 2) throw new Error(name.charAt(0).toUpperCase() + name.slice(1) + ' shows a single colour at ' + width + 'px: nothing visible is drawn.');
          r.ok = true; r.detail = name + ' draws ' + (best.colors >= 64 ? '64+' : String(best.colors)) + ' colours';
        }
        else if (s.action === 'wait') { await sleep(Math.min(Number(s.ms) || 500, 5000)); r.ok = true; }
        else if (s.action === 'scroll') {
          if (s.selector || s.text) { var se = find(s); if (!se) throw new Error('nothing on the page matches'); se.scrollIntoView({ block: 'center' }); }
          else f.contentWindow.scrollBy(0, Number(s.y) || 400);
          await sleep(150); r.ok = true;
        }
        else if (s.action === 'press') {
          var key = String(s.key || 'Enter'), te = (s.selector || s.text) ? find(s) : (doc().activeElement || doc().body); if (!te) throw new Error('nothing on the page matches');
          if (te.focus) te.focus();
          ['keydown', 'keypress', 'keyup'].forEach(function (type) { te.dispatchEvent(new KeyboardEvent(type, { key: key, bubbles: true, cancelable: true })); });
          if (key === 'Enter' && te.form && te.form.requestSubmit) te.form.requestSubmit();
          await sleep(s.wait || 200); await settle(); r.ok = true;
        }
        else if (s.action === 'hover') {
          var he = find(s); if (!he) throw new Error('nothing on the page matches');
          ['mouseover', 'mouseenter', 'mousemove'].forEach(function (type) { he.dispatchEvent(new MouseEvent(type, { bubbles: type !== 'mouseenter' })); });
          await sleep(200); r.ok = true;
        }
        else if (s.action === 'screenshot') { out.screenshot = true; r.ok = true; }
        else if (s.action === 'accept') {
          var op = s.op, target = String(s.target || ''), expected = String(s.value == null ? '' : s.value);
          var nodes = function () { return target ? Array.prototype.slice.call(doc().querySelectorAll(target)).filter(function (e) { return e.getClientRects().length > 0; }) : []; };
          r.action = op + (target ? ' ' + target : '');
          if (op === 'reload') {
            out.errors = out.errors.concat((f.contentWindow.__masonErrors || []).slice(0, 20));
            await new Promise(function (done) { f.onload = done; f.contentWindow.location.reload(); }); track();
            await sleep(300); r.ok = true;
          } else if (op === 'click' || op === 'double_click' || op === 'click_if_enabled' || op === 'fill') {
            var n = nodes()[0]; if (!n) throw new Error('nothing visible matches');
            if (op === 'click') n.click();
            else if (op === 'double_click') { n.click(); n.click(); n.dispatchEvent(new MouseEvent('dblclick', { bubbles: true })); }
            else if (op === 'click_if_enabled') { if (!n.disabled) n.click(); }
            else { n.focus(); n.value = expected; n.dispatchEvent(new Event('input', { bubbles: true })); n.dispatchEvent(new Event('change', { bubbles: true })); n.blur(); }
            await sleep(150); await settle(); r.ok = true;
          } else {
            var started = Date.now(), actual = '', count = 0;
            while (true) {
              var values = nodes().map(function (e) { return String(e.innerText || '').trim(); });
              count = values.length; actual = count === 1 ? values[0] : values.slice(0, 8).join(' | ');
              var pass = false;
              if (op === 'count_distinct') { var seen = {}; values.forEach(function (v) { seen[v.toLowerCase()] = 1; }); pass = count === Number(expected) && values.every(function (v) { return v.length > 0; }) && Object.keys(seen).length === count; }
              else if (op === 'empty') pass = count === 0 || (count === 1 && actual.length === 0);
              else if (op === 'shelf_price') { var m = /[$][ ]*([0-9]+([.][0-9]{1,2})?)/.exec(actual); pass = count === 1 && !!m && cents(m[1]) === cents(expected); }
              else if (op === 'money') pass = count === 1 && amount(actual) !== null && amount(actual) === cents(expected);
              else if (op === 'text') pass = count === 1 && actual === expected;
              else if (op === 'capture') pass = count === 1 && hasId(actual, expected);
              else if (op === 'same') pass = count === 1 && actual === captured;
              else if (op === 'new_id') pass = count === 1 && hasId(actual, expected) && unlabel(actual) !== unlabel(captured || '');
              else throw new Error('unknown step');
              if (pass) break;
              if (Date.now() - started >= 2200) throw new Error("expected '" + (op === 'same' ? captured : expected) + "', observed '" + actual.slice(0, 160) + "' (" + count + ' visible)');
              await sleep(75);
            }
            if (op === 'capture' || op === 'new_id') captured = actual;
            r.ok = true; r.detail = actual.slice(0, 160);
          }
        }
        else throw new Error('unknown action; use click, fill, scroll, press, hover, screenshot, expect_text, expect_no_text, expect_heading, expect_canvas or wait');
      } catch (error) { r.detail = String(error && error.message || error); }
      out.steps.push(r);
      if (!r.ok) break;
    }
    out.title = doc().title; out.text = String(doc().body.innerText || '').slice(0, 6000);
    out.errors = out.errors.concat((f.contentWindow.__masonErrors || []).slice(0, 20));
    out.console = (f.contentWindow.__masonConsole || []).slice(0, 40);
    out.controls = Array.prototype.slice.call(doc().querySelectorAll('button,a[href],input:not([type=hidden]):not([type=password]),select,textarea,[role=button]')).filter(function (e) { return e.getClientRects().length > 0; }).slice(0, 64).map(function (e) {
      var kind = e.tagName.toLowerCase(), selector = e.id ? '#' + e.id : kind + (e.name ? '[name="' + e.name + '"]' : '');
      return selector + ' | ' + kind + ' | ' + String(e.getAttribute('aria-label') || e.innerText || e.placeholder || e.value || e.name || e.type || '').trim().replace(/\s+/g, ' ').slice(0, 80);
    });
  } catch (error) { out.errors.push('The check could not run: ' + String(error && error.message || error)); }
  done();
})();
</script>
)html";

const char* const kAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

std::string base64(const std::string& data) {
    std::string out;
    for (size_t i = 0; i < data.size(); i += 3) {
        const unsigned a = static_cast<unsigned char>(data[i]);
        const unsigned b = i + 1 < data.size() ? static_cast<unsigned char>(data[i + 1]) : 0;
        const unsigned c = i + 2 < data.size() ? static_cast<unsigned char>(data[i + 2]) : 0;
        out += kAlphabet[a >> 2];
        out += kAlphabet[((a & 3) << 4) | (b >> 4)];
        out += i + 1 < data.size() ? kAlphabet[((b & 15) << 2) | (c >> 6)] : '=';
        out += i + 2 < data.size() ? kAlphabet[c & 63] : '=';
    }
    return out;
}

std::string unbase64(const std::string& text) {
    std::string out;
    unsigned buffer = 0;
    int bits = 0;
    for (const char c : text) {
        const char* at = std::strchr(kAlphabet, c);
        if (c == '=' || !at || !c) continue;
        buffer = (buffer << 6) | static_cast<unsigned>(at - kAlphabet);
        bits += 6;
        if (bits >= 8) {
            bits -= 8;
            out += static_cast<char>((buffer >> bits) & 0xFF);
        }
    }
    return out;
}

std::string percent_decode(const std::string& text) {
    std::string out;
    for (size_t i = 0; i < text.size(); i++) {
        if (text[i] == '%' && i + 2 < text.size() && std::isxdigit(static_cast<unsigned char>(text[i + 1])) && std::isxdigit(static_cast<unsigned char>(text[i + 2]))) {
            out += static_cast<char>(std::stoi(text.substr(i + 1, 2), nullptr, 16));
            i += 2;
        } else {
            out += text[i];
        }
    }
    return out;
}

std::string percent_encode(const std::string& text) {
    static const char* const hex = "0123456789ABCDEF";
    std::string out;
    for (const unsigned char c : text) {
        if (std::isalnum(c) || c == '-' || c == '_' || c == '.' || c == '~' || c == '/') out += static_cast<char>(c);
        else { out += '%'; out += hex[c >> 4]; out += hex[c & 15]; }
    }
    return out;
}

std::string content_type(const std::string& path) {
    std::string kind = fs::path(path).extension().string();
    if (!kind.empty()) kind = to_lower(kind.substr(1));
    static const std::pair<const char*, const char*> known[] = {
        {"html", "text/html; charset=utf-8"}, {"htm", "text/html; charset=utf-8"}, {"js", "text/javascript; charset=utf-8"}, {"mjs", "text/javascript; charset=utf-8"},
        {"css", "text/css; charset=utf-8"}, {"json", "application/json"}, {"map", "application/json"}, {"svg", "image/svg+xml"}, {"png", "image/png"},
        {"jpg", "image/jpeg"}, {"jpeg", "image/jpeg"}, {"gif", "image/gif"}, {"webp", "image/webp"}, {"ico", "image/x-icon"}, {"woff2", "font/woff2"}, {"woff", "font/woff"},
        {"txt", "text/plain; charset=utf-8"}, {"md", "text/plain; charset=utf-8"}, {"csv", "text/plain; charset=utf-8"}, {"wasm", "application/wasm"},
    };
    for (const auto& [extension, type] : known) {
        if (kind == extension) return type;
    }
    return "application/octet-stream";
}

/// A server on 127.0.0.1 that answers GET requests for project files until it is destroyed.
class Server {
public:
    explicit Server(const Workspace& workspace) : workspace_(workspace) {
        listener_ = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_addr.s_addr = inet_addr("127.0.0.1");
        socklen_t length = sizeof address;
        if (listener_ < 0 || bind(listener_, reinterpret_cast<sockaddr*>(&address), sizeof address) != 0 || getsockname(listener_, reinterpret_cast<sockaddr*>(&address), &length) != 0 ||
            listen(listener_, 16) != 0) {
            if (listener_ >= 0) close(listener_);
            throw Error("The page server could not start.");
        }
        port_ = ntohs(address.sin_port);
        thread_ = std::thread([this] { serve(); });
    }
    ~Server() {
        stopped_ = true;
        shutdown(listener_, SHUT_RDWR);
        close(listener_);
        if (thread_.joinable()) thread_.join();
    }
    int port() const { return port_; }

private:
    void serve() {
        while (!stopped_) {
            const int client = accept4(listener_, nullptr, nullptr, SOCK_CLOEXEC);
            if (client < 0) return;
            if (!stopped_) handle(client);
            close(client);
        }
    }
    void handle(int client) {
        timeval timeout{5, 0};
        setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof timeout);
        std::string request;
        char buffer[4096];
        while (request.size() < 16384 && request.find("\r\n\r\n") == std::string::npos) {
            const ssize_t count = recv(client, buffer, sizeof buffer, 0);
            if (count <= 0) break;
            request.append(buffer, static_cast<size_t>(count));
        }
        const std::vector<std::string> parts = split(request.substr(0, request.find("\r\n")), ' ', false);
        Reply reply{405, "text/plain; charset=utf-8", "Only GET is served."};
        if (parts.size() >= 2 && (parts[0] == "GET" || parts[0] == "HEAD")) reply = respond(parts[1], workspace_);
        std::string wire = "HTTP/1.1 " + std::to_string(reply.status) + (reply.status >= 200 && reply.status < 400 ? " OK" : " Error") + "\r\nContent-Type: " + reply.content_type +
                           "\r\nContent-Length: " + std::to_string(reply.body.size()) + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        if (parts.empty() || parts[0] != "HEAD") wire += reply.body;
        size_t sent = 0;
        while (sent < wire.size()) {
            const ssize_t count = send(client, wire.data() + sent, wire.size() - sent, MSG_NOSIGNAL);
            if (count <= 0) break;
            sent += static_cast<size_t>(count);
        }
    }

    Workspace workspace_;
    int listener_ = -1, port_ = 0;
    std::atomic<bool> stopped_{false};
    std::thread thread_;
};

}  // namespace

bool Result::passed() const {
    return errors.empty() && std::all_of(steps.begin(), steps.end(), [](const Step& step) { return step.ok; });
}

std::string find() {
    std::vector<std::string> candidates;
    if (const char* named = std::getenv("MASON_BROWSER"); named && *named) candidates.push_back(named);
    for (const char* folder : {"/usr/bin", "/usr/local/bin", "/snap/bin", "/opt/google/chrome"}) {
        for (const char* name : {"google-chrome", "google-chrome-stable", "chromium", "chromium-browser", "microsoft-edge", "brave-browser", "chrome"}) {
            candidates.push_back(std::string(folder) + "/" + name);
        }
    }
    for (const std::string& candidate : candidates) {
        std::error_code failure;
        if (access(candidate.c_str(), X_OK) == 0 && !fs::is_directory(candidate, failure)) return candidate;
    }
    return "";
}

std::string with_recorder(const std::string& html) {
    // After the doctype when there is one, so the page keeps its rendering mode.
    static const std::regex doctype("<!doctype[^>]*>", std::regex::icase);
    std::smatch match;
    std::string page = html;
    if (std::regex_search(page, match, doctype)) page.insert(static_cast<size_t>(match.position(0) + match.length(0)), kRecorder);
    else page = kRecorder + page;
    return page;
}

Reply respond(const std::string& target, const Workspace& workspace) {
    const std::string path = target.substr(0, target.find('?'));
    if (path == "/__mason/harness") return {200, "text/html; charset=utf-8", kHarness};
    std::string relative = percent_decode(path);
    relative.erase(0, relative.find_first_not_of('/'));
    if (relative.empty() || relative.back() == '/') relative += "index.html";
    std::optional<std::string> data;
    try {
        data = workspace.data(relative);
    } catch (const std::exception&) {
        // Outside the project, or excluded content.
    }
    if (!data) return {404, "text/plain; charset=utf-8", "Not in the project."};
    const std::string kind = content_type(relative);
    if (starts_with(kind, "text/html") && is_valid_utf8(*data)) {
        return {200, kind, with_recorder(*data)};
    }
    return {200, kind, *data};
}

Result run(const Workspace& workspace, const std::string& page, const json& steps, const CancelToken& cancel, const fs::path& screenshot) {
    const std::string program = find();
    if (program.empty()) {
        throw Error("No Chrome, Chromium, Edge or Brave was found on this computer, so the page cannot be checked. Install one, or set MASON_BROWSER to its program.");
    }
    std::string kind = fs::path(page).extension().string();
    if ((!workspace.exists(page) || (to_lower(kind) != ".html" && to_lower(kind) != ".htm"))) throw Error(page + " is not an HTML file in the project.");
    if (!steps.is_array() || steps.size() > 40) throw Error("steps must be a list of at most 40 steps.");

    Server server(workspace);
    struct Cleanup {
        fs::path folder;
        ~Cleanup() { std::error_code ignored; fs::remove_all(folder, ignored); }
    };
    const std::string address = "http://127.0.0.1:" + std::to_string(server.port()) + "/__mason/harness?page=" + replace_all(percent_encode("/" + page), "/", "%2F") + "&steps=" +
                                replace_all(replace_all(base64(steps.dump()), "+", "%2B"), "=", "%3D");
    // One headless browser run: the page's DOM with the result in it, or (picture) a PNG of the page after the steps.
    const auto launch = [&](bool picture) -> std::pair<std::string, bool> {
        const fs::path profile = fs::temp_directory_path() / ("mason-browser-" + new_id().substr(0, 12));
        const Cleanup cleanup{profile};
        // No profile, no extensions, no first-run screens, and no name resolves except this computer.
        std::vector<std::string> arguments = {program, "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-sync",
                                              "--mute-audio", "--user-data-dir=" + profile.string(), "--host-resolver-rules=MAP * ~NOTFOUND , EXCLUDE 127.0.0.1", "--window-size=1320,900",
                                              "--virtual-time-budget=20000",
                                              // Software WebGL (SwiftShader) for canvas checks; only local pages load, as the network is blocked above.
                                              // Under virtual time animation frames are rare unless the frame rate is unlimited.
                                              "--enable-unsafe-swiftshader", "--disable-frame-rate-limit"};
        // Chromium takes either the DOM or a picture in one run, so the picture is a second run of the same steps.
        if (picture) arguments.push_back("--screenshot=" + screenshot.string());
        else arguments.push_back("--dump-dom");
        arguments.push_back(address);
        int out[2];
        if (pipe2(out, O_CLOEXEC) != 0) throw Error("The browser could not start.");
        std::vector<char*> argv;
        for (std::string& argument : arguments) argv.push_back(argument.data());
        argv.push_back(nullptr);
        const pid_t child = fork();
        if (child < 0) { close(out[0]); close(out[1]); throw Error("The browser could not start."); }
        if (child == 0) {
            setsid();
            const int null = open("/dev/null", O_RDWR);
            dup2(null, STDIN_FILENO);
            dup2(out[1], STDOUT_FILENO);
            dup2(null, STDERR_FILENO);
            execv(argv[0], argv.data());
            _exit(127);
        }
        close(out[1]);
        std::string dom;
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(browser_seconds());
        bool stopped = false;
        char buffer[8192];
        while (true) {
            pollfd waiting{out[0], POLLIN, 0};
            if (poll(&waiting, 1, 200) > 0) {
                const ssize_t count = read(out[0], buffer, sizeof buffer);
                if (count <= 0) break;
                if (dom.size() < 8 * 1024 * 1024) dom.append(buffer, static_cast<size_t>(count));
            }
            if (is_cancelled(cancel) || std::chrono::steady_clock::now() > deadline) { stopped = true; break; }
        }
        close(out[0]);
        int status = 0;
        // A picture is written after the browser closes its output: let it finish before it is stopped.
        bool ended = false;
        while (picture && !stopped && !is_cancelled(cancel) && std::chrono::steady_clock::now() < deadline) {
            if (waitpid(child, &status, WNOHANG) == child) { ended = true; break; }
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
        kill(-child, SIGKILL);
        if (!ended) waitpid(child, &status, 0);
        check_cancel(cancel);
        return std::make_pair(dom, stopped);

    };
    // A headless browser now and then hangs before it loads the page, more often on a busy computer. The project's
    // files have no state to change, so one fresh browser is tried before the page is reported as not loading.
    json object;
    bool stopped = false;
    for (int attempt = 0; attempt < 2; ++attempt) {
        std::string dom;
        std::tie(dom, stopped) = launch(false);
        const size_t start = dom.find("MASON:");
        const size_t end = start == std::string::npos ? std::string::npos : dom.find(":MASON", start + 6);
        object = end == std::string::npos ? json() : json::parse(unbase64(dom.substr(start + 6, end - start - 6)), nullptr, false);
        if (object.is_object() || !stopped) break;
    }
    if (object.is_object() && !screenshot.empty()) launch(true);
    if (!object.is_object()) {
        throw Error("The browser gave no result for " + page + (stopped ? ". It did not finish within " + std::to_string(browser_seconds()) + " seconds." : ". It may have been stopped, or it could not load the page."));
    }
    Result result;
    result.title = object.value("title", "");
    result.text = object.value("text", "");
    if (object.contains("errors") && object["errors"].is_array()) {
        for (const json& item : object["errors"]) {
            if (item.is_string()) result.errors.push_back(item.get<std::string>());
        }
    }
    if (object.contains("controls") && object["controls"].is_array()) {
        for (const json& item : object["controls"]) {
            if (item.is_string()) result.controls.push_back(item.get<std::string>());
        }
    }
    if (object.contains("steps") && object["steps"].is_array()) {
        for (const json& item : object["steps"]) {
            if (item.is_object()) result.steps.push_back({item.value("action", ""), item.value("ok", false), item.value("detail", "")});
        }
    }
    if (object.contains("console") && object["console"].is_array()) {
        for (const json& item : object["console"]) {
            if (item.is_string()) result.console.push_back(item.get<std::string>());
        }
    }
    return result;
}

json offered_steps(const json& steps) {
    if (!steps.is_array()) return steps;
    json kept = json::array();
    for (json step : steps) {
        if (step.is_object() && step.contains("action") && step["action"].is_string()) {
            const std::string action = step["action"].get<std::string>();
            if (action == "load" || action == "look" || action == "console") continue;
            if (action == "type") {
                step["action"] = "fill";
                if (!step.contains("value") && step.contains("text") && step.contains("selector")) {
                    step["value"] = step["text"];
                    step.erase("text");
                }
            }
        }
        kept.push_back(std::move(step));
    }
    return kept;
}

bool wants_screenshot(const json& steps) {
    if (!steps.is_array()) return false;
    return std::any_of(steps.begin(), steps.end(), [](const json& step) { return step.is_object() && step.value("action", "") == "screenshot"; });
}

std::string report(const Result& result, const std::string& page) {
    std::string text = std::string(result.passed() ? "PASSED" : "FAILED") + ": " + page + (result.title.empty() ? "" : "  ·  title: " + result.title);
    for (size_t i = 0; i < result.steps.size(); i++) {
        const Step& step = result.steps[i];
        text += "\n" + std::to_string(i + 1) + ". " + step.action + ": " + (step.ok ? "ok" : "FAILED" + (step.detail.empty() ? "" : " (" + step.detail + ")"));
    }
    if (!result.errors.empty()) {
        text += "\nScript errors:";
        for (const std::string& error : result.errors) text += "\n  " + error;
    }
    if (!result.console.empty()) {
        text += "\nConsole:";
        for (const std::string& line : result.console) text += "\n  " + line;
    }
    if (!result.controls.empty()) {
        text += "\nControls (selector | kind | label):";
        for (const std::string& control : result.controls) text += "\n  " + control;
    }
    text += "\nWhat the page shows:\n" + (result.text.empty() ? std::string("  (nothing)") : result.text);
    return text;
}

struct PageServer::Impl {
    Workspace workspace;
    Server server;
    explicit Impl(const Workspace& project) : workspace(project), server(workspace) {}
};

PageServer::PageServer(const Workspace& workspace) : impl_(std::make_unique<Impl>(workspace)) {}
PageServer::~PageServer() = default;
int PageServer::port() const { return impl_->server.port(); }
std::string PageServer::address_of(const std::string& page) const { return "http://127.0.0.1:" + std::to_string(port()) + "/" + percent_encode(page); }

}  // namespace mason::browser
