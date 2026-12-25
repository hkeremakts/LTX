// The Build button, the link to the PDF and the list of problems. It must load without a DOM, so it
// imports nothing and gets what it needs from initBuild.

export const runningText = "Building… The first build on a server can take several minutes.";

export function isBuildKey(event) {
  return Boolean(event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey
    && (event.key === "s" || event.key === "S");
}

export function problemText({ file, line, message }) {
  if (!file) {
    return message;
  }

  return line ? `${file}:${line}: ${message}` : `${file}: ${message}`;
}

export function errorLines(problems, path) {
  const lines = problems
    .filter((one) => one.level === "error" && one.file === path && one.line)
    .map((one) => one.line);
  return [...new Set(lines)].sort((a, b) => a - b);
}

export async function buildWhenSaved(saved, run) {
  await saved();
  return await run();
}

const element = (id) => document.getElementById(id);

let page = null; // { saved, post, name, open, mark }
let project = null;
let turn = 0; // another number for each project, so that nothing of one is shown in another
let asked = 0; // only the newest build that was asked for here opens its PDF
let pending = 0; // builds asked for here that are not answered yet
let running = false; // the server says that the project is building
let waiting = false; // for the text to be saved
let result = null;
let failure = "";

function show() {
  let text = failure;
  if (waiting) {
    text = "The build starts when your text is saved.";
  } else if (running || pending > 0) {
    text = runningText;
  }

  element("build-state").textContent = text;
}

function showResult() {
  const link = element("open-pdf");
  link.hidden = !result?.hasPdf;
  if (result?.hasPdf) {
    link.href = `api/projects/${encodeURIComponent(project)}/pdf`;
  } else {
    link.removeAttribute("href");
  }

  const problems = result?.problems ?? [];
  const list = element("problems");
  list.replaceChildren(...problems.map((problem) => {
    const entry = document.createElement("li");
    const button = document.createElement("button");
    button.type = "button";
    button.className = problem.level === "error" ? "error" : "warning";
    button.textContent = problemText(problem);
    button.addEventListener("click", () => page.open(problem));
    entry.append(button);
    return entry;
  }));
  list.hidden = problems.length === 0;
  page.mark(problems);
}

// An answer may arrive after the message about a newer build.
function take(next) {
  if (!result || next.at >= result.at) {
    result = next;
    showResult();
  }
}

// Another project, or none.
export function resetBuild(id) {
  project = id;
  turn++;
  pending = 0;
  running = false;
  waiting = false;
  result = null;
  failure = "";
  showResult();
  show();
}

// A new connection: a build that ended while it was lost is not running any more.
export function rejoined() {
  running = false;
  show();
}

export function receiveBuild(message) {
  running = message.state === "running";
  if (running) {
    failure = "";
  } else {
    take(message.result);
  }

  show();
}

async function build() {
  if (project === null) {
    return;
  }

  const current = turn;
  const number = ++asked;
  const id = project;
  failure = "";
  waiting = true;
  show();
  let answer;
  try {
    answer = await buildWhenSaved(page.saved, () => {
      if (current !== turn) {
        return null; // the project was left while its text was saved
      }

      waiting = false;
      pending++;
      show();
      return page.post(`api/projects/${encodeURIComponent(id)}/build`, { name: page.name() })
        .finally(() => {
          if (current === turn) {
            pending--;
          }
        });
    });
  } catch (error) {
    if (current === turn) {
      failure = `The build failed. ${error.message}`;
      show();
    }

    return;
  }

  if (current !== turn || !answer) {
    return;
  }

  take(answer);
  show();
  if (answer.ok && number === asked) {
    // If the browser blocks the new tab, the link stays.
    window.open(`api/projects/${encodeURIComponent(id)}/pdf`, "_blank");
  }
}

export function initBuild(needs) {
  page = needs;
  element("build").addEventListener("click", build);
  window.addEventListener("keydown", (event) => {
    if (!isBuildKey(event) || project === null || element("frame").hidden) {
      return;
    }

    event.preventDefault(); // the browser must not save the page
    if (!event.repeat && !element("app").hidden && !element("app").inert) {
      build();
    }
  });
}
