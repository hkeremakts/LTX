// A new project from a ZIP file: choosing the file, sending it, and showing what was left out.
import { ask } from "./tree.js";
import { post } from "./upload.js";

const element = (id) => document.getElementById(id);
const MOST_BYTES = 50 * 1024 * 1024;
const TOO_LARGE = "A ZIP file can have at most 50 MB.";

// reload loads the list of projects again.
export function initZip(reload) {
  const input = element("zip-input");
  element("zip-project").addEventListener("click", () => input.click());
  input.addEventListener("change", () => {
    const file = input.files[0];
    input.value = ""; // so that the same file can be chosen again
    if (!file) {
      return;
    }

    if (element("notice").textContent === TOO_LARGE) {
      element("notice").textContent = "";
    }

    if (file.size > MOST_BYTES) {
      element("notice").textContent = TOO_LARGE;
      return;
    }

    askName(file, reload);
  });
}

function askName(file, reload) {
  ask({
    title: "New project from ZIP",
    label: "Name",
    value: file.name.replace(/\.zip$/i, ""),
    action: "Create",
    run: (name) => send(file, name),
    after: async (result) => {
      // Without a result, or after the dialog was closed, the list shows what there is.
      if (!result || result.closed) {
        await reload();
      } else if (result.notes.length === 0) {
        open(result.project);
      } else {
        showNotes(result.project, result.notes);
        await reload(); // the list behind the dialog has the project, also if it is not opened
      }
    },
  });
}

// Sends the file. Closing the dialog meanwhile aborts the request.
async function send(file, name) {
  const dialog = element("ask-dialog");
  const request = new AbortController();
  const abort = () => {
    if (!dialog.open) {
      request.abort();
    }
  };
  dialog.onclose = abort;
  element("ask-text").textContent = "Uploading …";
  try {
    const answer = await post(`api/projects/zip?name=${encodeURIComponent(name)}`, file, request.signal);
    // Known only now: ask closes the dialog itself before it calls after.
    return { ...answer, closed: request.signal.aborted || !dialog.open };
  } catch (error) {
    if (!request.signal.aborted) {
      element("ask-text").textContent = "";
    }

    throw error;
  } finally {
    if (dialog.onclose === abort) {
      dialog.onclose = null;
    }
  }
}

function open(project) {
  location.hash = `#/p/${project.id}`;
}

function showNotes(project, notes) {
  const dialog = element("zip-dialog");
  element("zip-notes").replaceChildren(...notes.map((note) => Object.assign(document.createElement("li"), {
    textContent: `${note.path}: ${note.message}`,
  })));
  element("zip-open").onclick = () => {
    dialog.close();
    open(project);
  };
  dialog.showModal();
}
