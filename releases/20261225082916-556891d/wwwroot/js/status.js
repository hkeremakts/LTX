"use strict";

function show(id, ok, text) {
  document.getElementById(id).textContent = (ok ? "✓ " : "✗ ") + text;
}

function details(health) {
  const error = health.error || {};
  return ` (step: ${health.step}, reason: ${health.reason ?? "none"}, type: ${error.type ?? "none"}, ` +
    `code: ${error.code ?? "none"}, method: ${error.method ?? "none"})`;
}

async function checkStart() {
  let health;
  try {
    const response = await fetch("api/health", { cache: "no-store" });
    if (!response.ok) {
      throw new Error(`HTTP ${response.status}`);
    }
    health = await response.json();
  } catch (error) {
    show("app", false, `App: no answer from api/health (${error.message})`);
    const others = [["folder", "Data folder"], ["database", "Database"], ["note", "Note"], ["backup", "Backup"]];
    for (const [id, name] of others) {
      show(id, false, `${name}: unknown`);
    }
    return;
  }

  // The steps in the order of the start. What comes after a failed step did not run.
  const steps = ["host", "folder", "database", "note"];
  const failed = health.state === "ok" ? steps.length : steps.indexOf(health.step);
  const places = { beside: "beside the site", inside: "inside the site", fixed: "fixed folder" };
  const lines = [
    ["app", "host", `App: version ${health.version}, ${health.bits} bit`],
    ["folder", "folder", `Data folder: ${places[health.data] ?? "not chosen"}`],
    ["database", "database", "Database"],
    ["note", "note", "Note"],
  ];
  for (const [id, step, text] of lines) {
    const index = steps.indexOf(step);
    let more = "";
    if (index === failed) {
      more = details(health);
    } else if (index > failed) {
      more = ": not reached";
    }
    show(id, index < failed, text + more);
  }

  const backups = {
    ok: "there is one of the last 3 days.",
    old: "the newest one is more than 3 days old.",
    none: "there is none yet.",
  };
  show("backup", health.backup === "ok", `Backup: ${backups[health.backup] ?? "unknown"}`);
}

function checkWebSocket() {
  const address = new URL("api/health/ws", location.href);
  address.protocol = location.protocol === "https:" ? "wss:" : "ws:";
  const socket = new WebSocket(address);
  let done = false;
  let timer;
  const finish = (ok) => {
    if (!done) {
      done = true;
      clearTimeout(timer);
      show("websocket", ok, "WebSocket");
    }
  };
  timer = setTimeout(() => {
    finish(false);
    socket.close();
  }, 10000);
  socket.onmessage = (event) => finish(event.data === "hello");
  socket.onerror = () => finish(false);
  socket.onclose = () => finish(false);
}

// Only a signed-in browser gets the list; for others the section stays hidden.
async function listErrors() {
  let notes;
  try {
    const response = await fetch("api/errors", { cache: "no-store" });
    if (!response.ok) {
      return;
    }
    notes = await response.json();
  } catch {
    return; // The lines above already tell that the app does not answer.
  }

  const lines = notes.map((note) => {
    const line = document.createElement("li");
    line.textContent = `${new Date(note.at).toLocaleString()}: ${note.type}, ` +
      `code: ${note.code ?? "none"}, method: ${note.method ?? "none"}`;
    return line;
  });
  if (lines.length === 0) {
    const none = document.createElement("li");
    none.textContent = "None";
    lines.push(none);
  }
  document.getElementById("error-list").replaceChildren(...lines);
  document.getElementById("errors").hidden = false;
}

checkStart();
checkWebSocket();
listErrors();
