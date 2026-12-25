// Chooses between the login view and the app, and runs the frame.
import { get, post } from "./api.js";
import { setPdfPane } from "./build.js";
import { initClaudeDialog, openClaudeDialog } from "./claude.js";
import { isUnsaved } from "./editor.js";
import { hideLogin, initLogin, showLogin } from "./login.js";
import { askName } from "./name.js";
import { initPasswordDialog, openPasswordDialog } from "./password.js";
import { PdfPane } from "./pdf.js";
import { initProjects, showRoute } from "./projects.js";
import { closeProject } from "./tree.js";

const element = (id) => document.getElementById(id);
const frame = element("frame");

async function start() {
  let session;
  try {
    session = await get("api/session");
  } catch (error) {
    if (!element("app").hidden) {
      element("notice").textContent = `LTX cannot be reached. ${error.message}`;
      return; // the page stays, with the text that is in it
    }

    element("login").hidden = false;
    element("login-error").textContent = `LTX cannot be reached. ${error.message}`;
    return;
  }

  element("menu").open = false;
  if (session.loggedIn) {
    hideLogin();
    coverPage(false);
    await askName();
    element("app").hidden = false;
    const routed = showRoute();
    limitColumns(); // the window may have become smaller while the columns were not shown
    await routed;
  } else {
    // A page that is in use stays below the login, so that no text is lost.
    coverPage(!element("app").hidden);
    for (const dialog of document.querySelectorAll("dialog[open]:not(#name-dialog)")) {
      dialog.close();
    }

    element("login-error").textContent = "";
    showLogin(session.password);
  }
}

function coverPage(covered) {
  element("app").inert = covered;
  element("login").classList.toggle("over", covered);
}

// After a lost connection: is the session still valid? fetch, because get() leaves the page during a restart.
async function checkSession() {
  let session;
  try {
    session = await (await fetch("api/session")).json();
  } catch {
    return; // not reachable yet
  }

  const covered = element("login").classList.contains("over");
  if ((session.loggedIn === false && !covered) || (session.loggedIn === true && covered)) {
    await start();
  }
}

function initMenu() {
  const menu = element("menu");
  element("connect-claude").addEventListener("click", () => {
    menu.open = false;
    element("notice").textContent = "";
    openClaudeDialog();
  });
  element("change-password").addEventListener("click", () => {
    menu.open = false;
    element("notice").textContent = "";
    openPasswordDialog();
  });
  element("sign-out").addEventListener("click", async () => {
    menu.open = false;
    if (isUnsaved()) {
      element("notice").textContent = "Wait until your text is saved.";
      return;
    }

    try {
      await post("api/logout");
    } catch (error) {
      element("notice").textContent = `Signing out failed. ${error.message}`;
      return;
    }

    element("notice").textContent = "";
    closeProject();
    element("app").hidden = true;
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
  const borders = document.querySelectorAll(".border");
  // The history panel stands in the place of the PDF column.
  const shown = (id) => element(id === "pdf" && !element("history").hidden ? "history" : id);
  const set = (name, width) => frame.style.setProperty(`--${name}`, `${width}px`);
  for (const border of borders) {
    const name = border.dataset.border;
    const direction = name === "files" ? 1 : -1;
    const limited = (width) => {
      const other = shown(name === "files" ? "pdf" : "files").offsetWidth;
      const most = Math.max(120, frame.clientWidth - other - 200);
      return Math.min(Math.max(width, 120), most);
    };
    const resize = (width) => set(name, limited(width));

    border.addEventListener("pointerdown", (event) => {
      event.preventDefault();
      border.setPointerCapture(event.pointerId);
      const from = event.clientX;
      const width = shown(name).offsetWidth;
      const move = (moved) => resize(width + direction * (moved.clientX - from));
      border.addEventListener("pointermove", move);
      border.addEventListener("lostpointercapture", () => border.removeEventListener("pointermove", move),
        { once: true });
    });
    border.addEventListener("keydown", (event) => {
      const step = { ArrowLeft: -20, ArrowRight: 20 }[event.key];
      if (step) {
        event.preventDefault();
        resize(shown(name).offsetWidth + direction * step);
      }
    });
  }

  // For a smaller window, and for columns that are shown again after it became smaller. Both columns are
  // limited together: the wider one gives way first, until both are equally wide. While the borders are not
  // shown (narrow page, project list) the widths do not count.
  const limitColumns = () => {
    if ([...borders].some((border) => border.offsetWidth === 0)) {
      return;
    }

    const columns = ["files", "pdf"].map((name) => ({ name, width: shown(name).offsetWidth }));
    const [wide, narrow] = columns.sort((a, b) => b.width - a.width);
    const room = frame.clientWidth - 200; // 200 px stay for the editor
    const first = Math.max(120, Math.min(wide.width, Math.max(room - narrow.width, Math.floor(room / 2))));
    const second = Math.max(120, Math.min(narrow.width, room - first));
    for (const [column, width] of [[wide, first], [narrow, second]]) {
      if (column.width > 0 && column.width !== width) {
        set(column.name, width);
      }
    }
  };
  window.addEventListener("resize", limitColumns);
  return limitColumns;
}

initLogin(start, start);
initPasswordDialog(() => {
  element("notice").textContent = "Password changed.";
  // The sockets close before the new cookie arrives, so the login may have appeared.
  checkSession();
});
initClaudeDialog();
initMenu();
initPanes();
const limitColumns = initBorders();
initProjects();
window.addEventListener("hashchange", limitColumns); // after the listener of initProjects(), which shows the frame
setPdfPane(new PdfPane(element("pdf-view"), element("pdf-toolbar")));
window.addEventListener("ltx:login", start);
window.addEventListener("ltx:offline", checkSession);
start();
