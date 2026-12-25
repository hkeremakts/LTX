// The dialog that changes the team password.
import { post } from "./api.js";

const element = (id) => document.getElementById(id);
const wait = countdown();

// The wait after too many wrong attempts, also used by the login: shows the remaining time and
// keeps a button off until it is over.
export function countdown() {
  let turn = 0; // a tick of an earlier countdown does nothing
  let held = null; // the button that is off

  function stop() {
    turn += 1;
    if (held) {
      held.disabled = false;
      held = null;
    }
  }

  // The message of the error names the seconds; they count down in the element of the message.
  function start(error, message, button) {
    const end = Date.now() + error.retryAfter * 1000;
    stop();
    const own = turn;
    const tick = () => {
      if (own !== turn) {
        return;
      }

      const seconds = Math.ceil((end - Date.now()) / 1000);
      if (seconds > 0) {
        message.textContent = error.message.replace(/\d+/, seconds);
        setTimeout(tick, 1000);
      } else {
        stop();
        message.textContent = "";
      }
    };
    held = button;
    button.disabled = true;
    tick();
  }

  return { start, stop, running: () => held !== null };
}

// Warns below 10 characters, counted as the server does. The password is still accepted.
export function watchLength(input, warning) {
  input.addEventListener("input", () => {
    const length = [...input.value.normalize("NFC").trim()].length;
    warning.hidden = length === 0 || length >= 10;
  });
}

export function openPasswordDialog() {
  element("password-form").reset();
  element("password-warning").hidden = true;
  element("password-error").textContent = "";
  element("password-dialog").showModal();
}

export function initPasswordDialog(onChanged) {
  const dialog = element("password-dialog");
  const form = element("password-form");
  watchLength(element("password-next"), element("password-warning"));
  element("password-cancel").addEventListener("click", () => dialog.close());
  dialog.addEventListener("close", () => {
    wait.stop();
    form.reset();
  });

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const next = element("password-next").value;
    if (next !== element("password-repeat").value) {
      element("password-error").textContent = "The two new passwords are not the same.";
      return;
    }

    const button = form.querySelector("button[type=submit]");
    button.disabled = true;
    element("password-error").textContent = "";
    try {
      await post("api/password", { current: element("password-current").value, next });
      dialog.close();
      onChanged();
    } catch (error) {
      if (error.code === "wait" && dialog.open) {
        wait.start(error, element("password-error"), button);
      } else {
        element("password-error").textContent = error.message;
      }
    } finally {
      button.disabled = wait.running();
    }
  });
}
