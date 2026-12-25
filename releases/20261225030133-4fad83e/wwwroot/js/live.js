// The WebSocket to the server: says hello, keeps the connection alive and connects again.
const retries = [500, 1000, 2000, 4000];
const longestRetry = 5000;
const pingEvery = 20_000;
const silence = 30_000;

export class Live {
  #options;
  #socket = null; // events of other sockets are ignored
  #online = false;
  #stopped = true;
  #run = 0; // makes the retry of an earlier start outdated
  #tries = 0;
  #heard = 0; // makes older watches outdated

  constructor({ url, name, openSocket, onMessage, onState, setTimer }) {
    this.#options = { url, name, openSocket, onMessage, onState, setTimer };
  }

  start() {
    this.#stopped = false;
    this.#run++;
    this.#connect();
  }

  send(message) {
    if (this.#online) {
      this.#socket.send(JSON.stringify(message));
    }
  }

  stop() {
    this.#stopped = true;
    this.#run++;
    const socket = this.#socket;
    this.#socket = null;
    this.#online = false;
    socket?.close();
  }

  #connect() {
    const socket = this.#options.openSocket(this.#options.url);
    this.#socket = socket;
    socket.onopen = () => {
      if (socket === this.#socket) {
        socket.send(JSON.stringify({ type: "hello", name: this.#options.name }));
      }
    };
    socket.onmessage = (event) => this.#receive(socket, event.data);
    socket.onclose = () => this.#lost(socket);
    socket.onerror = () => this.#lost(socket);
    this.#watch(socket);
  }

  #receive(socket, data) {
    if (socket !== this.#socket) {
      return;
    }

    this.#watch(socket);
    const message = JSON.parse(data);
    if (message.type === "welcome") {
      this.#online = true;
      this.#tries = 0;
      this.#ping(socket);
      this.#options.onState("online");
    }

    if (message.type !== "pong") {
      this.#options.onMessage(message);
    }
  }

  // Without a message for this long the connection counts as lost.
  #watch(socket) {
    const heard = ++this.#heard;
    this.#options.setTimer(() => {
      if (heard === this.#heard) {
        this.#lost(socket);
      }
    }, silence);
  }

  #ping(socket) {
    this.#options.setTimer(() => {
      if (socket === this.#socket) {
        socket.send(JSON.stringify({ type: "ping" }));
        this.#ping(socket);
      }
    }, pingEvery);
  }

  #lost(socket) {
    if (socket !== this.#socket) {
      return;
    }

    this.#socket = null;
    this.#online = false;
    socket.close();
    const run = this.#run;
    this.#options.onState("offline");
    if (this.#stopped || run !== this.#run) {
      return;
    }

    const base = retries[this.#tries++] ?? longestRetry;
    this.#options.setTimer(() => {
      if (run === this.#run && this.#socket === null) {
        this.#connect();
      }
    }, base * (0.8 + Math.random() * 0.4));
  }
}
