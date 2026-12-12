// node --test windows/tests/browser/design-layout.test.cjs
// Exercise the geometry shipped in WebView2, independent of Edge and display scaling.
const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const canvas = fs.readFileSync(path.resolve(__dirname, "../../src/Mason.Code.Core/CodeDesignCanvas.cs"), "utf8");
const code = canvas.slice(canvas.indexOf("const phone=f=>"), canvas.indexOf("function apply(){"));
const geometry = new vm.Script(code + `
  flow = settings.flow;
  source = settings.source;
  for (const f of frames) heights.set(f.path, f.measured);
  layout();
  ({boxes, source, edges, missingBoxes, fitScale, sizes: frames.map(heightOf)});
`);

const frames = ["about", "home", "menu", "visit", "other"].map((path, i) => ({
  path, w: 1440, h: 900, kind: "page", measured: [2200, 2750, 3800, 1800, 900][i]
}));
const links = ["menu", "about", "visit", "menu", "home"].map(to => ({from: "home", to}));
links.push({from: "menu", to: "home"}, {from: "other", to: "gone", missing: true});

function view(settings = {}) {
  return geometry.runInNewContext({
    settings, frames, links, start: "home", focus: null, variantsOf: null,
    filter: "all", thumb: false, drawing: {}, grown: {},
    stage: {clientWidth: 1024, clientHeight: 840}, ...settings
  });
}

test("Pages puts the start page first, reserves room below the tallest footer and hides links", () => {
  const {boxes, edges, sizes, fitScale, missingBoxes} = view();
  assert.equal(boxes.home.x, 0);
  assert.equal(sizes[2], 3800);
  assert.ok((boxes.other.y - sizes[2]) * fitScale >= 60);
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

test("Device filters hide unrelated targets and variants stay out of the overview", () => {
  const mixed = frames.map(f => ({...f, w: f.path === "visit" ? 390 : f.w, variantOf: f.path === "about" ? "home" : null}));
  const desktop = view({frames: mixed, flow: true, filter: "desktop"});
  assert.equal(desktop.edges.length, 1);
  assert.equal(desktop.edges[0].to, "menu");
  assert.deepEqual(Object.keys(view({frames: mixed, filter: "phone"}).boxes), ["visit"]);
});
