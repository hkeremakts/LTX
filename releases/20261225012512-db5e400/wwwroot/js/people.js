// The others in the project: who is there, and which file each has open.
let self = null; // the own connection
let list = [];

export function setSelf(connection) {
  self = connection;
}

export function setPeople(people) {
  list = people;
}

export const others = () => list.filter((one) => one.connection !== self);

function named(tag, className, person) {
  const node = document.createElement(tag);
  node.className = `${className} person-${person.color}`.trim();
  node.textContent = person.name;
  node.title = person.name;
  return node;
}

// The top bar: one button for each of the others, nothing when alone.
export function renderBar(container, onClick) {
  const focused = container.contains(document.activeElement) ? document.activeElement.dataset.connection : undefined;
  container.replaceChildren(...others().map((person) => {
    const button = named("button", "", person);
    button.type = "button";
    button.dataset.connection = person.connection;
    button.disabled = person.item === null;
    button.addEventListener("click", () => onClick(person));
    const entry = document.createElement("li");
    entry.append(button);
    return entry;
  }));
  container.hidden = others().length === 0;
  if (focused) {
    container.querySelector(`[data-connection="${CSS.escape(focused)}"]`)?.focus();
  }
}

// The marks behind a file in the tree.
export function renderMarks(container, item) {
  container.replaceChildren(...others()
    .filter((person) => person.item === item)
    .map((person) => named("span", "mark", person)));
}
