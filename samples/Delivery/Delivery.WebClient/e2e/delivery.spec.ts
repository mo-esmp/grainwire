import { expect, test } from "@playwright/test";
import type { Browser, BrowserContext, Page, WebSocketRoute } from "@playwright/test";
import type { Stage } from "../src/map/stage";

declare global {
  interface Window {
    stage: Stage | undefined;
  }
}

/** The browser contexts a test opened. Each is closed after its test, so that its connections end with it. */
const contexts: BrowserContext[] = [];

test.afterEach(async () => {
  await Promise.all(contexts.splice(0).map((context) => context.close()));
});

/**
 * Someone with a browser of their own. Without `map` the browser has no WebGL: the pages work all the same, and a test
 * that is not about the map does not have to draw it.
 */
async function person(browser: Browser, { map = false, width = 1280, height = 800 } = {}): Promise<Page> {
  const context = await browser.newContext({ viewport: { width, height } });
  contexts.push(context);
  if (!map) await context.addInitScript(() => (HTMLCanvasElement.prototype.getContext = () => null));
  return await context.newPage();
}

/** Orders the first dish of a shop, and returns the address of the order's page. */
async function order(page: Page, shop: string): Promise<string> {
  await page.goto("/");
  await page.getByRole("radio", { name: shop }).click();
  await page.getByRole("button", { name: /^Order for/ }).click();
  await expect(page).toHaveURL(/#\/order\/\w+$/);
  await expect(page.locator(".steps .placed")).toBeVisible();
  return page.url();
}

/** The history positions of the steps that the page shows, newest first. */
const positions = (page: Page) => page.locator(".steps li").evaluateAll((items) => items.map((item) => Number((item as HTMLElement).dataset["h"])));

test("a customer who was in a tunnel gets the steps they missed, in order, and tells the courier the code", async ({ browser }) => {
  const ada = await person(browser);
  await order(ada, "Bright Bowl");
  await expect(ada.locator(".steps .courier-found")).toBeVisible();
  await ada.getByRole("textbox", { name: "Note to the courier" }).fill("The bell is broken, call me.");
  await ada.getByRole("button", { name: "Send" }).click();
  await expect(ada.locator(".steps .written")).toContainText("You: “The bell is broken, call me.”");

  // Longer than the grace period, so the room has removed her by the time she is back.
  await ada.getByRole("button", { name: "Take the metro into a tunnel" }).click();
  await expect(ada.locator(".where")).toContainText("No signal.");
  await ada.waitForTimeout(15_000);
  const before = await positions(ada);
  await ada.getByRole("button", { name: "Leave the tunnel" }).click();
  await expect(ada.locator(".steps .missed").first()).toBeVisible();
  await expect(ada.locator(".steps .ready.missed")).toContainText("while you were away");
  await expect(ada.locator("#wire")).toContainText(/Back\. \d+ missed, in order/);
  const after = await positions(ada);
  expect(after.length).toBeGreaterThan(before.length);
  expect(after).toEqual([...after].sort((a, b) => b - a));
  expect(new Set(after).size).toBe(after.length);

  await ada.getByRole("button", { name: /^Tell \w+ the code$/ }).click({ timeout: 60_000 });
  await expect(ada.locator(".steps .delivered")).toBeVisible();
  await expect(ada.locator(".big")).toHaveText("Enjoy your meal");
  // The visitor's courier always meets a closed bridge, if there is a way around it.
  await expect(ada.locator(".steps .delayed")).toContainText("is closed. Taking another way.");
});

test("an order survives a reload of the page, and nobody else can open it", async ({ browser }) => {
  const ada = await person(browser);
  const url = await order(ada, "Canal Curry");
  await expect(ada.locator(".steps .accepted")).toBeVisible();
  await ada.reload();
  await expect(ada.locator(".steps li").last()).toContainText("You placed the order");
  await expect(ada.locator(".steps .missed")).toHaveCount(0);
  await ada.goto("/");
  await expect(ada.getByRole("link", { name: "Your order is still open. Look where it is" })).toBeVisible();

  const eve = await person(browser);
  await eve.goto(url);
  await expect(eve.getByRole("heading", { name: "That did not work" })).toBeVisible();
  await expect(eve.locator("#panel")).toContainText("This order is not yours.");
});

test("a shop's kitchen can be run by hand, and an order that nobody accepts is cancelled by its room", async ({ browser }) => {
  const cook = await person(browser);
  await cook.goto("/#/kitchen/night-oven");
  await expect(cook.getByRole("heading", { name: "The kitchen is yours" })).toBeVisible();
  const ada = await person(browser);
  const ticketOf = (url: string) => cook.locator(`[data-order="${url.split("/").pop()}"]`);

  const first = ticketOf(await order(ada, "Night Oven Pizza"));
  await expect(first).toContainText("1 × Margherita");
  await first.getByRole("button", { name: /^Accept/ }).click();
  await expect(ada.locator(".steps .accepted")).toBeVisible();
  await first.getByRole("button", { name: "Food is ready" }).click();
  await expect(ada.locator(".steps .ready")).toBeVisible();

  const second = ticketOf(await order(ada, "Night Oven Pizza"));
  await second.getByRole("button", { name: "Refuse" }).click();
  await expect(ada.locator("h1")).toHaveText("The shop cannot cook it now.");
  await expect(second).toHaveCount(0);

  const third = ticketOf(await order(ada, "Night Oven Pizza"));
  await expect(third.getByRole("button", { name: /^Accept/ })).toBeVisible();
  await expect(ada.locator("h1")).toHaveText("The shop did not answer in time.");
  await expect(third).toHaveCount(0);
});

test("a visitor takes a job, goes on with it after a reload, and needs the customer's code", { tag: "@first" }, async ({ browser }) => {
  const robin = await person(browser);
  await robin.goto("/#/ride");
  await expect(robin.locator(".job h1")).toHaveText(/^Waiting for a job|^A job from/);
  // The simulated customers may be busy with their food. Ada orders until every courier nearer to a shop has a job.
  const ada = await person(browser);
  const orders: string[] = [];
  let taken = false;
  for (let i = 0; i < 6 && !taken; i++) {
    orders.push(await order(ada, "Night Oven Pizza"));
    taken = await robin.getByRole("button", { name: "Take it" }).click({ timeout: 8_000 }).then(() => true, () => false);
  }
  expect(taken).toBe(true);
  const heading = robin.locator(".job h1");
  await expect(heading).toHaveText(/^Ride to|^Still cooking|^The food is ready/);
  // The shop cancels Ada's other orders. Nobody would open the door for them, and the next tests need their couriers.
  const mine = await robin.evaluate(() => localStorage.getItem("gracht.job"));
  const hers = orders.find((url) => url.endsWith(`/${mine}`));
  for (const url of orders.filter((other) => other !== hers)) {
    await robin.request.post(`/api/orders/${url.split("/").pop()}/cancel`, { data: { reason: "The test needs the courier." } });
  }
  await robin.reload();
  await expect(heading).toHaveText(/^Ride to|^Still cooking|^The food is ready/);

  await robin.getByRole("button", { name: "I have the food" }).click({ timeout: 60_000 });
  await expect(heading).toHaveText(/^Bring it to/);
  await robin.getByRole("button", { name: "I am at the door" }).click({ timeout: 60_000 });
  // A simulated customer tells the code without being asked. When the food is Ada's, she has to.
  if (hers) {
    await ada.goto(hers);
    await ada.getByRole("button", { name: /^Tell \w+ the code$/ }).click();
  }
  await expect(robin.locator(".heard")).toContainText(/The code is \d{4}/);
  const code = /\d{4}/.exec(await robin.locator(".heard").innerText())![0];
  const field = robin.getByRole("textbox", { name: "The customer’s code" });
  await field.fill(code === "0000" ? "1111" : "0000");
  await robin.getByRole("button", { name: "Hand over" }).click();
  await expect(robin.locator(".problem")).toHaveText("That is not the code. 4 tries left.");
  await field.fill(code);
  await robin.getByRole("button", { name: "Hand over" }).click();
  await expect(robin.locator(".job")).toContainText("Delivered. Well done.");
});

test("the map takes a click for the customer's door, and puts one in the water beside the nearest street", async ({ browser }) => {
  const ada = await person(browser, { map: true });
  await ada.goto("/");
  const address = ada.locator(".door strong");
  await expect(address).toHaveText(/^Rozenstraat \d+$/);
  // Stops the camera, which goes around the city, and looks for wide water that is in sight.
  await ada.locator("#map").focus();
  await ada.keyboard.press("+");
  await ada.waitForTimeout(1500);
  const at = await ada.evaluate(() => {
    const stage = window.stage!;
    const water = [[52.3812, 4.9035], [52.3835, 4.8975], [52.3752, 4.9105], [52.3765, 4.9165], [52.3622, 4.9068]] as const;
    return water.map(([lat, lng]) => stage.clientAt({ lat, lng }))
      .find(({ x, y }) => document.elementFromPoint(x, y)?.id === "map" && stage.city.streetAt(stage.spotAt(x, y)!) === "");
  });
  if (!at) throw new Error("No wide water is in sight.");
  await ada.mouse.click(at.x, at.y);
  await expect(address).not.toHaveText(/^Rozenstraat/);
  // The order's room takes only a door that a courier can reach.
  await ada.getByRole("button", { name: /^Order for/ }).click();
  await expect(ada.locator(".steps .placed")).toBeVisible();
  await expect(ada.locator(".place.shop")).toHaveText("Lantern Noodles");
});

test("the city shows every courier on duty, and follows the one that is chosen", async ({ browser }) => {
  const watcher = await person(browser, { map: true });
  await watcher.goto("/#/city");
  // The five simulated ones, and whoever another test has on duty.
  await expect.poll(() => watcher.locator(".couriers li").count()).toBeGreaterThanOrEqual(5);
  await expect(watcher.locator(".couriers")).toContainText(/Ben.*Daan.*Lena.*Noor.*Sami/s);
  const ben = watcher.getByRole("button", { name: /^Ben/ });
  await ben.click();
  await expect(ben).toHaveAttribute("aria-pressed", "true");
  // The camera comes down to Ben: his name is near the middle of what the panel leaves free.
  await expect.poll(async () => {
    const box = await watcher.locator(".rider", { hasText: "Ben" }).boundingBox();
    return box ? Math.abs(box.x - 855) + Math.abs(box.y - 400) : 9999;
  }).toBeLessThan(160);
  // The list is new every second, and the keyboard keeps its place in it.
  await ben.focus();
  await watcher.waitForTimeout(3_000);
  await expect(ben).toBeFocused();
});

test("an order that opens after the visitor went on is not shown, and is left", async ({ browser }) => {
  const ada = await person(browser);
  let holding = false;
  let joins = 0;
  let leaves = 0;
  const held: { server: WebSocketRoute; message: string | Buffer }[] = [];
  await ada.routeWebSocket(/\/mqtt$/, (socket) => {
    const server = socket.connectToServer();
    socket.onMessage((message) => {
      if (message.includes("order/") && message.includes("sys/leave")) leaves++;
      if (holding && message.includes("order/") && message.includes("sys/join")) {
        joins++;
        held.push({ server, message });
      } else {
        server.send(message);
      }
    });
  });
  const url = await order(ada, "Canal Curry");
  await ada.goto("/#/city");
  await expect(ada.getByRole("heading", { name: "The whole city" })).toBeVisible();
  const before = leaves;
  holding = true;
  await ada.evaluate((hash) => (location.hash = hash), new URL(url).hash);
  await expect.poll(() => joins).toBeGreaterThan(0);
  await ada.evaluate(() => (location.hash = "#/city"));
  await expect(ada.getByRole("heading", { name: "The whole city" })).toBeVisible();
  holding = false;
  for (const { server, message } of held.splice(0)) server.send(message);
  await expect.poll(() => leaves).toBeGreaterThan(before);
  await expect(ada.getByRole("heading", { name: "The whole city" })).toBeVisible();
  await expect(ada.locator("#wire")).toBeHidden();
});

test("on a phone the order button is in sight and the page is not wider than the screen", async ({ browser }) => {
  const ada = await person(browser, { map: true, width: 390, height: 780 });
  const errors: string[] = [];
  ada.on("pageerror", (error) => errors.push(error.message));
  await ada.goto("/");
  await expect(ada.getByRole("button", { name: /^Order for/ })).toBeInViewport({ ratio: 1 });
  for (const hash of ["#/", "#/ride", "#/kitchen", "#/city"]) {
    await ada.goto(`/${hash}`);
    await expect(ada.locator("#panel h1")).toBeVisible();
    expect(await ada.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);
  }
  expect(errors).toEqual([]);
});
