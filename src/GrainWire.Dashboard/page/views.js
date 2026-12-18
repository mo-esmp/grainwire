// The page's three places: the rooms, one room, and the latest problems. Everything that comes from a room (ids,
// player ids, roles, state, exception messages) can hold what a player typed, so it reaches the page only as text:
// through textContent, text nodes and properties, never as HTML.
//
// Each answer updates what is on the page in place: rows are kept by their key and only their text changes, so the
// focus, a selection and an open stack trace stay where they are between two answers.

import { exactNumbers } from "./api.js";
import { count, counted, duration, shownOf, size } from "./format.js";

const sorts = [
  ["attention", "attention"],
  ["members", "members"],
  ["commands", "commands"],
  ["newest", "newest"],
];

/** How long typing in the find box waits before asking, so that a word is one question and not one a letter. */
const typingPause = 250;

// ---------------------------------------------------------------- building blocks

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

function setClass(element, className) {
  if (element.className !== className) {
    element.className = className;
  }
}

/** The parts of a row, kept with it so that an answer can update them. */
const partsOf = new WeakMap();

/** The rows of each list, by their keys. */
const rowsOf = new WeakMap();

/**
 * Makes the children of a list the rows of the items, in their order. A row whose key was there before is the same
 * element, updated; only rows out of place are moved, and a focus lost by a move is put back.
 */
function updateList(list, items, keyOf, make, update) {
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

/** The options of a filter by room type: all, then every type the cluster has, and the one chosen even if it has none now. */
function setTypes(select, types, chosen) {
  const wanted = [...new Set([...types, ...(chosen ? [chosen] : [])])].sort();
  const values = ["", ...wanted];
  const have = [...select.options].map((option) => option.value);
  if (have.join("\n") !== values.join("\n")) {
    select.replaceChildren(h("option", { value: "", textContent: "all" }), ...wanted.map((type) => h("option", { value: type, textContent: type })));
  }

  if (select.value !== (chosen ?? "")) {
    select.value = chosen ?? "";
  }
}

export function roomHref(type, id) {
  return `#/rooms/${encodeURIComponent(type)}/${encodeURIComponent(id)}`;
}

/** What has a room's turn, in words, when it has no name of its own. */
const turnWords = {
  create: "Creating the room",
  join: "A join",
  command: "A command",
  sync: "A sync",
  leave: "A departure",
  detach: "Detaching lost connections",
  renew: "A lease renewal",
  history: "A read of the history",
  grace: "A grace period that ran out",
  leases: "The check of leases",
  deadline: "A deadline",
  execute: "Work through ExecuteAsync",
  inspect: "A look from the dashboard",
};

/** What has the turn: the command's own name, the deadline's, or the kind in words. */
function runningLabel(running) {
  if (running.name) {
    return running.kind === "deadline" ? `Deadline ${running.name}` : running.name;
  }

  return turnWords[running.kind] ?? running.kind;
}

function secondsSince(now, at) {
  return (now - Date.parse(at)) / 1000;
}

/** The text of a failure of the API, from its problem JSON. */
export function failureText(answer) {
  const title = typeof answer.body?.title === "string" ? answer.body.title : `The answer was ${answer.status}.`;
  return typeof answer.body?.detail === "string" ? `${title} ${answer.body.detail}` : title;
}

/** Names the silos missing from an answer, or gives null when none is. */
function missingText(missing) {
  const parts = [];
  if (missing?.noAnswer?.length) {
    parts.push(`no answer from ${missing.noAnswer.join(", ")}`);
  }

  if (missing?.olderVersion?.length) {
    parts.push(`on an older version, so not asked: ${missing.olderVersion.join(", ")}`);
  }

  return parts.length ? parts.join("; ") : null;
}

function missingCount(missing) {
  return (missing?.noAnswer?.length ?? 0) + (missing?.olderVersion?.length ?? 0);
}

// ---------------------------------------------------------------- problems, in a room and in the list of all

function makeProblem(problem, withRoom) {
  const ago = h("span", { className: "ago" });
  const head = h(
    "p",
    { className: "head" },
    h("span", { className: "symbol", ariaHidden: "true" }, "⚠ "),
    h("span", { className: "kind" }, problem.kind),
    " ",
    h("strong", { className: "name" }, problem.name),
    " ",
    h("code", { className: "exception" }, problem.exception),
    " ",
    ago,
  );
  if (withRoom) {
    head.append(" in ", h("a", { href: roomHref(problem.type, problem.id) }, `${problem.type}/${problem.id}`));
  }

  if (problem.player) {
    head.append(" · sent by ", h("span", { className: "player" }, problem.player));
  }

  const row = h("li", { className: "problem" }, head, h("p", { className: "message" }, problem.message));
  if (problem.stackTrace) {
    row.append(h("details", {}, h("summary", {}, "Stack trace"), h("pre", { className: "stack" }, problem.stackTrace)));
  }

  partsOf.set(row, { ago });
  return row;
}

function problemKey(problem) {
  return [problem.at, problem.type, problem.id, problem.incarnation, problem.kind, problem.name, problem.exception, problem.message].join("\u0000");
}

function updateProblems(list, problems, now, withRoom) {
  updateList(list, problems, problemKey, (problem) => makeProblem(problem, withRoom), (row, problem) => {
    setText(partsOf.get(row).ago, `${duration(secondsSince(now, problem.at))} ago`);
  });
}

// ---------------------------------------------------------------- the rooms

/**
 * The list of rooms, with its filters. The filters are in the page's address; a change of one is told to the app,
 * which puts it in the address and asks at once.
 */
export class RoomsView {
  #context;
  #route;
  #pending = 0;

  constructor(context, route) {
    this.#context = context;
    this.#route = route;
    this.title = h("h1", { id: "view-title", tabIndex: -1 }, "Rooms");
    this.type = h("select", { id: "type", name: "type" });
    this.find = h("input", {
      id: "find",
      name: "find",
      type: "search",
      value: route.search,
      autocomplete: "off",
      spellcheck: false,
      placeholder: "part of an id",
    });
    this.attention = h("input", { id: "attention", name: "attention", type: "checkbox", checked: route.attention });
    this.sort = h("select", { id: "sort", name: "sort" }, ...sorts.map(([value, text]) => h("option", { value, textContent: text })));
    this.sort.value = route.sort;
    const filters = h(
      "form",
      { className: "filters", role: "search", ariaLabel: "Filter the rooms" },
      h("label", {}, "Type ", this.type),
      h("label", {}, "Find ", this.find),
      h("label", { className: "check" }, this.attention, " needs attention"),
      h("label", {}, "Sort by ", this.sort),
    );
    this.count = h("p", { id: "rooms-count", className: "count" }, "Asking…");
    this.list = h("ul", { id: "rooms-list", className: "rooms" });
    this.element = h("section", { className: "place rooms-place" }, this.title, filters, this.count, this.list);
    setTypes(this.type, context.types(), route.type);

    // The page has no form to send: Enter in the find box asks at once instead.
    filters.addEventListener("submit", (event) => {
      event.preventDefault();
      this.#changed();
    });
    this.type.addEventListener("change", () => this.#changed());
    this.attention.addEventListener("change", () => this.#changed());
    this.sort.addEventListener("change", () => this.#changed());
    this.find.addEventListener("input", () => {
      clearTimeout(this.#pending);
      this.#pending = setTimeout(() => this.#changed(), typingPause);
    });
  }

  #changed() {
    clearTimeout(this.#pending);
    const route = { view: "rooms", type: this.type.value, search: this.find.value.trim(), attention: this.attention.checked, sort: this.sort.value };
    if (JSON.stringify(route) !== JSON.stringify(this.#route)) {
      this.#route = route;
      this.#context.change(route);
    }
  }

  question() {
    const query = new URLSearchParams();
    const route = this.#route;
    if (route.type) {
      query.set("type", route.type);
    }

    if (route.search) {
      query.set("search", route.search);
    }

    if (route.attention) {
      query.set("attention", "true");
    }

    if (route.sort !== "attention") {
      query.set("sort", route.sort);
    }

    const text = query.toString();
    return text ? `api/v1/rooms?${text}` : "api/v1/rooms";
  }

  types(types) {
    setTypes(this.type, types, this.#route.type);
  }

  focus() {
    this.title.focus();
  }

  /** Ends the pause after typing, so that a view that has left asks nothing and changes no address. */
  dispose() {
    clearTimeout(this.#pending);
  }

  /** Shows an answer; gives null when it was shown, or why not. */
  show(answer) {
    if (answer.status !== 200) {
      return failureText(answer);
    }

    const { rooms, matched, missing } = answer.body;
    const filtered = this.#route.type || this.#route.search || this.#route.attention;
    const counted = rooms.length || matched ? shownOf(rooms.length, matched, "room") : filtered ? "No room matches" : "No rooms are active";
    const missed = missingCount(missing);
    setText(this.count, missed ? `${counted}. The list is partial: ${missingText(missing)}.` : counted);
    updateList(this.list, rooms, (room) => `${room.type}/${room.id}`, makeRoomRow, (row, room) => updateRoomRow(row, room, this.#context.now(room.silo)));
    return null;
  }
}

function makeRoomRow(room) {
  const link = h("a", { className: "name", href: roomHref(room.type, room.id) }, `${room.type}/${room.id}`);
  const online = h("span", { className: "online" });
  const age = h("span", { className: "age" });
  const commands = h("span", { className: "commands" });
  const note = h("span", { className: "note" });
  const row = h("li", { className: "room" }, link, online, age, commands, note);
  partsOf.set(row, { online, age, commands, note });
  return row;
}

function updateRoomRow(row, room, now) {
  const parts = partsOf.get(row);
  setText(parts.online, `${count(room.online)} of ${count(room.members)} online`);
  setText(parts.age, room.creating ? "being created" : `active ${duration(secondsSince(now, room.activeSince))}`);
  setText(parts.commands, room.problems ? `${counted(room.commands, "command")} · ${counted(room.problems, "problem")}` : counted(room.commands, "command"));

  // Stuck and failing are said in words with a symbol; the colour only repeats them.
  if (room.stuck && room.running) {
    setMarked(parts.note, "⏳", `${runningLabel(room.running)} running for ${duration(room.running.seconds)}`);
  } else if (room.latestProblem) {
    const latest = room.latestProblem;
    setMarked(parts.note, "⚠", `${latest.name ?? latest.kind}: ${duration(secondsSince(now, latest.at))} ago`);
  } else {
    setText(parts.note, "");
  }

  setClass(row, `room${room.stuck ? " stuck" : ""}${room.latestProblem ? " failing" : ""}`);
}

// ---------------------------------------------------------------- one room

/**
 * A type or an id the page cannot ask for: a browser takes . and .. out of a path, so the request would be for
 * something else (".." would ask for the list of rooms), though a room may have such an id.
 */
const unaskable = new Set([".", ".."]);

/** One room: its summary, what came of looking in, its state, members, deadlines and problems. */
export class RoomView {
  #context;
  #route;

  constructor(context, route) {
    this.#context = context;
    this.#route = route;
    this.title = h("h1", { id: "room-title", tabIndex: -1 }, `${route.type}/${route.id}`);
    this.facts = h("p", { id: "room-facts", className: "facts" }, "Asking…");
    this.look = h("p", { id: "look", className: "look notice", hidden: true });
    this.stateBox = h("div", { className: "state-box" });
    // Where the browser cannot keep a number as the room wrote it (see exactNumbers), it says so in words.
    const rounding = h(
      "p",
      { id: "state-rounding", className: "count", hidden: exactNumbers },
      "This browser reads numbers as JavaScript does: a whole number beyond 9,007,199,254,740,991, or one with more than about 17 digits, may be shown rounded.",
    );
    this.statePane = h("section", { className: "pane" }, h("h2", {}, "State"), rounding, this.stateBox);
    this.membersCount = h("p", { id: "members-count", className: "count" });
    this.members = h("tbody");
    this.deadlinesCount = h("p", { id: "deadlines-count", className: "count" });
    this.deadlines = h("tbody");
    this.problemsCount = h("p", { id: "room-problems-count", className: "count" });
    this.problems = h("ol", { id: "room-problems", className: "problems" });
    this.truncated = h("p", { id: "truncated", className: "count", hidden: true });
    const table = (id, caption, headings, body) =>
      h(
        "table",
        { id },
        h("caption", { className: "hidden" }, caption),
        h("thead", {}, h("tr", {}, ...headings.map((heading) => h("th", { scope: "col" }, heading)))),
        body,
      );
    this.panes = h(
      "div",
      { className: "panes", hidden: true },
      this.statePane,
      h(
        "section",
        { className: "pane" },
        h("h2", {}, "Members"),
        this.membersCount,
        table("members", "Members", ["Player", "Role", "Presence", "Joined", "Connections"], this.members),
        h("h3", {}, "Deadlines"),
        this.deadlinesCount,
        table("deadlines", "Deadlines", ["Name", "Due"], this.deadlines),
        this.truncated,
      ),
      h("section", { className: "pane" }, h("h2", {}, "Problems"), this.problemsCount, this.problems),
    );
    const back = h("p", { className: "back" }, h("a", { href: "#/rooms" }, "← Rooms"));
    this.element = h("article", { className: "place room-place" }, back, this.title, this.facts, this.look, this.panes);
    const name = [route.type, route.id].find((part) => unaskable.has(part));
    if (name !== undefined) {
      this.#notThere(`The dashboard cannot open a room whose type or id is "${name}": a browser takes it out of the address it asks.`);
    }
  }

  /** The path of the room, or null for a type or an id that cannot be asked for. */
  question() {
    if (unaskable.has(this.#route.type) || unaskable.has(this.#route.id)) {
      return null;
    }

    return `api/v1/rooms/${encodeURIComponent(this.#route.type)}/${encodeURIComponent(this.#route.id)}`;
  }

  types() {}

  dispose() {}

  focus() {
    this.title.focus();
  }

  show(answer) {
    if (answer.status === 404) {
      this.#notThere("This room is not active. Every silo answered, and none has it.");
      return null;
    }

    if (answer.status === 503 && missingCount(answer.body?.missing) > 0) {
      const missing = answer.body.missing;
      this.#notThere(`This room was not found, but ${counted(missingCount(missing), "silo")} did not answer: it may be there. ${capital(missingText(missing))}.`);
      return null;
    }

    if (answer.status !== 200) {
      return failureText(answer);
    }

    const body = answer.body;
    const room = body.room;
    const now = this.#context.now(room.silo);
    setText(this.title, `${room.type}/${room.id}`);
    setText(this.facts, roomFacts(room, body, now));
    this.facts.hidden = false;
    this.panes.hidden = false;
    this.#showLook(body, room);
    this.#showMembers(body, now);
    this.#showProblems(body, room, now);
    return null;
  }

  #notThere(text) {
    setText(this.look, text);
    this.look.hidden = false;
    this.facts.hidden = true;
    this.panes.hidden = true;
  }

  /** The state as indented JSON when the look went well; in its place, what came of the look in words when not. */
  #showLook(body, room) {
    const words = lookWords(body, room);
    if (words === null) {
      this.look.hidden = true;
      setText(this.look, "");
      let state = this.stateBox.querySelector("#state");
      if (!state) {
        state = h("pre", { id: "state", className: "state", tabIndex: 0, ariaLabel: "State as JSON" });
        this.stateBox.replaceChildren(state);
      }

      setText(state, JSON.stringify(body.state, null, 2));
      this.statePane.hidden = false;
      return;
    }

    setText(this.look, words);
    this.look.hidden = false;
    this.stateBox.replaceChildren();
    this.statePane.hidden = true;
  }

  #showMembers(body, now) {
    setText(this.membersCount, body.memberCount ? shownOf(body.members.length, body.memberCount, "member") : "No members.");
    updateList(this.members, body.members, (member) => member.player, makeMemberRow, (row, member) => updateMemberRow(row, member, now));
    setText(this.deadlinesCount, body.deadlineCount ? shownOf(body.deadlines.length, body.deadlineCount, "deadline") : "No deadlines.");
    updateList(this.deadlines, body.deadlines, (deadline) => deadline.name, makeDeadlineRow, (row, deadline) => updateDeadlineRow(row, deadline, now));
    this.truncated.hidden = !body.truncated;
    setText(this.truncated, body.truncated ? "Rows were left out or texts cut to keep the answer small; the counts are whole." : "");
  }

  #showProblems(body, room, now) {
    const kept = body.problems.length;
    let text;
    if (room.problems === 0 && kept === 0) {
      text = "No problems since it became active.";
    } else if (kept < room.problems) {
      text = `${counted(room.problems, "problem")} since it became active; the latest ${count(kept)} ${kept === 1 ? "is" : "are"} kept.`;
    } else {
      text = counted(kept, "problem");
    }

    setText(this.problemsCount, text);
    updateProblems(this.problems, body.problems, now, false);
  }
}

function capital(text) {
  return text.charAt(0).toUpperCase() + text.slice(1);
}

function roomFacts(room, body, now) {
  const facts = [room.stored ? "stored" : "in memory"];
  if (room.creating) {
    facts.push("being created");
  }

  facts.push(`silo ${room.silo}`, `active ${duration(secondsSince(now, room.activeSince))}`);
  facts.push(`${counted(room.commands, "command")}, ${count(room.rejections)} rejected`);
  if (room.lastActivity) {
    facts.push(`last activity ${duration(secondsSince(now, room.lastActivity))} ago`);
  }

  facts.push(counted(body.keptEvents, "kept event"));
  return facts.join(" · ");
}

/** What came of looking into the room, in words, with the size or the error; null when it went well. */
function lookWords(body, room) {
  switch (body.look) {
    case "ok":
      return null;
    case "no-answer":
      return room.running
        ? `⏳ ${runningLabel(room.running)} has been running for ${duration(room.running.seconds)}, so the room did not answer in time.`
        : "The room did not answer in time; its state is not shown.";
    case "state-failed":
      return body.stateError ? `The state could not be read: ${body.stateError}` : "The state could not be read.";
    case "state-too-large":
      return `The state is ${size(body.stateBytes)}, over the 256 KB that is sent, so it is not shown.`;
    case "state-hidden":
      return "The room shows no state: its GetInspectedState returns null.";
    default:
      return `The look into the room came to ${body.look}.`;
  }
}

const presenceWords = { online: "online", reconnecting: "reconnecting", left: "left" };

function makeMemberRow(member) {
  // The labels head each cell where a narrow screen shows a member as a block and not as a row of the table.
  const cell = (label, className = "") => {
    const td = h("td", { className });
    td.dataset.label = label;
    return td;
  };
  const cells = { role: cell("Role"), presence: cell("Presence"), joined: cell("Joined"), connections: cell("Connections", "number") };
  const row = h("tr", {}, h("th", { scope: "row", className: "player" }, member.player), cells.role, cells.presence, cells.joined, cells.connections);
  partsOf.set(row, cells);
  return row;
}

function updateMemberRow(row, member, now) {
  const cells = partsOf.get(row);
  setText(cells.role, member.role ?? "–");
  setText(cells.presence, presenceWords[member.presence] ?? member.presence);
  setText(cells.joined, `${duration(secondsSince(now, member.joinedAt))} ago`);
  setText(cells.connections, count(member.connections));
  setClass(row, member.presence);
}

function makeDeadlineRow(deadline) {
  const due = h("td");
  const row = h("tr", {}, h("th", { scope: "row" }, deadline.name), due);
  partsOf.set(row, { due });
  return row;
}

function updateDeadlineRow(row, deadline, now) {
  const seconds = -secondsSince(now, deadline.dueAt);
  setText(partsOf.get(row).due, seconds >= 0 ? `in ${duration(seconds)}` : `${duration(-seconds)} ago`);
}

// ---------------------------------------------------------------- the latest problems

/** The latest problems of all silos, newest first. */
export class ProblemsView {
  #context;
  #route;

  constructor(context, route) {
    this.#context = context;
    this.#route = route;
    this.title = h("h1", { id: "view-title", tabIndex: -1 }, "Problems");
    this.type = h("select", { id: "problems-type", name: "type" });
    const filters = h("form", { className: "filters", ariaLabel: "Filter the problems" }, h("label", {}, "Type ", this.type));
    this.count = h("p", { id: "problems-count", className: "count" }, "Asking…");
    this.list = h("ol", { id: "problems-list", className: "problems" });
    this.element = h("section", { className: "place problems-place" }, this.title, filters, this.count, this.list);
    setTypes(this.type, context.types(), route.type);
    filters.addEventListener("submit", (event) => event.preventDefault());
    this.type.addEventListener("change", () => {
      this.#route = { view: "problems", type: this.type.value };
      this.#context.change(this.#route);
    });
  }

  question() {
    return this.#route.type ? `api/v1/problems?type=${encodeURIComponent(this.#route.type)}` : "api/v1/problems";
  }

  types(types) {
    setTypes(this.type, types, this.#route.type);
  }

  focus() {
    this.title.focus();
  }

  dispose() {}

  show(answer) {
    if (answer.status !== 200) {
      return failureText(answer);
    }

    const { problems, matched, missing } = answer.body;
    const counted = matched ? shownOf(problems.length, matched, "problem") : "No problems are kept";
    setText(this.count, missingCount(missing) ? `${counted}. The list is partial: ${missingText(missing)}.` : counted);
    updateProblems(this.list, problems, this.#context.now(null), true);
    return null;
  }
}
