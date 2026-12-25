// The widths of the columns when the window gets smaller.
import assert from "node:assert/strict";
import { test } from "node:test";
import { fakeElement, fakePage, response, settle } from "./fake-page.mjs";

const borders = ["files", "pdf"].map((name) => Object.assign(fakeElement(), { dataset: { border: name } }));
const element = fakePage({ ".border": borders });
globalThis.fetch = async () => response(200, { loggedIn: false, password: "ready" });
globalThis.localStorage = { getItem: () => null, setItem() {} };
globalThis.requestAnimationFrame = (run) => run();

const frame = element("frame");
element("history").hidden = true;
for (const id of ["frame", "files", "pdf"]) {
  element(id).offsetParent = {}; // they are on the screen
}

// A column is as wide as its variable says, or as the style sheet makes it.
const width = (name, usual) => Number.parseFloat(frame.style.getPropertyValue(`--${name}`)) || usual();
Object.defineProperty(element("files"), "offsetWidth", { get: () => width("files", () => 240) });
Object.defineProperty(element("pdf"), "offsetWidth", { get: () => width("pdf", () => frame.clientWidth * 0.4) });

async function start() {
  await import("../../src/Ltx/wwwroot/js/app.js");
  await settle();
}

const press = (border, key, times) => {
  for (let i = 0; i < times; i++) {
    borders[border].fire("keydown", { key });
  }
};
const widths = () => [element("files").offsetWidth, element("pdf").offsetWidth];

test("a smaller window applies the limits of the column widths again", async () => {
  await start();
  frame.clientWidth = 1600;
  press(0, "ArrowRight", 13); // files 500
  press(1, "ArrowLeft", 3); // pdf 700
  assert.deepEqual(widths(), [500, 700]);

  window.fire("resize");
  assert.deepEqual(widths(), [500, 700], "widths that fit must stay");
  frame.clientWidth = 900;
  window.fire("resize");

  const [files, pdf] = widths();
  assert.ok(files >= 120 && pdf >= 120, `no column below 120 px, got ${files} and ${pdf}`);
  assert.ok(files + pdf <= 700, `200 px must stay for the editor, got ${files} and ${pdf} of 900`);
});
