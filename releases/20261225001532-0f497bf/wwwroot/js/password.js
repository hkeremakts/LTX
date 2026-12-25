// The dialog that changes the team password.
import { post } from "./api.js";

const element = (id) => document.getElementById(id);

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
  dialog.addEventListener("close", () => form.reset());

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
      element("password-error").textContent = error.message;
    } finally {
      button.disabled = false;
    }
  });
}
