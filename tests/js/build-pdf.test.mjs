// What build.js tells the PDF column. A few fake elements stand in for the page.
import assert from "node:assert/strict";
import { test } from "node:test";

const empty = "Build the project to see the PDF here.";
const lastGood = "This is the PDF of the last good build";
const at = new Date(2026, 11, 25, 14, 32).getTime();
const earlier = new Date(2026, 11, 25, 9, 5).getTime();

function fakeElement() {
  return {
    hidden: false,
    inert: false,
    textContent: "",
    className: "",
    dataset: {},
    style: {},
    listeners: {},
    classList: { add() {}, remove() {}, toggle() {} },
    append() {},
    replaceChildren() {},
    setAttribute() {},
    removeAttribute(name) {
      delete this[name];
    },
    toggleAttribute() {},
    addEventListener(type, run) {
      this.listeners[type] = run;
    },
  };
}

const elements = new Map();
const element = (id) => {
  if (!elements.has(id)) {
    elements.set(id, fakeElement());
  }

  return elements.get(id);
};

const calls = []; // what the PDF column was told
let answer; // ends the build that was asked for here
let fail; // ends it with an error
let ready;

async function start(project = "p1") {
  const build = await import("../../src/Ltx/wwwroot/js/build.js");
  if (!ready) {
    globalThis.document = { getElementById: element, createElement: fakeElement };
    globalThis.window = { addEventListener() {}, open() {} };
    build.initBuild({
      saved: async () => {},
      post: () => new Promise((resolve, reject) => {
        answer = resolve;
        fail = reject;
      }),
      name: () => "Ayşe",
      open() {},
      mark() {},
    });
    build.setPdfPane({
      show: async (url) => {
        calls.push(["show", url.replace(/^\//, "")]);
      },
      clear: (message) => {
        calls.push(["clear", message]);
      },
    });
    ready = true;
  }

  build.resetBuild(null);
  build.resetBuild(project);
  calls.length = 0;
  return build;
}

const result = (changes) => ({
  ok: true, at, pdfAt: at, milliseconds: 1, by: "Ali", problems: [], hasPdf: true, ...changes,
});
const done = (changes) => ({ type: "build", state: "done", result: result(changes) });
const failed = (changes) => done({ ok: false, pdfAt: earlier, ...changes });
const shows = () => calls.filter(([what]) => what === "show").map(([, url]) => url);
const note = () => (element("pdf-note").hidden ? "" : element("pdf-note").textContent);

test("a good build loads its PDF, and the next one loads the new PDF", async () => {
  const build = await start();

  build.receiveBuild(done({ at: 100, pdfAt: 100 }));
  build.receiveBuild(done({ at: 200, pdfAt: 200 }));

  assert.deepEqual(shows(), ["api/projects/p1/pdf?at=100", "api/projects/p1/pdf?at=200"]);
  assert.equal(note(), "");
});

test("the same result a second time does not load the PDF again", async () => {
  const build = await start();

  build.receiveBuild(done());
  build.rejoined();
  build.receiveBuild(done());

  assert.equal(shows().length, 1);
});

test("after a failed build the old PDF stays, with the time of the last good build", async () => {
  const build = await start();
  build.receiveBuild(done({ at: earlier, pdfAt: earlier }));

  build.receiveBuild(failed());

  assert.deepEqual(shows(), [`api/projects/p1/pdf?at=${earlier}`]);
  assert.equal(calls.some(([what]) => what === "clear"), false, "the old pages must stay");
  assert.equal(note(), `${lastGood} (09:05)`);
});

test("a project opened after a failed build shows its last good PDF and says so", async () => {
  const build = await start();

  build.receiveBuild(failed({ pdfAt: at }));

  assert.deepEqual(shows(), [`api/projects/p1/pdf?at=${at}`]);
  assert.equal(note(), `${lastGood} (14:32)`);
});

test("a stored failed result without pdfAt shows the PDF and the line without a time", async () => {
  const build = await start();

  build.receiveBuild(failed({ pdfAt: undefined }));

  assert.deepEqual(shows(), [`api/projects/p1/pdf?at=${at}`]);
  assert.equal(note(), lastGood);
});

test("the line about the last good build goes away after the next good build", async () => {
  const build = await start();
  build.receiveBuild(failed({ at: 100 }));

  build.receiveBuild(done({ at: 200, pdfAt: 200 }));

  assert.equal(note(), "");
});

test("without any PDF the column says to build the project", async () => {
  const build = await start();

  build.receiveBuild(failed({ hasPdf: false, pdfAt: null }));

  assert.deepEqual(shows(), []);
  assert.deepEqual(calls.at(-1), ["clear", empty]);
  assert.equal(note(), "");
});

test("opening another project clears the PDF of the old one at once", async () => {
  const build = await start();
  build.receiveBuild(failed());
  calls.length = 0;

  build.resetBuild("p2");

  assert.deepEqual(calls.at(-1), ["clear", empty]);
  assert.deepEqual(shows(), []);
  assert.equal(note(), "");
});

test("the next project loads its own PDF, also with the same build time", async () => {
  const build = await start();
  build.receiveBuild(done({ at: 100, pdfAt: 100 }));

  build.resetBuild("p2");
  build.receiveBuild(done({ at: 100, pdfAt: 100 }));

  assert.deepEqual(shows(), ["api/projects/p1/pdf?at=100", "api/projects/p2/pdf?at=100"]);
});

test("an answer for a project that was left shows no PDF", async () => {
  const build = await start();
  element("build").listeners.click();
  await new Promise((resolve) => setTimeout(resolve, 5));

  build.resetBuild("p2");
  answer(result());
  await new Promise((resolve) => setTimeout(resolve, 5));

  assert.deepEqual(shows(), []);
});

test("while a build runs the PDF toolbar says who builds", async () => {
  const build = await start();

  build.receiveBuild({ type: "build", state: "running", by: "Ayşe" });
  assert.equal(element("pdf-state").textContent, "Building… (Ayşe)");

  build.receiveBuild(done());
  assert.equal(element("pdf-state").textContent, "");
});

test("a good build with an error entry is not called a failed build", async () => {
  const build = await start();
  const letters = { level: "error", file: null, line: null, message: "These letters are missing in the PDF: ş." };

  build.receiveBuild(done({ problems: [letters] }));

  assert.equal(element("problems").hidden, false);
  assert.equal(element("build-state").textContent, "");
  assert.equal(note(), "");
});

test("a new connection or another project ends the Building line", async () => {
  const build = await start();

  build.receiveBuild({ type: "build", state: "running", by: "Ayşe" });
  build.rejoined();
  assert.equal(element("pdf-state").textContent, "");

  build.receiveBuild({ type: "build", state: "running", by: "Ayşe" });
  build.resetBuild("p2");
  assert.equal(element("pdf-state").textContent, "");
});

const lost = "The connection was lost. The build goes on.";
const pause = () => new Promise((resolve) => setTimeout(resolve, 5));

async function failedRequest(error) {
  const build = await start();
  element("build").listeners.click();
  await pause();
  fail(error);
  await pause();
  return build;
}

test("a build whose request breaks through the network says that the build goes on", async () => {
  await failedRequest(new TypeError("Failed to fetch"));

  assert.equal(element("build-state").textContent, lost);
});

test("a build that the server refuses still says that it failed", async () => {
  const { ApiError } = await import("../../src/Ltx/wwwroot/js/api.js");

  await failedRequest(new ApiError(400, "bad_request", "No main file."));

  assert.equal(element("build-state").textContent, "The build failed. No main file.");
});

test("the result of done replaces the message about the lost connection", async () => {
  const build = await failedRequest(new TypeError("Failed to fetch"));

  build.receiveBuild(done());

  assert.equal(element("build-state").textContent, "");
});

test("the result of done replaces an earlier failure message", async () => {
  const { ApiError } = await import("../../src/Ltx/wwwroot/js/api.js");
  const build = await failedRequest(new ApiError(502, undefined, "The server answered 502."));

  build.receiveBuild(done());

  assert.equal(element("build-state").textContent, "");
});
