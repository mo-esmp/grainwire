import { expect, test } from "@playwright/test";
import type { APIRequestContext, Browser, BrowserContext, Page, WebSocketRoute } from "@playwright/test";

/**
 * A reader in their own browser context, with a switch that cuts their connection like a network failure, and one that
 * holds back the messages the page sends whose text holds a word (an MQTT topic such as `sys/join`) until released.
 */
interface Reader {
  page: Page;
  goOffline: () => Promise<void>;
  goOnline: () => void;
  hold: (topic: string) => void;
  /** How many messages are held back. */
  held: () => number;
  /** Sends the held messages that are still on an open connection, in order, and stops holding. */
  release: () => void;
}

/** The browser contexts a test opened. Each is closed after its test, so that its connections end with it. */
const contexts: BrowserContext[] = [];

test.afterEach(async () => {
  await Promise.all(contexts.splice(0).map((context) => context.close()));
});

async function reader(browser: Browser, name: string): Promise<Reader> {
  const context = await browser.newContext();
  contexts.push(context);
  await context.addInitScript((value) => localStorage.setItem("feed.name", value), name);
  const page = await context.newPage();

  let offline = false;
  let holding: string | undefined;
  const held: { socket: WebSocketRoute; server: WebSocketRoute; message: string | Buffer }[] = [];
  const open = new Set<WebSocketRoute>();
  await page.routeWebSocket(/\/mqtt$/, (socket) => {
    if (offline) {
      void socket.close();
      return;
    }

    const server = socket.connectToServer();

    // With a handler, what the page sends is no longer passed on by itself.
    socket.onMessage((message) => {
      if (holding !== undefined && message.includes(holding)) held.push({ socket, server, message });
      else server.send(message);
    });
    open.add(socket);
    socket.onClose(() => {
      open.delete(socket);
      void server.close();
    });
  });

  return {
    page,
    goOffline: async () => {
      offline = true;
      await Promise.all([...open].map((socket) => socket.close()));
    },
    goOnline: () => {
      offline = false;
    },
    hold: (topic) => {
      holding = topic;
    },
    held: () => held.length,
    release: () => {
      holding = undefined;
      for (const { socket, server, message } of held.splice(0)) {
        if (open.has(socket)) server.send(message);
      }
    },
  };
}

/** A feed id no other test uses. */
function feedId(prefix: string): string {
  return `${prefix}-${Date.now().toString(36)}${Math.random().toString(36).slice(2, 6)}`;
}

async function openFeed(page: Page, id: string): Promise<void> {
  await page.goto(`/#/f/${id}`);
  await expect(page.locator("#title")).toHaveText(id);
  await expect(page.locator("#post")).toBeEnabled();
}

async function post(page: Page, text: string): Promise<void> {
  await page.locator("#text").fill(text);
  await page.locator("#post").click();
  await expect(page.locator("#text")).toHaveValue("");
}

async function announce(request: APIRequestContext, id: string, text: string, author = "ci-bot"): Promise<void> {
  const response = await request.post(`/api/feeds/${id}/announcements`, { data: { author, text } });
  expect(response.status(), await response.text()).toBe(200);
}

/** The texts of the notices on the page, top to bottom. */
function texts(page: Page): Promise<string[]> {
  return page.locator("#notices .notice .text").allTextContents();
}

/** The history positions of the notices on the page, top to bottom. */
async function positions(page: Page): Promise<number[]> {
  return (await page.locator("#notices .notice").evaluateAll((items) => items.map((item) => (item as HTMLElement).dataset.h))).map(Number);
}

test("a notice reaches every reader live, and a reader who opens the feed later reads it on the first page", async ({ browser }) => {
  const id = feedId("live");
  const alice = await reader(browser, "alice");
  const bob = await reader(browser, "bob");

  await openFeed(alice.page, id);
  await openFeed(bob.page, id);
  await post(alice.page, "Release 1.2 is out");
  await expect(bob.page.locator("#notices .notice .text")).toHaveText(["Release 1.2 is out"]);
  await expect(bob.page.locator("#notices .notice .author")).toHaveText(["alice"]);
  await expect(alice.page.locator("#readers")).toHaveText("2 reading now");

  const carol = await reader(browser, "carol");
  await openFeed(carol.page, id);
  await expect(carol.page.locator("#notices .notice .text")).toHaveText(["Release 1.2 is out"]);
  await expect(carol.page.locator("#notices .away")).toHaveCount(0);
});

test("a reader whose connection drops is caught up with what was posted meanwhile, in order and once each", async ({ browser }) => {
  const id = feedId("drop");
  const alice = await reader(browser, "alice");
  const bob = await reader(browser, "bob");
  await openFeed(alice.page, id);
  await openFeed(bob.page, id);
  await post(alice.page, "before");
  await expect(bob.page.locator("#notices .notice .text")).toHaveText(["before"]);

  await bob.goOffline();
  await expect(bob.page.locator("#connection")).toHaveText("Connection lost. Reconnecting…");
  for (const text of ["one", "two", "three"]) await post(alice.page, text);

  bob.goOnline();
  await expect(bob.page.locator("#notices .notice .text")).toHaveText(["before", "one", "two", "three"]);
  await expect(bob.page.locator("#notices .notice[data-replayed]")).toHaveCount(3);
  await expect(bob.page.locator("#notices li").nth(1)).toHaveText("While you were away");
  await expect(bob.page.locator("#connection")).toHaveText("");
});

test("a reader who was away longer than the grace period is removed, and is caught up when they come back", async ({ browser }) => {
  const id = feedId("removed");
  const alice = await reader(browser, "alice");
  const bob = await reader(browser, "bob");
  await openFeed(alice.page, id);
  await openFeed(bob.page, id);
  await expect(alice.page.locator("#readers")).toHaveText("2 reading now");

  await bob.goOffline();

  // The server runs with a grace period of 3 seconds for these tests. Bob is reconnecting until it runs out, and is
  // then removed from the feed.
  await expect(alice.page.locator("#readers")).toHaveText("1 reading now, 1 reconnecting");
  await expect(alice.page.locator("#readers")).toHaveText("1 reading now", { timeout: 20_000 });
  await post(alice.page, "posted while bob was out of the feed");

  bob.goOnline();
  await expect(bob.page.locator("#notices .notice .text")).toHaveText(["posted while bob was out of the feed"]);
  await expect(bob.page.locator("#notices .notice[data-replayed]")).toHaveCount(1);
  await expect(alice.page.locator("#readers")).toHaveText("2 reading now");
});

test("an announcement into a feed nobody has open is kept, and one into a feed that does not exist creates nothing", async ({ browser, request }) => {
  const id = feedId("empty");
  const alice = await reader(browser, "alice");
  await openFeed(alice.page, id);
  await alice.page.close();

  await announce(request, id, "Deploy finished");

  const bob = await reader(browser, "bob");
  await openFeed(bob.page, id);
  await expect(bob.page.locator("#notices .notice .text")).toHaveText(["Deploy finished"]);
  await expect(bob.page.locator("#notices .notice .author")).toHaveText(["ci-bot"]);
  await expect(bob.page.locator("#notices .notice .tag")).toHaveText(["announcement"]);

  const missing = await request.post(`/api/feeds/${feedId("missing")}/announcements`, { data: { author: "ci-bot", text: "hello" } });
  expect(missing.status()).toBe(404);
});

test("a reader who missed more than one catch-up carries is told so, and pages back to the first notice with no duplicate", async ({ browser, request }) => {
  const id = feedId("gap");
  const alice = await reader(browser, "alice");
  await openFeed(alice.page, id);
  await post(alice.page, "first");
  await expect(alice.page.locator("#notices .notice .text")).toHaveText(["first"]);

  await alice.goOffline();
  await expect(alice.page.locator("#connection")).toHaveText("Connection lost. Reconnecting…");
  for (let i = 1; i <= 120; i++) await announce(request, id, `n${i}`);
  alice.goOnline();

  // One catch-up carries 100 notices at most. The page starts again from those, and says that some were missed.
  await expect(alice.page.locator("#gap")).toBeVisible();
  await expect(alice.page.locator("#notices .notice")).toHaveCount(100);
  expect((await texts(alice.page))[0]).toBe("n21");
  expect((await texts(alice.page))[99]).toBe("n120");

  while (await alice.page.locator("#load-earlier").isVisible()) {
    const before = await alice.page.locator("#notices .notice").count();
    await alice.page.locator("#load-earlier").click();
    await expect.poll(async () => (await alice.page.locator("#load-earlier").isVisible()) ? await alice.page.locator("#notices .notice").count() : -1).not.toBe(before);
  }

  await expect(alice.page.locator("#gap")).toBeHidden();
  const all = await texts(alice.page);
  expect(all).toEqual(["first", ...Array.from({ length: 120 }, (_, i) => `n${i + 1}`)]);
  const h = await positions(alice.page);
  expect(new Set(h).size).toBe(h.length);
  expect([...h].sort((a, b) => a - b)).toEqual(h);
});

test("a mention is kept for the reader it names alone, also while they are not in the feed", async ({ browser, request }) => {
  const id = feedId("mention");
  const alice = await reader(browser, "alice");
  const bob = await reader(browser, "bob");
  const carol = await reader(browser, "carol");
  await openFeed(alice.page, id);
  await openFeed(bob.page, id);
  await openFeed(carol.page, id);

  await post(alice.page, "@bob please review, thanks @alice");
  await expect(bob.page.locator("#mentions .notice .text")).toHaveText(["@bob please review, thanks @alice"]);
  await expect(carol.page.locator("#notices .notice")).toHaveCount(1);
  await expect(carol.page.locator("#mentions .notice")).toHaveCount(0);
  await expect(alice.page.locator("#mentions .notice")).toHaveCount(0);

  // Dave has never opened the feed. The mention is kept for him, and he reads it on his first page.
  await announce(request, id, "Heads up @dave.");
  const dave = await reader(browser, "dave");
  await openFeed(dave.page, id);
  await expect(dave.page.locator("#mentions .notice .text")).toHaveText(["Heads up @dave."]);
  await expect(carol.page.locator("#mentions .notice")).toHaveCount(0);
});

test("the topic is state: a reader who was away gets it with the snapshot, not as a replayed notice", async ({ browser }) => {
  const id = feedId("topic");
  const alice = await reader(browser, "alice");
  const bob = await reader(browser, "bob");
  await openFeed(alice.page, id);
  await openFeed(bob.page, id);
  await expect(bob.page.locator("#topic")).toHaveText("No topic");

  await bob.goOffline();
  await expect(bob.page.locator("#connection")).toHaveText("Connection lost. Reconnecting…");
  await alice.page.locator("#topic-input").fill("Freeze until Friday");
  await alice.page.locator("#set-topic").click();
  await expect(alice.page.locator("#topic")).toHaveText("Freeze until Friday");

  bob.goOnline();
  await expect(bob.page.locator("#topic")).toHaveText("Freeze until Friday");
  await expect(bob.page.locator("#notices .notice")).toHaveCount(0);
});

test("a notice whose text is markup is shown as text", async ({ browser }) => {
  const id = feedId("markup");
  const alice = await reader(browser, "alice");
  await openFeed(alice.page, id);
  const markup = `<img src=x onerror="document.title='owned'"><b>bold</b>`;
  await post(alice.page, markup);
  await expect(alice.page.locator("#notices .notice .text")).toHaveText([markup]);
  await expect(alice.page.locator("#notices img, #notices b")).toHaveCount(0);
  expect(await alice.page.title()).toBe("GrainWire Feed");
});

test("a page of history asked for before a gap is dropped, and paging back still reaches every notice", async ({ browser, request }) => {
  const id = feedId("stale-page");
  const alice = await reader(browser, "alice");
  await openFeed(alice.page, id);
  for (let i = 1; i <= 31; i++) await announce(request, id, `n${i}`);
  await expect(alice.page.locator("#notices .notice")).toHaveCount(31);

  // Alice opens the feed again in a fresh page: the first page holds the newest 30, so one notice is left to load.
  await alice.page.reload();
  await expect(alice.page.locator("#notices .notice")).toHaveCount(30);

  // "Load earlier" is asked for, and held back on its way. Then the connection drops and more than one catch-up's worth
  // is posted. The page asked for before ends before a hole: it must not end the paging.
  alice.hold("sys/history");
  await alice.page.locator("#load-earlier").click();
  await expect.poll(() => alice.held()).toBe(1);
  await alice.goOffline();
  await expect(alice.page.locator("#connection")).toHaveText("Connection lost. Reconnecting…");
  for (let i = 32; i <= 136; i++) await announce(request, id, `n${i}`);
  alice.goOnline();
  await expect(alice.page.locator("#gap")).toBeVisible();
  await expect(alice.page.locator("#notices .notice")).toHaveCount(100);

  // The page is sent again on the new connection, and comes back after the gap.
  await expect.poll(() => alice.held()).toBeGreaterThan(0);
  alice.release();
  await expect(alice.page.locator("#load-earlier")).toBeVisible();

  while (await alice.page.locator("#load-earlier").isVisible()) {
    const before = await alice.page.locator("#notices .notice").count();
    await alice.page.locator("#load-earlier").click();
    await expect.poll(async () => (await alice.page.locator("#load-earlier").isVisible()) ? await alice.page.locator("#notices .notice").count() : -1).not.toBe(before);
  }

  expect(await texts(alice.page)).toEqual(Array.from({ length: 136 }, (_, i) => `n${i + 1}`));
  expect(await positions(alice.page)).toEqual(Array.from({ length: 136 }, (_, i) => i + 1));
});

test("a join that finishes after Back is not shown, and the feed is left", async ({ browser }) => {
  const id = feedId("back");
  const bob = await reader(browser, "bob");
  await openFeed(bob.page, id);

  const alice = await reader(browser, "alice");
  await alice.page.goto("/");
  await expect(alice.page.locator("#open")).toBeVisible();
  alice.hold("sys/join");
  await alice.page.evaluate((feed) => {
    location.hash = `#/f/${feed}`;
  }, id);
  await expect.poll(() => alice.held()).toBe(1);
  await alice.page.goBack();
  await expect(alice.page.locator("#open")).toBeVisible();

  // The join goes through after Back. The page does not show it, and leaves the feed: bob sees alice as reconnecting
  // for her grace period (3 seconds in these tests), then gone.
  alice.release();
  await expect(bob.page.locator("#readers")).toHaveText("1 reading now, 1 reconnecting");
  await expect(bob.page.locator("#readers")).toHaveText("1 reading now", { timeout: 20_000 });
  await expect(alice.page.locator("#open")).toBeVisible();
  await expect(alice.page.locator("#title")).toHaveCount(0);
  expect(alice.page.url()).not.toContain("#/f/");
});

test("a name changed in another tab connects this tab again, so a post is never sent under the old name", async ({ browser }) => {
  const id = feedId("names");
  const context = await browser.newContext();
  contexts.push(context);
  const first = await context.newPage();
  const second = await context.newPage();

  async function openAs(page: Page, name: string): Promise<void> {
    await page.goto("/");
    await page.locator("#name").fill(name);
    await page.locator("#feed-id").fill(id);
    await page.locator("#open").click();
    await expect(page.locator("#post")).toBeEnabled();
  }

  await openAs(first, "alice");
  await openAs(second, "bobby");

  // The tabs share local storage, so the first tab's home page now shows bobby. A recent feed opened from it is opened
  // as bobby too, on a new connection.
  await first.getByRole("link", { name: "← Feeds" }).click();
  await expect(first.locator("#name")).toHaveValue("bobby");
  await first.locator(`a[href="#/f/${id}"]`).click();
  await post(first, "who am I?");
  await expect(second.locator("#notices .notice .author")).toHaveText(["bobby"]);

  // Mentions follow the name too: this tab reads bobby's, and alice's no longer reaches it.
  const carol = await reader(browser, "carol");
  await openFeed(carol.page, id);
  await post(carol.page, "@alice and @bobby");
  await expect(first.locator("#mentions .notice .text")).toHaveText(["@alice and @bobby"]);
  await expect(first.locator("#mentions .notice")).toHaveCount(1);
  await expect(second.locator("#mentions .notice")).toHaveCount(1);
});
