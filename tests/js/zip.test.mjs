// New project from a ZIP file: the button, the dialog, sending, and what happens afterwards.
import assert from "node:assert/strict";
import { test } from "node:test";
import { fakePage, response, settle } from "./fake-page.mjs";

const element = fakePage();
let calls = []; // { url, options }
let zipAnswer = () => response(200, created());
globalThis.fetch = async (url, options = {}) => {
  calls.push({ url, options });
  return url.startsWith("api/projects/zip") ? zipAnswer(url, options) : response(200, []);
};
globalThis.localStorage = { getItem: () => null, setItem() {} };
globalThis.WebSocket = class {
  send() {}
  close() {}
};

// As in a browser, emptying the value of a file input also empties its files.
const input = element("zip-input");
let inputValue = "";
Object.defineProperty(input, "value", {
  get: () => inputValue,
  set: (value) => {
    inputValue = value;
    if (value === "") {
      input.files = [];
    }
  },
});

const tooLarge = "A ZIP file can have at most 50 MB.";
const taken = "This name is already used.";
const limit = 50 * 1024 * 1024;
const created = (notes = []) => ({ project: { id: "p9", name: "Paper", mainFileId: null }, notes });
const sent = () => calls.filter((call) => call.url.startsWith("api/projects/zip"));
const listLoads = () => calls.filter((call) => call.url === "api/projects").length;

let ready = false;

async function start() {
  if (!ready) {
    const { initProjects } = await import("../../src/Ltx/wwwroot/js/projects.js");
    initProjects();
    ready = true;
  }

  for (const id of ["ask-dialog", "zip-dialog"]) {
    element(id).close();
  }

  await settle();
  calls = [];
  zipAnswer = () => response(200, created());
  location.hash = "#/";
  for (const id of ["notice", "ask-title", "ask-text", "ask-error"]) {
    element(id).textContent = "";
  }
}

async function choose(name = "Paper.zip", size = 1000) {
  const file = { name, size };
  input.files = [file];
  inputValue = `C:\\fakepath\\${name}`;
  input.fire("change");
  await settle();
  return file;
}

async function submit() {
  element("ask-form").fire("submit");
  await settle();
}

// The answer of the server comes when the test says so.
function waiting({ obeysAbort = true } = {}) {
  const one = {};
  zipAnswer = (url, options) => new Promise((resolve, reject) => {
    one.answer = resolve;
    if (obeysAbort) {
      options.signal?.addEventListener("abort", () => reject(new DOMException("Aborted.", "AbortError")));
    }
  });
  return one;
}

test("the button opens the choice of a file", async () => {
  await start();
  let opened = 0;
  input.addEventListener("click", () => opened++);

  element("zip-project").fire("click");

  assert.equal(opened, 1, "a click on zip-project must click zip-input");
});

test("after choosing a file the dialog asks for the name, without .zip", async () => {
  await start();

  await choose("Tez Şablonu.v2.ZIP");

  assert.equal(element("ask-dialog").open, true, "the dialog ask must open");
  assert.equal(element("ask-title").textContent, "New project from ZIP");
  assert.equal(element("ask-label").textContent, "Name");
  assert.equal(element("ask-input").value, "Tez Şablonu.v2");
  assert.equal(element("ask-action").textContent, "Create");
  assert.equal(sent().length, 0, "nothing is sent before Create");
});

test("the input is emptied, so that the same file can be chosen again", async () => {
  await start();

  await choose();

  assert.equal(input.value, "");
  element("ask-cancel").fire("click");
  await choose();
  assert.equal(element("ask-dialog").open, true);
});

test("choosing no file does nothing", async () => {
  await start();
  input.files = [];

  input.fire("change");
  await settle();

  assert.equal(element("ask-dialog").open, false);
});

test("Create sends the raw file with the name in the address", async () => {
  await start();
  const file = await choose();
  element("ask-input").value = "Tez & 1 #?";

  await submit();

  assert.equal(sent().length, 1);
  const [{ url, options }] = sent();
  assert.equal(url, `api/projects/zip?name=${encodeURIComponent("Tez & 1 #?")}`);
  assert.equal(options.method, "POST");
  assert.equal(options.headers["Content-Type"], "application/octet-stream");
  assert.equal(options.body, file);
});

test("a file over 50 MB is refused without sending it", async () => {
  await start();

  await choose("Big.zip", limit + 1);

  assert.equal(element("notice").textContent, tooLarge);
  assert.equal(element("ask-dialog").open, false, "no dialog for a file that is too large");
  assert.equal(sent().length, 0);
});

test("a file of exactly 50 MB is accepted, and the old message goes", async () => {
  await start();
  await choose("Big.zip", limit + 1);

  await choose("Fits.zip", limit);

  assert.equal(element("ask-dialog").open, true);
  assert.equal(element("notice").textContent, "");
});

test("while the file is sent, Create is disabled and the dialog says Uploading", async () => {
  await start();
  const request = waiting();
  await choose();

  await submit();

  assert.equal(element("ask-action").disabled, true);
  assert.equal(element("ask-text").textContent, "Uploading …");
  request.answer(response(200, created()));
  await settle();
});

test("the project opens after it was made", async () => {
  await start();
  await choose();

  await submit();

  assert.equal(location.hash, "#/p/p9");
  assert.equal(element("ask-dialog").open, false);
  assert.equal(element("zip-dialog").open, false, "without notes there is no second dialog");
});

test("an error is shown in the dialog, and another name works without choosing again", async () => {
  await start();
  zipAnswer = () => response(409, { error: "taken", message: taken });
  const file = await choose();

  await submit();

  assert.equal(element("ask-dialog").open, true);
  assert.equal(element("ask-error").textContent, taken);
  assert.equal(element("ask-action").disabled, false);
  assert.notEqual(element("ask-text").textContent, "Uploading …");

  zipAnswer = () => response(200, created());
  element("ask-input").value = "Paper 2";
  await submit();

  assert.equal(sent().length, 2);
  assert.equal(sent()[1].url, "api/projects/zip?name=Paper%202");
  assert.equal(sent()[1].options.body, file);
  assert.equal(location.hash, "#/p/p9");
});

test("closing the dialog aborts the request and loads the list again", async () => {
  await start();
  waiting();
  await choose();
  await submit();

  element("ask-cancel").fire("click");
  await settle();

  assert.equal(sent()[0].options.signal?.aborted, true, "the request must be aborted");
  assert.equal(location.hash, "#/");
  assert.ok(listLoads() > 0, "the project may exist anyway, so the list is loaded again");
});

test("a project that is made although the dialog was closed does not open", async () => {
  await start();
  const request = waiting({ obeysAbort: false });
  await choose();
  await submit();
  element("ask-cancel").fire("click");

  request.answer(response(200, created([{ path: "a", message: "b" }])));
  await settle();

  assert.equal(location.hash, "#/");
  assert.equal(element("zip-dialog").open, false);
  assert.ok(listLoads() > 0, "the list must show the new project");
});

test("notes are shown before the project opens", async () => {
  await start();
  const notes = [
    { path: "big.bin", message: "A file can have at most 20 MB." },
    { path: "<b>.txt", message: "A name cannot contain < > : \" \\ | ? *" },
  ];
  zipAnswer = () => response(200, created(notes));
  await choose();

  await submit();

  assert.equal(element("zip-dialog").open, true);
  assert.equal(element("ask-dialog").open, false);
  assert.equal(location.hash, "#/", "the project opens only with Open project");
  assert.deepEqual(
    element("zip-notes").children.map((line) => line.textContent),
    notes.map((note) => `${note.path}: ${note.message}`),
  );

  element("zip-open").fire("click");
  await settle();

  assert.equal(element("zip-dialog").open, false);
  assert.equal(location.hash, "#/p/p9");
});
