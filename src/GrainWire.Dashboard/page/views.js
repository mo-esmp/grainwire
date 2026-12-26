// The page's four places: the overview, the rooms, one room, and the latest problems. Everything that comes from a room (ids,
// player ids, roles, state, exception messages) can hold what a player typed, so it reaches the page only as text:
// through textContent, text nodes and properties, never as HTML.
//
// Each answer updates what is on the page in place: rows are kept by their key and only their text changes, so the
// focus, a selection and an open stack trace stay where they are between two answers.

import { average, span } from "./activity.js";
import { exactNumbers } from "./api.js";
import { TimeChart } from "./chart.js";
import { h, partsOf, setClass, setMarked, setText, updateList } from "./dom.js";
import { clock, count, counted, duration, percent, rate, shownOf, size, time } from "./format.js";

const sorts = [
  ["attention", "attention"],
  ["members", "members"],
  ["commands", "commands"],
  ["newest", "newest"],
];

/** How long typing in the find box waits before asking, so that a word is one question and not one a letter. */
const typingPause = 250;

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

// ---------------------------------------------------------------- the overview

/** How many commands each list of the overview shows, and how many problems. */
const listed = 5;

/** How many of the newest answers the table of the charts' numbers shows. */
const tabled = 30;

/** The pictures of the figures, as paths of 24 by 24. */
const icons = {
  rooms: "M12 3l8 4.5v9L12 21l-8-4.5v-9zM4 7.5l8 4.5 8-4.5M12 12v9",
  online: "M9 11a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7zM3 20c0-3.5 2.5-6 6-6s6 2.5 6 6M16 4.5a3.5 3.5 0 0 1 0 6M17.5 14.5c2.2.7 3.5 2.7 3.5 5.5",
  rate: "M13 3L5 14h6l-1 7 8-11h-6z",
  time: "M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18zM12 7v5l3.5 2",
  failed: "M8 3h8l5 5v8l-5 5H8l-5-5V8zM9 9l6 6M15 9l-6 6",
  attention: "M12 4l9 16H3zM12 10v4M12 17v.5",
};

function icon(name) {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  svg.setAttribute("viewBox", "0 0 24 24");
  svg.setAttribute("aria-hidden", "true");
  const path = document.createElementNS("http://www.w3.org/2000/svg", "path");
  path.setAttribute("d", icons[name]);
  svg.append(path);
  return svg;
}

/** What a command is called in a list: a name the room class does not declare is counted with all the others like it. */
function commandName(command) {
  return command.name === "_OTHER" ? "other names" : command.name;
}

/** The cluster at a glance: its figures, what its commands did while the page was open, and where to look first. */
export class OverviewView {
  #context;

  constructor(context) {
    this.#context = context;
    this.title = h("h1", { id: "view-title", tabIndex: -1 }, "Overview");

    this.figures = {};
    const figure = (name, id, label, extra = {}) => {
      const value = h("span", { className: "figure" }, "–");
      this.figures[name] = value;
      return h(extra.href ? "a" : "p", { id, className: "tile", ...extra }, icon(name), value, " ", h("span", { className: "label" }, label));
    };
    this.partialRate = h("span", { className: "mark" });
    const rateTile = figure("rate", "rate", "commands/s");
    rateTile.append(this.partialRate);
    this.partial = h("p", { id: "partial", className: "mark", hidden: true });
    this.summary = h(
      "section",
      { id: "summary", className: "summary", ariaLabel: "The cluster" },
      figure("rooms", "rooms-total", "rooms", { href: "#/rooms" }),
      figure("online", "online", "members online", { title: "Each room counts its own members, so a person in two rooms is counted twice." }),
      rateTile,
      figure("time", "average", "average, 1 min", { title: "From the start of a command in its room to its commit, over the last minute." }),
      figure("failed", "failed", "failed, 1 min", { title: "The commands of the last minute that failed on the server. One that the room refused has not failed." }),
      figure("attention", "attention-total", "need attention", { href: "#/rooms?attention=true" }),
    );

    this.commands = new TimeChart(
      "chart-commands",
      "Commands a second",
      [
        { name: "commands", of: (sample) => sample.perSecond, className: "commands", area: true },
        { name: "failed", of: (sample) => sample.failedPerSecond, className: "failed" },
      ],
      rate,
      span,
    );
    this.times = new TimeChart("chart-time", "Average time of a command", [{ name: "from start to commit", of: (sample) => sample.average, className: "time" }], time, span);

    this.most = bars("most-used", "Most used");
    this.failures = bars("most-failures", "Most failures");
    this.slowest = bars("slowest", "Slowest");

    this.numbers = h("tbody");
    this.table = h(
      "details",
      { id: "numbers", className: "card numbers" },
      h("summary", {}, "The charts' numbers"),
      table("numbers-table", "The charts' numbers, newest first", ["Time", "Commands/s", "Failed/s", "Average time"], this.numbers, "figures"),
    );
    this.table.addEventListener("toggle", () => this.#showNumbers());

    this.typeRows = h("tbody");
    this.siloRows = h("tbody");
    this.problemsCount = h("p", { id: "latest-problems-count", className: "count" }, "Asking…");
    this.problems = h("ol", { id: "latest-problems", className: "problems" });
    this.element = h(
      "section",
      { className: "place overview-place" },
      this.title,
      this.summary,
      this.partial,
      h("div", { className: "two" }, this.commands.element, this.times.element),
      h("h2", { className: "between" }, "Commands in the last minute"),
      h("div", { className: "three" }, this.most.element, this.failures.element, this.slowest.element),
      h(
        "div",
        { className: "two" },
        h("section", { className: "card" }, h("h2", {}, "Rooms by type"), table("types", "Rooms by type", ["Type", "Rooms", "Online", "Commands/s"], this.typeRows, "figures")),
        h("section", { className: "card" }, h("h2", {}, "Silos"), table("silos-table", "Silos", ["Silo", "Rooms", "Online", "Commands/s"], this.siloRows, "figures")),
      ),
      h("section", { className: "card" }, h("h2", {}, "Latest problems"), this.problemsCount, this.problems),
      this.table,
    );
  }

  question() {
    return `api/v1/problems?limit=${listed}`;
  }

  types() {}

  focus() {
    this.title.focus();
  }

  dispose() {
    this.commands.dispose();
    this.times.dispose();
  }

  /** Marks the figures as old, or as new again. */
  old(old) {
    this.summary.classList.toggle("old", old);
  }

  /**
   * Shows the cluster: { overview, missing, rate, activity }, with the overview's answer, how many silos are missing from it,
   * what rates.js and activity.js made of it.
   */
  overview({ overview, missing, rate: commands, activity }) {
    const silos = overview.silos.map((silo) => ({
      silo: silo.silo,
      rooms: silo.types.reduce((total, type) => total + type.rooms, 0),
      online: silo.types.reduce((total, type) => total + type.online, 0),
      attention: silo.attention,
      perSecond: activity.ofSilo(silo.silo),
    }));
    const sum = (pick) => silos.reduce((total, silo) => total + pick(silo), 0);
    const recent = activity.recent();
    const needing = sum((silo) => silo.attention);
    setText(this.figures.rooms, count(sum((silo) => silo.rooms)));
    setText(this.figures.online, count(sum((silo) => silo.online)));
    setText(this.figures.rate, rate(commands.perSecond));
    setText(this.partialRate, commands.partial && commands.perSecond !== null ? " (partial)" : "");
    setText(this.figures.time, time(average(recent.total)));
    setText(this.figures.failed, recent.total.count ? percent(recent.total.failures / recent.total.count) : "–");
    setText(this.figures.attention, count(needing));
    this.figures.failed.parentElement.classList.toggle("bad", recent.total.failures > 0);
    this.figures.attention.parentElement.classList.toggle("bad", needing > 0);
    setMarked(this.partial, "⚠", missing ? `The totals are partial: ${counted(missing, "silo")} did not answer.` : "");
    this.partial.hidden = missing === 0;
    this.summary.classList.toggle("partial", missing > 0);

    this.commands.show(activity.samples);
    this.times.show(activity.samples);
    this.samples = activity.samples;
    this.#showNumbers();
    this.#showCommands(recent);
    this.#showTypes(overview, recent);
    updateList(this.siloRows, silos, (silo) => silo.silo, (silo) => makeFigureRow(silo.silo), (row, silo) => updateFigureRow(row, [count(silo.rooms), count(silo.online), rate(silo.perSecond)]));
  }

  #showCommands({ seconds, commands }) {
    const most = (value) => commands.filter((command) => value(command) > 0).sort((x, y) => value(y) - value(x) || (keyOf(x) < keyOf(y) ? -1 : 1)).slice(0, listed);
    const waiting = seconds === 0 ? "Measuring…" : null;
    this.most.show(most((command) => command.count), (command) => command.count, (command) => `${rate(command.count / seconds)}/s`, waiting ?? "No command ran.");
    this.failures.show(
      most((command) => command.failures),
      (command) => command.failures,
      (command) => `${count(command.failures)} (${percent(command.failures / command.count)})`,
      waiting ?? "No command failed.",
    );
    this.slowest.show(most(average), average, (command) => time(average(command)), waiting ?? "No command ran.");
  }

  #showTypes(overview, { seconds, commands }) {
    const types = new Map();
    for (const { type, rooms, online } of overview.silos.flatMap((silo) => silo.types)) {
      const sum = types.get(type) ?? { type, rooms: 0, online: 0, commands: 0 };
      sum.rooms += rooms;
      sum.online += online;
      types.set(type, sum);
    }

    for (const command of commands) {
      const sum = types.get(command.type);
      if (sum) {
        sum.commands += command.count;
      }
    }

    updateList(
      this.typeRows,
      [...types.values()].sort((x, y) => y.rooms - x.rooms || (x.type < y.type ? -1 : 1)),
      (type) => type.type,
      (type) => makeFigureRow(h("a", { href: `#/rooms?${new URLSearchParams({ type: type.type })}` }, type.type)),
      (row, type) => updateFigureRow(row, [count(type.rooms), count(type.online), rate(seconds ? type.commands / seconds : null)]),
    );
  }

  /** The table is filled only while it is open. */
  #showNumbers() {
    if (this.table.open) {
      updateList(
        this.numbers,
        (this.samples ?? []).slice(-tabled).reverse(),
        (sample) => sample.at,
        (sample) => makeFigureRow(clock(sample.at)),
        (row, sample) => updateFigureRow(row, [rate(sample.perSecond), rate(sample.failedPerSecond), time(sample.average)]),
      );
    }
  }

  show(answer) {
    if (answer.status !== 200) {
      return failureText(answer);
    }

    const { problems, matched, missing } = answer.body;
    const words = matched ? shownOf(problems.length, matched, "problem") : "No problems are kept";
    setText(this.problemsCount, missingCount(missing) ? `${words}. The list is partial: ${missingText(missing)}.` : words);
    updateProblems(this.problems, problems, this.#context.now(null), true);
    return null;
  }
}

function keyOf(command) {
  return `${command.type}/${command.name}`;
}

function table(id, caption, headings, body, className = "") {
  return h(
    "table",
    { id, className },
    h("caption", { className: "hidden" }, caption),
    h("thead", {}, h("tr", {}, ...headings.map((heading) => h("th", { scope: "col" }, heading)))),
    body,
  );
}

/** A row of a table with its name first and figures after it. */
function makeFigureRow(name) {
  const cells = [0, 1, 2].map(() => h("td", { className: "number" }));
  const row = h("tr", {}, h("th", { scope: "row" }, name), ...cells);
  partsOf.set(row, { cells });
  return row;
}

function updateFigureRow(row, texts) {
  partsOf.get(row).cells.forEach((cell, i) => setText(cell, texts[i]));
}

/** A list of commands, each with a figure and a bar as long as its part of the first one's. */
function bars(id, title) {
  const list = h("ol", { className: "bars" });
  const empty = h("p", { className: "count" }, "Measuring…");
  return {
    element: h("section", { className: "card", id }, h("h3", {}, title), empty, list),
    show(commands, value, text, none) {
      empty.hidden = commands.length > 0;
      setText(empty, none);
      updateList(
        list,
        commands,
        keyOf,
        (command) => {
          const figure = h("span", { className: "amount" });
          const bar = h("span", { className: "bar" });
          const row = h("li", {}, h("span", { className: "command" }, commandName(command)), " ", h("span", { className: "of" }, command.type), " ", figure, h("span", { className: "track", ariaHidden: "true" }, bar));
          partsOf.set(row, { figure, bar });
          return row;
        },
        (row, command) => {
          const parts = partsOf.get(row);
          setText(parts.figure, text(command));
          parts.bar.style.width = `${Math.max(1, (value(command) / value(commands[0])) * 100)}%`;
        },
      );
    },
  };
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
    this.element = h("section", { className: "place rooms-place" }, this.title, filters, h("div", { className: "card" }, this.count, this.list));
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
    const route = { view: "rooms", type: this.type.value, search: this.find.value, attention: this.attention.checked, sort: this.sort.value };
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
    this.statePane = h("section", { className: "card pane" }, h("h2", {}, "State"), rounding, this.stateBox);
    this.membersCount = h("p", { id: "members-count", className: "count" });
    this.members = h("tbody");
    this.deadlinesCount = h("p", { id: "deadlines-count", className: "count" });
    this.deadlines = h("tbody");
    this.problemsCount = h("p", { id: "room-problems-count", className: "count" });
    this.problems = h("ol", { id: "room-problems", className: "problems" });
    this.truncated = h("p", { id: "truncated", className: "count", hidden: true });
    this.panes = h(
      "div",
      { className: "panes", hidden: true },
      this.statePane,
      h(
        "section",
        { className: "card pane" },
        h("h2", {}, "Members"),
        this.membersCount,
        table("members", "Members", ["Player", "Role", "Presence", "Joined", "Connections"], this.members),
        h("h3", {}, "Deadlines"),
        this.deadlinesCount,
        table("deadlines", "Deadlines", ["Name", "Due"], this.deadlines),
        this.truncated,
      ),
      h("section", { className: "card pane" }, h("h2", {}, "Problems"), this.problemsCount, this.problems),
    );
    const back = h("p", { className: "back" }, h("a", { href: "#/rooms" }, "← Rooms"));
    this.element = h("article", { className: "place room-place" }, back, this.title, this.facts, this.look, this.panes);
  }

  /**
   * The question for the room. Its type and id go in the query string, where every character comes back as it was: in a
   * path a browser takes out . and .., and the server leaves an encoded slash as it is, though a user channel's id is a
   * player id, which can hold anything.
   */
  question() {
    return `api/v1/room?${new URLSearchParams({ type: this.#route.type, id: this.#route.id })}`;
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
    showFacts(this.facts, roomFacts(room, body, now));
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
  // What this host's log lines write for the room: a value that stands for its id, unless the host writes ids.
  if (body.logId) {
    facts.push(`logged as ${room.type}/${body.logId}`);
  }

  return facts;
}

/** The facts, each in a box of its own that is updated in place. */
function showFacts(element, facts) {
  if (element.children.length !== facts.length) {
    element.replaceChildren(...facts.flatMap((fact, i) => (i ? [" ", h("span", {}, fact)] : [h("span", {}, fact)])));
    return;
  }

  facts.forEach((fact, i) => setText(element.children[i], fact));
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
    this.element = h("section", { className: "place problems-place" }, this.title, filters, h("div", { className: "card" }, this.count, this.list));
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
