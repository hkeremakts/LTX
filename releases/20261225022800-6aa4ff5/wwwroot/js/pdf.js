// The PDF column. A new PDF is drawn in a hidden layer and replaces the old one when it is ready.
import { Newest, readPlace, scrollFor } from "./pdf-place.js";

const fitWidth = "page-width";
const rendered = 3; // RenderingStates.FINISHED of the viewer
const longestDrawingWait = 2000;

let libraries = null;

// Loaded when the first PDF is shown, and only once.
function loadLibraries() {
  libraries ??= (async () => {
    const pdfjs = await import("/lib/pdf.mjs");
    globalThis.pdfjsLib = pdfjs; // the viewer takes the library from here
    pdfjs.GlobalWorkerOptions.workerSrc = "/lib/pdf.worker.mjs";
    const viewer = await import("/lib/pdf_viewer.mjs");
    return { pdfjs, viewer };
  })().catch((error) => {
    libraries = null; // the next try loads them again
    throw error;
  });
  return libraries;
}

function destroy(task) {
  task.destroy().catch((error) => console.warn("A PDF could not be closed.", error));
}

// Takes a layer away, with its pages and its document.
function dispose(view) {
  view.viewer.setDocument(null);
  view.links.setDocument(null);
  view.layer.remove();
  destroy(view.task);
}

function layoutOf(view) {
  const pages = [...view.layer.querySelectorAll(".pdfViewer > .page")];
  return { pageTops: pages.map((page) => page.offsetTop), pageHeights: pages.map((page) => page.offsetHeight) };
}

export class PdfPane {
  #container;
  #number;
  #count;
  #download;
  #message;
  #messageText;
  #retry;
  #newest = new Newest();
  #turn = 0; // another number for each show and clear
  #job = null; // the show that is on its way: { view, cancel, cancelled }
  #shown = null; // { layer, viewer, links, eventBus, task, url, ready }
  #place = null; // where one is reading; kept here because a hidden column has no positions
  #zoom = fitWidth; // or a number
  #away = true; // the column has no size
  #failedUrl = null;

  constructor(container, toolbar) {
    this.#container = container;
    this.#number = toolbar.querySelector("#pdf-page");
    this.#count = toolbar.querySelector("#pdf-pages");
    this.#download = toolbar.querySelector("#pdf-download");

    this.#message = document.createElement("div");
    this.#message.className = "pdf-message";
    this.#message.setAttribute("role", "status");
    this.#message.hidden = true;
    this.#messageText = document.createElement("span");
    this.#retry = document.createElement("button");
    this.#retry.type = "button";
    this.#retry.textContent = "Try again";
    this.#retry.addEventListener("click", () => this.show(this.#failedUrl));
    this.#message.append(this.#messageText, this.#retry);
    container.append(this.#message);

    toolbar.querySelector("#pdf-zoom-out").addEventListener("click", () => this.#step("decreaseScale"));
    toolbar.querySelector("#pdf-zoom-in").addEventListener("click", () => this.#step("increaseScale"));
    toolbar.querySelector("#pdf-fit").addEventListener("click", () => {
      this.#zoom = fitWidth;
      if (this.#shown) {
        this.#scale(this.#shown);
      }
    });
    new ResizeObserver(() => this.#resized()).observe(container);
  }

  async show(url) {
    const turn = this.#begin();
    const job = { view: null };
    job.cancelled = new Promise((resolve) => {
      job.cancel = resolve;
    });
    this.#job = job;
    let task = null;
    try {
      const { pdfjs, viewer } = await loadLibraries();
      if (turn !== this.#turn) {
        return;
      }

      // No ranges: the file on the server changes with the next build, and the pages must stay whole.
      task = pdfjs.getDocument({ url, isEvalSupported: false, enableXfa: false, disableRange: true });
      const loaded = await this.#newest.load(task);
      if (turn !== this.#turn || !loaded) {
        destroy(task);
        return;
      }

      job.view = this.#open(pdfjs, viewer, loaded, task, url);
      await Promise.race([job.view.viewer.pagesPromise, job.cancelled]);
      if (turn !== this.#turn) {
        return; // the layer is gone already, see #begin
      }

      await this.#draw(job);
      if (turn !== this.#turn) {
        return;
      }

      this.#swap(job.view);
      this.#job = null;
    } catch (error) {
      if (turn !== this.#turn) {
        return;
      }

      console.warn("A PDF could not be loaded.", error);
      this.#job = null;
      if (job.view) {
        dispose(job.view);
      } else if (task) {
        destroy(task);
      }

      this.#failedUrl = url;
      this.#say("The PDF could not be loaded.", true);
    }
  }

  clear(message) {
    this.#begin();
    if (this.#shown) {
      dispose(this.#shown);
      this.#shown = null;
    }

    this.#place = null;
    this.#number.textContent = "";
    this.#count.textContent = "";
    this.#download.removeAttribute("href");
    this.#say(message, false);
  }

  // Ends the show that is on its way.
  #begin() {
    this.#newest.cancel();
    if (this.#job) {
      this.#job.cancel();
      if (this.#job.view) {
        dispose(this.#job.view);
      }

      this.#job = null;
    }

    return ++this.#turn;
  }

  // A viewer for the document in a new layer, which is not to be seen yet.
  #open(pdfjs, library, loaded, task, url) {
    const layer = document.createElement("div");
    layer.className = "pdf-layer pdf-loading";
    const pages = document.createElement("div");
    pages.className = "pdfViewer";
    layer.append(pages);
    this.#container.append(layer);

    const eventBus = new library.EventBus();
    const links = new library.PDFLinkService({
      eventBus,
      externalLinkTarget: library.LinkTarget.BLANK,
      externalLinkRel: "noopener noreferrer",
    });
    const viewer = new library.PDFViewer({
      container: layer,
      viewer: pages,
      eventBus,
      linkService: links,
      annotationEditorMode: pdfjs.AnnotationEditorType.DISABLE,
    });
    links.setViewer(viewer);
    const view = { layer, viewer, links, eventBus, task, url, ready: false };

    eventBus.on("pagesinit", () => {
      view.ready = true;
      this.#scale(view);
    });
    eventBus.on("pagechanging", ({ pageNumber }) => {
      if (this.#shown === view) {
        this.#number.textContent = String(pageNumber);
      }
    });
    layer.addEventListener("scroll", () => {
      if (this.#shown === view && !this.#away && this.#visible()) {
        this.#place = readPlace({ scrollTop: layer.scrollTop, ...layoutOf(view) });
      }
    });

    viewer.setDocument(loaded);
    links.setDocument(loaded, null);
    return view;
  }

  // Draws the page that will be seen first, so that the swap shows no empty page.
  async #draw({ view, cancelled }) {
    if (!this.#visible() || document.visibilityState === "hidden") {
      return;
    }

    this.#scale(view);
    this.#restore(view);
    const number = Math.min(this.#place?.page ?? 1, view.viewer.pagesCount);
    if (view.viewer.getPageView(number - 1)?.renderingState === rendered) {
      return;
    }

    let listen;
    let timer;
    const drawn = new Promise((resolve) => {
      listen = ({ pageNumber }) => {
        if (pageNumber === number) {
          resolve();
        }
      };
      view.eventBus.on("pagerendered", listen);
      timer = setTimeout(resolve, longestDrawingWait);
    });
    await Promise.race([drawn, cancelled]);
    clearTimeout(timer);
    view.eventBus.off("pagerendered", listen);
  }

  #swap(view) {
    const old = this.#shown;
    this.#scale(view);
    view.layer.classList.remove("pdf-loading");
    this.#shown = view;
    this.#restore(view); // the place one has now, also after scrolling during the load
    if (old) {
      view.layer.scrollLeft = old.layer.scrollLeft;
      dispose(old);
    }

    this.#number.textContent = String(view.viewer.currentPageNumber);
    this.#count.textContent = String(view.viewer.pagesCount);
    this.#download.href = view.url;
    this.#message.hidden = true;
  }

  #visible() {
    return this.#container.offsetParent !== null && this.#container.clientWidth > 0;
  }

  // Without a size the width cannot be fitted; #resized does it later.
  #scale(view) {
    if (view.ready && this.#visible()) {
      view.viewer.currentScaleValue = this.#zoom;
    }
  }

  #restore(view) {
    if (!this.#visible()) {
      return;
    }

    view.layer.scrollTop = this.#place ? scrollFor(this.#place, layoutOf(view)) : 0;
    view.viewer.update();
  }

  #step(change) {
    const view = this.#shown;
    if (view) {
      view.viewer[change]();
      this.#zoom = view.viewer.currentScale;
    }
  }

  #resized() {
    if (!this.#visible()) {
      this.#away = true;
      return;
    }

    for (const view of [this.#job?.view, this.#shown]) {
      if (view) {
        this.#scale(view);
        this.#restore(view);
      }
    }

    this.#away = false;
  }

  #say(text, canRetry) {
    this.#messageText.textContent = text;
    this.#retry.hidden = !canRetry;
    this.#message.hidden = false;
  }
}
