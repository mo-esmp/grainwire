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
