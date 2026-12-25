// All calls of the page go through here. It must load without a DOM.

export class ApiError extends Error {
  constructor(status, code, message, retryAfter = 0) {
    super(message);
    this.name = "ApiError";
    this.status = status;
    this.code = code;
    this.retryAfter = retryAfter;
  }
}

export function get(url) {
  return call(url, {});
}

export function post(url, body) {
  return call(url, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
}

async function call(url, options) {
  const response = await fetch(url, options);
  if (response.ok) {
    return response.status === 204 ? undefined : response.json();
  }

  let answer = null;
  try {
    answer = await response.json();
  } catch {
    // Not from LTX, for example an error page of the host.
  }

  const error = new ApiError(
    response.status,
    answer?.error,
    answer?.message ?? `The server answered ${response.status}.`,
    Number(response.headers.get("Retry-After")) || 0,
  );
  if (error.status === 401 && error.code === "login") {
    window.dispatchEvent(new Event("ltx:login"));
  } else if (error.status === 503 && error.code === "not_started") {
    location.assign("/status.html");
  }

  throw error;
}
