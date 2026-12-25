import assert from "node:assert/strict";
import { test } from "node:test";
import {
  ChangeSet, EditorSelection, EditorState, EditorView, collab, getSyncedVersion, receiveUpdates, sendableUpdates,
} from "../../src/Ltx/wwwroot/lib/codemirror.js";

const load = () => import("../../src/Ltx/wwwroot/js/cursors.js");

// An editor of the client "me" with the cursors of the others, without a DOM.
async function editor(doc = "abc", version = 0) {
  const module = await load();
  let state = EditorState.create({
    doc,
    extensions: [collab({ startVersion: version, clientID: "me" }), module.cursorExtension()],
  });
  const self = {
    ...module,
    get state() {
      return state;
    },
    get text() {
      return state.doc.toString();
    },
    apply(spec) {
      state = state.update(spec).state;
      return state;
    },
    type(from, insert) {
      return self.apply({ changes: { from, insert }, selection: { anchor: from + insert.length } });
    },
    select(anchor, head = anchor) {
      return self.apply({ selection: EditorSelection.single(anchor, head) });
    },
    // A change of another person arrives, as the server sends it.
    arrive(from, insert, to = from) {
      const length = state.doc.length - sendableUpdates(state)
        .reduce((sum, one) => sum + one.changes.newLength - one.changes.length, 0);
      const changes = ChangeSet.of({ from, to, insert }, length);
      state = receiveUpdates(state, [{ clientID: "them", changes }]).state;
      return state;
    },
    // The server sends the own changes back.
    confirm() {
      state = receiveUpdates(state, sendableUpdates(state)).state;
      return state;
    },
    show(connection, anchor, head = anchor, name = "Ali", color = 1) {
      self.apply({ effects: module.setCursor.of({ connection, name, color, anchor, head }) });
    },
    cursor(connection) {
      const found = state.field(module.cursorField).get(connection);
      return found && [found.anchor, found.head];
    },
  };
  return self;
}

test("setCursor adds a cursor with name and colour, and replaces the one of the same connection", async () => {
  const me = await editor();

  me.show("c1", 1, 2, "Ayşe", 3);
  const first = me.state.field(me.cursorField).get("c1");
  me.show("c2", 0);
  me.show("c1", 3, 3, "Ayşe", 3);

  assert.deepEqual([first.name, first.color, first.anchor, first.head], ["Ayşe", 3, 1, 2]);
  assert.equal(me.state.field(me.cursorField).size, 2);
  assert.deepEqual(me.cursor("c1"), [3, 3]);
});

test("clearCursor removes the cursor of one connection only", async () => {
  const me = await editor();
  me.show("c1", 1);
  me.show("c2", 2);

  me.apply({ effects: me.clearCursor.of("c1") });

  assert.equal(me.cursor("c1"), undefined);
  assert.deepEqual(me.cursor("c2"), [2, 2]);
});

test("clearCursor of an unknown connection changes nothing", async () => {
  const me = await editor();
  me.show("c1", 1);

  me.apply({ effects: me.clearCursor.of("nobody") });

  assert.deepEqual(me.cursor("c1"), [1, 1]);
});

test("cursors move with the text before them and stay for changes after them", async () => {
  const me = await editor("abcdef");
  me.show("c1", 3, 4);

  me.type(0, "xx");
  assert.deepEqual(me.cursor("c1"), [5, 6]);
  me.type(8, "y");
  assert.deepEqual(me.cursor("c1"), [5, 6]);
});

test("a cursor in deleted text moves to where the text was", async () => {
  const me = await editor("abcdef");
  me.show("c1", 3);

  me.apply({ changes: { from: 1, to: 5 } });

  assert.deepEqual(me.cursor("c1"), [1, 1]);
});

test("a cursor moves behind the text that arrives at its place", async () => {
  const me = await editor("abc");
  me.show("c1", 3);

  me.arrive(3, "xy");

  assert.deepEqual(me.cursor("c1"), [5, 5]);
});

test("typing at the place of another cursor leaves it before the own text", async () => {
  const me = await editor("abc");
  me.show("c1", 3);

  me.type(3, "y");

  assert.deepEqual(me.cursor("c1"), [3, 3]);
});

test("two people type at the same position: both cursors stay behind their own text", async () => {
  const me = await editor("abc");
  me.select(3);
  me.show("them", 3);

  me.type(3, "y");
  me.arrive(3, "x");
  assert.equal(me.text, "abcxy");
  assert.deepEqual(me.cursor("them"), [4, 4]);
  assert.equal(me.state.selection.main.head, 5);

  // Their cursor message follows, with the position in the confirmed text "abcx".
  me.show("them", me.toLocal(me.state, 4));
  assert.deepEqual(me.cursor("them"), [4, 4]);
});

test("toLocal keeps a position while nothing is unconfirmed", async () => {
  const me = await editor("abc", 7);

  assert.equal(me.toLocal(me.state, 0), 0);
  assert.equal(me.toLocal(me.state, 3), 3);
});

test("toLocal moves a position through the own unconfirmed changes", async () => {
  const me = await editor("abcdef");

  me.type(0, "xx");
  me.type(3, "y");

  assert.equal(me.text, "xxaybcdef");
  assert.equal(me.toLocal(me.state, 0), 0);
  assert.equal(me.toLocal(me.state, 3), 6);
});

test("toLocal keeps a position before own text that was typed at that place", async () => {
  const me = await editor("abc");

  me.type(2, "yy");

  assert.equal(me.toLocal(me.state, 2), 2);
  assert.equal(me.toLocal(me.state, 3), 5);
});

test("toLocal gives the place of the gap for a position in own deleted text", async () => {
  const me = await editor("abcdef");

  me.apply({ changes: { from: 1, to: 5 } });

  assert.equal(me.toLocal(me.state, 3), 1);
});

// CursorSender: what this browser tells about its own cursor.
async function sender(t, doc = "abcdef", version = 0) {
  const me = await editor(doc, version);
  t.mock.timers.enable({ apis: ["setTimeout"] });
  const sent = [];
  const cursors = new me.CursorSender({
    item: "f1",
    send: (message) => sent.push(JSON.parse(JSON.stringify(message))),
  });
  return {
    me,
    sent,
    cursors,
    tick: (ms = 100) => t.mock.timers.tick(ms),
    move(anchor, head) {
      cursors.changed(me.select(anchor, head));
    },
  };
}

const message = (version, anchor, head = anchor) => ({ type: "cursor", item: "f1", version, anchor, head });

test("the cursor is sent after 100 ms with the newest position", async (t) => {
  const { sent, move, tick } = await sender(t, "abcdef", 7);

  move(1);
  tick(50);
  move(2);
  move(4, 3);
  tick(49);
  assert.deepEqual(sent, []);
  tick(1);

  assert.deepEqual(sent, [message(7, 4, 3)]);
});

test("the cursor is sent at most every 100 ms", async (t) => {
  const { sent, move, tick } = await sender(t);
  move(1);
  tick();

  move(2);
  tick(99);
  assert.equal(sent.length, 1);
  tick(1);

  assert.deepEqual(sent, [message(0, 1), message(0, 2)]);
});

test("a cursor that did not change is not sent again", async (t) => {
  const { sent, move, tick } = await sender(t);
  move(1);
  tick();

  move(1);
  tick(1000);
  move(2);
  move(1);
  tick(1000);

  assert.deepEqual(sent, [message(0, 1)]);
});

test("in an empty file the cursor is sent at 0", async (t) => {
  const { me, sent, cursors, tick } = await sender(t, "");

  cursors.changed(me.state);
  tick();

  assert.deepEqual(sent, [message(0, 0)]);
});

test("nothing is sent while a change is unconfirmed, and the position follows the confirmation", async (t) => {
  const { me, sent, cursors, tick } = await sender(t, "abc");

  cursors.changed(me.type(3, "d"));
  tick(1000);
  assert.deepEqual(sent, []);
  cursors.changed(me.confirm());
  tick();

  assert.equal(getSyncedVersion(me.state), 1);
  assert.deepEqual(sent, [message(1, 4)]);
});

test("a move that waits is not sent once something is typed", async (t) => {
  const { me, sent, cursors, move, tick } = await sender(t);

  move(1);
  tick(50);
  cursors.changed(me.type(1, "x"));
  tick(1000);

  assert.deepEqual(sent, []);
});

test("after stop nothing is sent any more", async (t) => {
  const { sent, cursors, move, tick } = await sender(t);

  move(1);
  cursors.stop();
  tick(1000);

  assert.deepEqual(sent, []);
});

// The drawn cursor. The page draws it anew, and shows its name again, when it is not equal to the old one.
function drawn(me) {
  for (const set of me.state.facet(EditorView.decorations)) {
    for (const range = set.iter(); range.value; range.next()) {
      if (range.value.spec.widget) {
        return range.value.spec.widget;
      }
    }
  }

  return assert.fail("no cursor is drawn");
}

test("a third person who types at a cursor does not make its name appear again", async () => {
  const me = await editor("abc");
  me.show("ali", 3);
  const before = drawn(me);

  me.arrive(3, "x");
  assert.equal(drawn(me).eq(before), true, "the name must not show again when the text arrives");
  // Ali's cursor stayed before the text of the third person, and Ali's browser says so.
  me.show("ali", 3);

  assert.deepEqual(me.cursor("ali"), [3, 3]);
  assert.equal(drawn(me).eq(before), true, "the name must not show again when Ali reports the same place");
});

test("a person who types makes the name at their cursor appear again", async () => {
  const me = await editor("abc");
  me.show("ali", 3);
  const before = drawn(me);

  me.arrive(3, "x");
  me.show("ali", 4);

  assert.equal(drawn(me).eq(before), false);
});

test("a person who moves after a third one typed there makes the name appear again", async () => {
  const me = await editor("abc");
  me.show("ali", 3);
  const before = drawn(me);

  me.arrive(3, "x");
  me.show("ali", 1);

  assert.equal(drawn(me).eq(before), false);
});

test("a name opens to the left only when there is no room on the right", async () => {
  const { opensLeft } = await load();

  assert.equal(typeof opensLeft, "function", "cursors.js must export opensLeft(cursorX, nameWidth, rightEdge)");
  assert.equal(opensLeft(100, 50, 400), false);
  assert.equal(opensLeft(350, 50, 400), false);
  assert.equal(opensLeft(351, 50, 400), true);
  assert.equal(opensLeft(400, 50, 400), true);
});
