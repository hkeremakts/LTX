// The wait after too many wrong attempts: shows the remaining time and keeps a button off until it is over.

export function countdown() {
  let timer = null;
  let held = null; // the button that is off

  function stop() {
    clearInterval(timer);
    timer = null;
    if (held) {
      held.disabled = false;
      held = null;
    }
  }

  // The message of the error names the seconds; they count down in the element of the message.
  function start(error, message, button) {
    const end = Date.now() + error.retryAfter * 1000;
    const tick = () => {
      const seconds = Math.ceil((end - Date.now()) / 1000);
      if (seconds > 0) {
        message.textContent = error.message.replace(/\d+/, seconds);
      } else {
        stop();
        message.textContent = "";
      }
    };
    stop();
    held = button;
    button.disabled = true;
    timer = setInterval(tick, 1000);
    tick();
  }

  return { start, stop, running: () => held !== null };
}
