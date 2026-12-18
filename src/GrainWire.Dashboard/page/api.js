// Asking the dashboard's API.

/** An answer the page cannot read, from something between it and the host: asked again, as a network error is. */
export class UnreadableAnswer extends Error {}

/**
 * Whether this browser can keep a number of an answer exactly as the host wrote it: JSON.parse gives a reviver the
 * number's text (context.source), and JSON.rawJSON makes JSON.stringify write that text back. Without them, a number
 * in a room's state with more than 2^53 or more digits than a double holds is shown rounded, and the page says so.
 */
export const exactNumbers = (() => {
  if (typeof JSON.rawJSON !== "function") {
    return false;
  }

  let source;
  JSON.parse("1", (key, value, context) => {
    source = context?.source;
    return value;
  });
  return source === "1";
})();

/**
 * The digits of a number's text without the zeros that do not change its value, and its exponent: "0.10" and "1e-1"
 * give "1e-1". Two texts of the same value give the same.
 */
function decimal(text) {
  const match = /^-?(\d*)(?:\.(\d*))?(?:[eE]([+-]?\d+))?$/.exec(text);
  if (!match) {
    return null;
  }

  const [, whole = "", fraction = "", exponent = "0"] = match;
  let digits = (whole + fraction).replace(/^0+/, "");
  let power = Number(exponent) - fraction.length;
  if (digits === "") {
    return "0";
  }

  const trailing = digits.length - digits.replace(/0+$/, "").length;
  digits = digits.slice(0, digits.length - trailing);
  power += trailing;
  return `${text.startsWith("-") ? "-" : ""}${digits}e${power}`;
}

/**
 * Keeps a number whose value a double cannot hold, such as 9007199254740993 or 0.10000000000000000555, as its own text,
 * which JSON.stringify writes back as it is. Every other number stays a number, so the page can count with it.
 */
function keepExact(key, value, context) {
  if (typeof value !== "number" || !exactNumbers || typeof context?.source !== "string") {
    return value;
  }

  // Most numbers are written as a double writes them back, and need no closer look.
  const source = context.source;
  const written = String(value);
  if (source === written) {
    return value;
  }

  return decimal(source) === decimal(written) ? value : JSON.rawJSON(source);
}

/**
 * Asks the API at a path relative to the page, such as "api/v1/overview", so that a path base in front of the page
 * works. Gives { status, body } for an answer in JSON, whatever its status, or { signedOut: true }. With exact, a number
 * a double cannot hold is kept as the host wrote it (see keepExact): for a room's state, which the page shows and does not
 * count with; every other answer is read as plain JSON.
 *
 * Signed out is what a sign-in in front of the page looks like to a request it refuses: a redirect to a login page
 * (opaque, since redirects are not followed), a 401 or a 403, or a page that is not JSON. A failure of the network
 * throws, as does an answer of 500 or more that is not JSON: that is a proxy whose host is not there, not a sign-in.
 */
export async function ask(path, { signal, exact = false } = {}) {
  const response = await fetch(path, {
    redirect: "manual",
    cache: "no-store",
    credentials: "same-origin",
    headers: { accept: "application/json" },
    signal,
  });
  if (response.type === "opaqueredirect" || response.status === 401 || response.status === 403) {
    return { signedOut: true };
  }

  let body;
  try {
    // As text, so that a number in a room's state that a double would round can be kept as it was written.
    const text = await response.text();
    body = exact ? JSON.parse(text, keepExact) : JSON.parse(text);
  } catch (error) {
    if (!(error instanceof SyntaxError)) {
      throw error;
    }

    if (response.status >= 500) {
      throw new UnreadableAnswer(`The host answered ${response.status}${response.statusText ? ` ${response.statusText}` : ""}.`);
    }

    return { signedOut: true };
  }

  if (body === null || typeof body !== "object") {
    return { signedOut: true };
  }

  return { status: response.status, body };
}
