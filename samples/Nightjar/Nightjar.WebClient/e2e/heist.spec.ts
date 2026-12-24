import { expect, test } from "@playwright/test";
import type { Browser, BrowserContext, Page, WebSocketRoute } from "@playwright/test";

// A test's pages go on drawing until they are closed, and would slow down the next one.
const contexts: BrowserContext[] = [];
test.afterEach(async () => {
  await Promise.all(contexts.splice(0).map((context) => context.close()));
});

interface Player {
  page: Page;
  /** Everything the server has sent this browser, as text. */
  heard: () => string;
  goOffline: () => Promise<void>;
  goOnline: () => void;
}

/** A player in their own browser context, with a switch that cuts their connection like a network failure. */
async function player(browser: Browser): Promise<Player> {
  const context = await browser.newContext();
  contexts.push(context);
  // Four pictures a second. Without a graphics card one takes long, and two browsers that draw all the time leave
  // nothing of the processor for the heist.
  await context.addInitScript(() => {
    window.requestAnimationFrame = (draw) => window.setTimeout(() => draw(performance.now()), 250);
  });
  const page = await context.newPage();

  let offline = false;
  const heard: Buffer[] = [];
  const open = new Set<WebSocketRoute>();
  await page.routeWebSocket(/\/mqtt$/, (socket) => {
    if (offline) {
      void socket.close();
      return;
    }

    const server = socket.connectToServer();
    server.onMessage((message) => {
      heard.push(Buffer.from(message));
      socket.send(message);
    });
    open.add(socket);
    socket.onClose(() => {
      open.delete(socket);
      void server.close();
    });
  });

  return {
    page,
    heard: () => Buffer.concat(heard).toString("latin1"),
    goOffline: async () => {
      offline = true;
      await Promise.all([...open].map((socket) => socket.close()));
    },
    goOnline: () => {
      offline = false;
    },
  };
}

/** Two browsers in one heist: the first makes it as the agent, the second opens the link. Both read how to play. */
async function heist(browser: Browser): Promise<{ agent: Player; hacker: Player; link: string }> {
  const agent = await player(browser);
  const hacker = await player(browser);
  await agent.page.goto("/?debug");
  await agent.page.getByRole("button", { name: "Be the agent" }).click();
  const link = await agent.page.getByLabel("Link for your partner").inputValue();
  expect(link).toMatch(/#\/h\/[0-9a-f]{32}$/);

  await hacker.page.goto(link.replace("/#", "/?debug#"), { waitUntil: "commit" });
  await expect(hacker.page.getByText("Vault symbols")).toBeVisible();
  await expect(hacker.page.getByRole("heading", { name: "You are the hacker" })).toBeVisible();
  await expect(agent.page.getByRole("heading", { name: "You are the agent" })).toBeVisible();

  // It begins when both are ready, and not before.
  await agent.page.getByRole("button", { name: "I am ready" }).click();
  await expect(hacker.page.getByText("Your partner is ready.")).toBeVisible();
  await expect(agent.page.getByText("The heist begins when your partner is ready.")).toBeVisible();
  await hacker.page.getByRole("button", { name: "I am ready" }).click();
  await expect(agent.page.locator("#sheet")).toBeHidden();
  await expect(hacker.page.locator("#sheet")).toBeHidden();
  return { agent, hacker, link };
}

/** Walks with the buttons for the keyboard: a click on the floor is a matter of the picture. */
async function walkTo(page: Page, place: string): Promise<void> {
  await page.getByRole("button", { name: `Walk to the ${place}`, includeHidden: true }).focus();
  await page.keyboard.press("Enter");
}

/** Where a browser shows the agent, and how far the heist's clock is ahead of the time of day there. */
async function shown(page: Page): Promise<{ x: number; z: number; ahead: number }> {
  return page
    .locator("#debug")
    .evaluate(({ dataset: { x, z, clock, at } }) => ({ x: Number(x), z: Number(z), ahead: Number(clock) - Number(at) }));
}

test("two players open the vault, although one drops out on the way, and neither browser is ever told the other's secret", async ({
  browser,
}) => {
  const { agent, hacker } = await heist(browser);

  // The hacker keeps the guard out and the camera blind, and the agent sets off. Each sees what the other does.
  await hacker.page.getByRole("switch", { name: "Lock corridor door" }).click();
  await hacker.page.getByRole("switch", { name: "Loop camera 1" }).click();
  await expect(hacker.page.getByRole("switch", { name: "Loop camera 1" })).toBeChecked();
  await walkTo(agent.page, "vault");
  await expect.poll(async () => (await shown(hacker.page)).x).toBeLessThan(0);

  // The agent's connection goes, and the heist stands still for both.
  await agent.goOffline();
  await expect(hacker.page.getByRole("heading", { name: "Your partner's connection is gone" })).toBeVisible();
  await expect(agent.page.getByRole("heading", { name: "Your connection is gone" })).toBeVisible();
  const before = await shown(hacker.page);
  await hacker.page.waitForTimeout(1500);
  const after = await shown(hacker.page);
  expect([after.x, after.z]).toEqual([before.x, before.z]);

  // They come back to their seat, and walk on from there.
  agent.goOnline();
  await expect(hacker.page.locator("#sheet")).toBeHidden();
  await expect(agent.page.locator("#sheet")).toBeHidden();

  // The agent reads the symbols at the vault, the hacker has the digit for each on the note.
  await expect(agent.page.getByText("Vault lock")).toBeVisible();
  const symbols = await agent.page
    .locator("#dials button")
    .evaluateAll((dials) => dials.map((dial) => (dial as HTMLElement).dataset.symbol!));
  expect(symbols).toHaveLength(3);
  for (const symbol of symbols) {
    const digit = await hacker.page.locator(`#codes [data-symbol="${symbol}"] b`).innerText();
    await agent.page.getByRole("button", { name: `Dial under the ${symbol}` }).press(digit);
  }

  await agent.page.getByRole("button", { name: "Turn the handle" }).click();
  await expect(agent.page.getByRole("heading", { name: "The vault is open" })).toBeVisible();
  await expect(hacker.page.getByRole("heading", { name: "The vault is open" })).toBeVisible();

  // What came over the wire, snapshots after the reconnect included. A page can hide nothing it was sent.
  const [toAgent, toHacker] = [agent.heard(), hacker.heard()];
  expect(toAgent).toContain('"symbols":[');
  expect(toHacker).toContain('"digit":');
  expect(toHacker).toContain('"x":-9.6'); // the guard at the post
  expect(toAgent).not.toMatch(/"digit"|"note"|"suspicion":|"radio":/);
  expect(toAgent).not.toContain('"x":-9.6');
  expect(toHacker).not.toMatch(/"symbols"|"lock":\[/);

  // Another heist in the same room, with another code to read.
  await hacker.page.getByRole("button", { name: "Play again" }).click();
  await expect(agent.page.locator("#sheet")).toBeHidden();
  await expect(agent.page.getByText("Vault lock")).toBeHidden();
});

test("both browsers show the agent at the same place at the same time", async ({ browser }) => {
  const { agent, hacker } = await heist(browser);
  // A browser sets its heist by the quickest message so far, and its first ones come while it is busy with its first
  // pictures. The agent keeps to the south, where neither the guard nor the camera disturbs the walk.
  for (const place of ["crates", "entrance", "crates"]) {
    await walkTo(agent.page, place);
    await agent.page.waitForTimeout(700);
  }

  // Both run on this machine and so by one time of day: what is left is how far their heists are apart. Most of it is
  // the drawing without a graphics card, which keeps a message waiting.
  const [a, b] = [await shown(agent.page), await shown(hacker.page)];
  const apart = Math.abs(a.ahead - b.ahead);
  console.log(`The two heists are ${apart.toFixed(0)} ms apart.`);
  expect(apart).toBeLessThan(150);

  // And they arrive at the same place, where the server says the walk ends.
  await expect
    .poll(async () => {
      const [here, there] = [await shown(agent.page), await shown(hacker.page)];
      return here.x > 4 && Math.hypot(here.x - there.x, here.z - there.z) < 0.01;
    })
    .toBe(true);
});

test("an alarm sends the agent back to the entrance, and a third browser finds no seat", async ({ browser }) => {
  const { agent, hacker, link } = await heist(browser);
  const third = await player(browser);
  await third.page.goto(link, { waitUntil: "commit" });
  // Without a graphics card the third gallery is made while the other two are drawn, which takes up to half a minute.
  await expect(third.page.getByText("This heist has its two players already.")).toBeVisible({ timeout: 60_000 });
  await third.page.close();

  // Each is told what to do next, and can read how to play again.
  const tip = agent.page.locator("#tip");
  await expect(tip).toContainText(/click or tap the floor to walk/i);
  await agent.page.getByRole("button", { name: "How to play" }).click();
  await expect(agent.page.getByRole("heading", { name: "You are the agent" })).toBeVisible();
  await agent.page.getByRole("button", { name: "Back to the heist" }).click();
  await expect(agent.page.locator("#sheet")).toBeHidden();

  // Guessing at the lock is what the guards hear.
  await hacker.page.getByRole("switch", { name: "Loop camera 1" }).click();
  await walkTo(agent.page, "vault");
  const handle = agent.page.getByRole("button", { name: "Turn the handle" });
  await expect(handle).toBeEnabled();
  await expect(tip).toContainText("Say the three symbols to your partner.");
  await expect(hacker.page.locator("#tip")).toContainText("Your agent is at the vault.");
  const alarm = agent.page.getByText("You start again from the entrance.");
  // The alarm lasts eight seconds. Slow browsers need all of them, so everything it shows is watched for at once.
  const shownByAlarm = Promise.all([
    expect(alarm).toBeVisible(),
    expect(hacker.page.locator("#banner")).toBeVisible(),
    expect(hacker.page.locator("#state")).toHaveText("Alarm"),
  ]);
  for (let i = 0; i < 8 && !(await alarm.isVisible()); i++) {
    await handle.click({ timeout: 2000 }).catch(() => {});
    await agent.page.waitForTimeout(250);
  }

  await shownByAlarm;
  await expect(agent.page.locator("#banner")).toContainText("Next time,");
  await expect(hacker.page.locator("#banner")).toContainText("Next time,");
  await expect(alarm).toBeHidden();
  await expect.poll(async () => (await shown(agent.page)).z).toBeCloseTo(5.2, 1);
  await expect(hacker.page.locator("#state")).toHaveText("All quiet");
});
