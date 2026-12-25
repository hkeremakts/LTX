import assert from "node:assert/strict";
import { test } from "node:test";

const load = () => import("../../src/Ltx/wwwroot/js/upload.js");

const files = (...names) => names.map((name) => ({ name }));
const refusal = (code, message) => Object.assign(new Error(message), { code });
const never = () => assert.fail("must not ask to replace");

test("uploadAll sends the files one after another and reports each", async () => {
  const { uploadAll } = await load();
  const log = [];
  const send = async (file, replace) => {
    log.push(`start ${file.name} ${replace}`);
    await new Promise((done) => setTimeout(done, 5));
    log.push(`end ${file.name}`);
    return {};
  };

  const results = await uploadAll(files("a", "b"), send, never);

  assert.deepEqual(log, ["start a false", "end a", "start b false", "end b"]);
  assert.deepEqual(results.map((one) => [one.name, one.ok]), [["a", true], ["b", true]]);
});

test("uploadAll goes on after a failure and keeps its message", async () => {
  const { uploadAll } = await load();
  const send = async (file) => {
    if (file.name === "a") {
      throw refusal("too_large", "A file can have at most 20 MB.");
    }

    return {};
  };

  const results = await uploadAll(files("a", "b"), send, never);

  assert.deepEqual(results.map((one) => [one.name, one.ok]), [["a", false], ["b", true]]);
  assert.equal(results[0].message, "A file can have at most 20 MB.");
});

test("uploadAll asks before it replaces a taken file", async () => {
  const { uploadAll } = await load();
  const calls = [];
  const send = async (file, replace) => {
    calls.push(replace);
    if (!replace) {
      throw refusal("taken", "This name is already used.");
    }

    return {};
  };
  const asked = [];

  const results = await uploadAll(files("a"), send, async (file) => {
    asked.push(file.name);
    return true;
  });

  assert.deepEqual(asked, ["a"]);
  assert.deepEqual(calls, [false, true]);
  assert.equal(results[0].ok, true);
});

test("uploadAll leaves the file when the answer is no, and goes on", async () => {
  const { uploadAll } = await load();
  const calls = [];
  const send = async (file, replace) => {
    calls.push(`${file.name} ${replace}`);
    if (file.name === "a") {
      throw refusal("taken", "This name is already used.");
    }

    return {};
  };

  const results = await uploadAll(files("a", "b"), send, async () => false);

  assert.deepEqual(calls, ["a false", "b false"]);
  assert.deepEqual(results.map((one) => one.ok), [false, true]);
  assert.equal(results[0].message, "Not uploaded.");
});

test("uploadAll reports a folder that cannot be replaced", async () => {
  const { uploadAll } = await load();
  const send = async () => {
    throw refusal("taken", "This name is already used.");
  };

  const results = await uploadAll(files("a"), send, async () => true);

  assert.equal(results[0].ok, false);
  assert.equal(results[0].message, "This name is already used.");
});

test("uploadAll says that a file that is not UTF-8 cannot be edited", async () => {
  const { uploadAll } = await load();

  const results = await uploadAll(files("a.tex"), async () => ({ note: "not_utf8" }), never);

  assert.equal(results[0].ok, true);
  assert.match(results[0].message, /cannot be edited until it is saved as UTF-8/);
});

test("uploadAll with no files sends nothing", async () => {
  const { uploadAll } = await load();

  assert.deepEqual(await uploadAll([], () => assert.fail("must not send"), never), []);
});

// A window that takes listeners, and what they do with a drag of the given kinds.
async function guarded(type, types) {
  const { guardFileDrops } = await load();
  assert.equal(typeof guardFileDrops, "function", "upload.js must export guardFileDrops(target)");
  const listeners = {};
  guardFileDrops({
    addEventListener: (name, run) => {
      listeners[name] = run;
    },
  });
  let prevented = false;
  listeners[type]?.({
    dataTransfer: { types },
    preventDefault: () => {
      prevented = true;
    },
  });
  return prevented;
}

for (const type of ["dragover", "drop"]) {
  test(`${type} of files anywhere on the window is prevented`, async () => {
    assert.equal(await guarded(type, ["Files"]), true);
  });

  test(`${type} of text is left to the browser`, async () => {
    assert.equal(await guarded(type, ["text/plain"]), false);
  });
}

test("uploadAddress puts the path into the query only", async () => {
  const { uploadAddress } = await load();
  const path = "img/Şekil 1 & 2 #%+?.png";

  for (const replace of [false, true]) {
    const address = uploadAddress("abc123", path, replace);
    const url = new URL(address, "https://example.test/");

    assert.ok(!address.startsWith("/"), "the address is relative, like the other calls of the page");
    assert.equal(url.pathname, "/api/projects/abc123/upload");
    assert.equal(url.searchParams.get("path"), path);
    assert.equal(url.searchParams.get("replace"), String(replace));
  }
});
