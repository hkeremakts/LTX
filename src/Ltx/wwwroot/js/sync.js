// Keeps one open file in step with the server. No DOM and no network.
import { ChangeSet, collab, getSyncedVersion, receiveUpdates, sendableUpdates } from "../lib/codemirror.js";

export const ownStep = "ltx.step"; // userEvent of a change that gets its own history entry

const wait = 100;
const most = 500; // updates of one push
const longestMessage = 4 * 1024 * 1024; // bytes of UTF-8; the server closes above this

const bytes = (value) => new TextEncoder().encode(JSON.stringify(value)).length;

export class FileSync {
  #item;
  #version;
  #clientId;
  #send;
  #tooLarge;
  #state = null; // the newest one seen
  #timer = null;
  #pushing = false; // a push is on its way
  #atOnce = false; // send what waits without the timer
  #connected = true;
  #reopening = false; // open was sent, the missing updates are not here yet

  constructor({ item, version, clientId, send, tooLarge = () => {} }) {
    this.#item = item;
    this.#version = version;
    this.#clientId = clientId;
    this.#send = send;
    this.#tooLarge = tooLarge; // one change does not fit in a message
  }

  extension() {
    return collab({ startVersion: this.#version, clientID: this.#clientId });
  }

  changed(state) {
    this.#state = state;
    const atOnce = this.#atOnce;
    this.#atOnce = false;
    if (!this.#mayPush() || !this.unsaved(state)) {
      return;
    }

    if (atOnce) {
      this.#push();
    } else {
      this.#schedule();
    }
  }

  receive(state, message) {
    this.#state = state;
    if (message.item !== this.#item) {
      return null;
    }

    if (message.type === "stale") {
      this.#pushing = false;
      if (this.#mayPush() && this.unsaved(state)) {
        this.#push();
      }

      return null;
    }

    if (message.type !== "updates") {
      return null;
    }

    const reopened = this.#reopening;
    this.#reopening = false;
    if (message.updates.length === 0) {
      if (reopened && this.unsaved(state)) {
        this.#schedule();
      }

      return null;
    }

    // An own change in the answer says that the push was stored.
    if (reopened || message.updates.some((one) => one.clientId === this.#clientId)) {
      this.#pushing = false;
      this.#atOnce = true;
    }

    return receiveUpdates(state, message.updates.map((one) => ({
      clientID: one.clientId,
      changes: ChangeSet.fromJSON(one.changes),
    })));
  }

  disconnected() {
    this.#connected = false;
    this.#pushing = false;
    this.#atOnce = false;
    this.#stopTimer();
  }

  reconnected(state) {
    this.disconnected(); // whatever was on its way is settled by the answer
    this.#state = state;
    this.#connected = true;
    this.#reopening = true;
    this.#send({ type: "open", item: this.#item, version: getSyncedVersion(state) });
  }

  unsaved(state) {
    return sendableUpdates(state).length > 0;
  }

  #mayPush() {
    return this.#connected && !this.#reopening && !this.#pushing;
  }

  #schedule() {
    this.#timer ??= setTimeout(() => {
      this.#timer = null;
      if (this.#mayPush() && this.unsaved(this.#state)) {
        this.#push();
      }
    }, wait);
  }

  #stopTimer() {
    if (this.#timer !== null) {
      clearTimeout(this.#timer);
      this.#timer = null;
    }
  }

  #push() {
    this.#stopTimer();
    const message = { type: "push", item: this.#item, version: getSyncedVersion(this.#state), updates: [] };
    let size = bytes(message);
    // A change of its own goes alone; what stands before it goes first.
    const waiting = sendableUpdates(this.#state);
    const own = waiting.findIndex((update) => update.origin.isUserEvent(ownStep));
    if (own === 0) {
      message.separate = true;
      size = bytes(message);
    }

    for (const update of waiting.slice(0, own === 0 ? 1 : own < 0 ? most : Math.min(own, most))) {
      const one = { clientId: update.clientID, changes: update.changes.toJSON() };
      size += bytes(one) + 1; // and its comma
      if (size > longestMessage) {
        break;
      }

      message.updates.push(one);
    }

    // Sending it would only end the connection, again after every reconnect.
    if (message.updates.length === 0) {
      this.#tooLarge();
      return;
    }

    this.#pushing = true;
    this.#send(message);
  }
}
