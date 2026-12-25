// The place one is reading in a PDF, and which loading task still counts. No DOM and no imports.

// The page at the top of the view, counted from 1, and how far into it (0 to 1).
export function readPlace({ scrollTop, pageTops, pageHeights }) {
  let index = pageTops.length - 1;
  while (index >= 0 && pageTops[index] > scrollTop) {
    index--;
  }

  if (index < 0) {
    return { page: 1, part: 0 };
  }

  const part = (scrollTop - pageTops[index]) / pageHeights[index];
  return { page: index + 1, part: Math.min(Math.max(part, 0), 1) };
}

export function scrollFor(place, { pageTops, pageHeights }) {
  if (pageTops.length === 0) {
    return 0;
  }

  if (place.page > pageTops.length) {
    return pageTops[pageTops.length - 1];
  }

  return pageTops[place.page - 1] + place.part * pageHeights[place.page - 1];
}

// Only the newest loading task counts. A task is { promise, destroy() }, as getDocument returns it.
export class Newest {
  #unfinished = null; // { task, drop }

  load(task) {
    this.cancel();
    return new Promise((resolve, reject) => {
      // A destroyed task need not settle, so its load is answered at once.
      const current = { task, drop: () => resolve(null) };
      this.#unfinished = current;
      const end = (settle, value) => {
        if (this.#unfinished === current) {
          this.#unfinished = null;
          settle(value);
        }
      };
      task.promise.then((document) => end(resolve, document), (error) => end(reject, error));
    });
  }

  cancel() {
    const current = this.#unfinished;
    if (current) {
      this.#unfinished = null;
      current.drop();
      // Nothing waits for this task any more, so a failure to destroy it matters to nobody.
      Promise.resolve(current.task.destroy()).catch(() => {});
    }
  }
}
