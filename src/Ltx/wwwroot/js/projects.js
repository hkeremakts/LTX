// The list of projects, and which view the address asks for: /#/p/<project id> is a project.
import { get, post } from "./api.js";
import {
  ask, button, closeProject, create, initTree, leaveNotice, loadFailed, loadTree, loadWorked, openProject, showDeleted,
} from "./tree.js";
import { initZip } from "./zip.js";

const element = (id) => document.getElementById(id);
let asked = 0; // only the newest answer is shown

function addressedProject() {
  return /^#\/p\/([^/]+)$/.exec(location.hash)?.[1] ?? null;
}

export async function showRoute() {
  const id = addressedProject();
  element("projects").hidden = id !== null;
  element("frame").hidden = id === null;
  document.querySelector(".panes").hidden = id === null;
  if (id === null) {
    closeProject();
    await loadProjects();
  } else {
    asked++;
    await openProject(id);
  }
}

async function loadProjects() {
  const number = ++asked;
  let projects;
  let deleted;
  try {
    [projects, deleted] = await Promise.all([get("api/projects"), get("api/projects/deleted")]);
  } catch (error) {
    loadFailed(error.message);
    return;
  }

  if (number !== asked) {
    return;
  }

  loadWorked();

  element("no-projects").hidden = projects.length > 0;
  element("projects-title").hidden = projects.length === 0;
  element("deleted-projects").hidden = deleted.length === 0;
  element("project-list").replaceChildren(...projects.map(row));
}

function row(project) {
  const link = create("a", { className: "name", href: `#/p/${project.id}`, textContent: project.name });
  const rename = button("Rename", () => ask({
    title: `Rename ${project.name}`,
    label: "New name",
    value: project.name,
    action: "Rename",
    run: (name) => post(`api/projects/${project.id}/rename`, { name }),
    after: loadProjects,
  }));
  const remove = button("Delete", () => ask({
    title: "Delete",
    text: `Delete the project ${project.name}? It can be restored for 30 days.`,
    action: "Delete",
    run: () => post(`api/projects/${project.id}/delete`),
    after: loadProjects,
  }));
  return create("li", {}, link, rename, remove);
}

// Loads what is on the screen again, since others may have changed it.
async function reload() {
  if (element("app").hidden) {
    return;
  }

  if (addressedProject() === null) {
    await loadProjects();
  } else {
    await loadTree();
  }
}

export function initProjects() {
  initTree();
  initZip(loadProjects);
  element("new-project").addEventListener("click", () => ask({
    title: "New project",
    label: "Name",
    action: "Create",
    run: (name) => post("api/projects", { name }),
    after: async (project) => {
      if (project) {
        location.hash = `#/p/${project.id}`;
      } else {
        await loadProjects();
      }
    },
  }));
  element("deleted-projects").addEventListener("click", () => showDeleted(
    "Deleted projects",
    async () => (await get("api/projects/deleted")).map((one) => ({ ...one, label: one.name })),
    (id) => post(`api/projects/${id}/restore`),
    loadProjects,
  ));
  window.addEventListener("hashchange", async () => {
    if (element("app").hidden) {
      return;
    }

    leaveNotice(addressedProject() === null);
    for (const dialog of document.querySelectorAll("dialog[open]")) {
      dialog.close();
    }

    await showRoute();
  });
  window.addEventListener("focus", reload);
}
