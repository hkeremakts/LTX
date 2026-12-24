import assert from "node:assert/strict";
import { beforeEach, test } from "node:test";

let requests;
let answer;
let logins;
let opened;

globalThis.window = new EventTarget();
window.addEventListener("ltx:login", () => logins++);
globalThis.location = { assign: (url) => opened.push(url) };
window.location = globalThis.location;
globalThis.fetch = async (url, options = {}) => {
  requests.push({ url, options });
  return answer();
};

beforeEach(() => {
  requests = [];
  logins = 0;
  opened = [];
});

const load = () => import("../../src/Ltx/wwwroot/js/api.js");
const json = (status, body) => () => new Response(JSON.stringify(body), {
  status,
  headers: { "Content-Type": "application/json" },
});
const empty = () => new Response(null, { status: 204 });

async function failure(promise) {
  const { ApiError } = await load();
  let caught;
  await assert.rejects(promise, (error) => {
    caught = error;
    return error instanceof ApiError;
  }, "An error answer must reject with ApiError.");
  return caught;
}

test("get returns the JSON of the answer", async () => {
  const { get } = await load();
  answer = json(200, { loggedIn: false });

  assert.deepEqual(await get("api/session"), { loggedIn: false });
  assert.equal(requests[0].url, "api/session");
  assert.equal(requests[0].options.method ?? "GET", "GET");
});

test("post sends the body as JSON, not in the address, and accepts 204", async () => {
  const { post } = await load();
  answer = empty;
  const body = { password: crypto.randomUUID() };

  await post("api/login", body);

  const [{ url, options }] = requests;
  assert.equal(url, "api/login");
  assert.equal(options.method, "POST");
  assert.equal(new Headers(options.headers).get("Content-Type"), "application/json");
  assert.deepEqual(JSON.parse(options.body), body);
});

test("post without a body works", async () => {
  const { post } = await load();
  answer = empty;

  await post("api/logout");

  assert.equal(requests[0].options.method, "POST");
});

test("an error answer becomes ApiError with status, code and message", async () => {
  const { post } = await load();
  answer = json(401, { error: "wrong_password", message: "Wrong password." });

  const error = await failure(post("api/login", {}));

  assert.equal(error.status, 401);
  assert.equal(error.code, "wrong_password");
  assert.equal(error.message, "Wrong password.");
  assert.equal(logins, 0, "A wrong password must not reopen the login view.");
});

test("401 with the code login shows the login view", async () => {
  const { get } = await load();
  answer = json(401, { error: "login", message: "Please sign in." });

  const error = await failure(get("api/errors"));

  assert.equal(error.code, "login");
  assert.equal(logins, 1, "Expected one ltx:login event on window.");
});

test("503 not_started opens the status page", async () => {
  const { get } = await load();
  answer = json(503, { error: "not_started", message: "LTX could not start. See /status.html." });

  await failure(get("api/session"));

  assert.deepEqual(opened, ["/status.html"]);
});

test("an error answer without JSON still becomes ApiError", async () => {
  const { get } = await load();
  answer = () => new Response("<html>Bad gateway</html>", { status: 502 });

  const error = await failure(get("api/session"));

  assert.equal(error.status, 502);
  assert.deepEqual(opened, []);
  assert.equal(logins, 0);
});
