// The dialog that asks a question, and the message line of the top bar after loading.
import assert from "node:assert/strict";
import { test } from "node:test";
import { fakePage, response, settle } from "./fake-page.mjs";

const element = fakePage();
let answers = {}; // address → [status, body]
globalThis.fetch = async (url) => response(...(answers[url] ?? [200, []]));
globalThis.localStorage = { getItem: () => null, setItem() {} };
globalThis.WebSocket = class {
  send() {}
  close() {}
};

const notFound = "Not found. It may have been deleted.";
const notice = () => element("notice").textContent;
const tree = { project: { id: "p1", name: "Thesis", mainFileId: null }, items: [] };
let pages;

async function start(t) {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  if (!pages) {
    const projects = await import("../../src/Ltx/wwwroot/js/projects.js");
    const { ask } = await import("../../src/Ltx/wwwroot/js/tree.js");
    projects.initProjects();
    pages = { ...projects, ask };
  }

  answers = {};
  element("notice").textContent = "";
  element("ask-dialog").close();
  return pages;
}

async function goTo(hash) {
  location.hash = hash;
  window.fire("hashchange");
  await settle();
}

const focus = async () => {
  window.fire("focus");
  await settle();
};

test("Not found is still shown after the page has gone back to the project list", async (t) => {
  await start(t);
  answers["api/projects/gone/items"] = [404, { error: "not_found", message: notFound }];

  await goTo("#/p/gone");

  assert.equal(location.hash, "#/");
  assert.equal(element("projects").hidden, false);
  assert.equal(notice(), notFound);
});

test("an error of loading the list disappears after the next load that works", async (t) => {
  await start(t);
  answers["api/projects"] = [500, { message: "The list broke." }];
  await goTo("#/");
  assert.equal(notice(), "The list broke.");

  answers = {};
  await focus();

  assert.equal(notice(), "");
});

test("an error of loading a project disappears after the next load that works", async (t) => {
  await start(t);
  answers["api/projects/p1/items"] = [500, { message: "The files broke." }];
  await goTo("#/p/p1");
  assert.equal(notice(), "The files broke.");

  answers["api/projects/p1/items"] = [200, tree];
  await focus();

  assert.equal(notice(), "");
});

test("a load that works leaves other messages alone", async (t) => {
  await start(t);
  await goTo("#/");
  element("notice").textContent = "Password changed.";

  await focus();

  assert.equal(notice(), "Password changed.");
});

// A question whose request the test ends.
function question(ask, title) {
  const one = { after: 0 };
  ask({
    title,
    label: "Name",
    action: "OK",
    run: () => new Promise((resolve, reject) => Object.assign(one, { resolve, reject })),
    after: () => {
      one.after++;
    },
  });
  return one;
}

const submit = async () => {
  element("ask-form").fire("submit");
  await settle();
};

// The first question was sent and cancelled, then a second one is open.
async function two(t) {
  const { ask } = await start(t);
  const first = question(ask, "First");
  await submit();
  element("ask-cancel").fire("click");
  const second = question(ask, "Second");
  return { first, second };
}

test("a late answer of an earlier question leaves the later dialog open", async (t) => {
  const { first, second } = await two(t);

  first.resolve({});
  await settle();

  assert.equal(element("ask-dialog").open, true, "the second dialog must stay open");
  assert.equal(second.after, 0);
  assert.equal(first.after, 1, "the first change happened, so its list is still loaded again");
});

test("a late error of an earlier question is not shown in the later dialog", async (t) => {
  const { first } = await two(t);

  first.reject(new Error("The first name is taken."));
  await settle();

  assert.equal(element("ask-error").textContent, "");
  assert.equal(element("ask-action").disabled, false);
});

test("a late error of an earlier question does not enable the button of a request that runs", async (t) => {
  const { first, second } = await two(t);
  await submit();
  assert.ok(second.resolve, "the second question must send its own request");

  first.reject(new Error("Too late."));
  await settle();

  assert.equal(element("ask-action").disabled, true);
});
