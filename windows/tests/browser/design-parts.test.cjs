// The page parts Match compares (design-canvas.md §7) and how far a page runs off its edge, measured by the frame script itself.
const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const canvas = fs.readFileSync(path.resolve(__dirname, "../../src/Mason.Code.Core/CodeDesignCanvas.cs"), "utf8");
const code = canvas.slice(canvas.indexOf("/*parts*/"), canvas.indexOf("/*end parts*/"));

// Just enough of a page: elements with a tag, a box, a style and children.
function el(tag, box, style = {}, children = [], text = "") {
  const e = { tagName: tag.toUpperCase(), box, style: { visibility: "visible", fontSize: "16px", backgroundColor: "rgba(0, 0, 0, 0)", backgroundImage: "none", ...style }, children, textContent: text || children.map(c => c.textContent).join("") };
  e.getBoundingClientRect = () => ({ left: box[0], top: box[1], width: box[2], height: box[3] });
  const walk = n => n.children.flatMap(c => [c, ...walk(c)]);
  e.contains = o => o === e || walk(e).includes(o);
  e.querySelectorAll = q => { const tags = q.split(",").filter(s => !s.startsWith("[")).map(s => s.toUpperCase()); return walk(e).filter(c => tags.includes(c.tagName)); };
  for (const c of children) c.parentElement = e;
  return e;
}
function measure(body, h = 900) {
  const html = el("html", [0, 0, 1440, 2000], {}, [body]);
  const document = { body, querySelectorAll: html.querySelectorAll };
  return JSON.parse(JSON.stringify(vm.runInNewContext(code + ";measureParts(" + h + ")", { document, innerWidth: 1440, scrollY: 0, getComputedStyle: e => e.style })));
}
const link = (x, y) => el("a", [x, y, 60, 20], {}, [], "Link");
const solid = { backgroundColor: "rgb(255, 0, 0)" };

test("title, bar, footer and main button", () => {
  const parts = measure(el("body", [0, 0, 1440, 2000], {}, [
    el("nav", [0, 0, 1440, 76], {}, [link(0, 0), link(80, 0), el("a", [160, 0, 90, 40], solid, [], "Sign in")]),
    el("header", [0, 80, 1440, 600], {}, [el("h1", [100, 120, 600, 80], { fontSize: "72px" }, [], "Hi"), el("a", [100, 300, 200, 85.04], solid, [], "Go"), el("a", [320, 300, 80, 85], solid, [], "Or"), el("a", [500, 300, 400, 90], {}, [], "Plain")]),
    el("footer", [0, 1800, 1440, 190], {}, [link(0, 1800)])]));
  assert.deepEqual(parts, { title: 72, header: 76, headerLinks: 3, footer: 190, footerLinks: 1, button: 85 });
});
test("a hero is not the bar, and a page without parts says so", () => {
  const parts = measure(el("body", [0, 0, 1440, 900], {}, [el("header", [0, 0, 1440, 300], {}, [el("h1", [0, 0, 500, 60], { fontSize: "54px" }, [], "Hi")])]));
  assert.deepEqual(parts, { title: 54, header: null, headerLinks: 0, footer: null, footerLinks: 0, button: null });
});
test("hidden links and buttons below the first screen are not counted", () => {
  const parts = measure(el("body", [0, 0, 1440, 2000], {}, [
    el("nav", [0, 0, 1440, 60], {}, [link(0, 0), el("a", [0, 0, 0, 0], {}, [], "In the menu")]),
    el("section", [0, 60, 1440, 1500], {}, [el("h1", [0, 80, 500, 60], {}, [], "Hi"), el("button", [0, 1200, 200, 40], solid, [], "Later")])]));
  assert.equal(parts.headerLinks, 1); assert.equal(parts.button, null);
});
