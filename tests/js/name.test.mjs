import assert from "node:assert/strict";
import { test } from "node:test";

const load = () => import("../../src/Ltx/wwwroot/js/name.js");

test("cleanName trims the name", async () => {
  const { cleanName } = await load();

  assert.equal(cleanName("  Ayşe Yılmaz "), "Ayşe Yılmaz");
});

test("cleanName takes 1 to 40 characters", async () => {
  const { cleanName } = await load();

  assert.equal(cleanName("a"), "a");
  assert.equal(cleanName("a".repeat(40)), "a".repeat(40));
  assert.equal(cleanName("a".repeat(41)), null);
  assert.equal(cleanName(""), null);
  assert.equal(cleanName("   "), null);
});

test("cleanName refuses control characters", async () => {
  const { cleanName } = await load();

  assert.equal(cleanName("a\u0007b"), null);
  assert.equal(cleanName("a\nb"), null);
  assert.equal(cleanName("a\u007fb"), null);
});
