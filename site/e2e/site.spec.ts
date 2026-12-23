import { expect, test } from "@playwright/test";
import type { Page } from "@playwright/test";

const pages = ["/", "/features/", "/mqttwire/", "/built-with/", "/is-it-for-you/", "/benchmarks/", "/status/", "/docs/", "/docs/getting-started/", "/docs/rooms/", "/404.html"];

async function openHome(page: Page): Promise<void> {
  // Without motion a change is there at once, and a browser without a graphics card is slow to draw it.
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto("/#test");
  await expect(page.locator("body")).toHaveClass(/ready/);
}

test("a move goes to the grain, and only then to everyone in the room", async ({ page }) => {
  await openHome(page);
  await page.locator("#room").scrollIntoViewIfNeeded();
  const button = page.locator("#send");
  const said = page.locator("#say-room");
  await button.click();
  await expect(said).toContainText("goes to the room’s grain as a command");
  await expect(button).toBeDisabled();
  await expect(said).toContainText("commits it");
  await expect(said).toContainText("Everyone in the room has event 42");
  await expect(button).toBeEnabled();
});

test("the rooms of a struck server carry on from the others, and return", async ({ page }) => {
  await openHome(page);
  await page.locator("#servers").scrollIntoViewIfNeeded();
  const servers = page.locator(".pin.server");
  await page.locator("#strike").click();
  await expect(page.locator("#say-servers")).toContainText("Server 2 is gone");
  await expect(page.locator("#say-servers")).toContainText("Its rooms carry on from the other silos");
  await expect(servers).toHaveText(["server 1: 4 rooms", "server 2: down", "server 3: 3 rooms", "server 4: 3 rooms"]);

  await page.locator("#strike").click();
  await expect(servers).toHaveText(["server 1: 2 rooms", "server 2: 3 rooms", "server 3: 2 rooms", "server 4: 3 rooms"]);
});

test("a struck server is back when the visitor scrolls on", async ({ page }) => {
  await openHome(page);
  await page.locator("#servers").scrollIntoViewIfNeeded();
  await page.locator("#strike").click();
  await expect(page.locator("#strike")).toHaveText("Bring it back");
  await page.locator("#start").scrollIntoViewIfNeeded();
  await expect(page.locator("#strike")).toHaveText("Strike a silo");
});

test("a server can be struck by clicking its silo", async ({ page }) => {
  await openHome(page);
  await page.locator("#servers").evaluate((section) => section.scrollIntoView({ block: "center" }));
  await expect.poll(() => page.evaluate(() => window.scene.stage.at)).toBe(2);
  const silo = await page.evaluate(() => {
    const { stage, field } = window.scene;
    const point = field.silos[1]!.root.position.clone();
    point.setY(point.y + 6).project(stage.camera);
    return { x: ((point.x + 1) / 2) * innerWidth, y: ((1 - point.y) / 2) * innerHeight };
  });
  await page.mouse.click(silo.x, silo.y);
  await expect(page.locator("#strike")).toHaveText("Bring it back");
});

test("a message runs through the code of the room, line by line", async ({ page }) => {
  await openHome(page);
  const room = page.locator("#trial");
  const status = room.locator(".status");
  const running = room.locator('[data-side="server"] .now');
  await room.getByRole("textbox").fill("Good evening");
  await room.getByRole("button", { name: "Send" }).click();
  await expect(running).toContainText('[OnMessage("say")]');
  await expect(running).toContainText("IsNullOrWhiteSpace");
  await expect(running).toContainText('Broadcast("said"');
  await expect(status).toHaveText("All 3 members have “Good evening”.");

  await room.getByText("chat.ts").click();
  await expect(room.locator('[data-side="browser"] .now')).toContainText('room.on("said"');
  await expect(running).toBeHidden();
});

test("the room refuses an empty message, and can be reset", async ({ page }) => {
  await openHome(page);
  const room = page.locator("#trial");
  await room.getByRole("button", { name: "Try an empty message" }).click();
  await expect(room.locator(".status")).toContainText("Rejected: “Say something first.”");
  await expect(room.locator('[data-side="server"] .now')).toContainText("Reject(");
  await room.getByRole("button", { name: "Reset" }).click();
  await expect(room.getByRole("textbox")).toHaveValue("Hello, room!");
  await expect(room.locator(".now")).toHaveCount(0);
});

async function openChess(page: Page) {
  // Without motion the demo waits for the visitor, and does not play a move by itself.
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto("/built-with/");
  const demo = page.locator("#match");
  await expect(demo.getByRole("button", { name: "Play the next move" })).toBeEnabled();
  const press = (name: string) => demo.getByRole("button", { name }).click();
  return { demo, press, told: demo.locator(".told"), events: demo.locator(".event"), ben: demo.locator(".ben p span") };
}

test("a player who was cut off gets the game back with one snapshot", async ({ page }) => {
  const { press, told, events, ben } = await openChess(page);
  await press("Cut Ben’s connection");
  await expect(told).toContainText("Ben is reconnecting, and keeps his seat");
  await press("Play the next move");
  await expect(told).toContainText("Ada has Qxf3. Ben is offline");
  await expect(ben).toHaveText("1 behind");
  await expect(events.last().locator(".has")).toHaveCount(1);
  await press("Reconnect Ben");
  await expect(told).toContainText("One snapshot of the game brought his board up to date");
  await expect(ben).toHaveText("to move");
  await expect(events.last().locator(".has")).toHaveCount(2);
});

test("the chess room refuses an illegal move, and plays a legal one that is clicked", async ({ page }) => {
  const { demo, press, told, events } = await openChess(page);
  await press("Try an illegal move");
  await expect(told).toContainText("“That move is not legal.” Nothing changed");
  await expect(demo.locator(".bad")).toContainText("rejected");
  await expect(events.last()).toContainText("Bxf3");

  const board = demo.locator(".ada .board");
  const box = (await board.boundingBox())!;
  const click = (file: number, rank: number) => board.click({ position: { x: ((file + 0.5) * box.width) / 8, y: ((8.5 - rank) * box.height) / 8 } });
  await click(6, 2);
  await expect(told).toContainText("Ada picks g2");
  await expect(demo.locator(".goal")).toHaveCount(3);
  await click(5, 3);
  await expect(told).toContainText("Both players have event 9, gxf3");
  await expect(demo.locator(".bad")).toHaveCount(0);
  await press("Start again");
  await expect(events.last()).toContainText("Bxf3");
});

test("a server is down while the visitor reads what happens then", async ({ page }) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto("/features/#test");
  await expect(page.locator("body")).toHaveClass(/ready/);
  const stopped = () => page.evaluate(() => window.scene.field.stopped);
  await page.locator("#trouble").evaluate((section) => section.scrollIntoView({ block: "center" }));
  await expect.poll(stopped).toBe(true);
  await page.evaluate(() => scrollTo(0, 0));
  await expect.poll(stopped).toBe(false);
});

test("the pages work when the scene cannot start", async ({ page }) => {
  await page.addInitScript(() => {
    HTMLCanvasElement.prototype.getContext = () => null;
  });
  await page.goto("/");
  await expect(page.locator("body")).toHaveClass(/no-scene/);
  await expect(page.locator("#send")).toBeHidden();
  await expect(page.locator(".scene img")).toBeVisible();
  await expect(page.getByRole("heading", { name: "A grain is one C# class" })).toBeVisible();
  await page.locator("#trial").getByRole("button", { name: "Send" }).click();
  await expect(page.locator("#trial .status")).toContainText("All 3 members have");
});

test("the menu opens on a phone", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 780 });
  await page.goto("/features/");
  const link = page.getByRole("navigation", { name: "Main" }).getByRole("link", { name: "Built with it" });
  await expect(link).toBeHidden();
  await page.getByRole("button", { name: "Menu" }).click();
  await link.click();
  await expect(page).toHaveURL(/built-with/);
});

test("the docs can be searched", async ({ page }) => {
  await page.goto("/docs/");
  await page.getByRole("button", { name: "Search" }).click();
  await page.getByRole("searchbox").or(page.locator("dialog input")).first().fill("sticky sessions");
  await expect(page.locator("dialog").getByRole("link", { name: "Hosting" }).first()).toBeVisible();
});

for (const width of [360, 760, 1280]) {
  test(`no page is wider than a screen of ${width} pixels, and none reports an error`, async ({ page }) => {
    const errors: string[] = [];
    page.on("pageerror", (error) => errors.push(error.message));
    page.on("console", (message) => {
      if (message.type() === "error") errors.push(`${page.url()}: ${message.text()}`);
    });
    await page.setViewportSize({ width, height: 800 });
    for (const path of pages) {
      await page.goto(path);
      expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth), path).toBeLessThanOrEqual(0);
    }
    expect(errors).toEqual([]);
  });
}
