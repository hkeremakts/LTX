// The view before signing in: the setup, the password question or why neither works.
import { post } from "./api.js";
import { countdown } from "./countdown.js";
import { watchLength } from "./password.js";

const element = (id) => document.getElementById(id);
const wait = countdown();

export function showLogin(state) {
  element("login").hidden = false;
  element("unprepared").hidden = state !== "unprepared";
  element("setup-form").hidden = state !== "locked";
  element("login-form").hidden = state !== "ready";
  const first = state === "locked" ? element("setup-code") : element("login-password");
  first.focus();
}

export function hideLogin() {
  element("login").hidden = true;
  element("setup-form").reset();
  element("login-form").reset();
  element("setup-warning").hidden = true;
  stopWait();
  element("login-error").textContent = "";
}

// onDone runs after signing in; onChanged when the state of the server is another than shown.
export function initLogin(onDone, onChanged) {
  watchLength(element("setup-password"), element("setup-warning"));

  element("setup-form").addEventListener("submit", (event) => {
    event.preventDefault();
    const password = element("setup-password").value;
    if (password !== element("setup-repeat").value) {
      element("login-error").textContent = "The two passwords are not the same.";
      return;
    }

    send(event.target, "api/setup", { code: element("setup-code").value, password }, onDone, onChanged);
  });

  element("login-form").addEventListener("submit", (event) => {
    event.preventDefault();
    send(event.target, "api/login", { password: element("login-password").value }, onDone, onChanged);
  });
}

async function send(form, url, body, onDone, onChanged) {
  const button = form.querySelector("button[type=submit]");
  button.disabled = true;
  element("login-error").textContent = "";
  try {
    await post(url, body);
  } catch (error) {
    if (error.code === "wait") {
      stopWait();
      wait.start(error, element("login-error"), button);
      return;
    }

    button.disabled = false;
    element("login-error").textContent = error.message;
    if (["closed", "locked", "unprepared"].includes(error.code)) {
      onChanged();
    }

    return;
  }

  button.disabled = false;
  onDone();
}

function stopWait() {
  wait.stop();
  for (const button of document.querySelectorAll("#login button[type=submit]")) {
    button.disabled = false;
  }
}
