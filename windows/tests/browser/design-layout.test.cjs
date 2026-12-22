// node --test windows/tests/browser/design-layout.test.cjs
// Exercise the geometry shipped in WebView2, independent of Edge and display scaling.
const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const canvas = fs.readFileSync(path.resolve(__dirname, "../../src/Mason.Code.Core/CodeDesignCanvas.cs"), "utf8");
const code = canvas.slice(canvas.indexOf("/*board*/"), canvas.indexOf("function apply(){"));
const geometry = new vm.Script(code + `
  cards = frames.filter(f => !f.variantOf).map(f => ({path: f.path, w: f.w, h: f.h, group: f.w < 600 ? "Phone" : "Desktop", unit: f.deck ? "slide" : "page", page: f.path, size: f.deck ? null : f.w < 600 ? "Phone" : "Desktop", title: f.path}));
  flow = settings.flow;
  source = settings.source;
  for (const f of frames) heights.set(f.path, f.measured);
  layout();
  ({boxes, film, onBoard, laid, source, edges, missingBoxes, fitScale, sizes: frames.map(heightOf)});
`);

const frames = ["about", "home", "menu", "visit", "other"].map((path, i) => ({
  path, w: 1440, h: 900, kind: "page", measured: [2200, 2750, 3800, 1800, 900][i]
}));
const links = ["menu", "about", "visit", "menu", "home"].map(to => ({from: "home", to}));
links.push({from: "menu", to: "home"}, {from: "other", to: "gone", missing: true});

function view(settings = {}) {
  return geometry.runInNewContext({
    settings, frames, links, start: "home", focus: null, variantsOf: null,
    thumb: false, history: null, drawing: {}, grown: {},
    stage: {clientWidth: 1024, clientHeight: 840}, ...settings
  });
}

test("By size gives pages of any length one height and hides links", () => {
  const {boxes, edges, sizes, missingBoxes, onBoard} = view();
  assert.ok(onBoard);
  assert.equal(sizes[2], 3800);
  assert.equal(new Set(Object.values(boxes).map(b => b.h)).size, 1);
  assert.equal(boxes.about.k, boxes.about.w / 1440);
  assert.equal(edges.length, 0);
  assert.equal(Object.keys(missingBoxes).length, 0);
});

test("Flow reserves a clear lane for three distinct outgoing links and stacks equally wide targets", () => {
  for (const clientWidth of [400, 800, 1200, 1700]) {
    const {boxes, edges, fitScale} = view({flow: true, stage: {clientWidth, clientHeight: 850}});
    assert.equal(edges.length, 3);
    assert.equal(boxes.other, undefined);
    assert.ok((boxes.menu.x - 1440) * fitScale >= 110);
    assert.equal(boxes.menu.k, boxes.visit.k);
    assert.ok(boxes.menu.y + boxes.menu.h < boxes.about.y);
    assert.ok(boxes.about.y + boxes.about.h < boxes.visit.y);
  }
});

test("Changing the source never draws return links or drops missing destinations", () => {
  const menu = view({flow: true, source: "menu"});
  assert.equal(menu.edges.length, 1);
  assert.equal(menu.edges[0].to, "home");
  const other = view({flow: true, source: "other"});
  assert.ok(other.missingBoxes.gone.x > 1440);
  assert.equal(other.boxes.home, undefined);
});

test("Focus, thumbnails, slides and SVGs retain their declared viewport", () => {
  assert.equal(view({focus: "home", flow: true}).sizes[1], 900);
  assert.equal(view({thumb: true}).sizes[1], 900);
  const media = [{...frames[0], deck: "deck"}, {...frames[1], kind: "svg"}];
  assert.deepEqual(Array.from(view({frames: media}).sizes), [900, 900]);
  assert.equal(view().sizes[1], 2750);
});

test("Variants stay out of the overview, and Flow without links is the board", () => {
  const mixed = frames.map(f => ({...f, variantOf: f.path === "about" ? "home" : null}));
  assert.equal(view({frames: mixed}).boxes.about, undefined);
  assert.equal(view({frames: mixed, flow: true}).edges.length, 2);
  assert.ok(view({flow: true, links: []}).onBoard);
});

test("An open page has its group's other pages in one row that fits", () => {
  for (const clientWidth of [360, 700, 1600]) {
    const {boxes, film} = view({focus: "menu", stage: {clientWidth, clientHeight: 840}});
    const row = Object.values(boxes).filter(b => b.film);
    assert.ok(film);
    assert.equal(boxes.menu.film, undefined);
    assert.ok(row.every(b => b.h === 64 && b.sx >= 24 - .01 && b.sx + b.w <= clientWidth - 24 + .01));
    if (clientWidth === 1600) assert.deepEqual(Object.keys(boxes).filter(k => boxes[k].film).sort((a, b) => boxes[a].sx - boxes[b].sx), ["about", "home", "visit", "other"]);
    else assert.ok(boxes.visit.film);
  }
  assert.equal(view({focus: "menu", stage: {clientWidth: 900, clientHeight: 400}}).film, false);
  assert.equal(view({focus: "menu", history: {path: "menu"}}).film, false);
});
