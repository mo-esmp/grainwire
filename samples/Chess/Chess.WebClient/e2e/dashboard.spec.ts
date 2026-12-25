import { expect, test } from "@playwright/test";
import type { Browser, Locator, Page, Request, Route } from "@playwright/test";

// The dashboard of the chess server (GrainWire.Dashboard, mapped at /grainwire in Development). Some tests play real
// games; the others answer the page's questions themselves with page.route, for what a single silo cannot show.

const dashboard = "/grainwire/";
const rooms = `${dashboard}#/rooms`;
const api = "/grainwire/api/v1/";

/** A player in their own browser context. */
async function player(browser: Browser, name: string): Promise<Page> {
  const context = await browser.newContext();
  await context.addInitScript((value) => localStorage.setItem("chess.name", value), name);
  return context.newPage();
}

/** Two players who have started a game, white first; the game's id. */
async function startGame(browser: Browser, white: string, black: string): Promise<{ white: Page; black: Page; id: string }> {
  const whitePage = await player(browser, white);
  const blackPage = await player(browser, black);
  await whitePage.goto("/");
  await whitePage.getByRole("button", { name: "Create a game" }).click();
  await expect(whitePage).toHaveURL(/#\/g\/[0-9a-f]{32}$/);
  await blackPage.goto(whitePage.url());
  await expect(blackPage.locator("#role")).toHaveText("You play black");
  await expect(whitePage.locator("#status")).toHaveText("Your move.");
  const id = /#\/g\/([0-9a-f]{32})$/.exec(whitePage.url())![1]!;
  return { white: whitePage, black: blackPage, id };
}

async function move(page: Page, from: string, to: string): Promise<void> {
  await page.locator(`[data-square="${from}"]`).click();
  await page.locator(`[data-square="${to}"]`).click();
}

/** The row of a game in the list of rooms. */
function row(page: Page, id: string) {
  return page.locator(".room").filter({ has: page.getByRole("link", { name: `chess/${id}`, exact: true }) });
}

/** Counts the questions the page asks of the API. */
function countQuestions(page: Page): { readonly count: number; readonly urls: string[] } {
  const urls: string[] = [];
  page.on("request", (request: Request) => {
    if (new URL(request.url()).pathname.startsWith(api)) {
      urls.push(request.url());
    }
  });
  return {
    get count() {
      return urls.length;
    },
    urls,
  };
}

/** Presses Tab until the focus is on the element, or fails after a bounded number of presses. */
async function tabTo(page: Page, target: Locator, what: string): Promise<void> {
  for (let i = 0; i < 40; i++) {
    await page.keyboard.press("Tab");
    if (await target.evaluate((element) => element === document.activeElement).catch(() => false)) {
      return;
    }
  }

  throw new Error(`Tab never reached ${what}.`);
}

// ---------------------------------------------------------------- answers made up for the page

const at = Date.UTC(2026, 11, 18, 12, 0, 0);

function time(seconds: number): string {
  return new Date(at + seconds * 1000).toISOString().replace(".000Z", "Z");
}

interface CommandAnswer {
  type: string;
  name: string;
  count: number;
  rejections: number;
  failures: number;
  milliseconds: number;
}

interface SiloAnswer {
  silo: string;
  seconds: number;
  commands: number;
  rooms?: number;
  online?: number;
  attention?: number;
  byCommand?: CommandAnswer[];
}

/** An overview, as GET api/v1/overview answers it. */
function overview(silos: SiloAnswer[], noAnswer: string[] = [], olderVersion: string[] = []) {
  return {
    cluster: "games",
    silos: silos.map((silo) => ({
      silo: silo.silo,
      at: time(silo.seconds),
      attention: silo.attention ?? 0,
      commands: silo.commands,
      rejections: 0,
      problems: 0,
      types: [{ type: "chess", rooms: silo.rooms ?? 0, online: silo.online ?? 0 }],
      byCommand: silo.byCommand ?? [],
    })),
    missing: { noAnswer, olderVersion },
  };
}

const siloA = "10.0.0.4:11111@500";
const siloB = "10.0.0.5:11111@500";
const none = { noAnswer: [] as string[], olderVersion: [] as string[] };

/** A room's summary, as the lists and one room give it. */
function roomRow(id: string, extra: Record<string, unknown> = {}) {
  return {
    type: "chess",
    id,
    silo: siloA,
    incarnation: "inc-1",
    createdAt: time(-360),
    activeSince: time(-360),
    stored: true,
    creating: false,
    members: 2,
    online: 2,
    commands: 22,
    rejections: 0,
    problems: 0,
    lastActivity: time(-14),
    running: null,
    stuck: false,
    latestProblem: null,
    ...extra,
  };
}

function details(room: ReturnType<typeof roomRow>, extra: Record<string, unknown> = {}) {
  return {
    room,
    look: "ok",
    state: { fen: "8/8/8/8/8/8/8/8 w - - 0 1" },
    stateBytes: 32,
    stateError: null,
    members: [
      { player: "anna", role: "white", presence: "online", joinedAt: time(-300), connections: 1 },
      { player: "ben", role: "black", presence: "reconnecting", joinedAt: time(-290), connections: 0 },
    ],
    memberCount: 2,
    deadlines: [],
    deadlineCount: 0,
    truncated: false,
    keptEvents: 0,
    problems: [],
    logId: "#3f9a1c0e7b2d4a65",
    missing: none,
    ...extra,
  };
}

/** Whether a request asks for one room: by its type and id in the query string, where every character comes back. */
function isRoom(url: URL, id: string, type = "chess"): boolean {
  return url.pathname === `${api}room` && url.searchParams.get("type") === type && url.searchParams.get("id") === id;
}

function json(route: Route, body: unknown, status = 200, contentType = "application/json; charset=utf-8"): Promise<void> {
  return route.fulfill({ status, contentType, body: JSON.stringify(body), headers: { "cache-control": "no-store" } });
}

async function answerOverview(page: Page, body: unknown): Promise<void> {
  await page.route((url) => url.pathname === `${api}overview`, (route) => json(route, body));
}

async function answerRooms(page: Page, rooms: unknown[], matched = rooms.length): Promise<void> {
  await page.route((url) => url.pathname === `${api}rooms`, (route) => json(route, { matched, rooms, missing: none }));
}

async function answerRoom(page: Page, id: string, status: number, body: unknown): Promise<void> {
  await page.route(
    (url) => isRoom(url, id),
    (route) => json(route, body, status, status === 200 ? "application/json; charset=utf-8" : "application/problem+json; charset=utf-8"),
  );
}

// ---------------------------------------------------------------- with real games

test("an operator finds a game, opens it and sees a move arrive", async ({ browser }) => {
  const game = await startGame(browser, "anna", "ben");
  const operator = await browser.newPage();
  await operator.goto(rooms);

  await operator.getByLabel("Find").fill(game.id);
  await expect(row(operator, game.id)).toContainText("2 of 2 online");
  await row(operator, game.id).getByRole("link").click();
  await expect(operator).toHaveURL(new RegExp(`#/rooms/chess/${game.id}$`));
  await expect(operator.locator("#members")).toContainText("anna");
  await expect(operator.locator("#members")).toContainText("ben");
  await expect(operator.locator("#state")).toContainText("PPPPPPPP");

  // The server writes no ids in its logs, so the page says what its lines write for this game instead.
  await expect(operator.locator("#room-facts")).toContainText(/logged as chess\/#[0-9a-f]{16}/);
  await expect(operator.locator("#room-facts")).not.toContainText(game.id);

  // The page is not loaded again: the move comes with the next answer.
  await operator.evaluate(() => ((window as unknown as { loadedOnce: boolean }).loadedOnce = true));
  await move(game.white, "e2", "e4");
  await expect(operator.locator("#state")).toContainText("4P3", { timeout: 5_000 });
  expect(await operator.evaluate(() => (window as unknown as { loadedOnce?: boolean }).loadedOnce)).toBe(true);
});

test("text a player typed is shown as text", async ({ browser }) => {
  const name = `<img src=x onerror="window.hacked=1">`;
  const game = await startGame(browser, name, "ben");
  const operator = await browser.newPage();
  await operator.goto(`${dashboard}#/rooms/chess/${game.id}`);

  await expect(operator.locator("#members")).toContainText(name);
  await expect(operator.locator("#state")).toContainText(name.replaceAll('"', '\\"'));
  await expect(operator.locator("main img")).toHaveCount(0);
  expect(await operator.evaluate(() => typeof (window as unknown as { hacked?: unknown }).hacked)).toBe("undefined");
});

test("the link to a game opens it in a new window", async ({ browser }) => {
  const game = await startGame(browser, "anna", "ben");
  const operator = await browser.newPage();
  await operator.goto(`${dashboard}#/rooms?search=${game.id}`);

  const link = row(operator, game.id).getByRole("link");
  const [opened] = await Promise.all([operator.context().waitForEvent("page"), link.click({ modifiers: ["Shift"] })]);
  await expect(opened).toHaveURL(new RegExp(`/grainwire/#/rooms/chess/${game.id}$`));
  await expect(opened.locator("#members")).toContainText("anna");

  // The list stays where it was.
  await expect(operator).toHaveURL(new RegExp(`#/rooms\\?search=${game.id}$`));
});

test("the list can be used with the keyboard alone", async ({ browser }) => {
  const game = await startGame(browser, "anna", "ben");
  const operator = await browser.newPage();
  await operator.goto(rooms);
  await expect(operator.locator("#rooms-list")).toBeVisible();

  await tabTo(operator, operator.locator("#find"), "the find box");
  await operator.keyboard.type(game.id);
  await expect(row(operator, game.id)).toBeVisible();
  await expect(operator).toHaveURL(new RegExp(`search=${game.id}`));

  await tabTo(operator, row(operator, game.id).getByRole("link"), "the game's link");

  // Rows are updated in place: two more answers later, the focus is still on the link.
  for (let i = 0; i < 2; i++) {
    await operator.waitForResponse((response) => new URL(response.url()).pathname === `${api}rooms`);
  }

  await expect(row(operator, game.id).getByRole("link")).toBeFocused();
  await operator.keyboard.press("Enter");
  await expect(operator).toHaveURL(new RegExp(`#/rooms/chess/${game.id}$`));
  await expect(operator.locator("#room-title")).toBeFocused();
  await expect(operator.locator("#members")).toContainText("anna");
});

test("nothing scrolls sideways at 360 pixels", async ({ browser }) => {
  const game = await startGame(browser, "a-player-whose-name-is-long-enough-to-need-wrapping-on-a-phone", "ben");
  await move(game.white, "e2", "e4");
  const operator = await browser.newPage();
  await operator.setViewportSize({ width: 360, height: 740 });

  const sideways = () => operator.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  await operator.goto(rooms);
  await expect(row(operator, game.id)).toBeVisible();
  expect(await sideways()).toBeLessThanOrEqual(0);

  await operator.goto(`${dashboard}#/rooms/chess/${game.id}`);
  await expect(operator.locator("#state")).toContainText("4P3");
  expect(await sideways()).toBeLessThanOrEqual(0);

  await operator.goto(`${dashboard}#/problems`);
  await expect(operator.locator("#problems-list")).toBeAttached();
  expect(await sideways()).toBeLessThanOrEqual(0);

  await operator.goto(`${dashboard}#/`);
  await expect(operator.locator("#types")).toContainText("chess");
  expect(await sideways()).toBeLessThanOrEqual(0);
});

test("the page asks nothing while its tab is hidden", async ({ page }) => {
  const questions = countQuestions(page);
  await page.goto(rooms);
  await expect(page.locator("#rooms-list")).toBeVisible();
  await expect.poll(() => questions.count).toBeGreaterThanOrEqual(2);

  // Playwright's tabs are never hidden, so the page is told it is, as a browser tells it.
  const setHidden = (hidden: boolean) =>
    page.evaluate((value) => {
      Object.defineProperty(document, "hidden", { configurable: true, get: () => value });
      Object.defineProperty(document, "visibilityState", { configurable: true, get: () => (value ? "hidden" : "visible") });
      document.dispatchEvent(new Event("visibilitychange"));
    }, hidden);

  await setHidden(true);
  const asked = questions.count;
  await page.waitForTimeout(5_000);
  expect(questions.count).toBe(asked);

  // Shown again, it asks at once.
  await setHidden(false);
  await expect.poll(() => questions.count, { timeout: 1_500 }).toBeGreaterThan(asked);
});

// ---------------------------------------------------------------- with answers made up

/** Lets the first question of each kind through to the server, and answers every later one with answer. */
async function answerFromTheSecondPoll(page: Page, answer: (route: Route) => Promise<void>): Promise<void> {
  await page.unrouteAll();
  const seen = new Map<string, number>();
  await page.route(
    (url) => url.pathname.startsWith(api),
    async (route) => {
      const kind = new URL(route.request().url()).pathname;
      const times = (seen.get(kind) ?? 0) + 1;
      seen.set(kind, times);
      await (times === 1 ? route.fallback() : answer(route));
    },
  );
}

test("an operator who is signed out is told so", async ({ page }) => {
  // Round one: from the second poll on, the API answers with a redirect to a login page.
  // Round two, on a new load: from the second poll on, it answers 401.
  for (const signedOut of ["redirect", "401"] as const) {
    await answerFromTheSecondPoll(page, (route) =>
      signedOut === "redirect"
        ? route.fulfill({ status: 302, headers: { location: "/login?returnUrl=%2Fgrainwire%2F" } })
        : route.fulfill({ status: 401, headers: { "www-authenticate": "Cookie" } }),
    );
    const questions = countQuestions(page);
    await page.goto(dashboard);
    await expect(page.locator("#signed-out")).toContainText("You are signed out");
    await expect(page.locator("#old")).toBeVisible();
    await expect(page.locator("#summary")).toHaveClass(/\bold\b/);
    await expect(page.locator("body")).not.toContainText("JSON");

    // Asking stops.
    await page.waitForTimeout(500);
    const asked = questions.count;
    await page.waitForTimeout(4_500);
    expect(questions.count, signedOut).toBe(asked);
  }
});

test("a silo that is missing is named and the totals are marked as partial", async ({ page }) => {
  await answerOverview(page, overview([{ silo: siloA, seconds: 0, commands: 100, rooms: 3, online: 5 }], [siloB]));
  await page.goto(dashboard);

  await expect(page.locator("#silos")).toContainText("1 of 2 silos answered");
  await expect(page.locator("#missing")).toContainText(siloB);
  await expect(page.locator("#partial")).toBeVisible();
  await expect(page.locator("#partial")).toContainText("partial");
  await expect(page.locator("#rooms-total")).toContainText("3");
  // The total adds up each room's members online, so it is not called a count of people.
  await expect(page.locator("#online")).toHaveText("5 members online");
  await expect(page.locator("#online")).toHaveAttribute("title", /person in two rooms is counted twice/);

  // The same answer again leaves nothing to compare: the rate is not known.
  await expect(page.locator("#rate")).toContainText("–");
});

test("a stuck game shows what has been running", async ({ page }) => {
  const stuck = roomRow("stuck-game", { stuck: true, running: { kind: "command", name: "move", seconds: 14.2 } });
  await answerOverview(page, overview([{ silo: siloA, seconds: 0, commands: 22, rooms: 1, online: 2, attention: 1 }]));
  await answerRooms(page, [stuck]);
  await answerRoom(page, "stuck-game", 200, details(stuck, { look: "no-answer", state: null, stateBytes: 0 }));
  await page.goto(rooms);

  await expect(row(page, "stuck-game")).toContainText("move running for 14 s");
  await expect(row(page, "stuck-game")).toContainText("6 min");
  await row(page, "stuck-game").getByRole("link").click();
  await expect(page.locator("#look")).toContainText("move has been running for 14 s");
  await expect(page.locator("#state")).toHaveCount(0);
});

test("what came of a look is said in words", async ({ page }) => {
  const room = roomRow("looked-at");
  await answerOverview(page, overview([{ silo: siloA, seconds: 0, commands: 22, rooms: 1, online: 2 }]));
  const looks: [string, Record<string, unknown>, string][] = [
    ["no-answer", { state: null }, "did not answer"],
    ["state-failed", { state: null, stateError: "The serializer threw: Boom." }, "The serializer threw: Boom."],
    ["state-too-large", { state: null, stateBytes: 400 * 1024 }, "400 KB"],
    ["state-hidden", { state: null }, "shows no state"],
  ];
  for (const [look, extra, words] of looks) {
    await page.unroute((url) => isRoom(url, "looked-at"));
    await answerRoom(page, "looked-at", 200, details(room, { look, ...extra }));
    await page.goto(`${dashboard}#/rooms/chess/looked-at`);
    await page.reload();
    await expect(page.locator("#look"), look).toContainText(words);
  }
});

/** Answers for one room with a state in JSON text of the test's own, which JSON.stringify would round. */
async function answerRoomWithState(page: Page, id: string, state: string): Promise<void> {
  const body = JSON.stringify(details(roomRow(id), { state: "(state)" })).replace('"(state)"', state);
  await page.route(
    (url) => isRoom(url, id),
    (route) => route.fulfill({ status: 200, contentType: "application/json; charset=utf-8", body, headers: { "cache-control": "no-store" } }),
  );
}

// More than 2^53, and more digits than a double keeps: a browser that reads them as numbers shows 9007199254740992 and 0.1.
const exactState = '{"id":9007199254740993,"share":0.10000000000000000555,"small":1.5,"tiny":1E-7,"name":"anna"}';

test("the numbers of a room's state are shown as the room wrote them", async ({ page }) => {
  await answerRoomWithState(page, "exact", exactState);
  await page.goto(`${dashboard}#/rooms/chess/exact`);

  await expect(page.locator("#state")).toBeVisible();
  const shown = ["{", '  "id": 9007199254740993,', '  "share": 0.10000000000000000555,', '  "small": 1.5,', '  "tiny": 1e-7,', '  "name": "anna"', "}"];
  await expect.poll(() => page.locator("#state").textContent()).toBe(shown.join("\n"));
  await expect(page.locator("#state-rounding")).toBeHidden();
});

test("only a room's answer is read number by number", async ({ page }) => {
  // Counts the answers read with and without a reviver; the page's own check of the browser parses "1".
  await page.addInitScript(() => {
    const parse = JSON.parse;
    const counts = { plain: 0, revived: 0 };
    Reflect.set(window, "answersParsed", counts);
    JSON.parse = (text: string, reviver?: (this: unknown, key: string, value: unknown) => unknown) => {
      if (text.startsWith("{")) {
        counts[reviver ? "revived" : "plain"]++;
      }

      return parse(text, reviver);
    };
  });
  const parsed = () => page.evaluate(() => Reflect.get(window, "answersParsed") as { plain: number; revived: number });
  await answerRoomWithState(page, "exact", exactState);

  await page.goto(`${dashboard}#/rooms`);
  await expect.poll(async () => (await parsed()).plain).toBeGreaterThanOrEqual(2);
  expect((await parsed()).revived).toBe(0);

  await page.goto(`${dashboard}#/rooms/chess/exact`);
  await expect.poll(() => page.locator("#state").textContent()).toContain("9007199254740993");
  expect((await parsed()).revived).toBeGreaterThan(0);
});

test("a browser that would round the numbers of a state says so", async ({ page }) => {
  await page.addInitScript(() => Reflect.deleteProperty(JSON, "rawJSON"));
  await answerRoomWithState(page, "rounded", exactState);
  await page.goto(`${dashboard}#/rooms/chess/rounded`);

  await expect(page.locator("#state")).toBeVisible();
  await expect(page.locator("#state-rounding")).toBeVisible();
  await expect(page.locator("#state-rounding")).toContainText("may be shown rounded");
});

test("a game that is gone and one that may be there read differently", async ({ page }) => {
  await answerRoom(page, "gone", 404, { title: "The room is not active.", status: 404, missing: none });
  await answerRoom(page, "maybe", 503, {
    title: "The room was not found, and a silo did not answer: it may be there.",
    status: 503,
    missing: { noAnswer: [siloB], olderVersion: [] },
  });

  await page.goto(`${dashboard}#/rooms/chess/gone`);
  await expect(page.locator("#look")).toContainText("This room is not active.");
  await expect(page.locator("#look")).not.toContainText("may be there");

  await page.goto(`${dashboard}#/rooms/chess/maybe`);
  await expect(page.locator("#look")).toContainText("may be there");
  await expect(page.locator("#look")).toContainText(siloB);
});

test("a list that was cut says how many there are", async ({ page }) => {
  await answerRooms(page, [roomRow("one"), roomRow("two")], 10_000);
  await page.goto(rooms);
  await expect(page.locator("#rooms-count")).toContainText("2 of 10,000");
});

// ---------------------------------------------------------------- the overview

/** What a command did since its silo started. */
function did(name: string, count: number, rejections: number, failures: number, milliseconds: number, type = "chess"): CommandAnswer {
  return { type, name, count, rejections, failures, milliseconds };
}

test("the overview shows what the commands of a real game did", async ({ browser }) => {
  const operator = await browser.newPage();
  await operator.goto(dashboard);
  await expect(operator.locator("#view-title")).toHaveText("Overview");
  // Names of their own: the pages of the other tests stay open, and the gateway takes five connections of one player.
  const game = await startGame(browser, "olga", "pavel");
  await expect(operator.locator("#types")).toContainText("chess");

  await move(game.white, "e2", "e4");
  await expect(operator.locator("#most-used")).toContainText("move");
  await expect(operator.locator("#slowest")).toContainText("move");
  await expect(operator.locator("#average .figure")).toHaveText(/^[\d.]+ m?s$/);
  await expect(operator.locator("#failed .figure")).toHaveText("0%");
  await expect(operator.locator("#most-failures")).toContainText("No command failed.");
  await expect(operator.locator("#chart-commands path.line.commands")).toBeAttached();

  // A figure leads to the place that explains it.
  await operator.locator("#rooms-total").click();
  await expect(row(operator, game.id)).toContainText("2 of 2 online");

  // Back again, the history of the charts is still there: the page keeps it while it is open.
  await operator.locator("#nav-overview").click();
  await expect(operator.locator("#most-used")).toContainText("move");
});

test("the overview ranks the commands of the last minute by what they did in it", async ({ page }) => {
  // Two silos. What they did before the page was opened is in the first answer, and counts for nothing.
  const before = [did("move", 1_000, 10, 500, 9_000), did("resign", 50, 0, 0, 50)];
  const answers = [
    overview([
      { silo: siloA, seconds: 0, commands: 1_050, rooms: 3, online: 6, byCommand: before },
      { silo: siloB, seconds: 0, commands: 0, rooms: 1, online: 2 },
    ]),
    overview([
      { silo: siloA, seconds: 2, commands: 1_076, rooms: 3, online: 6, attention: 1, byCommand: [did("move", 1_020, 12, 501, 9_040), did("resign", 54, 0, 0, 450)] },
      { silo: siloB, seconds: 2, commands: 10, rooms: 1, online: 2, byCommand: [did("move", 8, 0, 3, 16), did("_OTHER", 2, 2, 0, 1, "chat")] },
    ]),
  ];
  let asked = 0;
  await page.route((url) => url.pathname === `${api}overview`, (route) => json(route, answers[Math.min(asked++, 1)]));
  await page.goto(dashboard);

  // 28 moves and 4 resignations of 2 seconds; 4 of 34 failed; 457 ms for the 34.
  await expect(page.locator("#most-used li")).toHaveText([/^move chess 14\/s$/, /^resign chess 2\/s$/, /^other names chat 1\/s$/]);
  await expect(page.locator("#most-failures li")).toHaveText([/^move chess 4 \(14%\)$/]);
  await expect(page.locator("#slowest li")).toHaveText([/^resign chess 100 ms$/, /^move chess 2 ms$/, /^other names chat 0.5 ms$/]);
  await expect(page.locator("#rate .figure")).toHaveText("18");
  await expect(page.locator("#average .figure")).toHaveText("13 ms");
  await expect(page.locator("#failed .figure")).toHaveText("12%");
  await expect(page.locator("#attention-total .figure")).toHaveText("1");
  await expect(page.locator("#types tbody tr")).toHaveText([/^chess4816$/]);
  await expect(page.locator("#silos-table tbody tr")).toHaveText([/3613$/, /125$/]);
});

test("the charts can be read with the keyboard and as a table", async ({ page }) => {
  let asked = 0;
  await page.route((url) => url.pathname === `${api}overview`, (route) => {
    const n = asked++;
    return json(route, overview([{ silo: siloA, seconds: 2 * n, commands: 20 * n * n, byCommand: [did("move", 20 * n * n, 0, 0, 40 * n * n)] }]));
  });
  await page.goto(dashboard);
  const commands = page.locator("#chart-commands .legend .value").first();
  await expect(commands).toHaveText("30");
  await page.locator("#chart-commands svg.plot").focus();

  // 10 a second in the first 2 seconds, and 20 more in each 2 after them. The keys stop at the first.
  for (let i = 0; i < 6; i++) {
    await page.keyboard.press("ArrowLeft");
  }

  await expect(commands).toHaveText("10");
  await expect(page.locator("#chart-commands .when")).not.toHaveText("now");
  await page.keyboard.press("ArrowRight");
  await expect(commands).toHaveText("30");
  await page.keyboard.press("Escape");
  await expect(page.locator("#chart-commands .when")).toHaveText("now");

  await page.locator("#numbers summary").click();
  await expect(page.locator("#numbers-table tbody tr").last()).toContainText("10");
  await expect(page.locator("#numbers-table tbody tr").last()).toContainText("2 ms");
});

// ---------------------------------------------------------------- the rate, with the shipped rates.js

interface Rate {
  perSecond: number | null;
  partial: boolean;
}

/** Feeds the answers to one Rates of the page's own rates.js, and gives what it returned for each. */
async function rates(page: Page, answers: unknown[]): Promise<Rate[]> {
  await page.goto(dashboard);
  return page.evaluate(
    async ([url, list]) => {
      const { Rates } = await import(url as string);
      const rates = new Rates();
      return (list as unknown[]).map((answer) => rates.update(answer));
    },
    [`${dashboard}rates.js`, answers] as const,
  );
}

test.describe("the rate", () => {
  test("one silo from 100 to 160 commands in 2 s is 30", async ({ page }) => {
    const result = await rates(page, [
      overview([{ silo: siloA, seconds: 0, commands: 100 }]),
      overview([{ silo: siloA, seconds: 2, commands: 160 }]),
    ]);
    expect(result).toEqual([
      { perSecond: null, partial: false },
      { perSecond: 30, partial: false },
    ]);
  });

  test("a new silo, one with a new generation and one that was missing are left out of one round", async ({ page }) => {
    const restartedA = "10.0.0.4:11111@900";
    const siloC = "10.0.0.6:11111@500";
    const result = await rates(page, [
      overview([{ silo: siloA, seconds: 0, commands: 100 }, { silo: siloB, seconds: 0, commands: 100 }]),
      // B does not answer: A alone, 10 a second, and the totals are partial.
      overview([{ silo: siloA, seconds: 2, commands: 120 }], [siloB]),
      // B is back and C is new: both are left out of this round.
      overview([{ silo: siloA, seconds: 4, commands: 140 }, { silo: siloB, seconds: 4, commands: 500 }, { silo: siloC, seconds: 4, commands: 7 }]),
      // All three count.
      overview([{ silo: siloA, seconds: 6, commands: 160 }, { silo: siloB, seconds: 6, commands: 540 }, { silo: siloC, seconds: 6, commands: 67 }]),
      // A restarted: a new generation, with fewer commands, is left out of this round.
      overview([{ silo: restartedA, seconds: 8, commands: 3 }, { silo: siloB, seconds: 8, commands: 580 }, { silo: siloC, seconds: 8, commands: 127 }]),
      overview([{ silo: restartedA, seconds: 10, commands: 23 }, { silo: siloB, seconds: 10, commands: 620 }, { silo: siloC, seconds: 10, commands: 187 }]),
    ]);
    expect(result).toEqual([
      { perSecond: null, partial: false },
      { perSecond: 10, partial: true },
      { perSecond: 10, partial: true },
      { perSecond: 60, partial: false },
      { perSecond: 50, partial: true },
      { perSecond: 60, partial: false },
    ]);
  });

  test("a silo that leaves never makes it negative", async ({ page }) => {
    const result = await rates(page, [
      overview([{ silo: siloA, seconds: 0, commands: 100 }, { silo: siloB, seconds: 0, commands: 90_000 }]),
      overview([{ silo: siloA, seconds: 2, commands: 120 }, { silo: siloB, seconds: 2, commands: 90_100 }]),
      // B has left the cluster: its 90,100 commands leave the totals, and the rate is A's.
      overview([{ silo: siloA, seconds: 4, commands: 140 }]),
    ]);
    expect(result).toEqual([
      { perSecond: null, partial: false },
      { perSecond: 60, partial: false },
      { perSecond: 10, partial: false },
    ]);
  });

  test("the same answer twice keeps the last rate", async ({ page }) => {
    const second = overview([{ silo: siloA, seconds: 2, commands: 160 }]);
    const result = await rates(page, [overview([{ silo: siloA, seconds: 0, commands: 100 }]), second, second]);
    expect(result.map((rate) => rate.perSecond)).toEqual([null, 30, 30]);
  });

  test("with nothing to compare it is null and shows as –", async ({ page }) => {
    const first = overview([{ silo: siloA, seconds: 0, commands: 100 }]);
    expect(await rates(page, [first])).toEqual([{ perSecond: null, partial: false }]);

    await answerOverview(page, first);
    await page.goto(dashboard);
    await page.reload();
    await expect(page.locator("#rate")).toHaveText("– commands/s");
  });
});

// ---------------------------------------------------------------- fix round 1

test("a login page, a proxy's error page and a 403 are told apart", async ({ page }) => {
  const rounds: [string, (route: Route) => Promise<void>, boolean][] = [
    ["a login page answered 200", (route) => route.fulfill({ status: 200, contentType: "text/html", body: "<!DOCTYPE html><title>Sign in</title><form><input name=user></form>" }), true],
    ["a proxy's 502 page", (route) => route.fulfill({ status: 502, contentType: "text/html", body: "<html><body><h1>502 Bad Gateway</h1></body></html>" }), false],
    ["403", (route) => route.fulfill({ status: 403 }), true],
  ];
  for (const [what, answer, signedOut] of rounds) {
    await answerFromTheSecondPoll(page, answer);
    const questions = countQuestions(page);
    await page.goto(dashboard);
    await expect(page.locator("#old"), what).toBeVisible();
    if (signedOut) {
      await expect(page.locator("#signed-out"), what).toContainText("You are signed out");
      await page.waitForTimeout(500);
      const asked = questions.count;
      await page.waitForTimeout(4_500);
      expect(questions.count, what).toBe(asked);
    } else {
      // The numbers are old and the page asks again: a host behind a proxy comes back.
      await expect(page.locator("#old"), what).toContainText("502");
      const asked = questions.count;
      await expect.poll(() => questions.count, { message: what, timeout: 6_000 }).toBeGreaterThanOrEqual(asked + 2);
      await expect(page.locator("#signed-out"), what).toBeHidden();
    }

    await expect(page.locator("body"), what).not.toContainText("JSON");
  }
});

test("an answer the page cannot show marks the numbers as old, and the page asks again", async ({ page }) => {
  const questions = countQuestions(page);
  await answerRoom(page, "broken", 200, { missing: none });
  await page.goto(`${dashboard}#/rooms/chess/broken`);

  await expect(page.locator("#old")).toContainText("could not be shown");
  const asked = () => questions.urls.filter((url) => isRoom(new URL(url), "broken")).length;
  await expect.poll(asked, { timeout: 6_000 }).toBeGreaterThanOrEqual(3);
});

test("a room whose id a path would change is asked for by its own id, and opened", async ({ page }) => {
  // A browser takes . and .. out of a path, and a server leaves an encoded slash as it is and decodes the rest; a user
  // channel's id is a player id, which can hold any of them. In the query string each comes back as it was.
  const questions = countQuestions(page);
  const ids = ["..", ".", "alice/team", "alice%2Fteam", "a+b &c=d#é?"];
  for (const id of ids) {
    await answerRoom(page, id, 200, details(roomRow(id), { state: { name: id } }));
  }

  for (const id of ids) {
    await page.goto(`${dashboard}#/rooms/chess/${encodeURIComponent(id)}`);
    await expect(page.locator("h1"), id).toHaveText(`chess/${id}`);
    await expect(page.locator("#state"), id).toContainText(JSON.stringify(id));
  }

  const asked = questions.urls.map((url) => new URL(url)).filter((url) => url.pathname === `${api}room`);
  expect(new Set(asked.map((url) => url.searchParams.get("id")))).toEqual(new Set(ids));
});

test("Find asks for the text as it is typed, spaces and all", async ({ page }) => {
  // A player id can hold spaces: "ann " finds "ann b" and not "anne", and a space alone finds every id with one.
  const questions = countQuestions(page);
  const searches = () =>
    questions.urls.map((url) => new URL(url)).filter((url) => url.pathname === `${api}rooms`).map((url) => url.searchParams.get("search"));
  await page.goto(rooms);

  await page.getByLabel("Find").fill("ann ");
  await expect.poll(searches).toContain("ann ");
  await page.getByLabel("Find").fill(" ");
  await expect.poll(searches).toContain(" ");

  // The address keeps it, so a reload asks the same.
  await page.reload();
  await expect(page.getByLabel("Find")).toHaveValue(" ");
});

test("typing in Find and leaving at once does not bring the list back", async ({ page }) => {
  await page.goto(rooms);
  await expect(page.locator("#find")).toBeVisible();

  // In one turn of the page, so that the place changes well within the pause that typing waits for.
  await page.evaluate(() => {
    const find = document.getElementById("find") as HTMLInputElement;
    find.value = "abc";
    find.dispatchEvent(new Event("input", { bubbles: true }));
    location.hash = "#/problems";
  });
  await expect(page.locator("#problems-list")).toBeAttached();
  await page.waitForTimeout(1_000);
  await expect(page).toHaveURL(/#\/problems$/);
  await expect(page.locator("#problems-list")).toBeAttached();
});

test("a question the API calls not valid is not asked again until the filters change", async ({ page }) => {
  const questions = countQuestions(page);
  const lists = () => questions.urls.filter((url) => new URL(url).pathname === `${api}rooms`).length;
  await page.route(
    (url) => url.pathname === `${api}rooms`,
    (route) => json(route, { title: "The question is not valid.", status: 400, detail: "limit must be a whole number from 1 to 500." }, 400, "application/problem+json; charset=utf-8"),
  );
  await page.goto(rooms);

  await expect(page.locator("#old")).toContainText("The question is not valid.");
  await expect(page.locator("#old")).toContainText("stopped asking");
  await page.waitForTimeout(4_500);
  expect(lists()).toBe(1);

  await page.getByLabel("needs attention").check();
  await expect.poll(lists).toBe(2);
});

test("the page's address without its trailing slash opens the page", async ({ page }) => {
  await page.goto("/grainwire");
  await expect(page).toHaveURL(/\/grainwire\/$/);
  await expect(page.locator("#silos")).toContainText(/\d+ of \d+ silos? answered/);
  await expect(page.locator("#view-title")).toHaveText("Overview");
});
