// node --test windows/tests/browser/design-board.cjs           check the layouts in shared/tests/design-board.json
// node windows/tests/browser/design-board.cjs --write          write them again from board() in CodeDesignCanvas.cs
// The grouping cases in the same file are written by hand and checked by each platform's own tests.
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const root = path.resolve(__dirname, "../../..");
const file = path.join(root, "shared/tests/design-board.json");
const canvas = fs.readFileSync(path.join(root, "windows/src/Mason.Code.Core/CodeDesignCanvas.cs"), "utf8");
const board = vm.runInNewContext(canvas.slice(canvas.indexOf("/*board*/"), canvas.indexOf("/*end board*/")) + ";board");
const round = v => Math.round(v * 100) / 100;

function cards(spec) {
  const desktop = n => ({ path: `design/${n}.html`, w: 1440, h: 900, group: "Desktop", unit: "page", page: n, size: "Desktop", title: n });
  const tablet = n => ({ path: `design/tablet-${n}.html`, w: 834, h: 1194, group: "Tablet", unit: "page", page: n, size: "Tablet", title: n });
  const phone = n => ({ path: `design/mobile-${n}.html`, w: 390, h: 844, group: "Phone", unit: "page", page: n, size: "Phone", title: n });
  const names = n => Array.from({ length: n }, (_, i) => "p" + (i + 1));
  return [
    ...names(spec.desktop || 0).map(desktop), ...names(spec.tablet || 0).map(tablet), ...names(spec.phone || 0).map(phone),
    ...names(spec.slides || 0).map(n => ({ path: `design/pitch/${n}.html`, w: 1920, h: 1080, group: "Slides · Pitch", unit: "slide", page: null, size: null, title: n })),
    ...names(spec.posters || 0).map(n => ({ path: `design/poster-${n}.html`, w: 1080, h: 1620, group: "Poster", unit: "piece", page: null, size: null, title: n })),
    ...names(spec.graphics || 0).map(n => ({ path: `design/${n}.svg`, w: 200, h: 80, group: "Graphics", unit: "piece", page: null, size: null, title: n }))
  ];
}
function result(c) {
  const all = board(c.cards, c.view, c.width, c.height, c.zoom);
  const box = b => [b.x, b.y, b.w, b.h].map(round);
  return {
    zoom: all.zoom, height: round(all.height), boxes: c.cards.map(k => [k.path, ...box(all.boxes[k.path])]),
    heads: all.heads.map(h => ({ title: h.title, x: round(h.x), y: round(h.y), count: h.count, unit: h.unit, of: h.of, draw: h.draw })),
    slots: all.slots.map(s => ({ page: s.page, size: s.size, box: box(s) }))
  };
}
const sets = [
  { name: "harbor", desktop: 9, phone: 2, slides: 3, posters: 1 }, { name: "every page on a phone", desktop: 9, phone: 9 },
  { name: "one page", desktop: 1 }, { name: "phones only", phone: 12 }, { name: "three sizes", desktop: 4, tablet: 2, phone: 3, graphics: 2 },
  { name: "a deck", slides: 14 }, { name: "pieces only", posters: 5, graphics: 1 }, { name: "forty pages", desktop: 40, phone: 7 }
];
const windowsOf = [[1216, 777], [820, 700], [420, 640]];

if (process.argv.includes("--write")) {
  const old = JSON.parse(fs.readFileSync(file, "utf8"));
  const layouts = [];
  for (const { name, ...spec } of sets) for (const [width, height] of windowsOf) for (const view of ["size", "page"])
    layouts.push({ name: `${name}, ${view}, ${width}`, view, width, height, zoom: null, cards: cards(spec) });
  layouts.push({ name: "harbor, size, large cards", view: "size", width: 1216, height: 777, zoom: 170, cards: cards(sets[0]) });
  layouts.push({ name: "harbor, page, small cards", view: "page", width: 1216, height: 777, zoom: 60, cards: cards(sets[0]) });
  const during = cards(sets[4]).map((c, i) => i === 1 || i === 6 ? { ...c, waiting: true } : c);
  for (const view of ["size", "page"]) layouts.push({ name: `reserved places are not counted, ${view}`, view, width: 1216, height: 777, zoom: null, cards: during });
  layouts.push({ name: "only reserved places", view: "size", width: 1216, height: 777, zoom: null, cards: cards(sets[2]).map(c => ({ ...c, waiting: true })) });
  for (const c of layouts) c.expected = result(c);
  const line = c => "    " + JSON.stringify(c);
  fs.writeFileSync(file, `{\n  "groups": [\n${old.groups.map(line).join(",\n")}\n  ],\n  "layouts": [\n${layouts.map(line).join(",\n")}\n  ]\n}\n`);
  console.log(layouts.length + " layouts");
} else {
  const { test } = require("node:test");
  const assert = require("node:assert/strict");
  const { layouts } = JSON.parse(fs.readFileSync(file, "utf8"));
  test("board() gives every shared layout", () => {
    assert.ok(layouts.length > 40);
    for (const c of layouts) assert.deepEqual(JSON.parse(JSON.stringify(result(c))), c.expected, c.name);
  });
  test("a taller window never makes the automatic fit worse", () => {
    for (const { name, ...spec } of sets) for (const view of ["size", "page"]) for (let width = 420; width <= 1700; width += 40) {
      let zoom = 0, fits = false;
      for (let height = 500; height <= 1400; height += 50) {
        const all = board(cards(spec), view, width, height, null), now = all.height <= height + 6;
        assert.ok(all.zoom >= zoom && (now || !fits), `${name}, ${view}, ${width}x${height}`);
        zoom = all.zoom; fits = now;
      }
    }
  });
  test("cards never overlap, never leave the canvas, and share one height in a row", () => {
    for (const c of layouts) {
      const list = c.expected.boxes.map(([p, x, y, w, h]) => ({ p, x, y, w, h })).concat(c.expected.slots.map(s => ({ p: "slot", x: s.box[0], y: s.box[1], w: s.box[2], h: s.box[3] })));
      for (const [i, a] of list.entries()) {
        assert.ok(a.x >= 23.9 && a.x + a.w <= c.width - 23.9 && a.y + a.h <= c.expected.height, c.name + " " + a.p);
        for (const b of list.slice(i + 1)) {
          assert.ok(a.x + a.w <= b.x + .1 || b.x + b.w <= a.x + .1 || a.y + a.h <= b.y + .1 || b.y + b.h <= a.y + .1, `${c.name}: ${a.p} over ${b.p}`);
        }
      }
      const group = Object.fromEntries(c.cards.map(k => [k.path, k.group]));
      for (const a of list) for (const b of list) if (a.p !== "slot" && b.p !== "slot" && a.y === b.y && group[a.p] === group[b.p]) assert.ok(Math.abs(a.h - b.h) < .1, c.name);
    }
  });
}
