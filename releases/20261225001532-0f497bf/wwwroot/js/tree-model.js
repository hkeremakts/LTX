// Turns the flat list of items into nested nodes. It must load without a DOM.

// Folders first, then by name.
function compare(one, other) {
  const folders = Number(other.item.kind === "folder") - Number(one.item.kind === "folder");
  return folders || one.name.localeCompare(other.name);
}

export function buildTree(items) {
  const nodes = new Map(items.map((item) => [
    item.path,
    { item, name: item.path.slice(item.path.lastIndexOf("/") + 1), children: [] },
  ]));
  const top = [];
  for (const [path, node] of nodes) {
    const parent = nodes.get(path.slice(0, Math.max(path.lastIndexOf("/"), 0)));
    (parent ? parent.children : top).push(node);
  }

  for (const node of nodes.values()) {
    node.children.sort(compare);
  }

  return top.sort(compare);
}
