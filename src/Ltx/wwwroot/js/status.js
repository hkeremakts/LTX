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
    for (const [id, name] of [["folder", "Data folder"], ["database", "Database"], ["note", "Note"]]) {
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

checkStart();
checkWebSocket();
