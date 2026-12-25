import assert from "node:assert/strict";
import { test } from "node:test";

const load = () => import("../../src/Ltx/wwwroot/js/live.js");

// A Live with sockets and a clock that only the test moves.
async function setup() {
  const { Live } = await load();
  let now = 0;
  let order = 0;
  const timers = [];
  const sockets = [];
  const messages = [];
  const states = [];
  const live = new Live({
    url: "wss://example.test/ws?project=p1",
    name: "Ayşe",
    openSocket: (url) => {
      const socket = {
        url,
        sent: [],
        closed: false,
        readyState: 0,
        send(text) {
          this.sent.push(JSON.parse(text));
        },
        close() {
          this.closed = true;
          this.readyState = 3;
        },
      };
      sockets.push(socket);
      return socket;
    },
    onMessage: (message) => messages.push(message),
    onState: (state) => states.push(state),
    setTimer: (run, ms) => {
      timers.push({ at: now + ms, order: order++, run });
    },
  });

  const advance = (ms) => {
    const end = now + ms;
    for (;;) {
      const [next] = timers.filter((one) => one.at <= end).sort((a, b) => a.at - b.at || a.order - b.order);
      if (!next) {
        break;
      }

      timers.splice(timers.indexOf(next), 1);
      now = next.at;
      next.run();
    }

    now = end;
  };
  const socket = () => sockets.at(-1);
  const receive = (message, to = socket()) => to.onmessage({ data: JSON.stringify(message) });
  const join = () => {
    socket().readyState = 1;
    socket().onopen();
    receive({ type: "welcome", connection: "c", name: "Ayşe" });
  };
  const drop = () => {
    socket().readyState = 3;
    socket().onclose({ code: 1006 });
  };
  // The time until the next socket is opened, in steps of 10 ms.
  const wait = () => {
    const before = sockets.length;
    let waited = 0;
    while (sockets.length === before && waited < 10_000) {
      advance(10);
      waited += 10;
    }

    return waited;
  };
  const about = (waited, base) => assert.ok(
    waited >= base * 0.8 && waited <= base * 1.2 + 10,
    `waited ${waited} ms, expected ${base} ms ± 20 %`,
  );

  return { live, sockets, socket, messages, states, advance, receive, join, drop, wait, about };
}

test("start opens one socket and says hello with the name first", async () => {
  const { live, sockets, socket, states } = await setup();

  live.start();
  socket().readyState = 1;
  socket().onopen();

  assert.equal(sockets.length, 1);
  assert.equal(socket().url, "wss://example.test/ws?project=p1");
  assert.deepEqual(socket().sent, [{ type: "hello", name: "Ayşe" }]);
  assert.deepEqual(states, []);
});

test("welcome means online and messages are passed on", async () => {
  const { live, join, receive, messages, states } = await setup();
  live.start();

  join();
  receive({ type: "tree", items: [] });

  assert.deepEqual(states, ["online"]);
  assert.deepEqual(messages.map((one) => one.type), ["welcome", "tree"]);
});

test("send puts a message on the socket as JSON", async () => {
  const { live, socket, join } = await setup();
  live.start();
  join();

  live.send({ type: "open", item: "f1" });

  assert.deepEqual(socket().sent.at(-1), { type: "open", item: "f1" });
});

test("send while offline drops the message, also after reconnecting", async () => {
  const { live, socket, join, drop, wait } = await setup();
  live.start();
  join();
  drop();

  live.send({ type: "push" });
  wait();
  join();

  assert.deepEqual(socket().sent, [{ type: "hello", name: "Ayşe" }]);
});

test("a lost connection is offline and retried after 0.5, 1, 2, 4 and then every 5 seconds", async () => {
  const { live, join, drop, wait, about, states, sockets } = await setup();
  live.start();
  join();
  drop();
  assert.deepEqual(states, ["online", "offline"]);

  for (const base of [500, 1000, 2000, 4000, 5000, 5000]) {
    about(wait(), base);
    drop();
  }

  assert.equal(sockets.length, 7);
  // One "offline" for every lost try, so that the app can ask for the session before the next.
  assert.deepEqual(states, ["online", ...Array(7).fill("offline")]);
});

test("after a successful connection the waiting starts at 0.5 seconds again", async () => {
  const { live, join, drop, wait, about, states } = await setup();
  live.start();
  join();
  drop();
  wait();
  drop();
  wait();
  join();

  drop();

  about(wait(), 500);
  assert.equal(states.at(-2), "online");
});

test("an error followed by a close gives one retry", async () => {
  const { live, join, drop, socket, sockets, advance } = await setup();
  live.start();
  join();

  socket().onerror?.({});
  drop();
  advance(700);

  assert.equal(sockets.length, 2);
});

test("a ping is sent every 20 seconds and answers keep the connection", async () => {
  const { live, join, socket, sockets, advance, receive, messages, states } = await setup();
  live.start();
  join();

  for (let i = 1; i <= 4; i++) {
    advance(20_000);
    assert.equal(socket().sent.filter((one) => one.type === "ping").length, i);
    receive({ type: "pong" });
  }

  assert.equal(sockets.length, 1);
  assert.deepEqual(states, ["online"]);
  assert.deepEqual(messages.map((one) => one.type), ["welcome"]);
});

test("30 seconds without a message count as lost, without waiting for the socket to say so", async () => {
  const { live, join, socket, advance, states, wait, about } = await setup();
  live.start();
  join();
  const first = socket();

  advance(29_900);
  assert.deepEqual(states, ["online"]);
  advance(100);

  assert.deepEqual(states, ["online", "offline"]);
  assert.equal(first.closed, true);
  about(wait(), 500);
});

test("a socket that was given up is not listened to any more", async () => {
  const { live, join, drop, socket, sockets, wait, receive, messages, advance } = await setup();
  live.start();
  join();
  const first = socket();
  drop();
  wait();

  receive({ type: "tree" }, first);
  first.onclose({ code: 1006 });
  advance(2000);

  assert.deepEqual(messages.map((one) => one.type), ["welcome"]);
  assert.equal(sockets.length, 2);
});

test("stop closes the socket and nothing is retried", async () => {
  const { live, join, socket, sockets, advance } = await setup();
  live.start();
  join();

  live.stop();
  socket().onclose?.({ code: 1000 });
  advance(60_000);

  assert.equal(socket().closed, true);
  assert.equal(sockets.length, 1);
});

test("stop while waiting for a retry opens no socket", async () => {
  const { live, join, drop, sockets, advance } = await setup();
  live.start();
  join();
  drop();

  live.stop();
  advance(60_000);

  assert.equal(sockets.length, 1);
});
