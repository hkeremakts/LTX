// The countdown after too many wrong attempts, in the dialog "Change password" and at the login.
import assert from "node:assert/strict";
import { test } from "node:test";
import { fakeElement, fakePage, response, settle } from "./fake-page.mjs";

const loginButton = fakeElement();
const element = fakePage({ "#login button[type=submit]": [loginButton] });
element("login-form").querySelector = () => loginButton;
const message = (seconds) => `Too many wrong attempts. Try again in ${seconds} seconds.`;
globalThis.fetch = async () => response(429, { error: "wait", message: message(30) }, { "Retry-After": "30" });

const error = () => element("password-error").textContent;
const button = () => element("password-form").querySelector("button[type=submit]");
let dialog;

async function refused(t) {
  t.mock.timers.enable({ apis: ["setTimeout", "setInterval", "Date"] });
  if (!dialog) {
    dialog = await import("../../src/Ltx/wwwroot/js/password.js");
    dialog.initPasswordDialog(() => {});
  }

  element("password-dialog").close();
  dialog.openPasswordDialog();
  element("password-form").fire("submit");
  await settle();
}

test("Change password counts down after too many wrong attempts and keeps the button off", async (t) => {
  await refused(t);
  assert.equal(error(), message(30));
  assert.equal(button().disabled, true);

  t.mock.timers.tick(1000);

  assert.equal(error(), message(29));
  assert.equal(button().disabled, true);
});

test("Change password can be tried again when the countdown is over", async (t) => {
  await refused(t);

  for (let second = 0; second < 30; second++) {
    t.mock.timers.tick(1000);
  }

  assert.equal(error(), "");
  assert.equal(button().disabled, false);
});

test("an old countdown does not write into the dialog that is opened again", async (t) => {
  await refused(t);

  element("password-cancel").fire("click");
  dialog.openPasswordDialog();
  t.mock.timers.tick(1000);

  assert.equal(error(), "");
  assert.equal(button().disabled, false);
});

test("the login still counts down", async (t) => {
  t.mock.timers.enable({ apis: ["setTimeout", "setInterval", "Date"] });
  const { initLogin } = await import("../../src/Ltx/wwwroot/js/login.js");
  initLogin(() => {}, () => {});

  element("login-form").fire("submit");
  await settle();
  t.mock.timers.tick(1000);

  assert.equal(element("login-error").textContent, message(29));
  assert.equal(loginButton.disabled, true);
});
