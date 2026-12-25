// The dialog that connects Claude: makes a key, shows it once, and lists and disconnects the keys.
import { get, post } from "./api.js";
import { cleanName, currentName } from "./name.js";

const element = (id) => document.getElementById(id);
const shown = ["url", "header", "value", "command"];
// Goes up when the dialog closes, so that a late answer never shows a key in a later one.
let opening = 0;

function clearKey() {
  element("claude-result").hidden = true;
  element("claude-copied").textContent = "";
  for (const part of shown) {
    element(`claude-${part}`).textContent = "";
  }
}

const time = (at) => new Date(at).toLocaleString();

function row(key) {
  const item = document.createElement("li");
  const name = document.createElement("span");
  name.className = "name";
  const used = key.usedAt === null ? "never used" : `last used ${time(key.usedAt)}`;
  name.textContent = `${key.name} · created ${time(key.createdAt)} · ${used}`;

  const disconnect = document.createElement("button");
  disconnect.type = "button";
  disconnect.textContent = "Disconnect";
  disconnect.addEventListener("click", async () => {
    disconnect.disabled = true;
    element("claude-error").textContent = "";
    try {
      await post(`api/claude/${encodeURIComponent(key.id)}/revoke`);
      await showKeys();
    } catch (error) {
      element("claude-error").textContent = error.message;
      disconnect.disabled = false;
    }
  });

  item.append(name, disconnect);
  return item;
}

async function showKeys() {
  try {
    const keys = await get("api/claude");
    element("claude-keys").replaceChildren(...keys.map(row));
  } catch (error) {
    element("claude-error").textContent = error.message;
  }
}

export function openClaudeDialog() {
  clearKey();
  element("claude-name").value = currentName() ?? "";
  element("claude-error").textContent = "";
  element("claude-keys").replaceChildren();
  element("claude-dialog").showModal();
  showKeys();
}

export function initClaudeDialog() {
  const dialog = element("claude-dialog");
  const form = element("claude-form");
  element("claude-close").addEventListener("click", () => dialog.close());
  dialog.addEventListener("close", () => {
    opening += 1;
    clearKey();
  });

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const name = cleanName(element("claude-name").value);
    if (name === null) {
      element("claude-error").textContent = "A name needs 1 to 40 characters and no control characters.";
      return;
    }

    const button = form.querySelector("button[type=submit]");
    const asked = opening;
    button.disabled = true;
    element("claude-error").textContent = "";
    clearKey();
    try {
      const made = await post("api/claude", { name });
      if (asked === opening) {
        for (const part of shown) {
          element(`claude-${part}`).textContent = made[part];
        }

        element("claude-result").hidden = false;
        await showKeys();
      }
    } catch (error) {
      element("claude-error").textContent = error.message;
    } finally {
      button.disabled = false;
    }
  });

  for (const button of dialog.querySelectorAll("button[data-copy]")) {
    button.addEventListener("click", async () => {
      const status = element("claude-copied");
      try {
        await navigator.clipboard.writeText(element(button.dataset.copy).textContent);
        status.textContent = "Copied.";
      } catch {
        status.textContent = "Copying failed. Select the text and copy it yourself.";
      }
    });
  }
}
