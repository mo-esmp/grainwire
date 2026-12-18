// The dashboard's page: its places by their addresses, and the questions it asks of the API while it is shown.
//
// Addresses: #/rooms?type=&search=&attention=&sort=, #/rooms/{type}/{id} and #/problems?type=.
// Two kinds of question are asked while the tab is shown: the overview, and the place's own. Each kind is asked one
// at a time, the next 2 s after the last was answered, so a slow cluster is asked less often and never piles up.

import { ask, UnreadableAnswer } from "./api.js";
import { clock, count, counted, rate } from "./format.js";
import { Rates } from "./rates.js";
import { failureText, ProblemsView, RoomsView, RoomView, setMarked, setText } from "./views.js";

const interval = 2000;
const sorts = new Set(["attention", "members", "commands", "newest"]);

/** Asks one kind of question again and again: never two at once, the next one 2 s after the last was answered. */
class Poller {
  #question;
  #answered;
  #timer = 0;
  #asking = null;

  #exact;

  /**
   * question gives the path to ask, or null when there is nothing to ask. answered gets { status, body },
   * { signedOut: true } or { error }, and says whether to ask again. exact says whether the answer holds a room's
   * state, whose numbers are kept as the host wrote them.
   */
  constructor(question, answered, exact = () => false) {
    this.#question = question;
    this.#answered = answered;
    this.#exact = exact;
  }

  /** Asks now, and drops a question still being asked. */
  start() {
    this.stop();
    void this.#ask();
  }

  stop() {
    clearTimeout(this.#timer);
    this.#timer = 0;
    this.#asking?.abort();
    this.#asking = null;
  }

  async #ask() {
    const question = this.#question();
    if (question === null) {
      return;
    }

    const asking = new AbortController();
    this.#asking = asking;
    let answer;
    try {
      answer = await ask(question, { signal: asking.signal, exact: this.#exact() });
    } catch (error) {
      if (asking.signal.aborted) {
        return;
      }

      answer = { error };
    }

    // Stopped or started again while this was asked: the answer is no longer wanted.
    if (this.#asking !== asking) {
      return;
    }

    this.#asking = null;
    let again = true;
    try {
      again = this.#answered(answer);
    } catch (error) {
      // A fault of the page must not end the asking without a word: it is reported, and the next answer may do.
      reportError(error);
    }

    if (again) {
      this.#timer = setTimeout(() => void this.#ask(), interval);
    }
  }
}

// ---------------------------------------------------------------- the page's state

const byId = (id) => document.getElementById(id);
const main = byId("main");
const rates = new Rates();

/** Each silo's clock less this computer's, from its last answer: ages are counted by the silo's clock. */
let offsets = new Map();
let types = [];
let signedOut = false;
let lastAnswered = 0;

/** Why each kind of question last failed, and whether it is asked again; empty when every kind's last answer was good. */
const failures = new Map();

let view = null;

/** What a place's view may ask of the page. */
const context = {
  /** The time now by a silo's clock; by the clocks of all of them, when it is not known which. */
  now(silo) {
    const offset = offsets.get(silo) ?? average([...offsets.values()]);
    return Date.now() + offset;
  },
  types: () => types,
  /** A filter changed: it goes in the address, without a new entry in the history, and the place asks at once. */
  change(next) {
    history.replaceState(null, "", addressOf(next));
    askPlace();
  },
};

function average(values) {
  return values.length ? values.reduce((sum, value) => sum + value, 0) / values.length : 0;
}

// ---------------------------------------------------------------- addresses

function parseAddress(hash) {
  const text = hash.replace(/^#/, "");
  const mark = text.indexOf("?");
  const path = mark < 0 ? text : text.slice(0, mark);
  const query = new URLSearchParams(mark < 0 ? "" : text.slice(mark + 1));
  const parts = path.split("/").filter((part) => part !== "");
  if (parts[0] === "rooms" && parts.length === 3) {
    try {
      return { view: "room", type: decodeURIComponent(parts[1]), id: decodeURIComponent(parts[2]) };
    } catch {
      // A broken escape in an address someone typed: the list, as for any address the page does not know.
    }
  }

  if (parts[0] === "problems") {
    return { view: "problems", type: query.get("type") ?? "" };
  }

  const sort = query.get("sort") ?? "attention";
  return {
    view: "rooms",
    type: query.get("type") ?? "",
    search: query.get("search") ?? "",
    attention: query.get("attention") === "true",
    sort: sorts.has(sort) ? sort : "attention",
  };
}

function addressOf(next) {
  const query = new URLSearchParams();
  if (next.type) {
    query.set("type", next.type);
  }

  if (next.view === "problems") {
    return query.size ? `#/problems?${query}` : "#/problems";
  }

  if (next.search) {
    query.set("search", next.search);
  }

  if (next.attention) {
    query.set("attention", "true");
  }

  if (next.sort && next.sort !== "attention") {
    query.set("sort", next.sort);
  }

  return query.size ? `#/rooms?${query}` : "#/rooms";
}

// ---------------------------------------------------------------- asking

const overview = new Poller(() => "api/v1/overview", (answer) => answered("overview", answer, showOverview));
const place = new Poller(
  () => view.question(),
  (answer) => answered("place", answer, (shown) => view.show(shown)),
  () => view instanceof RoomView,
);

/**
 * Takes an answer of one kind: shows it, or marks the numbers as old and says why. Gives whether to ask again: not
 * after a 400 for the place's question, which cannot get better until its filters or the place change.
 */
function answered(kind, answer, show) {
  if (answer.signedOut) {
    signOut();
    return false;
  }

  let failure = null;
  if (answer.error) {
    failure = { text: errorText(answer.error), again: true };
  } else {
    try {
      const text = show(answer);
      if (text !== null) {
        const again = !(kind === "place" && answer.status === 400);
        failure = { text: again ? text : `${text} The page has stopped asking it until the filters or the place change.`, again };
      }
    } catch (error) {
      failure = { text: `The last answer could not be shown (${error}).`, again: true };
    }
  }

  if (failure === null) {
    failures.delete(kind);
    lastAnswered = Date.now();
  } else {
    failures.set(kind, failure);
  }

  showFreshness();
  return failure?.again ?? true;
}

function errorText(error) {
  if (error instanceof UnreadableAnswer) {
    return error.message;
  }

  return "The host could not be reached.";
}

function signOut() {
  signedOut = true;
  overview.stop();
  place.stop();
  byId("signed-out").hidden = false;
  showFreshness();
}

function startAsking() {
  if (signedOut || document.hidden) {
    return;
  }

  overview.start();
  place.start();
}

/** Asks the place's question now, as its view or its filters changed. */
function askPlace() {
  if (signedOut || document.hidden) {
    return;
  }

  place.start();
}

// Nothing is asked while the tab is hidden; shown again, the page asks at once.
document.addEventListener("visibilitychange", () => {
  if (document.hidden) {
    overview.stop();
    place.stop();
  } else {
    startAsking();
  }
});

byId("reload").addEventListener("click", () => location.reload());

// ---------------------------------------------------------------- the parts every place has

function showOverview(answer) {
  if (answer.status !== 200) {
    return failureText(answer);
  }

  const body = answer.body;
  const missing = body.missing.noAnswer.length + body.missing.olderVersion.length;
  const answeredAt = Date.now();
  offsets = new Map(body.silos.map((silo) => [silo.silo, Date.parse(silo.at) - answeredAt]));
  types = [...new Set(body.silos.flatMap((silo) => silo.types.map((type) => type.type)))].sort();
  view.types(types);

  setText(byId("cluster"), `cluster "${body.cluster}"`);
  setText(byId("silos"), `${count(body.silos.length)} of ${counted(body.silos.length + missing, "silo")} answered`);
  const names = [];
  if (body.missing.noAnswer.length) {
    names.push(`No answer from ${body.missing.noAnswer.join(", ")}.`);
  }

  if (body.missing.olderVersion.length) {
    names.push(`On an older version, so not asked: ${body.missing.olderVersion.join(", ")}.`);
  }

  const missingNote = byId("missing");
  setMarked(missingNote, names.length ? "⚠" : "", names.join(" "));
  missingNote.hidden = names.length === 0;

  const sum = (pick) => body.silos.reduce((total, silo) => total + pick(silo), 0);
  setText(byId("rooms-total"), count(sum((silo) => silo.types.reduce((total, type) => total + type.rooms, 0))));
  setText(byId("online-total"), count(sum((silo) => silo.types.reduce((total, type) => total + type.online, 0))));
  setText(byId("attention-total"), count(sum((silo) => silo.attention)));

  const commands = rates.update(body);
  const rateNote = byId("rate");
  setText(rateNote.querySelector(".figure"), rate(commands.perSecond));
  setText(rateNote.querySelector(".mark"), commands.partial && commands.perSecond !== null ? " (partial)" : "");

  const partial = byId("partial");
  setMarked(partial, "⚠", missing ? `The totals are partial: ${counted(missing, "silo")} did not answer.` : "");
  partial.hidden = missing === 0;
  byId("summary").classList.toggle("partial", missing > 0);
  return null;
}

/** Marks the numbers as old while the last answer of a kind failed, and says since when and why. */
function showFreshness() {
  const old = signedOut || failures.size > 0;
  byId("summary").classList.toggle("old", old);
  const note = byId("old");
  note.hidden = !old;
  if (!old) {
    return;
  }

  const since = lastAnswered ? `These numbers are old: the last answer came at ${clock(lastAnswered)}.` : "There is no answer yet.";
  const failure = [...failures.values()][0];
  const why = signedOut ? "" : ` ${failure.text}${failure.again ? " Asking again every 2 s." : ""}`;
  setMarked(note, "⏱", `${since}${why}`);
}

// ---------------------------------------------------------------- places

function show(focus) {
  const next = parseAddress(location.hash);

  // The view that leaves takes its timers with it, so that it cannot change the address of the next one.
  view?.dispose();
  view = next.view === "room" ? new RoomView(context, next) : next.view === "problems" ? new ProblemsView(context, next) : new RoomsView(context, next);
  main.replaceChildren(view.element);
  for (const [id, current] of [["nav-rooms", next.view !== "problems"], ["nav-problems", next.view === "problems"]]) {
    byId(id).ariaCurrent = current ? "page" : null;
  }

  document.title = next.view === "room" ? `${next.type}/${next.id} · GrainWire` : next.view === "problems" ? "Problems · GrainWire" : "Rooms · GrainWire";

  // A place reached from a link takes the focus, so that the keyboard goes on from there; the first one does not.
  if (focus) {
    view.focus();
  }

  failures.delete("place");
  showFreshness();
}

window.addEventListener("hashchange", () => {
  show(true);
  askPlace();
});
show(false);
startAsking();
