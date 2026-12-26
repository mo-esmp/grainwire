// Making and updating what is on the page. Everything that comes from a room reaches it only as text: through textContent,
// text nodes and properties, never as HTML.

/** Makes an element with properties (never HTML) and children; strings become text nodes. */
export function h(tag, properties = {}, ...children) {
  const element = document.createElement(tag);
  Object.assign(element, properties);
  element.append(...children.filter((child) => child !== null && child !== undefined));
  return element;
}

/** Sets the text of an element only when it changed, so that a selection in it stays. */
export function setText(element, text) {
  if (element.textContent !== text) {
    element.textContent = text;
  }
}

/** Shows a symbol and words: the symbol is hidden from screen readers, and the words say it all. */
export function setMarked(element, symbol, text) {
  const whole = symbol ? `${symbol} ${text}` : text;
  if (element.textContent !== whole) {
    element.replaceChildren(...(symbol ? [h("span", { className: "symbol", ariaHidden: "true" }, `${symbol} `)] : []), text);
  }
}

export function setClass(element, className) {
  if (element.className !== className) {
    element.className = className;
  }
}

/** The parts of a row, kept with it so that an answer can update them. */
export const partsOf = new WeakMap();

/** The rows of each list, by their keys. */
const rowsOf = new WeakMap();

/**
 * Makes the children of a list the rows of the items, in their order. A row whose key was there before is the same
 * element, updated; only rows out of place are moved, and a focus lost by a move is put back.
 */
export function updateList(list, items, keyOf, make, update) {
  const focused = list.contains(document.activeElement) ? document.activeElement : null;
  const before = rowsOf.get(list) ?? new Map();
  const after = new Map();
  let cursor = list.firstElementChild;
  for (const item of items) {
    const key = keyOf(item);
    if (after.has(key)) {
      continue;
    }

    const row = before.get(key) ?? make(item);
    update(row, item);
    after.set(key, row);
    if (row === cursor) {
      cursor = cursor.nextElementSibling;
    } else if (row.isConnected && typeof list.moveBefore === "function") {
      // moveBefore keeps the focus and the state of what it moves, where the browser has it.
      list.moveBefore(row, cursor);
    } else {
      list.insertBefore(row, cursor);
    }
  }

  while (cursor) {
    const next = cursor.nextElementSibling;
    cursor.remove();
    cursor = next;
  }

  rowsOf.set(list, after);
  if (focused?.isConnected && document.activeElement !== focused) {
    focused.focus({ preventScroll: true });
  }
}
