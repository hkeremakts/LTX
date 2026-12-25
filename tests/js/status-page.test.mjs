// The line of the status page about the backup. status.js is a plain script, so it runs in its own context.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { runInNewContext } from "node:vm";

const root = new URL("../../src/Ltx/wwwroot/", import.meta.url);
const script = readFileSync(new URL("js/status.js", root), "utf8");

// Runs the script with this answer of api/health, or without an answer, and gives the line about the backup.
async function backupLine(health) {
  const elements = new Map();
  const element = (id) => {
    if (!elements.has(id)) {
      elements.set(id, { textContent: "", hidden: false, replaceChildren() {} });
    }

    return elements.get(id);
  };
  runInNewContext(script, {
    document: { getElementById: element, createElement: () => ({}) },
    location: { href: "https://ltx.test/status.html", protocol: "https:" },
    URL,
    fetch: async (url) => {
      if (url !== "api/health" || health === null) {
        throw new Error("no answer");
      }

      return { ok: true, json: async () => health };
    },
    WebSocket: class {
      close() {}
    },
    setTimeout: () => 0,
    clearTimeout() {},
  });
  await new Promise((resolve) => setImmediate(resolve));
  return element("backup").textContent;
}

const health = (backup) => ({ version: "1", state: "ok", step: null, bits: 64, data: "beside", backup });

for (const [state, line] of [
  ["ok", "✓ Backup: there is one of the last 3 days."],
  ["old", "✗ Backup: the newest one is more than 3 days old."],
  ["none", "✗ Backup: there is none yet."],
]) {
  test(`the status page says in words that the backup is "${state}"`, async () => {
    assert.equal(await backupLine(health(state)), line);
  });
}

test("without an answer of the server the state of the backup is unknown", async () => {
  assert.equal(await backupLine(null), "✗ Backup: unknown");
});

test("status.html has a line for the backup", () => {
  assert.match(readFileSync(new URL("status.html", root), "utf8"), /id="backup"/);
});
