import { expect, test } from "@playwright/test";
import type { Browser, BrowserContext, Page, ViewportSize, WebSocketRoute } from "@playwright/test";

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
async function player(browser: Browser, viewport?: ViewportSize): Promise<Player> {
  const context = await browser.newContext(viewport && { viewport });
  contexts.push(context);
  // Two pictures a second. Without a graphics card one takes long, and two browsers that draw all the time leave
  // nothing of the processor for the heist.
  await context.addInitScript(() => {
    window.requestAnimationFrame = (draw) => window.setTimeout(() => draw(performance.now()), 500);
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

/**
 * Two browsers in one heist: the first makes it as the agent, the second opens the link. Both skip the introduction, and
 * read how to play.
 */
async function heist(browser: Browser, desk?: ViewportSize): Promise<{ agent: Player; hacker: Player; link: string }> {
  const agent = await player(browser);
  const hacker = await player(browser, desk);
  await agent.page.goto("/?debug");
  await agent.page.getByRole("button", { name: "Be the agent" }).click();
  const link = await agent.page.getByLabel("Link for your partner").inputValue();
  expect(link).toMatch(/#\/h\/[0-9a-f]{32}$/);

  await hacker.page.goto(link.replace("/#", "/?debug#"), { waitUntil: "commit" });
  for (const { page } of [agent, hacker]) {
    await expect(page.locator("#story")).toBeVisible();
    await page.getByRole("button", { name: "Skip" }).click();
  }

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
async function walkTo(page: Page, name: string): Promise<void> {
  // The buttons are made anew in every room, and nobody sees them, so it is one step in the page.
  await page.locator(`#places [data-go="${name}"]`).evaluate((button) => (button as HTMLElement).click());
}

/** Walks to a thing and waits until the agent stands at it. */
async function goTo(page: Page, name: string): Promise<void> {
  await walkTo(page, name);
  await expect(page.locator(`#hand[data-at="${name}"]`)).toBeVisible();
}

/** Where a browser shows the agent, and how far the heist's clock is ahead of the time of day there. */
async function shown(page: Page): Promise<{ x: number; z: number; ahead: number }> {
  return page
    .locator("#debug")
    .evaluate(({ dataset: { x, z, clock, at } }) => ({ x: Number(x), z: Number(z), ahead: Number(clock) - Number(at) }));
}

/** The words of a paper's line on the hacker's desk. */
async function paper(page: Page, name: string): Promise<string[]> {
  await page.getByRole("tab", { name }).click();
  return page.locator("#paper li").allInnerTexts();
}

/** The number of the coat with the key card: the memo has a name, and the hacker's book the number. */
async function numberOfCoat(agent: Page, hacker: Page): Promise<string> {
  await goTo(agent, "memo");
  const name = /the coat of (.+)\.$/.exec(await agent.locator("#hand blockquote").innerText())![1]!;
  const line = (await paper(hacker, "Cloakroom")).find((text) => text.startsWith(name))!;
  return /\d+/.exec(line)![0];
}

/** The hacker's judgement: waits until no guard the desk shows is in one of the rooms. */
async function free(page: Page, ...rooms: string[]): Promise<void> {
  await page.waitForFunction(
    (rooms) =>
      !document
        .querySelector<HTMLElement>("#debug")!
        .dataset.guards!.split(" ")
        .some((room) => rooms.includes(room)),
    rooms,
    { polling: 100, timeout: 90_000 },
  );
}

/**
 * Waits for what a guard says on the radio. It says more than the map: what they have just begun. The page itself looks
 * for it, because the other guard may speak a moment later.
 */
async function hear(page: Page, words: string): Promise<void> {
  await page.waitForFunction(
    (words) => words.split("|").some((some) => document.querySelector("#heard")!.textContent.includes(some)),
    words,
    { polling: 100, timeout: 90_000 },
  );
}

/** Loops the camera, when Post 2 has just left for the far side of the round. */
async function loop(page: Page): Promise<void> {
  await hear(page, "Going round to the hall|Coming into the hall");
  await page.getByRole("switch", { name: "Loop camera 1" }).click();
  await expect(page.getByRole("switch", { name: "Loop camera 1" })).toBeChecked({ timeout: 5000 });
}

/**
 * Does a part of the heist, and again after an alarm: a slow machine makes slow thieves, and the rules allow for being
 * caught. What two quick ones can do is a matter for the tests of the rules.
 */
async function until(agent: Page, done: () => Promise<boolean>, attempt: () => Promise<void>): Promise<void> {
  // The screen shows nothing of what the agent has while the alarm is on.
  const isDone = async () => {
    await expect(agent.locator("#banner")).toBeHidden();
    return done();
  };
  for (let failures = 0; !(await isDone()); ) {
    try {
      await attempt();
    } catch (error) {
      if (++failures === 5) throw error;
      const { room, x, z } = await agent.locator("#debug").evaluate(({ dataset }) => ({ ...dataset }));
      console.log(`Once more in the ${room}, at ${x}, ${z}: ${String(error).split("\n")[0]}`);
    }
  }
}

test("two players bring the Lark out, although one drops out on the way, and neither browser is told the other's secrets", async ({
  browser,
}) => {
  test.setTimeout(600_000);
  const { agent, hacker } = await heist(browser);
  const [inside, outside] = [agent.page, hacker.page];
  const known = inside.locator("#known");
  const deed = inside.locator("#hand .deed");

  // The cloakroom: the memo has a name, and the hacker's book has the number of that person's coat.
  await until(
    inside,
    async () => (await known.innerText()).includes("key card"),
    async () => {
      await free(outside, "cloakroom");
      const coat = inside.locator("#places button", { hasText: `coat ${await numberOfCoat(inside, outside)}` });
      await goTo(inside, (await coat.getAttribute("data-go"))!);
      await deed.click();
      await expect(known).toContainText("key card");
    },
  );

  // The agent's connection goes, and the heist stands still for both.
  await agent.goOffline();
  await expect(outside.getByRole("heading", { name: "Your partner's connection is gone" })).toBeVisible();
  await expect(inside.getByRole("heading", { name: "Your connection is gone" })).toBeVisible();
  const clock = () => outside.locator("#debug").evaluate(({ dataset }) => Number(dataset.clock));
  await outside.waitForTimeout(1500); // for the last picture that was still being drawn
  const stopped = await clock();
  await outside.waitForTimeout(1500);
  expect(await clock()).toBe(stopped);

  // They come back to their seat, and go on from there.
  agent.goOnline();
  await expect(outside.locator("#sheet")).toBeHidden();
  await expect(inside.locator("#sheet")).toBeHidden();
  await expect(known).toContainText("key card");

  // The hall: across in the dark, while both guards are elsewhere.
  await until(
    inside,
    async () => (await inside.locator('#places [data-go="picture-0"]').count()) > 0,
    async () => {
      if ((await inside.locator('#places [data-go="door"]').count()) === 0) {
        // Post 3 goes to and fro between the two rooms, and the coats hide the agent until the guard has left.
        await hear(outside, "Back through the hall");
        await walkTo(inside, "walk:11,6.9");
        await expect(inside.locator('#places [data-go="door"]')).toHaveCount(1);
      }

      await walkTo(inside, "walk:13.3,9.3"); // behind the desk in the lobby
      await expect.poll(async () => (await shown(inside)).z, { timeout: 10_000 }).toBeGreaterThan(9.2);
      await free(outside, "hall");
      await outside.getByRole("switch", { name: "Hall lights" }).click();
      await walkTo(inside, "door");
      await expect(inside.locator('#hand[data-at="door"]')).toHaveCount(1); // the key card opens it at once
      await walkTo(inside, "door");
      await expect(inside.locator('#places [data-go="picture-0"]')).toHaveCount(1);
    },
  );

  // The gallery: one painting is not what the catalogue says, and behind it are the symbols of the vault.
  const looked = new Set<number>();
  await until(
    inside,
    async () => (await known.innerText()).includes("vault"),
    async () => {
      const next = [0, 1, 2, 3].find((i) => !looked.has(i))!;
      await loop(outside);
      await goTo(inside, `picture-${next}`);
      const seen = (await inside.locator("#hand canvas").getAttribute("aria-label"))!;
      const lines = await paper(outside, "Paintings");
      if (!lines[next]!.replace(/\s+/g, " ").includes(seen)) {
        await deed.click();
        await expect(known).toContainText("For the vault");
      }

      looked.add(next);
      await walkTo(inside, "walk:0.9,5.2"); // behind the statue, where the guard does not look
    },
  );
  expect(looked.size).toBeGreaterThan(0);

  // The vault: the agent has the symbols, the hacker the digit for each.
  await until(
    inside,
    async () => (await inside.locator("#tip").innerText()).includes("The vault is open"),
    async () => {
      await loop(outside);
      await goTo(inside, "lock");
      await outside.getByRole("tab", { name: "Vault" }).click();
      const dials = inside.locator("#dials button");
      const symbols = await dials.evaluateAll((all) => all.map((dial) => (dial as HTMLElement).dataset.symbol!));
      expect(symbols).toHaveLength(3);
      for (const symbol of symbols) {
        const digit = await outside.locator(`#paper [data-symbol="${symbol}"] b`).innerText();
        await inside.getByRole("button", { name: `Dial under the ${symbol}` }).press(digit);
      }

      await inside.getByRole("button", { name: "Turn the handle" }).click();
      await expect(inside.locator("#tip")).toContainText("The vault is open");
    },
  );

  // Safari draws nothing while it builds a shader. All rooms and every light share a few dozen: a light that comes and
  // goes in the scene, instead of getting dark, would make them some three hundred.
  for (const page of [inside, outside])
    expect(await page.locator("#debug").evaluate(({ dataset }) => Number(dataset.shaders))).toBeLessThan(80);

  // What came over the wire by now, snapshots after the reconnect included. A page can hide nothing it was sent.
  const [toAgent, toHacker] = [agent.heard(), hacker.heard()];
  expect(toAgent).toContain('"symbols":[');
  expect(toHacker).toContain('"digit":');
  expect(toAgent).not.toMatch(/"digit"|"note"|"book"|"catalogue"|"suspicion":|"radio":/);
  expect(toHacker).not.toMatch(/"symbols"|"tickets"|"memo":"/);

  await walkTo(inside, "lock");
  await expect(inside.locator('#hand[data-at="lark"]')).toBeVisible();
  await deed.click();
  await expect(inside.locator("#countdown")).toBeVisible();

  // Out through four shutters: the agent reads two symbols, and the hacker finds their breaker.
  for (let i = 0; i < 4; i++) {
    await expect(inside.locator(`#places [data-go="shutter-${i}"]`)).toHaveCount(1);
    await goTo(inside, `shutter-${i}`);
    const plate = await inside.locator("#plate").getAttribute("data-symbols");
    await outside.locator(`#paper [data-symbols="${plate}"]`).click();
  }

  await expect(inside.getByRole("heading", { name: "The Lark is yours" })).toBeVisible();
  await expect(outside.getByRole("heading", { name: "The Lark is yours" })).toBeVisible();

  // Another heist in the same room, from the cloakroom again.
  await outside.getByRole("button", { name: "Play again" }).click();
  await expect(inside.locator("#sheet")).toBeHidden();
  await expect(inside.locator('#places [data-go="memo"]')).toHaveCount(1);
});

test("both browsers show the agent at the same place at the same time, and the desk fits on a phone", async ({ browser }) => {
  const { agent, hacker } = await heist(browser, { width: 390, height: 664 });
  // A browser sets its heist by the quickest message so far, and its first ones come while it is busy with its first
  // pictures.
  for (const place of ["coat-4", "memo", "coat-4"]) {
    await walkTo(agent.page, place);
    await agent.page.waitForTimeout(700);
  }

  // Both run on this machine and so by one time of day: what is left is how far their heists are apart. Most of it is
  // the drawing without a graphics card, which keeps a message waiting, until one gets through quickly.
  let apart = Infinity;
  await expect
    .poll(async () => {
      const [a, b] = [await shown(agent.page), await shown(hacker.page)];
      return (apart = Math.abs(a.ahead - b.ahead));
    })
    .toBeLessThan(150);
  console.log(`The two heists are ${apart.toFixed(0)} ms apart.`);

  // And they arrive at the same place, where the server says the walk ends.
  await expect
    .poll(async () => {
      const [here, there] = [await shown(agent.page), await shown(hacker.page)];
      return here.x < 10 && Math.hypot(here.x - there.x, here.z - there.z) < 0.01;
    })
    .toBe(true);

  // On the phone everything the hacker needs is in view without scrolling, whichever paper is on top.
  const desk = hacker.page;
  for (const name of ["Cloakroom", "Paintings", "Vault", "Cameras"]) {
    await desk.getByRole("tab", { name }).click();
    for (const part of ["#map", "#tip", "#heard", "[data-flip=loop]", "[data-flip=hall]", name === "Cameras" ? ".mons" : "#paper"]) {
      await expect(desk.locator(part)).toBeInViewport({ ratio: 1 });
    }
    expect(await desk.locator("#paper").evaluate((paper) => paper.scrollHeight - paper.clientHeight)).toBeLessThanOrEqual(0);
  }

  // What a player sets is kept.
  await desk.getByRole("button", { name: "Sound" }).click();
  await desk.getByRole("button", { name: "How to play" }).click();
  await expect(desk.getByLabel("Sound", { exact: true }).last()).toHaveValue("0");
  await desk.getByLabel("Simple picture").check();
  expect(await desk.evaluate(() => [localStorage.getItem("nightjar.volume"), localStorage.getItem("nightjar.simple")])).toEqual([
    "0",
    "yes",
  ]);
});

test("an alarm sends the agent back to the door, and a third browser finds no seat", async ({ browser }) => {
  const { agent, hacker, link } = await heist(browser);
  const [inside, outside] = [agent.page, hacker.page];
  const third = await player(browser);
  await third.page.goto(link, { waitUntil: "commit" });
  // Without a graphics card the third gallery is made while the other two are drawn, which takes up to half a minute.
  await expect(third.page.getByText("This heist has its two players already.")).toBeVisible({ timeout: 60_000 });
  await third.page.close();

  // Each is told what to do next, and can read how to play again.
  const tip = inside.locator("#tip");
  await expect(tip).toContainText(/Click or tap/);
  await inside.getByRole("button", { name: "How to play" }).click();
  await expect(inside.getByRole("heading", { name: "You are the agent" })).toBeVisible();
  await inside.getByRole("button", { name: "Back to the heist" }).click();
  await expect(inside.locator("#sheet")).toBeHidden();

  // Rummaging through a coat that is not the right one is what the guards hear.
  const right = await numberOfCoat(inside, outside);
  const wrong = inside.locator("#places button", { hasNotText: right }).filter({ hasText: "coat" }).first();
  await goTo(inside, (await wrong.getAttribute("data-go"))!);
  const alarm = inside.getByText("You start again from the door of this room.");
  // The alarm lasts eight seconds. Slow browsers need all of them, so everything it shows is watched for at once.
  const shownByAlarm = Promise.all([
    expect(alarm).toBeVisible({ timeout: 60_000 }),
    expect(outside.locator("#banner")).toBeVisible({ timeout: 60_000 }),
    expect(outside.locator("#state")).toHaveText("Alarm", { timeout: 60_000 }),
  ]);
  for (let i = 0; i < 20 && !(await alarm.isVisible()); i++) {
    await inside
      .locator("#hand .deed")
      .click({ timeout: 2000 })
      .catch(() => {});
  }

  await shownByAlarm;
  await expect(inside.locator("#banner")).toContainText("Next time,");
  await expect(outside.locator("#banner")).toContainText("Next time,");
  // Both hear it, and only the hacker has the radio.
  await expect(inside.locator("#debug")).toHaveAttribute("data-heard", /hangers.*caught/);
  await expect(outside.locator("#debug")).toHaveAttribute("data-heard", /caught/);
  await expect(outside.locator("#debug")).toHaveAttribute("data-heard", /radio/);
  await expect(inside.locator("#debug")).not.toHaveAttribute("data-heard", /radio/);
  await expect(alarm).toBeHidden();
  await expect(outside.locator("#state")).toHaveText("All quiet");
});
