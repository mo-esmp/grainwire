import { expect, test } from "@playwright/test";
import type { Page } from "@playwright/test";
import type { Chess, Square } from "chess.js";
import type { Scene } from "../src/demo/scene";

declare global {
  interface Window {
    demo: { scene: Scene; game: Chess };
  }
}

const pages = ["/", "/features/", "/mqttwire/", "/built-with/", "/is-it-for-you/", "/benchmarks/", "/status/", "/docs/", "/docs/getting-started/", "/docs/rooms/", "/404.html"];

async function openDemo(page: Page): Promise<void> {
  // Without motion a move takes no time, and a browser without a graphics card is slow to draw it.
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto("/#test");
  await expect(page.locator("#stage")).toHaveClass(/ready/);
}

async function click(page: Page, board: "ada" | "ben", square: Square): Promise<void> {
  const { x, y } = await page.evaluate(([name, target]) => window.demo.scene.where(window.demo.scene[name], target), [board, square] as const);
  await page.mouse.click(x, y);
}

const position = (page: Page, board: "ada" | "ben") => page.evaluate((name) => window.demo.scene[name].fen, board);

test("a player who drops misses a move, and catches up when they come back", async ({ page }) => {
  await openDemo(page);
  await page.getByRole("button", { name: "Cut Ben’s connection" }).click();
  await expect(page.locator("#say")).toContainText("Ada is told Ben is reconnecting.");
  await expect(page.locator("#tag-b")).toHaveText("Ben offline");

  await page.getByRole("button", { name: "Play the next move" }).click();
  await expect(page.locator("#say")).toHaveText("Committed. Ada sees Qxf3. Ben’s board is now out of date.");
  expect(await position(page, "ada")).not.toBe(await position(page, "ben"));
  await expect(page.getByRole("button", { name: "Play the next move" })).toBeDisabled();

  await page.getByRole("button", { name: "Reconnect Ben" }).click();
  await expect(page.locator("#say")).toContainText("his board caught up");
  expect(await position(page, "ada")).toBe(await position(page, "ben"));
});

test("the room refuses an illegal move and a move out of turn, and neither changes a board", async ({ page }) => {
  await openDemo(page);
  const before = await position(page, "ada");
  await page.getByRole("button", { name: "Try an illegal move" }).click();
  await expect(page.locator("#say")).toContainText("That move is not legal");

  await click(page, "ben", "a7");
  await click(page, "ben", "a6");
  await expect(page.locator("#say")).toContainText("It’s not your turn");
  expect(await position(page, "ada")).toBe(before);
  expect(await position(page, "ben")).toBe(before);
});

test("a piece is moved by clicking it and a square, and the scripted game ends in checkmate", async ({ page }) => {
  await openDemo(page);
  await click(page, "ada", "d1");
  await click(page, "ada", "f3");
  await expect(page.locator("#say")).toContainText("event 9: Qxf3");

  const play = page.getByRole("button", { name: "Play the next move" });
  for (let moves = 9; moves < 33; moves++) {
    await play.click();
    await expect.poll(() => page.evaluate(() => window.demo.game.history().length)).toBe(moves + 1);
    if (moves < 32) await expect(play).toBeEnabled();
  }
  await expect(page.locator("#say")).toContainText("Checkmate.");
  await expect(play).toBeDisabled();
  expect(await position(page, "ada")).toBe(await position(page, "ben"));
});

test("the page works when the demo cannot start", async ({ page }) => {
  await page.addInitScript(() => {
    HTMLCanvasElement.prototype.getContext = () => null;
  });
  await page.goto("/");
  await expect(page.locator("#wait")).toContainText("couldn’t start");
  await expect(page.getByRole("heading", { name: "The room is one class" })).toBeVisible();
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
