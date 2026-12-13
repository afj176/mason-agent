#include "browser.hpp"
#include "model.hpp"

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
        else if (s.action === 'capture') {
          // The element with its computed styles inlined (only what differs from a plain element of its kind), and the
          // pictures it uses, fetched as data so Mason can save them under design/assets/ (design-tools.md §3).
          var ce = s.selector ? doc().querySelector(s.selector) : null; if (!ce) throw new Error('nothing on the page matches');
          var cwin = f.contentWindow, clone = ce.cloneNode(true);
          var from = [ce].concat(Array.prototype.slice.call(ce.querySelectorAll('*'))), into = [clone].concat(Array.prototype.slice.call(clone.querySelectorAll('*')));
          var probe = document.createElement('div'); probe.style.cssText = 'position:absolute;left:-99999px;top:0'; document.body.appendChild(probe);
          var plain = {}, pics = [], named = {};
          var defaults = function (tag) { if (plain[tag]) return plain[tag]; var e = document.createElement(tag); probe.appendChild(e); var cs = getComputedStyle(e), m = {}; for (var k = 0; k < cs.length; k++) m[cs[k]] = cs.getPropertyValue(cs[k]); plain[tag] = m; return m; };
          var picture = function (url) {
            if (!url || /^data:/.test(url)) return url;
            var abs = new URL(url, cwin.location.href).href; if (named[abs]) return named[abs];
            var name = (abs.split('?')[0].split('#')[0].split('/').pop() || 'picture').replace(/[^A-Za-z0-9._-]/g, '-'), n = name, k = 2;
            while (pics.some(function (p) { return p.name === n; })) n = (k++) + '-' + name;
            named[abs] = 'assets/' + n; pics.push({ name: n, url: abs }); return named[abs];
          };
          for (var ci = 0; ci < from.length; ci++) {
            var cs = cwin.getComputedStyle(from[ci]), base = defaults(from[ci].tagName.toLowerCase()), css = [];
            for (var cj = 0; cj < cs.length; cj++) {
              var key = cs[cj], v = cs.getPropertyValue(key); if (base[key] === v) continue;
              if (/url\(/.test(v)) v = v.replace(/url\("?([^")]+)"?\)/g, function (m, u) { return 'url("' + picture(u) + '")'; });
              css.push(key + ':' + v);
            }
            into[ci].setAttribute('style', css.join(';'));
            if (from[ci].tagName === 'IMG') { into[ci].setAttribute('src', picture(from[ci].currentSrc || from[ci].src)); into[ci].removeAttribute('srcset'); }
          }
          probe.remove();
          var saved = [];
          for (var pi = 0; pi < pics.length; pi++) {
            try {
              var blob = await (await cwin.fetch(pics[pi].url)).blob();
              if (blob.size > 1536 * 1024) continue;
              var data = await new Promise(function (done) { var fr = new FileReader(); fr.onload = function () { done(fr.result); }; fr.onerror = function () { done(''); }; fr.readAsDataURL(blob); });
              if (data) saved.push({ name: pics[pi].name, data: data });
            } catch (e) {}
          }
          out.captures = (out.captures || []).concat([{ selector: s.selector, html: clone.outerHTML, elements: from.length, pictures: saved }]);
          r.ok = true; r.detail = from.length + ' elements';
        }
        else if (s.action === 'accept') {
          var op = s.op, target = String(s.target || ''), expected = String(s.value == null ? '' : s.value);
          var nodes = function () { return target ? Array.prototype.slice.call(doc().querySelectorAll(target)).filter(function (e) { return e.getClientRects().length > 0 && e.ownerDocument.defaultView.getComputedStyle(e).visibility === "visible"; }) : []; };
          r.action = op + (target ? ' ' + target : '');
          if (op === 'reload') {
            out.errors = out.errors.concat((f.contentWindow.__masonErrors || []).slice(0, 20));
            await new Promise(function (done) { f.onload = done; f.contentWindow.location.reload(); }); track();
            await sleep(300); r.ok = true;
          } else if (op === 'click' || op === 'double_click' || op === 'click_if_enabled' || op === 'fill') {
            var matches = nodes(); if (matches.length !== 1) throw new Error('expected one visible match'); var n = matches[0];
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
        else throw new Error('unknown action; use click, fill, scroll, press, hover, screenshot, capture, expect_text, expect_no_text, expect_heading, expect_canvas or wait');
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

// The page that renders one design frame at its size (design-tools.md §9.2). Without shot it reports the frame's
// console, what overflows its width, the requests that left this computer and where a region is; with shot it only
// shows the frame (or the region of it) at the top left, for the picture.
const char* const kDesignHarness = R"html(<!doctype html><meta charset="utf-8"><title>Mason design</title>
<style>html,body{margin:0;padding:0;overflow:hidden;background:#fff}#box{position:relative;overflow:hidden}#f{border:0;display:block;position:absolute;left:0;top:0;background:#fff}</style>
<div id="box"><iframe id="f"></iframe></div><pre id="mason-result"></pre>
<script>
(async function () {
  var q = new URLSearchParams(location.search), f = document.getElementById('f'), box = document.getElementById('box');
  var w = Number(q.get('w')) || 1440, h = Number(q.get('h')) || 900, shot = q.get('shot') === '1';
  var x = Number(q.get('x')) || 0, y = Number(q.get('y')) || 0, rw = Number(q.get('rw')) || w, rh = Number(q.get('rh')) || h;
  box.style.width = (shot ? rw : w) + 'px'; box.style.height = (shot ? rh : h) + 'px';
  f.style.width = w + 'px'; f.style.height = (shot && q.has('full') ? rh : h) + 'px';
  var region = q.get('region');
  if (shot) { f.style.left = -x + 'px'; f.style.top = -y + 'px'; document.getElementById('mason-result').style.display = 'none'; }
  await new Promise(function (r) { f.onload = r; f.src = q.get('page'); });
  await new Promise(function (r) { setTimeout(r, 400); });
  if (shot) {
    // The picture of a region is cropped to the element's box: scrolled to it when it starts below the frame.
    if (region) {
      try {
        var sw = f.contentWindow, se = f.contentDocument.querySelector(region);
        if (se) {
          var sr = se.getBoundingClientRect();
          if (sr.top < 0 || sr.top >= h) { sw.scrollTo(0, Math.max(0, sr.top + sw.scrollY)); sr = se.getBoundingClientRect(); }
          f.style.left = -Math.max(0, Math.floor(sr.left)) + 'px'; f.style.top = -Math.max(0, Math.floor(sr.top)) + 'px';
        }
      } catch (e) {}
    }
    return;
  }
  var out = { console: [], overflow: [], requests: [], region: null, shows: [] };
  try {
    var win = f.contentWindow, d = f.contentDocument;
    out.pageHeight = Math.max(d.documentElement.scrollHeight, d.body ? d.body.scrollHeight : 0);
    out.console = (win.__masonErrors || []).slice(0, 20).concat((win.__masonConsole || []).slice(0, 20));
    // The part of an element you can see (docs/design/run-fixes.md §5): its box cut by every ancestor that clips it
    // (overflow hidden, clip, auto or scroll, and clip-path inset). Hidden, see-through and empty boxes have none.
    function visible(e) {
      var st = win.getComputedStyle(e);
      if (st.display === 'none' || st.visibility === 'hidden' || st.visibility === 'collapse' || Number(st.opacity) === 0) return null;
      var r = e.getBoundingClientRect();
      if (r.width <= 0 || r.height <= 0) return null;
      var v = { left: r.left, top: r.top, right: r.right, bottom: r.bottom };
      var fixed = st.position === 'fixed', skip = st.position === 'absolute' ? e.offsetParent : null;
      for (var a = e.parentElement; a && a !== d.documentElement; a = a.parentElement) {
        var s = win.getComputedStyle(a);
        if (Number(s.opacity) === 0 || s.display === 'none') return null;
        // A fixed box is cut only by the frame; an absolute one only by its containing block and what holds that.
        var clips = !fixed && !skip && a !== d.body;
        if (skip && a === skip) { skip = null; clips = !fixed && a !== d.body; }
        if (clips) {
          var ar = a.getBoundingClientRect();
          if (/hidden|clip|auto|scroll/.test(s.overflowX) || /^inset\(/.test(s.clipPath || '')) { v.left = Math.max(v.left, ar.left); v.right = Math.min(v.right, ar.right); }
          if (/hidden|clip|auto|scroll/.test(s.overflowY) || /^inset\(/.test(s.clipPath || '')) { v.top = Math.max(v.top, ar.top); v.bottom = Math.min(v.bottom, ar.bottom); }
          if (v.right - v.left <= 0 || v.bottom - v.top <= 0) return null;
        }
        if (!skip && !fixed) { if (s.position === 'fixed') fixed = true; else if (s.position === 'absolute') skip = a.offsetParent; }
      }
      return v;
    }
    function sel(e) {
      var parts = [];
      while (e && e.nodeType === 1 && e !== d.body && e !== d.documentElement) {
        if (e.id) { parts.unshift('#' + e.id); break; }
        var s = e.tagName.toLowerCase(), c = String(e.getAttribute('class') || '').trim().split(/\s+/).filter(Boolean)[0];
        if (c) s += '.' + c;
        var same = e.parentElement ? Array.prototype.filter.call(e.parentElement.children, function (x) { return x.tagName === e.tagName; }) : [];
        if (same.length > 1) s += ':nth-of-type(' + (same.indexOf(e) + 1) + ')';
        parts.unshift(s); e = e.parentElement;
      }
      return parts.join(' > ') || 'body';
    }
    if (d.body) {
      var over = [];
      Array.prototype.forEach.call(d.body.querySelectorAll('*'), function (e) {
        if (over.length >= 10 || over.some(function (o) { return o.contains(e); })) return;
        // Only what shows counts: the visible part past the frame's right edge.
        var v = visible(e);
        if (v && v.right > w + 0.5) { over.push(e); out.overflow.push(sel(e) + ' is ' + Math.round(v.right - w) + 'px wider than the frame'); }
      });
    }
    // Requests that left the frame's own origin (and this computer); the frame's origin is never one of them.
    var origin = win.location.origin;
    (win.performance && win.performance.getEntriesByType ? win.performance.getEntriesByType('resource') : []).forEach(function (entry) {
      var u = String(entry.name || '');
      if (!/^https?:/i.test(u) || u === origin || u.indexOf(origin + '/') === 0) return;
      if (!/^https?:\/\/(127\.0\.0\.1|localhost|\[::1\])([:/]|$)/i.test(u)) out.requests.push(u);
    });
    var root = d.body, re = null;
    if (region) {
      try { re = d.querySelector(region); } catch (e) {}
      if (re) {
        root = re;
        var rr = re.getBoundingClientRect();
        out.region = { x: Math.max(0, Math.floor(rr.left)), y: Math.max(0, Math.floor(rr.top)), w: Math.max(1, Math.ceil(rr.width)), h: Math.max(1, Math.ceil(rr.height)) };
      }
      else out.regionMissing = true;
    }
    // What it shows: the frame (or the region's element first, with its own size and place) and the parts inside it.
    // aria-hidden decoration with a visible box is listed and marked, so a drawn picture is not taken for missing.
    if (root) {
      var clear = 'rgba(0, 0, 0, 0)', bg = function (e) { return win.getComputedStyle(e).backgroundColor; };
      var named = function (e) { var s = e.tagName.toLowerCase(), c = String(e.getAttribute('class') || '').trim().split(/\s+/).filter(Boolean)[0]; return e.id ? s + '#' + e.id : c ? s + '.' + c : s; };
      var line = function (e, v) {
        var decoration = e.getAttribute('aria-hidden') === 'true';
        var t = decoration ? '' : String(e.innerText || e.getAttribute('alt') || e.getAttribute('aria-label') || e.value || '').trim().replace(/\s+/g, ' ').slice(0, 70);
        return named(e) + ' at ' + Math.round(v.left) + ',' + Math.round(v.top) + ' ' + Math.round(v.right - v.left) + '×' + Math.round(v.bottom - v.top) + (t ? ' "' + t + '"' : '') + (bg(e) !== clear ? ' on ' + bg(e) : '') + (decoration ? ' (decoration)' : '');
      };
      if (root === d.body) {
        var page = bg(d.body) === clear ? bg(d.documentElement) : bg(d.body), body = win.getComputedStyle(d.body);
        out.shows.push('Page background ' + page + ', text ' + body.color + ', font ' + String(body.fontFamily).split(',')[0]);
      } else {
        var own = visible(root) || root.getBoundingClientRect();
        out.shows.push(line(root, own));
      }
      Array.prototype.forEach.call(root.querySelectorAll('header,nav,main,section,article,aside,footer,form,h1,h2,h3,button,a,img,svg,canvas,input,[aria-hidden="true"]'), function (e) {
        if (out.shows.length >= 40) return;
        // Inside decoration that is already listed: the decoration says it.
        var hidden = e.parentElement && e.parentElement.closest('[aria-hidden="true"]');
        if (hidden && root.contains(hidden) && hidden !== root) return;
        var v = visible(e);
        if (v) out.shows.push(line(e, v));
      });
    }
  } catch (error) { out.console.push('The frame could not be read: ' + String(error && error.message || error)); }
  // design-live.md §2 and §7: every element you can see, with its box and colours, to compare pages and name marks.
  try {
    var dd = f.contentDocument, ww = f.contentWindow;
    if (q.get('elements') === '1' && dd && dd.body) {
      var first = function (e) { return String(e.getAttribute('class') || '').trim().split(/\s+/).filter(Boolean)[0]; };
      var short = function (e) {
        var s = e.tagName.toLowerCase(), c = first(e);
        if (e.id) return '#' + e.id;
        if (c) return s + '.' + c;
        for (var p = e.parentElement; p && p !== dd.body; p = p.parentElement) {
          if (p.id) return '#' + p.id + ' ' + s;
          if (first(p)) return '.' + first(p) + ' ' + s;
        }
        return s;
      };
      out.elements = [];
      Array.prototype.forEach.call(dd.body.querySelectorAll('*'), function (e) {
        if (out.elements.length >= 400 || /^(script|style|meta|link|br|title|head)$/i.test(e.tagName)) return;
        var st = ww.getComputedStyle(e), r = e.getBoundingClientRect();
        if (st.display === 'none' || st.visibility === 'hidden' || Number(st.opacity) === 0 || r.width <= 0 || r.height <= 0) return;
        var own = Array.prototype.some.call(e.childNodes, function (n) { return n.nodeType === 3 && n.textContent.trim(); });
        out.elements.push({ selector: short(e), text: own ? String(e.innerText || '').trim().replace(/\s+/g, ' ').slice(0, 60) : '', x: Math.round(r.left + ww.scrollX), y: Math.round(r.top + ww.scrollY),
          width: Math.round(r.width), height: Math.round(r.height), color: st.color, background: st.backgroundColor, font: String(st.fontFamily).split(',')[0].replace(/["']/g, '').trim() });
      });
    }
  } catch (error) {}
  document.getElementById('mason-result').textContent = 'MASON:' + btoa(unescape(encodeURIComponent(JSON.stringify(out)))) + ':MASON';
})();
</script>
)html";

// The page Mason prints to PDF: each frame on its own page of its own size (design-tools.md §4.6).
const char* const kPrintHarness = R"html(<!doctype html><meta charset="utf-8"><title>Mason export</title>
<style>html,body{margin:0;padding:0}.mason-page{break-after:page;page-break-after:always;overflow:hidden}.mason-page:last-child{break-after:auto;page-break-after:auto}iframe{border:0;display:block}</style>
<script>
(function () {
  var q = new URLSearchParams(location.search), pages = JSON.parse(decodeURIComponent(escape(atob(q.get('pages') || 'W10=')))), rules = '';
  pages.forEach(function (p, i) { rules += '@page p' + i + '{size:' + p.w + 'px ' + p.h + 'px;margin:0}'; });
  document.write('<style>' + rules + '</style>');
  pages.forEach(function (p, i) { document.write('<div class="mason-page" style="page:p' + i + ';width:' + p.w + 'px;height:' + p.h + 'px"><iframe src="' + encodeURI(p.p) + '" style="width:' + p.w + 'px;height:' + p.h + 'px"></iframe></div>'); });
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
        {"jpg", "image/jpeg"}, {"jpeg", "image/jpeg"}, {"gif", "image/gif"}, {"webp", "image/webp"}, {"ico", "image/x-icon"}, {"woff2", "font/woff2"}, {"woff", "font/woff"}, {"ttf", "font/ttf"}, {"otf", "font/otf"}, {"mp4", "video/mp4"}, {"webm", "video/webm"},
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
    /// With `upstream` ("http://127.0.0.1:5173"), every path but the harness's is fetched from that server on this
    /// computer, so a harness page can read a running preview as its own origin (design-live.md §2).
    explicit Server(const Workspace& workspace, std::string upstream = "") : workspace_(workspace), upstream_(std::move(upstream)) {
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
        if (parts.size() >= 2 && (parts[0] == "GET" || parts[0] == "HEAD")) reply = upstream_.empty() || starts_with(parts[1], "/__mason/") ? respond(parts[1], workspace_) : relay(parts[1]);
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

    /// A page of the running preview: its body, typed by its path (a module without an extension is JavaScript, a
    /// path without one is a page).
    Reply relay(const std::string& target) const {
        try {
            const HttpResponse fetched = http_get(upstream_ + target, {}, 20);
            const std::string path = target.substr(0, target.find('?'));
            std::string kind = content_type(path);
            const std::string extension = to_lower(fs::path(path).extension().string());
            if (extension.empty() || path.back() == '/') kind = starts_with(path, "/@") || starts_with(path, "/node_modules/") ? "text/javascript; charset=utf-8" : "text/html; charset=utf-8";
            else if (extension == ".ts" || extension == ".tsx" || extension == ".jsx" || extension == ".vue" || extension == ".svelte") kind = "text/javascript; charset=utf-8";
            if (starts_with(kind, "text/html") && is_valid_utf8(fetched.body)) return {static_cast<int>(fetched.status), kind, with_recorder(fetched.body)};
            return {static_cast<int>(fetched.status), kind, fetched.body};
        } catch (const std::exception&) {
            return {502, "text/plain; charset=utf-8", "The preview did not answer."};
        }
    }

    Workspace workspace_;
    std::string upstream_;
    int listener_ = -1, port_ = 0;
    std::atomic<bool> stopped_{false};
    std::thread thread_;
};

}  // namespace

/// One headless browser run of `address` with `extra` arguments: what it printed, and whether it was stopped. With
/// `waits_for_exit` (a picture or a PDF), the browser is let finish writing before it is stopped.
std::pair<std::string, bool> launch_browser(const std::string& program, const std::string& address, const std::vector<std::string>& extra, bool waits_for_exit, const CancelToken& cancel);
/// The result a harness page wrote into itself, or null.
json result_of(const std::string& dom);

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
    if (path == "/__mason/design") return {200, "text/html; charset=utf-8", kDesignHarness};
    if (path == "/__mason/print") return {200, "text/html; charset=utf-8", kPrintHarness};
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
    const std::string address = "http://127.0.0.1:" + std::to_string(server.port()) + "/__mason/harness?page=" + replace_all(percent_encode("/" + page), "/", "%2F") + "&steps=" +
                                replace_all(replace_all(base64(steps.dump()), "+", "%2B"), "=", "%3D");
    // One headless browser run: the page's DOM with the result in it, or (picture) a PNG of the page after the steps.
    // Chromium takes either the DOM or a picture in one run, so the picture is a second run of the same steps.
    const auto launch = [&](bool picture) -> std::pair<std::string, bool> {
        return launch_browser(program, address, {"--window-size=1320,900", picture ? "--screenshot=" + screenshot.string() : std::string("--dump-dom")}, picture, cancel);
    };
    // A headless browser now and then hangs before it loads the page, more often on a busy computer. The project's
    // files have no state to change, so one fresh browser is tried before the page is reported as not loading.
    json object;
    bool stopped = false;
    for (int attempt = 0; attempt < 2; ++attempt) {
        std::string dom;
        std::tie(dom, stopped) = launch(false);
        object = result_of(dom);
        if (object.is_object() || !stopped) break;
    }
    // A headless browser now and then ends without its picture on a busy computer: try again, with a short pause.
    if (object.is_object() && !screenshot.empty()) {
        for (int attempt = 0; attempt < 4; ++attempt) {
            if (attempt > 0) std::this_thread::sleep_for(std::chrono::milliseconds(300 * attempt));
            launch(true);
            std::error_code missing;
            if (fs::exists(screenshot, missing) && fs::file_size(screenshot, missing) > 0) break;
        }
    }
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
    if (object.contains("captures") && object["captures"].is_array()) {
        for (const json& item : object["captures"]) {
            if (!item.is_object()) continue;
            Capture capture{item.value("selector", ""), item.value("html", ""), item.value("elements", 0), {}};
            for (const json& picture : item.value("pictures", json::array())) {
                if (picture.is_object()) capture.pictures.emplace_back(picture.value("name", ""), picture.value("data", ""));
            }
            result.captures.push_back(std::move(capture));
        }
    }
    return result;
}

namespace {
struct Cleanup {
    fs::path folder;
    ~Cleanup() { std::error_code ignored; fs::remove_all(folder, ignored); }
};
}  // namespace

std::pair<std::string, bool> launch_browser(const std::string& program, const std::string& address, const std::vector<std::string>& extra, bool waits_for_exit, const CancelToken& cancel) {
        const bool picture = waits_for_exit;
        const fs::path profile = fs::temp_directory_path() / ("mason-browser-" + new_id().substr(0, 12));
        const Cleanup cleanup{profile};
        // No profile, no extensions, no first-run screens, and no name resolves except this computer.
        std::vector<std::string> arguments = {program, "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-sync",
                                              "--mute-audio", "--user-data-dir=" + profile.string(), "--host-resolver-rules=MAP * ~NOTFOUND , EXCLUDE 127.0.0.1",
                                              // The disposable headless profile must not wait on a desktop keyring in WSL or CI.
                                              "--password-store=basic", "--virtual-time-budget=20000",
                                              // Software WebGL (SwiftShader) for canvas checks; only local pages load, as the network is blocked above.
                                              "--enable-unsafe-swiftshader"};
        // Canvas checks need animation frames under virtual time. Uncapped frames can stall
        // Chrome's screenshot writer, so keep normal scheduling for PNG captures.
        if (std::none_of(extra.begin(), extra.end(), [](const std::string& arg) { return starts_with(arg, "--screenshot="); }))
            arguments.push_back("--disable-frame-rate-limit");
        arguments.insert(arguments.end(), extra.begin(), extra.end());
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
}

json result_of(const std::string& dom) {
    const size_t start = dom.find("MASON:");
    const size_t end = start == std::string::npos ? std::string::npos : dom.find(":MASON", start + 6);
    return end == std::string::npos ? json() : json::parse(unbase64(dom.substr(start + 6, end - start - 6)), nullptr, false);
}

namespace {
Render render_with(const Workspace& workspace, const std::string& upstream, const std::string& page, int width, int height, const std::string& region, const fs::path& picture, int scale,
                   bool elements, const CancelToken& cancel, bool full_page = false);
}  // namespace

Render render(const Workspace& workspace, const std::string& page, int width, int height, const std::string& region, const fs::path& picture, int scale, const CancelToken& cancel, bool full_page) {
    return render_with(workspace, "", page, width, height, region, picture, scale, false, cancel, full_page);
}

Render render_page(const Workspace& workspace, const std::string& page, int width, int height, const fs::path& picture, const CancelToken& cancel) {
    static const std::regex address("^https?://(127\\.0\\.0\\.1|localhost|\\[::1\\])(:[0-9]+)?(/.*)?$", std::regex::icase);
    std::smatch parts;
    if (std::regex_match(page, parts, address)) {
        const std::string host = to_lower(parts[1].str()) == "localhost" ? "127.0.0.1" : parts[1].str();
        const std::string path = parts[3].matched && !parts[3].str().empty() ? parts[3].str() : "/";
        return render_with(workspace, "http://" + host + parts[2].str(), path.substr(1), width, height, "", picture, 1, true, cancel);
    }
    if (starts_with(page, "http:") || starts_with(page, "https:")) throw Error(page + " is not on this computer: Compare opens the project's own preview.");
    return render_with(workspace, "", starts_with(page, "/") ? page.substr(1) : page, width, height, "", picture, 1, true, cancel);
}

namespace {
Render render_with(const Workspace& workspace, const std::string& upstream, const std::string& page, int width, int height, const std::string& region, const fs::path& picture, int scale,
                   bool elements, const CancelToken& cancel, bool full_page) {
    const std::string program = find();
    if (program.empty()) throw Error("No Chrome, Chromium, Edge or Brave was found on this computer, so the frame cannot be rendered. Install one, or set MASON_BROWSER to its program.");
    const std::string kind = to_lower(fs::path(page).extension().string());
    if (upstream.empty() && (!workspace.exists(page) || (kind != ".html" && kind != ".htm" && kind != ".svg"))) throw Error(page + " is not an HTML or SVG frame in the project.");
    width = std::clamp(width, 16, 7680);
    height = std::clamp(height, 16, 7680);
    Server server(workspace, upstream);
    const std::string base = "http://127.0.0.1:" + std::to_string(server.port()) + "/__mason/design?page=" + replace_all(percent_encode("/" + page), "/", "%2F") + "&w=" + std::to_string(width) +
                             "&h=" + std::to_string(height) + (elements ? "&elements=1" : "");
    json object;
    bool stopped = false;
    for (int attempt = 0; attempt < 2; ++attempt) {
        std::string dom;
        std::tie(dom, stopped) = launch_browser(program, base + (region.empty() ? "" : "&region=" + percent_encode(region)), {"--window-size=" + std::to_string(width) + "," + std::to_string(height), "--dump-dom"}, false, cancel);
        object = result_of(dom);
        if (object.is_object() || !stopped) break;
    }
    if (!object.is_object()) throw Error("The browser gave no result for " + page + (stopped ? ". It did not finish within " + std::to_string(browser_seconds()) + " seconds." : "."));
    Render found;
    for (const char* key : {"console", "overflow", "requests", "shows"}) {
        std::vector<std::string>& into = std::string(key) == "console" ? found.console : std::string(key) == "overflow" ? found.overflow : std::string(key) == "shows" ? found.shows : found.requests;
        for (const json& item : object.value(key, json::array())) {
            if (item.is_string() && std::find(into.begin(), into.end(), item.get<std::string>()) == into.end()) into.push_back(item.get<std::string>());
        }
    }
    // Only canvas previews expand. Keep export, Compare and view_design at their requested viewport.
    const int limit = std::max(height, std::min(60000, 64000000 / width));
    found.document_height = std::clamp(object.value("pageHeight", height), height, limit);
    if (full_page && region.empty()) height = found.document_height;
    found.region_missing = object.value("regionMissing", false);
    if (!picture.empty()) {
        int x = 0, y = 0, w = width, h = height;
        if (object.contains("region") && object["region"].is_object()) {
            x = object["region"].value("x", 0);
            y = object["region"].value("y", 0);
            w = std::clamp(object["region"].value("w", width), 1, width);
            h = std::clamp(object["region"].value("h", height), 1, height);
        }
        const bool cropped = object.contains("region") && object["region"].is_object();
        const std::string address = base + (full_page ? "&full=1" : "") + "&shot=1&x=" + std::to_string(x) + "&y=" + std::to_string(y) + "&rw=" + std::to_string(w) + "&rh=" + std::to_string(h) +
                                    (cropped ? "&region=" + percent_encode(region) : "");
        // A headless browser now and then ends without its picture on a busy computer: try again, with a short pause.
        bool made = false;
        for (int attempt = 0; attempt < 4 && !made; ++attempt) {
            if (attempt > 0) std::this_thread::sleep_for(std::chrono::milliseconds(300 * attempt));
            launch_browser(program, address, {"--window-size=" + std::to_string(w) + "," + std::to_string(h), "--hide-scrollbars", "--force-device-scale-factor=" + std::to_string(std::clamp(scale, 1, 4)), "--screenshot=" + picture.string()}, true, cancel);
            std::error_code missing;
            made = fs::exists(picture, missing) && fs::file_size(picture, missing) > 0;
        }
        if (!made) throw Error("The browser did not make the picture of " + page + ".");
    }
    if (object.contains("elements") && object["elements"].is_array()) found.elements = object["elements"];
    return found;
}
}  // namespace

void print_pdf(const Workspace& workspace, const std::vector<std::tuple<std::string, int, int>>& pages, const fs::path& pdf, const CancelToken& cancel) {
    const std::string program = find();
    if (program.empty()) throw Error("No Chrome, Chromium, Edge or Brave was found on this computer, so the PDF cannot be made. Install one, or set MASON_BROWSER to its program.");
    if (pages.empty()) throw Error("There is nothing to print.");
    json listed = json::array();
    for (const auto& [path, width, height] : pages) {
        if (!workspace.exists(path)) throw Error(path + " is not in the project.");
        listed.push_back({{"p", "/" + path}, {"w", width}, {"h", height}});
    }
    Server server(workspace);
    const std::string address = "http://127.0.0.1:" + std::to_string(server.port()) + "/__mason/print?pages=" + replace_all(replace_all(base64(listed.dump()), "+", "%2B"), "=", "%3D");
    std::error_code ignored;
    fs::remove(pdf, ignored);
    launch_browser(program, address, {"--no-pdf-header-footer", "--print-to-pdf-no-header", "--print-to-pdf=" + pdf.string()}, true, cancel);
    if (!fs::exists(pdf, ignored) || fs::file_size(pdf, ignored) == 0) throw Error("The browser did not make the PDF.");
}

std::string save_capture(const Workspace& workspace, const Capture& capture) {
    int saved = 0;
    for (const auto& [name, data] : capture.pictures) {
        const size_t comma = data.find(',');
        if (name.empty() || comma == std::string::npos || data.compare(0, 5, "data:") != 0 || data.substr(0, comma).find(";base64") == std::string::npos) continue;
        workspace.write_data("design/assets/" + name, unbase64(data.substr(comma + 1)));
        saved++;
    }
    return "Captured " + capture.selector + ": " + std::to_string(capture.elements) + " elements, " + std::to_string(saved) + " pictures saved to design/assets/";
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
