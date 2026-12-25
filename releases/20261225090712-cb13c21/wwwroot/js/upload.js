// Uploads files one after another and shows a result per file. It must load without a DOM.
import { ApiError } from "./api.js";

const element = (id) => document.getElementById(id);
let runs = 0; // only the newest run asks in the dialog

// A file that is dropped where nothing takes it would be opened by the browser, which leaves the page.
export function guardFileDrops(target) {
  for (const type of ["dragover", "drop"]) {
    target.addEventListener(type, (event) => {
      if (event.dataTransfer.types.includes("Files")) {
        event.preventDefault();
      }
    });
  }
}

export function uploadAddress(projectId, path, replace) {
  const id = encodeURIComponent(projectId);
  return `api/projects/${id}/upload?path=${encodeURIComponent(path)}&replace=${replace}`;
}

export async function uploadAll(files, send, confirmReplace) {
  const results = [];
  for (const file of files) {
    results.push(await uploadOne(file, send, confirmReplace));
  }

  return results;
}

async function uploadOne(file, send, confirmReplace) {
  const { name } = file;
  try {
    let answer;
    try {
      answer = await send(file, false);
    } catch (error) {
      if (error.code !== "taken") {
        throw error;
      }

      if (!(await confirmReplace(file))) {
        return { name, ok: false, message: "Not uploaded." };
      }

      answer = await send(file, true);
    }

    const message = answer?.note === "not_utf8"
      ? "Uploaded, but it cannot be edited until it is saved as UTF-8."
      : "Uploaded.";
    return { name, ok: true, message };
  } catch (error) {
    return { name, ok: false, message: error.message };
  }
}

// api.js sends JSON only, so the raw bytes are sent here and errors are treated the same way.
export async function post(address, file, signal) {
  const response = await fetch(address, {
    method: "POST",
    headers: { "Content-Type": "application/octet-stream" },
    body: file,
    signal,
  });
  if (response.ok) {
    return response.json();
  }

  let answer = null;
  try {
    answer = await response.json();
  } catch {
    // Not from LTX, for example an error page of the host.
  }

  const error = new ApiError(
    response.status,
    answer?.error,
    answer?.message ?? `The server answered ${response.status}.`,
  );
  if (error.status === 401 && error.code === "login") {
    window.dispatchEvent(new Event("ltx:login"));
  } else if (error.status === 503 && error.code === "not_started") {
    location.assign("/status.html");
  }

  throw error;
}

// Uploads the files into a folder of the project, "" for its top, and calls after for each.
export async function startUpload(projectId, folder, files, after) {
  if (files.length === 0) {
    return;
  }

  const run = ++runs;
  const dialog = element("upload-dialog");
  const question = element("upload-question");
  const close = element("upload-close");
  const lines = files.map((file) => Object.assign(document.createElement("li"), {
    textContent: `${file.name}: waiting`,
  }));
  let closed = false;
  let answer = null; // answers the open question

  const reply = (yes) => {
    question.hidden = true;
    answer?.(yes);
    answer = null;
  };
  const confirmReplace = (file) => new Promise((resolve) => {
    if (closed || run !== runs) {
      resolve(false);
      return;
    }

    answer = resolve;
    element("upload-taken").textContent = `${file.name} exists already.`;
    question.hidden = false;
    element("upload-skip").focus();
  });
  const send = (file, replace) => post(
    uploadAddress(projectId, folder ? `${folder}/${file.name}` : file.name, replace), file);

  element("upload-list").replaceChildren(...lines);
  question.hidden = true;
  close.disabled = true;
  close.onclick = () => dialog.close();
  element("upload-replace").onclick = () => reply(true);
  element("upload-skip").onclick = () => reply(false);
  // While files are sent, Escape only skips the file of the question.
  dialog.oncancel = (event) => {
    if (close.disabled) {
      event.preventDefault();
      reply(false);
    }
  };
  // The page closes all dialogs when the address changes or the session ends.
  dialog.onclose = () => {
    if (!dialog.open) {
      closed = true;
      reply(false);
    }
  };
  dialog.showModal();

  for (const [index, file] of files.entries()) {
    lines[index].textContent = `${file.name}: uploading`;
    const [result] = await uploadAll([file], send, confirmReplace);
    lines[index].textContent = `${result.name}: ${result.message}`;
    lines[index].className = result.ok ? "" : "error";
    await after();
  }

  if (run === runs) {
    close.disabled = false;
    close.focus();
  }
}
