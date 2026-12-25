import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import {
  ChangeSet, EditorState, Text, collab, receiveUpdates, sendableUpdates,
} from "../../src/Ltx/wwwroot/lib/codemirror.js";

const load = () => import("../../src/Ltx/wwwroot/js/undo.js");

const toText = (string) => Text.of(string.split("\n"));
const apply = (changes, string) => changes.apply(toText(string)).toString();

// The stored history of one file. Version n is texts[n]; updates[n - 1] turns n - 1 into n.
function file(start) {
  const texts = [start];
  const updates = [];
  const self = {
    texts,
    updates,
    get text() {
      return texts.at(-1);
    },
    get version() {
      return updates.length;
    },
    push(changes) {
      updates.push(changes.toJSON());
      texts.push(apply(changes, self.text));
      return self;
    },
    change(spec) {
      return self.push(ChangeSet.of(spec, self.text.length));
    },
    // Replaces the first `old` (which must be there) by `next`.
    replace(old, next) {
      const from = self.text.indexOf(old);
      assert.ok(from >= 0, `"${old}" is not in "${self.text}"`);
      return self.change({ from, to: from + old.length, insert: next });
    },
    insert(at, insert) {
      return self.change({ from: at, insert });
    },
  };
  return self;
}

const input = (history, from, to, pending = []) => ({
  text: history.texts[from], from, to, updates: history.updates.slice(from), pending,
});

// The ChangeSet that undoes the versions from+1 … to, or null.
async function undo(history, from, to, pending) {
  const { undoChange } = await load();
  return undoChange(input(history, from, to, pending));
}

// The text after the undo was applied to the current one, or null.
async function undone(history, from, to = from + 1) {
  const changes = await undo(history, from, to);
  return changes === null ? null : apply(changes, history.text);
}

// Undoes and stores the result, as the editor does. Returns the version before it.
async function undoAndStore(history, from, to = from + 1) {
  const changes = await undo(history, from, to);
  assert.ok(changes !== null, `undoing ${from + 1}…${to} of "${history.text}" must give a change`);
  const before = history.version;
  history.push(changes);
  return before;
}

test("undo.js has no DOM", async () => {
  await load();
  const script = await readFile(new URL("../../src/Ltx/wwwroot/js/undo.js", import.meta.url), "utf8");
  assert.doesNotMatch(script, /\b(document|window)\./);
});

test("an insertion is taken out again", async () => {
  const history = file("the sat").insert(4, "cat ");
  assert.equal(await undone(history, 0), "the sat");
});

test("a deletion is put back", async () => {
  const history = file("the cat sat").replace("cat ", "");
  assert.equal(await undone(history, 0), "the cat sat");
});

test("a replacement is turned around", async () => {
  const history = file("the cat sat").replace("cat", "dog");
  assert.equal(await undone(history, 0), "the cat sat");
});

test("a change of several versions and several lines is undone as one", async () => {
  const history = file("one\ntwo\nthree")
    .replace("two", "2\n2b")
    .replace("one", "1")
    .insert(0, "zero\n");
  assert.equal(await undone(history, 0, 3), "one\ntwo\nthree");
});

test("an old change is undone and later work before and after it stays", async () => {
  const history = file("the cat sat on the mat")
    .replace("cat", "dog")
    .insert(0, "Today ")
    .replace("mat", "sofa");
  assert.equal(await undone(history, 0), "Today the cat sat on the sofa");
});

test("text that others wrote inside an inserted passage stays", async () => {
  const history = file("a cat").insert(2, "big fat ").insert(6, "very ");
  assert.equal(await undone(history, 0), "a very cat");
});

test("what is left of a partly rewritten replacement is undone", async () => {
  const history = file("the cat sat").replace("cat", "doggy").replace("gy", "");
  assert.equal(await undone(history, 0), "the cat sat");
});

test("an insertion that was deleted later gives null", async () => {
  const history = file("the sat").insert(4, "cat ").replace("cat ", "");
  assert.equal(await undone(history, 0), null);
});

test("a replacement whose new text was rewritten gives null and brings nothing back", async () => {
  const history = file("the cat sat").replace("cat", "dog").replace("dog", "cow");
  assert.equal(await undone(history, 0), null);
});

test("a change that changed nothing in the end gives null", async () => {
  const history = file("abc").insert(1, "x").replace("x", "");
  assert.equal(await undone(history, 0, 2), null);
});

test("each passage is judged on its own", async () => {
  // One change with two passages: "one" → "1" and "three" → "3".
  const history = file("one two three");
  history.change([{ from: 0, to: 3, insert: "1" }, { from: 8, to: 13, insert: "3" }]);
  history.replace("1", "uno");
  assert.equal(await undone(history, 0), "uno two three");
});

for (const [name, start, old, next] of [
  ["an insertion", "the sat", "sat", "cat sat"],
  ["a deletion", "the cat sat", "cat ", ""],
  ["a replacement", "the cat sat", "cat", "dog"],
]) {
  test(`undoing ${name} twice: the second time gives null`, async () => {
    const history = file(start).replace(old, next);
    await undoAndStore(history, 0);
    assert.equal(await undone(history, 0), null);
  });

  test(`undoing the undo of ${name} brings the text back`, async () => {
    const history = file(start).replace(old, next);
    const changed = history.text;
    const version = await undoAndStore(history, 0);
    assert.equal(await undone(history, version), changed);
  });

  test(`after an undo of the undo of ${name}, undoing it once more does no damage`, async () => {
    const history = file(start).replace(old, next);
    const version = await undoAndStore(history, 0);
    await undoAndStore(history, version);
    const again = await undone(history, 0);
    assert.ok(again === null || again === start, `expected null or "${start}", got "${again}"`);
  });
}

test("undoing a deletion twice gives null when others typed at that place before the undo", async () => {
  const history = file("the cat sat").replace("cat ", "").insert(4, "old ");
  await undoAndStore(history, 0);
  assert.equal(await undone(history, 0), null);
});

test("undoing a deletion twice gives null when others typed just before the restored text", async () => {
  const history = file("the cat sat").replace("cat ", "");
  await undoAndStore(history, 0);
  history.insert(history.text.indexOf("cat"), "black ");
  assert.equal(await undone(history, 0), null);
});

test("undoing a deletion twice gives null when others typed just after the restored text", async () => {
  const history = file("the cat sat").replace("cat ", "");
  await undoAndStore(history, 0);
  history.insert(history.text.indexOf("sat"), "that ");
  assert.equal(await undone(history, 0), null);
});

test("undoing a change with two deletions twice gives null when they moved together", async () => {
  const history = file("aXXbYYc");
  history.change([{ from: 1, to: 3 }, { from: 4, to: 6 }]); // → "abc"
  history.replace("b", "");
  await undoAndStore(history, 0);
  assert.equal(history.text, "aXXYYc");
  assert.equal(await undone(history, 0), null);
});

test("a deletion is put back again after the restored text was deleted once more", async () => {
  const history = file("the cat sat").replace("cat ", "");
  await undoAndStore(history, 0);
  history.replace("cat ", "");
  assert.equal(await undone(history, 0), "the cat sat");
});

test("a deletion that someone already pasted back at that place gives null", async () => {
  const history = file("the cat sat").replace("cat ", "").insert(4, "cat ");
  assert.equal(await undone(history, 0), null);
});

test("a deletion is put back if the same text was inserted somewhere else", async () => {
  const history = file("the cat sat").replace("cat ", "").insert(0, "cat ");
  assert.equal(await undone(history, 0), "cat the cat sat");
});

test("a deletion is put back if a longer text containing it was inserted at that place", async () => {
  const history = file("x cat y").replace("cat", "").insert(2, "concatenate");
  const text = await undone(history, 0);
  assert.ok(text !== null, "the deleted word was not put back by anyone");
  assert.equal(text.length, "x concatenate y".length + 3);
  assert.ok(text.includes("concatenate"), text);
});

test("unconfirmed typing in the same passage stays, and the result fits the editor", async () => {
  const history = file("a cat").insert(2, "big fat ");
  const pending = ChangeSet.of({ from: 6, insert: "very " }, history.text.length);
  const changes = await undo(history, 0, 1, [pending]);
  assert.equal(apply(changes, apply(pending, history.text)), "a very cat");
});

test("unconfirmed changes count: a deletion not yet sent leaves nothing to undo", async () => {
  const history = file("the sat").insert(4, "cat ");
  const pending = ChangeSet.of({ from: 4, to: 8 }, history.text.length);
  assert.equal(await undo(history, 0, 1, [pending]), null);
});

test("an undo that is not yet confirmed is not made a second time", async () => {
  const history = file("the cat sat").replace("cat ", "");
  const first = await undo(history, 0, 1);
  assert.equal(await undo(history, 0, 1, [first]), null);
});

test("someone typing in the passage while the undo is sent: both end with the same text", async () => {
  const history = file("a cat").insert(2, "big fat ");
  const start = (clientID) => EditorState.create({
    doc: history.text, extensions: [collab({ startVersion: 1, clientID })],
  });
  let mine = start("me");
  let theirs = start("them");
  const wire = (state) => sendableUpdates(state).map((one) => ({ clientID: one.clientID, changes: one.changes }));

  theirs = theirs.update({ changes: { from: 6, insert: "very " } }).state;
  mine = mine.update({ changes: await undo(history, 0, 1) }).state;
  const first = wire(theirs); // the server takes theirs first
  theirs = theirs.update(receiveUpdates(theirs, first)).state;
  mine = mine.update(receiveUpdates(mine, first)).state;
  const second = wire(mine);
  mine = mine.update(receiveUpdates(mine, second)).state;
  theirs = theirs.update(receiveUpdates(theirs, second)).state;

  assert.equal(mine.doc.toString(), "a very cat");
  assert.equal(theirs.doc.toString(), "a very cat");
});

test("textsOf gives the text before and after the change, without later ones", async () => {
  const { textsOf } = await load();
  const history = file("zero").insert(4, "\none").insert(0, "new ").insert(0, "later ");
  assert.deepEqual(
    textsOf({ text: history.texts[1], from: 1, to: 2, updates: history.updates.slice(1) }),
    { before: "zero\none", after: "new zero\none" },
  );
  assert.deepEqual(
    textsOf({ text: history.texts[0], from: 0, to: 2, updates: history.updates }),
    { before: "zero", after: "new zero\none" },
  );
});

// The one change of a ChangeSet: [from, to, inserted].
function passages(changes) {
  const found = [];
  changes.iterChanges((fromA, toA, fromB, toB, inserted) => found.push([fromA, toA, inserted.toString()]));
  return found;
}

for (const [name, current, target, expected] of [
  ["keeps the common start and end", "the cat sat", "the dog sat", [[4, 7, "dog"]]],
  ["replaces everything between the first and the last difference", "a1b2c", "a9b8c", [[1, 4, "9b8"]]],
  ["only adds when the text grows", "aaa", "aaaa", [[3, 3, "a"]]],
  ["only removes when the text shrinks", "aaaa", "aaa", [[3, 4, ""]]],
  ["works across lines", "one\ntwo\nthree", "one\n2\nthree", [[4, 7, "2"]]],
  ["does not cut an emoji after its first half", "a😀b", "a😁b", [[1, 3, "😁"]]],
  ["does not cut an emoji before its second half", "a\u{1F600}b", "a\u{1F200}b", [[1, 3, "\u{1F200}"]]],
]) {
  test(`replaceChange ${name}`, async () => {
    const { replaceChange } = await load();
    const changes = replaceChange(current, target);
    assert.equal(apply(changes, current), target);
    assert.deepEqual(passages(changes), expected);
  });
}

test("replaceChange gives null when the texts are the same", async () => {
  const { replaceChange } = await load();
  assert.equal(replaceChange("same\ntext", "same\ntext"), null);
});

test("10,000 updates are put together in under a second", async () => {
  const limit = process.env.CI ? 10_000 : 1000; // the shared computers of GitHub are several times slower
  const { textsOf, undoChange } = await load();
  let length = 200_000;
  const updates = [];
  for (let i = 0; i < 10_000; i++) {
    // Scattered over the whole file, so that the changes do not melt into one.
    updates.push(ChangeSet.of({ from: (i * 7919) % length, insert: "x" }, length).toJSON());
    length++;
  }

  const text = "-".repeat(200_000);
  for (const to of [1, 500, 10_000]) {
    let started = performance.now();
    undoChange({ text, from: 0, to, updates, pending: [] });
    const undoTime = performance.now() - started;
    started = performance.now();
    textsOf({ text, from: 0, to, updates });
    const textsTime = performance.now() - started;
    assert.ok(undoTime < limit, `undoChange with to=${to} took ${Math.round(undoTime)} ms`);
    assert.ok(textsTime < limit, `textsOf with to=${to} took ${Math.round(textsTime)} ms`);
  }
});

// Random changes. Every character is new, so it is known who wrote what and nothing can match by chance.
function random(seed) {
  let state = seed;
  let letter = 0x4e00;
  const below = (limit) => {
    state = (state * 48271) % 2147483647;
    return state % limit;
  };
  const fresh = (count) => Array.from({ length: count }, () => String.fromCharCode(letter++)).join("");
  return {
    below,
    fresh,
    change(history) {
      const { length } = history.text;
      const from = below(length + 1);
      const kind = length === 0 ? 0 : below(3); // insert, delete, replace
      const to = kind === 0 ? from : Math.min(length, from + 1 + below(5));
      const insert = kind === 1 ? "" : fresh(1 + below(4));
      return from === to && insert === "" ? history : history.change({ from, to, insert });
    },
    times(history, count) {
      for (let i = 0; i < count; i++) {
        this.change(history);
      }

      return history;
    },
  };
}

// What rule 1 asks for, told for texts in which every character occurs once.
async function checkUndo(history, from, to, note) {
  const before = history.texts[from];
  const after = history.texts[to];
  const current = history.text;
  let done = ChangeSet.empty(before.length);
  for (let version = from; version < to; version++) {
    done = done.compose(ChangeSet.fromJSON(history.updates[version]));
  }

  const expected = new Set(current);
  done.iterChanges((fromA, toA, fromB, toB) => {
    const inserted = [...after.slice(fromB, toB)];
    if (inserted.length > 0 && !inserted.some((one) => current.includes(one))) {
      return; // nothing of it is left
    }

    for (const one of inserted) {
      expected.delete(one);
    }

    for (const one of before.slice(fromA, toA)) {
      expected.add(one);
    }
  });

  const changes = await undo(history, from, to);
  const result = changes === null ? current : apply(changes, current);
  const where = `${note}: "${before}" → "${after}" → now "${current}" gave "${result}"`;
  assert.equal([...result].sort().join(""), [...expected].sort().join(""), `wrong characters, ${where}`);
  for (const order of [before, current]) {
    assert.equal(
      [...result].filter((one) => order.includes(one)).join(""),
      [...order].filter((one) => result.includes(one)).join(""),
      `wrong order, ${where}`,
    );
  }

  assert.equal(changes === null, result === current, `an empty result must be null, ${where}`);
  return changes;
}

test("random changes before, after and inside the passage, then undo and undo of the undo", async () => {
  for (let seed = 1; seed <= 500; seed++) {
    const dice = random(seed);
    const history = file(dice.fresh(dice.below(20)));
    dice.times(history, dice.below(3));
    const from = history.version;
    dice.times(history, 1 + dice.below(3));
    const to = history.version;
    dice.times(history, dice.below(6));

    const changes = await checkUndo(history, from, to, `seed ${seed}`);
    if (changes !== null) {
      const version = history.version;
      history.push(changes);
      dice.times(history, dice.below(4));
      await checkUndo(history, version, version + 1, `seed ${seed}, undo of the undo`);
    }
  }
});

test("random changes: undoing one passage twice gives null the second time", async () => {
  for (let seed = 1; seed <= 500; seed++) {
    const dice = random(seed);
    const history = file(dice.fresh(1 + dice.below(20)));
    const from = history.version;
    dice.change(history);
    if (history.version === from) {
      continue;
    }

    dice.times(history, dice.below(6));
    const changes = await undo(history, from, from + 1);
    if (changes === null) {
      continue;
    }

    history.push(changes);
    if (seed % 3 === 1) {
      history.insert(0, dice.fresh(2));
    } else if (seed % 3 === 2) {
      history.insert(history.text.length, dice.fresh(2));
    }

    assert.equal(await undone(history, from), null, `seed ${seed}: "${history.texts[from]}" → now "${history.text}"`);
  }
});
