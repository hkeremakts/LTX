import assert from "node:assert/strict";
import { test } from "node:test";
import { ChangeSet, EditorState, Text, getSyncedVersion } from "../../src/Ltx/wwwroot/lib/codemirror.js";

const load = () => import("../../src/Ltx/wwwroot/js/sync.js");

// One editor with its FileSync. Messages are kept as they would arrive over the wire.
async function editor(t, doc = "abc", version = 0) {
  const { FileSync } = await load();
  t.mock.timers.enable({ apis: ["setTimeout"] });
  const sent = [];
  const sync = new FileSync({
    item: "f1",
    version,
    clientId: "me",
    send: (message) => sent.push(JSON.parse(JSON.stringify(message))),
  });
  let state = EditorState.create({ doc, extensions: [sync.extension()] });

  const self = {
    sync,
    sent,
    tick: (ms = 100) => t.mock.timers.tick(ms),
    get state() {
      return state;
    },
    get text() {
      return state.doc.toString();
    },
    get synced() {
      return getSyncedVersion(state);
    },
    get unsaved() {
      return sync.unsaved(state);
    },
    type(from, insert) {
      state = state.update({ changes: { from, insert } }).state;
      sync.changed(state);
    },
    // A change that gets its own entry in the history, such as an undo from the panel.
    async step(from, insert) {
      const { ownStep } = await load();
      assert.ok(ownStep, "sync.js must export ownStep, the userEvent of a change of its own");
      state = state.update({ changes: { from, insert }, userEvent: ownStep }).state;
      sync.changed(state);
    },
    receive(message) {
      const transaction = sync.receive(state, message);
      if (transaction) {
        state = transaction.state;
        sync.changed(state);
      }

      return transaction;
    },
    updates(from, updates) {
      return self.receive({ type: "updates", item: "f1", from, updates });
    },
    // The server stored the last push and sends it back.
    confirm(push = sent.at(-1)) {
      return self.updates(push.version, push.updates.map((one) => ({ ...one, author: "Me" })));
    },
  };
  return self;
}

const theirs = (changes) => ({ clientId: "them", author: "Ali", changes });

const apply = (text, updates) => updates
  .reduce((doc, one) => ChangeSet.fromJSON(one.changes).apply(doc), Text.of(text.split("\n")))
  .toString();

test("nothing is sent before 100 ms, then one push with all changes", async (t) => {
  const me = await editor(t);

  me.type(3, "d");
  me.tick(60);
  me.type(4, "e");
  me.tick(39);
  assert.deepEqual(me.sent, []);
  me.tick(1);

  assert.equal(me.sent.length, 1);
  const [push] = me.sent;
  assert.equal(push.type, "push");
  assert.equal(push.item, "f1");
  assert.equal(push.version, 0);
  assert.deepEqual(push.updates.map((one) => one.clientId), ["me", "me"]);
  assert.equal(apply("abc", push.updates), "abcde");
});

test("nothing is sent when nothing was typed", async (t) => {
  const me = await editor(t);

  me.sync.changed(me.state);
  me.tick(1000);

  assert.deepEqual(me.sent, []);
  assert.equal(me.unsaved, false);
});

test("a change is unsaved until the server sends it back", async (t) => {
  const me = await editor(t);

  me.type(3, "d");
  assert.equal(me.unsaved, true);
  me.tick();
  assert.equal(me.unsaved, true);
  me.confirm();

  assert.equal(me.unsaved, false);
  assert.equal(me.synced, 1);
  assert.equal(me.text, "abcd");
});

test("only one push is on its way, the rest follows at once after the confirmation", async (t) => {
  const me = await editor(t);
  me.type(3, "d");
  me.tick();

  me.type(4, "e");
  me.tick(1000);
  assert.equal(me.sent.length, 1);
  me.confirm(me.sent[0]);

  assert.equal(me.sent.length, 2);
  assert.equal(me.sent[1].version, 1);
  assert.equal(apply("abcd", me.sent[1].updates), "abcde");
});

test("changes of others are taken over and give a transaction", async (t) => {
  const me = await editor(t);

  const transaction = me.updates(0, [theirs([3, [0, "Y"]])]);

  assert.notEqual(transaction, null);
  assert.equal(me.text, "abcY");
  assert.equal(me.synced, 1);
  assert.equal(me.unsaved, false);
  me.tick(1000);
  assert.deepEqual(me.sent, []);
});

test("an empty list of updates gives null", async (t) => {
  const me = await editor(t);

  assert.equal(me.updates(0, []), null);
});

test("messages of another file are ignored", async (t) => {
  const me = await editor(t);

  const answer = me.receive({ type: "updates", item: "other", from: 0, updates: [theirs([3, [0, "Y"]])] });

  assert.equal(answer, null);
  assert.equal(me.text, "abc");
});

test("after stale the own change is sent again at once, on top of the change of the other", async (t) => {
  const me = await editor(t);
  me.type(0, "X");
  me.tick();

  me.updates(0, [theirs([3, [0, "Y"]])]);
  assert.equal(me.text, "XabcY");
  assert.equal(me.sent.length, 1);
  assert.equal(me.receive({ type: "stale", item: "f1" }), null);

  assert.equal(me.sent.length, 2);
  assert.equal(me.sent[1].version, 1);
  assert.equal(apply("abcY", me.sent[1].updates), "XabcY");
});

test("one push holds at most 500 updates and the rest follows", async (t) => {
  const me = await editor(t, "");
  for (let i = 0; i < 501; i++) {
    me.type(i, "x");
  }

  me.tick();
  assert.equal(me.sent[0].updates.length, 500);
  me.confirm();

  assert.equal(me.sent.length, 2);
  assert.equal(me.sent[1].updates.length, 1);
  assert.equal(me.sent[1].version, 500);
});

test("nothing is sent while disconnected, and reconnecting opens with the confirmed version", async (t) => {
  const me = await editor(t, "abc", 7);
  me.type(3, "d");
  me.tick();
  me.sync.disconnected();
  me.type(4, "e");
  me.tick(1000);
  assert.equal(me.sent.length, 1);

  me.sync.reconnected(me.state);
  me.tick(1000);

  assert.deepEqual(me.sent.slice(1), [{ type: "open", item: "f1", version: 7 }]);
  assert.equal(me.unsaved, true);
  assert.equal(me.text, "abcde");
});

test("after reconnecting, text the server does not have is sent", async (t) => {
  const me = await editor(t);
  me.type(3, "d");
  me.tick();
  me.sync.disconnected();
  me.sync.reconnected(me.state);

  me.updates(0, []);
  me.tick();

  assert.equal(me.sent.length, 3);
  assert.equal(me.sent[2].type, "push");
  assert.equal(me.sent[2].version, 0);
  assert.equal(apply("abc", me.sent[2].updates), "abcd");
});

test("a push that was stored while the connection broke is not entered twice", async (t) => {
  const me = await editor(t);
  me.type(3, "d");
  me.tick();
  const lost = me.sent[0];
  me.sync.disconnected();
  me.sync.reconnected(me.state);

  me.confirm(lost);
  me.tick(1000);

  assert.equal(me.text, "abcd");
  assert.equal(me.synced, 1);
  assert.equal(me.unsaved, false);
  assert.deepEqual(me.sent.map((one) => one.type), ["push", "open"]);
});

// Each push as [separate, number of updates].
const shape = (messages) => messages
  .filter((one) => one.type === "push")
  .map((one) => [one.separate === true, one.updates.length]);

test("a change of its own is pushed with separate: true, typing without the field", async (t) => {
  const me = await editor(t);
  me.type(3, "d");
  me.tick();
  me.confirm();

  await me.step(4, "e");
  me.tick();

  assert.equal("separate" in me.sent[0], false);
  assert.equal(me.sent[1].separate, true);
  assert.equal(apply("abcd", me.sent[1].updates), "abcde");
});

test("typing before and after a change of its own goes in other pushes", async (t) => {
  const me = await editor(t);
  me.type(3, "d");
  me.type(4, "e");
  await me.step(5, "f");
  me.type(6, "g");

  me.tick();
  me.confirm();
  me.tick();
  me.confirm();
  me.tick();
  me.confirm();

  assert.deepEqual(shape(me.sent), [[false, 2], [true, 1], [false, 1]]);
  assert.equal(me.unsaved, false);
  assert.equal(me.text, "abcdefg");
});

test("two changes of their own are two pushes", async (t) => {
  const me = await editor(t);
  await me.step(3, "d");
  await me.step(4, "e");

  me.tick();
  me.confirm();
  me.tick();

  assert.deepEqual(shape(me.sent), [[true, 1], [true, 1]]);
});

test("a change of its own stays one when the text of others arrives first", async (t) => {
  const me = await editor(t);
  await me.step(3, "d");

  me.updates(0, [theirs([[0, "Y"], 3])]);
  me.tick();

  assert.deepEqual(shape(me.sent), [[true, 1]]);
  assert.equal(apply("Yabc", me.sent[0].updates), "Yabcd");
});

test("after stale a change of its own is sent again as one", async (t) => {
  const me = await editor(t);
  await me.step(3, "d");
  me.tick();

  me.updates(0, [theirs([[0, "Y"], 3])]);
  me.receive({ type: "stale", item: "f1" });

  assert.deepEqual(shape(me.sent), [[true, 1], [true, 1]]);
  assert.equal(me.sent[1].version, 1);
});

test("after reconnecting a lost change of its own is sent as one, apart from new typing", async (t) => {
  const me = await editor(t);
  await me.step(3, "d");
  me.tick();
  me.sync.disconnected();
  me.type(4, "e");
  me.sync.reconnected(me.state);

  me.updates(0, []);
  me.tick();
  me.confirm();
  me.tick();

  assert.deepEqual(shape(me.sent), [[true, 1], [true, 1], [false, 1]]);
});
