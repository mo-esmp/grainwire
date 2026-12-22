import { expect, test } from "@playwright/test";
import type { Browser, Page } from "@playwright/test";

// The page asks the server for MessagePack when it is opened with ?wire=msgpack. This is the test that MQTT.js's browser
// bundle sends and receives such messages in a real browser. What the connection carries is read from the WebSocket's
// frames, as the browser reports them.

/** What the page's connection to the gateway carried. */
interface Wire {
  /** The addresses the page connected to. */
  urls: string[];
  sent: Buffer[];
  received: Buffer[];
}

/** A player in their own browser context, with everything their connection carries. */
async function player(browser: Browser, name: string): Promise<{ page: Page; wire: Wire }> {
  const context = await browser.newContext();
  await context.addInitScript((value) => localStorage.setItem("chess.name", value), name);
  const page = await context.newPage();
  const wire: Wire = { urls: [], sent: [], received: [] };
  page.on("websocket", (socket) => {
    wire.urls.push(socket.url());
    socket.on("framesent", ({ payload }) => wire.sent.push(Buffer.from(payload)));
    socket.on("framereceived", ({ payload }) => wire.received.push(Buffer.from(payload)));
  });
  return { page, wire };
}

async function move(page: Page, from: string, to: string): Promise<void> {
  await page.locator(`[data-square="${from}"]`).click();
  await page.locator(`[data-square="${to}"]`).click();
}

/** A short string as MessagePack writes it: its length in the first byte, then its text. */
function str(text: string): Buffer {
  return Buffer.concat([Buffer.of(0xa0 | text.length), Buffer.from(text)]);
}

test("two players play a game over MessagePack", async ({ browser }) => {
  const alice = await player(browser, "alice");
  const bob = await player(browser, "bob");

  await alice.page.goto("/?wire=msgpack");
  await alice.page.getByRole("button", { name: "Create a game" }).click();
  await expect(alice.page.locator("#role")).toHaveText("You play white");

  // The invite link keeps the format, so bob's page asks for it too.
  await expect(alice.page).toHaveURL(/\/\?wire=msgpack#\/g\/[0-9a-f]{32}$/);
  await bob.page.goto(alice.page.url());
  await expect(bob.page.locator("#role")).toHaveText("You play black");
  await expect(alice.page.locator('[data-seat="black"] .who')).toHaveText("bob");
  await expect(alice.page.locator("#status")).toHaveText("Your move.");

  // 1. f3 e5
  await move(alice.page, "f2", "f3");
  await expect(bob.page.locator("#status")).toHaveText("Your move.");
  await move(bob.page, "e7", "e5");
  await expect(alice.page.locator("#status")).toHaveText("Your move.");

  // The server refuses an illegal move, and nothing changes.
  await move(alice.page, "g2", "g6");
  await expect(alice.page.locator("#notice")).toHaveText("That move is not legal");

  // 2. g4 Qh4#
  await move(alice.page, "g2", "g4");
  await expect(bob.page.locator("#status")).toHaveText("Your move.");
  await move(bob.page, "d8", "h4");
  for (const { page } of [alice, bob]) {
    await expect(page.locator("#status")).toHaveText("Black wins (checkmate).");
    await expect(page.locator("#moves")).toContainText("Qh4#");
  }

  // It was MessagePack in both directions, and nothing was JSON.
  for (const { wire } of [alice, bob]) {
    expect(wire.urls).toHaveLength(1);
    expect(wire.urls[0]).toMatch(/\/mqtt\?gw-format=msgpack$/);
    const sent = Buffer.concat(wire.sent);
    const received = Buffer.concat(wire.received);
    expect(sent.includes(str("from"))).toBe(true); // the move command's data
    expect(received.includes(Buffer.concat([str("t"), str("moved")]))).toBe(true);
    expect(sent.includes('"cmd"')).toBe(false);
    expect(received.includes('{"t"')).toBe(false);
  }
});
