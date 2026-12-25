// The panel "History": the list, the preview and its buttons.
import assert from "node:assert/strict";
import { test } from "node:test";
import { fakePage, response, settle, views } from "./fake-page.mjs";

const element = fakePage();
const requests = []; // { url, done, answer(body), fail(message) }
globalThis.fetch = (url) => new Promise((resolve) => {
  const request = {
    url,
    done: false,
    answer(body) {
      request.done = true;
      resolve(response(200, body));
    },
    fail(message) {
      request.done = true;
      resolve(response(500, { message }));
    },
  };
  requests.push(request);
});

const blocked = "This file cannot be changed now.";
let panel;
let file;

const entry = (id, author, fromVersion, toVersion) => ({
  id, author, fromVersion, toVersion, source: "user", endedAt: "2026-12-25T10:00:00Z",
});
const first = entry(5, "Ali", 0, 1);
const one = { version: 1, text: "", updates: [{ changes: [[0, "one"]] }] };
const two = { version: 2, text: "", updates: [{ changes: [[0, "one"]] }, { changes: [3, [0, " two"]] }] };

async function open(t) {
  t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
  if (!panel) {
    panel = await import("../../src/Ltx/wwwroot/js/history.js");
    panel.init(() => file);
  }

  panel.close();
  requests.length = 0;
  file = { id: "f1", view: { state: null, dispatch() {} }, blocked: false, shared: false };
  element("history-open").fire("click");
}

const names = () => element("history-list").children.map((row) => row.children[0].textContent.split(",")[0]);
const waiting = (part) => requests.filter((request) => !request.done && request.url.includes(part));
const click = async (row) => {
  element("history-list").children[row].children[0].fire("click");
  await settle();
};
const reload = async (t) => {
  panel.changed();
  t.mock.timers.tick(1000);
  await settle();
};

test("an old list answer that arrives late never replaces a newer list", async (t) => {
  await open(t);
  await reload(t);
  const [older, newer] = waiting("/history");

  newer.answer([entry(6, "Eda", 1, 2), first]);
  await settle();
  older.answer([first]);
  await settle();

  assert.deepEqual(names(), ["Eda", "Ali", "Created"]);
});

test("an old list request that fails late shows no error over a newer list", async (t) => {
  await open(t);
  await reload(t);
  const [older, newer] = waiting("/history");

  newer.answer([first]);
  await settle();
  older.fail("Something old went wrong.");
  await settle();

  assert.equal(element("history-note").textContent, "");
});

// The list with one entry, which is selected.
async function selected(t) {
  await open(t);
  waiting("/history")[0].answer([first]);
  await settle();
  await click(0);
  waiting("/changes?from=0")[0].answer(one);
  await settle();
  assert.equal(views.at(-1).state.doc.toString(), "one");
}

test("a selected entry that has grown gets its preview loaded again", async (t) => {
  await selected(t);

  await reload(t);
  waiting("/history")[0].answer([entry(5, "Ali", 0, 2)]);
  await settle();
  assert.equal(waiting("/changes?from=0").length, 1, "the grown entry must be loaded again");
  waiting("/changes?from=0")[0].answer(two);
  await settle();

  assert.equal(views.at(-1).state.doc.toString(), "one two");
  element("history-back").fire("click");
  await settle();
  const asked = waiting("/changes?from=2");
  assert.equal(asked.length, 1, "the button must act on the version that is shown");
  asked[0].answer({ version: 2, text: "one two", updates: [] });
  await settle(); // the panel is not busy any more for the next test
});

test("an entry that grows while its preview is loading is loaded again", async (t) => {
  await open(t);
  waiting("/history")[0].answer([first]);
  await settle();
  await click(0);
  await reload(t);
  waiting("/history")[0].answer([entry(5, "Ali", 0, 2)]);
  await settle();
  waiting("/changes")[0].answer(one);
  await settle();

  assert.equal(waiting("/changes").length, 1);
});

test("the stored name of Claude is shown as it is", async (t) => {
  await open(t);
  waiting("/history")[0].answer([{ ...entry(7, "Claude (Ali)", 0, 1), source: "claude" }]);
  await settle();

  assert.equal(names()[0], "Claude (Ali)");
});

test("a selected entry that did not grow is not loaded again", async (t) => {
  await selected(t);

  await reload(t);
  waiting("/history")[0].answer([entry(6, "Eda", 1, 2), first]);
  await settle();

  assert.equal(waiting("/changes").length, 0);
});

for (const [button, what] of [["history-undo", "Undo this change"], ["history-back", "Go back to this version"]]) {
  test(`${what}: a blocked file says that it cannot be changed`, async (t) => {
    await selected(t);
    file.blocked = true;

    element(button).fire("click");
    await settle();

    assert.equal(element("history-note").textContent, blocked);
  });

  test(`${what}: a file that gets blocked while loading says that it cannot be changed`, async (t) => {
    await selected(t);

    element(button).fire("click");
    await settle();
    file.blocked = true;
    waiting("/changes")[0].answer(one);
    await settle();

    assert.equal(element("history-note").textContent, blocked);
  });
}
