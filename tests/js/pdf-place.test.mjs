import assert from "node:assert/strict";
import { test } from "node:test";

const load = () => import("../../src/Ltx/wwwroot/js/pdf-place.js");

// Three pages of 1000 with gaps of 10.
const layout = { pageTops: [10, 1020, 2030], pageHeights: [1000, 1000, 1000] };

test("readPlace gives the page at the top of the view, counted from 1, and how far into it", async () => {
  const { readPlace } = await load();

  assert.deepEqual(readPlace({ scrollTop: 10, ...layout }), { page: 1, part: 0 });
  assert.deepEqual(readPlace({ scrollTop: 1270, ...layout }), { page: 2, part: 0.25 });
  assert.deepEqual(readPlace({ scrollTop: 2530, ...layout }), { page: 3, part: 0.5 });
});

test("readPlace keeps part between 0 and 1 above the first page, in a gap and below the last", async () => {
  const { readPlace } = await load();

  assert.deepEqual(readPlace({ scrollTop: 0, ...layout }), { page: 1, part: 0 });
  assert.deepEqual(readPlace({ scrollTop: 1015, ...layout }), { page: 1, part: 1 });
  assert.deepEqual(readPlace({ scrollTop: 9999, ...layout }), { page: 3, part: 1 });
});

test("scrollFor goes to the same place of the same page at another zoom", async () => {
  const { readPlace, scrollFor } = await load();
  const zoomed = { pageTops: [10, 2020, 4030], pageHeights: [2000, 2000, 2000] };

  const place = readPlace({ scrollTop: 1270, ...layout });

  assert.equal(scrollFor(place, zoomed), 2520);
  assert.equal(scrollFor(place, layout), 1270);
});

test("scrollFor shows the top of the last page when the new PDF has fewer pages", async () => {
  const { scrollFor } = await load();

  assert.equal(scrollFor({ page: 7, part: 0.5 }, layout), 2030);
});

test("a PDF without pages gives page 1 and the top", async () => {
  const { readPlace, scrollFor } = await load();
  const empty = { pageTops: [], pageHeights: [] };

  assert.deepEqual(readPlace({ scrollTop: 50, ...empty }), { page: 1, part: 0 });
  assert.equal(scrollFor({ page: 3, part: 0.5 }, empty), 0);
});

// A loading task as pdf.js makes it: a promise, and destroy(), which rejects the promise.
function loadingTask({ deaf = false } = {}) {
  const task = { destroyed: 0 };
  task.promise = new Promise((resolve, reject) => {
    task.resolve = resolve;
    task.reject = reject;
  });
  task.destroy = async () => {
    task.destroyed++;
    if (!deaf) {
      task.reject(new Error("destroyed"));
    }
  };
  return task;
}

test("Newest.load gives the document of the only task", async () => {
  const { Newest } = await load();
  const newest = new Newest();
  const task = loadingTask();

  const loaded = newest.load(task);
  task.resolve("document");

  assert.equal(await loaded, "document");
  assert.equal(task.destroyed, 0);
});

test("Newest.load destroys the older unfinished task and gives only the newest document", async () => {
  const { Newest } = await load();
  const newest = new Newest();
  const [first, second] = [loadingTask(), loadingTask()];

  const older = newest.load(first);
  const newer = newest.load(second);
  second.resolve("second");

  assert.equal(await older, null, "the replaced load gives null, not an error");
  assert.equal(await newer, "second");
  assert.equal(first.destroyed, 1);
  assert.equal(second.destroyed, 0);
});

test("Newest.load gives null for an older task that still finishes", async () => {
  const { Newest } = await load();
  const newest = new Newest();
  const [first, second] = [loadingTask({ deaf: true }), loadingTask()];

  const older = newest.load(first);
  const newer = newest.load(second);
  first.resolve("first");

  assert.equal(await older, null);
  second.resolve("second");
  assert.equal(await newer, "second");
});

test("Newest.load leaves a finished task alone, because its pages are still shown", async () => {
  const { Newest } = await load();
  const newest = new Newest();
  const [first, second] = [loadingTask(), loadingTask()];
  const older = newest.load(first);
  first.resolve("first");
  await older;

  const newer = newest.load(second);
  second.resolve("second");
  await newer;
  newest.cancel();

  assert.equal(first.destroyed, 0);
  assert.equal(second.destroyed, 0);
});

test("Newest.load fails when the newest task fails", async () => {
  const { Newest } = await load();
  const newest = new Newest();
  const task = loadingTask();

  const loaded = newest.load(task);
  task.reject(new Error("broken PDF"));

  await assert.rejects(loaded, /broken PDF/);
});

test("Newest.cancel destroys the unfinished task and its load gives null", async () => {
  const { Newest } = await load();
  const newest = new Newest();
  const task = loadingTask();

  const loaded = newest.load(task);
  newest.cancel();

  assert.equal(await loaded, null);
  assert.equal(task.destroyed, 1);
});
