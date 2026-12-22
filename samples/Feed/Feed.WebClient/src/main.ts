import { connect, NotConnectedError, OutcomeUnknownError, RejectedError, RoomError } from "@grainwire/client";
import type { EventMeta, GrainWireClient, HistoryEvent, SnapshotInfo, TypedRoom } from "@grainwire/client";
import { FeedRoom } from "./feed.contract";
import type { FeedView, Notice } from "./feed.contract";

// The whole browser side of the feed sample. The feed's room keeps its notices (`keep: true` on the server), and the
// client library does the rest: a client that was away gets what it missed through its ordinary event handlers,
// marked as replayed, before the snapshot; and `room.history()` pages back through older notices.
//
// The commands, the events and their data are declared once, in Feed.Contracts/FeedContract.cs. Building that project
// writes them as types into feed.contract.ts.

/** The most notices the page holds. Past it the oldest are dropped, and "Load earlier" brings them back. */
const MaxNotices = 1000;

/** The most mentions the side panel holds. */
const MaxMentions = 100;

/** How many notices one press of "Load earlier" asks for. */
const PageSize = 30;

/** The server's rule for a name, which is also the player id: a mention reaches exactly the name it spells. */
const NamePattern = /^[a-z0-9][a-z0-9_.-]{1,22}[a-z0-9]$/;

/** The rule for a room id. */
const FeedIdPattern = /^[A-Za-z0-9_.~-]{1,128}$/;

/** A notice with its position in the feed's history, which orders notices and is the same for every reader. */
interface Item {
  h: number;
  notice: Notice;
  /** True for a notice this client missed and got when it came back. */
  replayed: boolean;
}

const app = document.querySelector<HTMLDivElement>("#app")!;
let client: GrainWireClient | undefined;
let room: TypedRoom<FeedRoom> | undefined;
let view: FeedView | undefined;
let closedMessage = "";

/** The notices on the page, oldest first, each position once. */
let notices: Item[] = [];
const shown = new Set<number>();
let mentions: Item[] = [];
const mentioned = new Set<number>();

/** The position of the first notice of the latest catch-up: the "while you were away" line goes above it. */
let awaySince: number | undefined;
/** The first replayed notice of the catch-up that is arriving now, before its snapshot. */
let catchUpStart: number | undefined;
/** True after a snapshot that said notices were missed and not replayed. */
let gap = false;
/** True while older notices may still be read. */
let more = true;
/** True once notices were dropped from the top of the page (MaxNotices): pages then name where they end. */
let trimmed = false;
let loading = false;
/**
 * Counts the gaps of the open feed. A page asked for before a gap is not applied after it: it ends before a hole that the
 * page no longer shows, and the client library has already moved its own starting point.
 */
let pagingEpoch = 0;

/** Counts the routes opened in this tab, so that a connection or a join that finishes after the next route is ignored. */
let navigation = 0;
/** The feed the current route shows, or undefined on the home page. */
let currentFeed: string | undefined;
/** The name this tab's connection was made with: its player id. Other tabs share local storage, not the connection. */
let connectedAs: string | undefined;
let connecting: Promise<GrainWireClient> | undefined;
/** Removes the handlers the open feed added to its room. */
let unsubscribers: (() => void)[] = [];

// ---------------------------------------------------------------- who you are

function readerName(): string {
  let name = localStorage.getItem("feed.name");
  if (!name || !NamePattern.test(name)) {
    name = `guest-${Math.random().toString(36).slice(2, 6).padEnd(4, "0")}`;
    localStorage.setItem("feed.name", name);
  }

  return name;
}

function recentFeeds(): string[] {
  try {
    const value: unknown = JSON.parse(localStorage.getItem("feed.recent") ?? "[]");
    return Array.isArray(value) ? value.filter((id): id is string => typeof id === "string" && FeedIdPattern.test(id)).slice(0, 8) : [];
  } catch {
    return [];
  }
}

function remember(id: string): void {
  localStorage.setItem("feed.recent", JSON.stringify([id, ...recentFeeds().filter((other) => other !== id)].slice(0, 8)));
}

// ---------------------------------------------------------------- small DOM helpers

/** Makes an element. Text always goes in as text, never as markup: notices are written by anyone. */
function el<K extends keyof HTMLElementTagNameMap>(tag: K, props: Partial<HTMLElementTagNameMap[K]> = {}, ...children: (Node | string)[]): HTMLElementTagNameMap[K] {
  const element = Object.assign(document.createElement(tag), props);
  element.append(...children);
  return element;
}

function byId<T extends HTMLElement>(id: string): T | null {
  return document.getElementById(id) as T | null;
}

// ---------------------------------------------------------------- pages

function route(): void {
  const match = /^#\/f\/([A-Za-z0-9_.~-]{1,128})$/.exec(location.hash);
  if (match) void openFeed(match[1]!);
  else showHome();
}

function showHome(): void {
  navigation++;
  currentFeed = undefined;
  void leaveFeed();
  const name = el("input", { id: "name", maxLength: 24, value: readerName() });
  const feed = el("input", { id: "feed-id", maxLength: 128, placeholder: "releases", value: "" });
  const title = el("input", { id: "feed-title", maxLength: 60, placeholder: "Optional, for a new feed" });
  const error = el("p", { id: "home-error", className: "error" });
  const open = el("button", { id: "open", className: "primary", textContent: "Open feed" });

  const recent = recentFeeds();
  app.replaceChildren(
    el("main", { className: "home" },
      el("h1", { textContent: "GrainWire Feed" }),
      el("p", { className: "lead", textContent: "Notice feeds whose room keeps what is posted. Close the tab, come back later, and the feed catches you up." }),
      el("label", {}, "Your name ", name),
      el("label", {}, "Feed ", feed),
      el("label", {}, "Title ", title),
      open,
      error,
      ...(recent.length === 0 ? [] : [
        el("h2", { textContent: "Recent feeds" }),
        el("ul", { className: "recent" }, ...recent.map((id) => el("li", {}, el("a", { href: `#/f/${id}`, textContent: id })))),
      ])));

  open.addEventListener("click", () => {
    const chosen = name.value.trim().toLowerCase();
    if (!NamePattern.test(chosen)) {
      error.textContent = "A name is 3 to 24 characters of a-z, 0-9, _, . and -, starting and ending with a letter or digit.";
      return;
    }

    const id = feed.value.trim();
    if (!FeedIdPattern.test(id)) {
      error.textContent = "A feed id is 1 to 128 characters of A-Z, a-z, 0-9, _, ., ~ and -.";
      return;
    }

    // Opening the feed connects again when this tab's connection has another name.
    localStorage.setItem("feed.name", chosen);
    sessionStorage.setItem(`feed.title.${id}`, title.value.trim());
    location.hash = `#/f/${id}`;
  });
}

function resetFeed(): void {
  view = undefined;
  closedMessage = "";
  notices = [];
  shown.clear();
  mentions = [];
  mentioned.clear();
  awaySince = undefined;
  catchUpStart = undefined;
  gap = false;
  more = true;
  trimmed = false;
  loading = false;
  pagingEpoch++;
}

/**
 * This tab's connection for `name`. The name is the player id, and local storage is shared with other
 * tabs that may have changed it, so a connection made with another name is closed and a new one made.
 */
async function clientFor(name: string): Promise<GrainWireClient> {
  if (connectedAs !== name) {
    const old = connecting;
    connecting = undefined;
    client = undefined;
    connectedAs = name;
    void old?.then((previous) => previous.close(), () => undefined);
  }

  const attempt = connecting ??= connect({
    url: `${location.protocol === "https:" ? "wss" : "ws"}://${location.host}/mqtt`,
    username: name,
    token: "dev",
  }).then((connected) => {
    if (connecting === attempt) {
      client = connected;
      connected.onStateChange(() => {
        if (client === connected) renderHeader();
      });
    }

    return connected;
  });

  try {
    return await attempt;
  } catch (error) {
    // A failed connection is not kept: the next feed opened tries again.
    if (connecting === attempt) {
      connecting = undefined;
      connectedAs = undefined;
    }

    throw error;
  }
}

async function openFeed(id: string): Promise<void> {
  const visit = ++navigation;
  currentFeed = id;
  await leaveFeed();
  if (visit !== navigation) return;
  resetFeed();
  app.replaceChildren(el("main", { className: "feed" }, el("p", { className: "status", textContent: "Connecting…" })));
  const title = sessionStorage.getItem(`feed.title.${id}`) || undefined;
  sessionStorage.removeItem(`feed.title.${id}`);
  const name = readerName();
  let joined: TypedRoom<FeedRoom>;
  try {
    const connected = await clientFor(name);
    if (visit !== navigation) return;

    // Opening a feed that does not exist creates it; the title is used only then.
    joined = await connected.join(FeedRoom, id, { create: true, options: { title } });
  } catch (error) {
    if (visit !== navigation) return;
    app.replaceChildren(el("main", { className: "feed" },
      el("p", { className: "status", textContent: describe(error) }),
      el("p", {}, el("a", { href: "#/", textContent: "Back" }))));
    return;
  }

  if (visit !== navigation) {
    // Another route was opened while this join was on its way. A route on the same feed with the same connection gets
    // this very room from its own join, so it is left only when nothing now shows it.
    if (currentFeed !== id || connectedAs !== name) void joined.leave().catch(() => undefined);
    return;
  }

  room = joined;
  remember(id);
  layout();

  // A notice. A replayed one was missed while this client was away: after a reconnect, after it was removed from the
  // feed for being away longer than the grace period, or after the room restarted. Replayed notices come before the
  // snapshot that ends their catch-up.
  unsubscribers.push(joined.on("posted", (notice, meta) => {
    if (joined !== room) return;
    const h = positionOf(meta);
    if (h === undefined) return;
    if (meta.replayed === true && catchUpStart === undefined) {
      // The first notice of this catch-up: the "while you were away" line moves above it.
      catchUpStart = h;
      awaySince = h;
    }

    add({ h, notice, replayed: meta.replayed === true });
  }));

  unsubscribers.push(joined.on("mentioned", (notice, meta) => {
    if (joined !== room) return;
    const h = positionOf(meta);
    if (h !== undefined) addMention({ h, notice, replayed: meta.replayed === true });
  }));

  unsubscribers.push(joined.on("topic-changed", (changed) => {
    if (joined !== room || !view) return;
    view = { ...view, topic: changed.topic ?? null };
    renderHeader();
  }));

  unsubscribers.push(joined.onSnapshot((snapshot, info) => {
    if (joined !== room) return;
    applySnapshot(snapshot, info);
  }));

  unsubscribers.push(joined.onPresence(() => renderHeader()));
  unsubscribers.push(joined.onClosed((closed) => {
    if (joined !== room) return;
    closedMessage = closed.reason === "lost" ? "This feed was lost on the server." : (closed.message ?? "This feed was closed.");
    renderHeader();
  }));

  renderHeader();
}

async function leaveFeed(): Promise<void> {
  for (const unsubscribe of unsubscribers.splice(0)) unsubscribe();
  const leaving = room;
  room = undefined;
  await leaving?.leave().catch(() => undefined);
}

/** A kept event always has a position; an event without one is not a notice of this feed. */
function positionOf(meta: EventMeta): number | undefined {
  return typeof meta.h === "number" && meta.h > 0 ? meta.h : undefined;
}

function applySnapshot(snapshot: FeedView, info: SnapshotInfo): void {
  const first = view === undefined;
  view = snapshot;
  if (info.historyGap) {
    // More was missed than one catch-up carries, or than the feed still keeps. What is on the page ends before a hole,
    // so start again from the notices just replayed; "Load earlier" pages back from them.
    const keepFrom = catchUpStart ?? Number.POSITIVE_INFINITY;
    notices = notices.filter((item) => item.h >= keepFrom);
    shown.clear();
    for (const item of notices) shown.add(item.h);
    awaySince = undefined;
    gap = true;
    more = true;
    trimmed = false;

    // A page on its way ends before the hole: drop it when it comes, and let the next one start from here.
    pagingEpoch++;
    loading = false;
    renderNotices();
  } else if (catchUpStart !== undefined) {
    renderNotices();
  }

  catchUpStart = undefined;
  renderHeader();

  // A fresh page has no place in the feed's history, so its join brings no catch-up: show the newest notices.
  if (first && notices.length === 0) void loadEarlier();
}

function add(item: Item): void {
  if (shown.has(item.h)) return;
  shown.add(item.h);
  const last = notices[notices.length - 1];
  if (!last || item.h > last.h) {
    notices.push(item);
  } else {
    notices.splice(insertionPoint(notices, item.h), 0, item);
  }

  if (notices.length > MaxNotices) {
    for (const dropped of notices.splice(0, notices.length - MaxNotices)) shown.delete(dropped.h);
    trimmed = true;
    more = true;
  }

  renderNotices();
}

function addMention(item: Item): void {
  if (mentioned.has(item.h)) return;
  mentioned.add(item.h);
  mentions.splice(insertionPoint(mentions, item.h), 0, item);
  if (mentions.length > MaxMentions) {
    for (const dropped of mentions.splice(0, mentions.length - MaxMentions)) mentioned.delete(dropped.h);
  }

  renderMentions();
}

function insertionPoint(items: Item[], h: number): number {
  let low = 0;
  let high = items.length;
  while (low < high) {
    const middle = (low + high) >>> 1;
    if (items[middle]!.h < h) low = middle + 1;
    else high = middle;
  }

  return low;
}

/** Reads the page of notices before the oldest one shown. Only one page is asked for at a time. */
async function loadEarlier(): Promise<void> {
  const reading = room;
  if (!reading || loading || !more) return;
  const epoch = pagingEpoch;
  loading = true;
  renderHeader();
  try {
    // Without a position, each call continues where the last ended, starting before what this client was given since
    // it joined (or since a gap). Once the page has dropped notices from its top, it names where the page ends.
    const page = await reading.history<Notice>({ limit: PageSize, before: trimmed ? notices[0]?.h : undefined });
    if (reading !== room || epoch !== pagingEpoch) return;
    more = page.more;
    for (const kept of page.events) addKept(kept);
    // The page holds what came before the replayed notices, so what the gap notice spoke of is being read now.
    gap = false;
  } catch (error) {
    if (reading === room && epoch === pagingEpoch) setError(describe(error));
  } finally {
    if (reading === room && epoch === pagingEpoch) {
      loading = false;
      renderNotices();
      renderHeader();
    }
  }
}

function addKept(kept: HistoryEvent<Notice>): void {
  if (kept.name === "posted") add({ h: kept.h, notice: kept.data, replayed: false });
  else if (kept.name === "mentioned") addMention({ h: kept.h, notice: kept.data, replayed: false });
}

async function post(): Promise<void> {
  const box = byId<HTMLTextAreaElement>("text");
  const posting = room;
  if (!box || !posting) return;
  const text = box.value.trim();
  if (!text) return;
  setError("");
  try {
    await posting.request("post", { text });
    box.value = "";
  } catch (error) {
    setError(describe(error));
  }
}

async function setTopic(): Promise<void> {
  const box = byId<HTMLInputElement>("topic-input");
  const setting = room;
  if (!box || !setting) return;
  setError("");
  try {
    await setting.request("set-topic", { topic: box.value });
    box.value = "";
  } catch (error) {
    setError(describe(error));
  }
}

// ---------------------------------------------------------------- drawing

function layout(): void {
  const text = el("textarea", { id: "text", rows: 3, maxLength: 1000, placeholder: "Post a notice. @name tells someone." });
  const postButton = el("button", { id: "post", className: "primary", textContent: "Post" });
  const earlier = el("button", { id: "load-earlier", textContent: "Load earlier" });
  const topicInput = el("input", { id: "topic-input", maxLength: 120, placeholder: "New topic (empty clears it)" });
  const topicButton = el("button", { id: "set-topic", textContent: "Set topic" });

  app.replaceChildren(
    el("main", { className: "feed" },
      el("header", {},
        el("p", {}, el("a", { href: "#/", textContent: "← Feeds" })),
        el("h1", { id: "title" }),
        el("p", { className: "topic" }, el("span", { id: "topic" })),
        el("p", { className: "topic-form" }, topicInput, topicButton),
        el("p", { id: "connection", className: "status" }),
        el("p", { id: "readers", className: "muted" })),
      el("div", { className: "columns" },
        el("section", { className: "notices" },
          el("p", { id: "gap", className: "notice-gap", hidden: true, textContent: "Some notices were missed while you were away. Load earlier to read them." }),
          earlier,
          el("ol", { id: "notices" }),
          el("div", { className: "composer" }, text, postButton),
          el("p", { id: "error", className: "error" })),
        el("aside", {},
          el("h2", { textContent: "Mentions" }),
          el("ol", { id: "mentions" })))));

  postButton.addEventListener("click", () => void post());
  text.addEventListener("keydown", (event) => {
    if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) void post();
  });
  earlier.addEventListener("click", () => void loadEarlier());
  topicButton.addEventListener("click", () => void setTopic());
}

function renderHeader(): void {
  const title = byId("title");
  if (!title) return;
  title.textContent = view?.title ?? "";
  byId("topic")!.textContent = view?.topic ? view.topic : "No topic";

  const connection = byId("connection")!;
  connection.textContent = closedMessage
    || (client?.state === "connected" ? "" : client?.state === "reconnecting" ? "Connection lost. Reconnecting…" : "Offline.");

  // A reader whose connection dropped stays a member, as reconnecting, until the grace period runs out.
  const online = room?.members.filter((member) => member.status === "online").length ?? 0;
  const reconnecting = room?.members.filter((member) => member.status === "reconnecting").length ?? 0;
  byId("readers")!.textContent = `${online} reading now${reconnecting > 0 ? `, ${reconnecting} reconnecting` : ""}`;

  byId("gap")!.hidden = !gap;
  const earlier = byId<HTMLButtonElement>("load-earlier")!;
  earlier.hidden = !more;
  earlier.disabled = loading;
  earlier.textContent = loading ? "Loading…" : "Load earlier";

  const post = byId<HTMLButtonElement>("post")!;
  post.disabled = !room || room.closed || client?.state !== "connected";
}

function noticeElement(item: Item): HTMLLIElement {
  const li = el("li", { className: `notice ${item.notice.kind === "announcement" ? "announcement" : ""}` },
    el("div", { className: "meta" },
      el("strong", { className: "author", textContent: item.notice.author }),
      item.notice.kind === "announcement" ? el("span", { className: "tag", textContent: "announcement" }) : "",
      el("time", { dateTime: item.notice.at, textContent: new Date(item.notice.at).toLocaleString() })),
    el("p", { className: "text", textContent: item.notice.text }));
  li.dataset.h = String(item.h);
  if (item.replayed) li.dataset.replayed = "true";
  return li;
}

function renderNotices(): void {
  const list = byId("notices");
  if (!list) return;
  const children: HTMLElement[] = [];
  for (const item of notices) {
    if (item.h === awaySince) children.push(el("li", { className: "away", textContent: "While you were away" }));
    children.push(noticeElement(item));
  }

  list.replaceChildren(...children);
  renderHeader();
}

function renderMentions(): void {
  const list = byId("mentions");
  if (!list) return;
  list.replaceChildren(...[...mentions].reverse().map(noticeElement));
}

function setError(message: string): void {
  const error = byId("error");
  if (error) error.textContent = message;
}

function describe(error: unknown): string {
  if (error instanceof RejectedError || error instanceof RoomError) return error.reason ?? error.code;
  if (error instanceof NotConnectedError) return "You are offline. Reconnecting…";
  if (error instanceof OutcomeUnknownError) return "It is not known whether that went through. Check the feed before you send it again.";
  return error instanceof Error ? error.message : "Something went wrong.";
}

window.addEventListener("hashchange", route);
route();
