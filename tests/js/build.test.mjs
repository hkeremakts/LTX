import assert from "node:assert/strict";
import { test } from "node:test";

const load = () => import("../../src/Ltx/wwwroot/js/build.js");

const problem = (level, file, line, message = "Bad") => ({ level, file, line, message });

test("isBuildKey takes Ctrl+S and Cmd+S", async () => {
  const { isBuildKey } = await load();

  assert.equal(isBuildKey({ key: "s", ctrlKey: true }), true);
  assert.equal(isBuildKey({ key: "s", metaKey: true }), true);
  assert.equal(isBuildKey({ key: "S", metaKey: true }), true);
});

test("isBuildKey leaves other keys alone", async () => {
  const { isBuildKey } = await load();

  assert.equal(isBuildKey({ key: "s" }), false);
  assert.equal(isBuildKey({ key: "a", ctrlKey: true }), false);
  assert.equal(isBuildKey({ key: "s", ctrlKey: true, altKey: true }), false);
  assert.equal(isBuildKey({ key: "s", ctrlKey: true, shiftKey: true }), false);
});

test("problemText shows file and line when they are known", async () => {
  const { problemText } = await load();

  assert.equal(problemText(problem("error", "a/b.tex", 3)), "a/b.tex:3: Bad");
  assert.equal(problemText(problem("error", "a.tex", null)), "a.tex: Bad");
  assert.equal(problemText(problem("error", null, null)), "Bad");
});

test("errorLines gives the lines of the errors in the open file, each once", async () => {
  const { errorLines } = await load();
  const problems = [
    problem("error", "main.tex", 9),
    problem("error", "main.tex", 3),
    problem("error", "main.tex", 3, "Other"),
    problem("warning", "main.tex", 4),
    problem("error", "other.tex", 5),
    problem("error", "main.tex", null),
    problem("error", null, null),
  ];

  assert.deepEqual(errorLines(problems, "main.tex"), [3, 9]);
  assert.deepEqual(errorLines([], "main.tex"), []);
});

test("buildWhenSaved builds only after the text is saved", async () => {
  const { buildWhenSaved } = await load();
  const log = [];
  let save;
  const saved = () => new Promise((resolve) => {
    save = resolve;
  });

  const done = buildWhenSaved(saved, async () => {
    log.push("build");
    return "result";
  });
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.deepEqual(log, []);
  save();

  assert.equal(await done, "result");
  assert.deepEqual(log, ["build"]);
});

test("runningText warns that the first build takes long", async () => {
  const { runningText } = await load();

  assert.equal(runningText, "Building… The first build on a server can take several minutes.");
});
