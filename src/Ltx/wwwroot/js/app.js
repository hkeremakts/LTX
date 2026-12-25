// Chooses between the login view and the app, and runs the frame.
import { get, post } from "./api.js";
import { hideLogin, initLogin, showLogin } from "./login.js";
import { initPasswordDialog, openPasswordDialog } from "./password.js";
import { initProjects, showRoute } from "./projects.js";

const element = (id) => document.getElementById(id);
const frame = element("frame");

async function start() {
  let session;
  try {
    session = await get("api/session");
  } catch (error) {
    element("app").hidden = true;
    element("login").hidden = false;
    element("login-error").textContent = `LTX cannot be reached. ${error.message}`;
    return;
  }

  element("menu").open = false;
  if (session.loggedIn) {
    hideLogin();
    element("app").hidden = false;
    await showRoute();
  } else {
    element("app").hidden = true;
    for (const dialog of document.querySelectorAll("dialog[open]")) {
      dialog.close();
    }

    element("login-error").textContent = "";
    showLogin(session.password);
  }
}

function initMenu() {
  const menu = element("menu");
  element("change-password").addEventListener("click", () => {
    menu.open = false;
    element("notice").textContent = "";
    openPasswordDialog();
  });
  element("sign-out").addEventListener("click", async () => {
    try {
      await post("api/logout");
    } catch (error) {
      element("notice").textContent = `Signing out failed. ${error.message}`;
      return;
    }

    element("notice").textContent = "";
    await start();
  });
  menu.addEventListener("keydown", (event) => {
    if (event.key === "Escape") {
      menu.open = false;
      menu.querySelector("summary").focus();
    }
  });
  document.addEventListener("click", (event) => {
    if (!menu.contains(event.target)) {
      menu.open = false;
    }
  });
}

// On narrow screens one column is shown, chosen with the three buttons.
function initPanes() {
  const buttons = document.querySelectorAll(".panes button");
  for (const button of buttons) {
    button.addEventListener("click", () => {
      frame.dataset.pane = button.dataset.pane;
      for (const other of buttons) {
        other.setAttribute("aria-pressed", String(other === button));
      }
    });
  }
}

// The two borders can be dragged, or moved with the arrow keys.
function initBorders() {
  for (const border of document.querySelectorAll(".border")) {
    const name = border.dataset.border;
    const column = element(name);
    const direction = name === "files" ? 1 : -1;
    const resize = (width) => {
      const other = element(name === "files" ? "pdf" : "files").offsetWidth;
      const most = Math.max(120, frame.clientWidth - other - 200);
      frame.style.setProperty(`--${name}`, `${Math.min(Math.max(width, 120), most)}px`);
    };

    border.addEventListener("pointerdown", (event) => {
      event.preventDefault();
      border.setPointerCapture(event.pointerId);
      const from = event.clientX;
      const width = column.offsetWidth;
      const move = (moved) => resize(width + direction * (moved.clientX - from));
      border.addEventListener("pointermove", move);
      border.addEventListener("lostpointercapture", () => border.removeEventListener("pointermove", move),
        { once: true });
    });
    border.addEventListener("keydown", (event) => {
      const step = { ArrowLeft: -20, ArrowRight: 20 }[event.key];
      if (step) {
        event.preventDefault();
        resize(column.offsetWidth + direction * step);
      }
    });
  }
}

initLogin(start, start);
initPasswordDialog(() => {
  element("notice").textContent = "Password changed.";
});
initMenu();
initPanes();
initBorders();
initProjects();
window.addEventListener("ltx:login", start);
start();
