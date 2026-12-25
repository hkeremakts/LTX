// The name under which others see this browser. Asked each time the page is opened.
const stored = "ltx.name";
let name = null;
let asking = null;

// The trimmed name, or null if it is not 1 to 40 characters without control characters.
export function cleanName(value) {
  const clean = value.trim();
  const length = [...clean].length;
  return length >= 1 && length <= 40 && !/[\p{Cc}\p{Cs}]/u.test(clean) ? clean : null;
}

export const currentName = () => name;

// Resolves with the name once the dialog is answered; at once after that.
export function askName() {
  asking ??= new Promise((resolve) => {
    const dialog = document.getElementById("name-dialog");
    const input = document.getElementById("name-input");
    const error = document.getElementById("name-error");
    try {
      input.value = localStorage.getItem(stored) ?? "";
    } catch {
      input.value = ""; // the browser does not let the page remember
    }

    // There is no way around the name.
    dialog.addEventListener("cancel", (event) => event.preventDefault());
    dialog.addEventListener("close", () => {
      if (name === null) {
        dialog.showModal();
      }
    });
    document.getElementById("name-form").addEventListener("submit", (event) => {
      event.preventDefault();
      const clean = cleanName(input.value);
      if (clean === null) {
        error.textContent = "A name needs 1 to 40 characters and no control characters.";
        return;
      }

      name = clean;
      try {
        localStorage.setItem(stored, clean);
      } catch {
        // Then it is asked with an empty field next time.
      }

      dialog.close();
      resolve(clean);
    });
    dialog.showModal();
  });
  return asking;
}
