import { expect, test } from "@playwright/test";
import type { Browser, Page } from "@playwright/test";
import { chess } from "./sites";
import { visitor } from "./visitor";
import type { Visitor } from "./visitor";

// The chess sample's Blazor WebAssembly client, which plays through GrainWire.Client. The TypeScript client has the
// same test in samples/Chess/Chess.WebClient/e2e; the two pages use the same ids and texts.

function player(browser: Browser, name: string): Promise<Visitor> {
  return visitor(browser, chess, { Chess: { ServerUrl: chess.mqtt } }, { "chess.name": name });
}

async function move(page: Page, from: string, to: string): Promise<void> {
  await page.locator(`[data-square="${from}"]`).click();
  await page.locator(`[data-square="${to}"]`).click();
}

test("two players play a game, one reloads and one drops, and both get the game back", async ({ browser }) => {
  const alice = await player(browser, "alice");
  const bob = await player(browser, "bob");

  // Alice creates a game and gets a link without the "create" part.
  await alice.page.goto("/");
  await alice.page.getByRole("button", { name: "Create a game" }).click();
  await expect(alice.page.locator("#status")).toHaveText("Waiting for an opponent. Send them the invite link.");
  await expect(alice.page).toHaveURL(/\/g\/[0-9a-f]{32}$/);
  await expect(alice.page.locator("#role")).toHaveText("You play white");

  // Bob opens the link and takes black. Alice's page shows it without a reload.
  await bob.page.goto(alice.page.url());
  await expect(bob.page.locator("#role")).toHaveText("You play black");
  await expect(alice.page.locator("#status")).toHaveText("Your move.");
  await expect(bob.page.locator("#status")).toHaveText("alice to move.");
  await expect(alice.page.locator('[data-seat="black"] .who')).toHaveText("bob");
  await expect(alice.page.locator('[data-seat="black"] .presence')).toHaveText("online");

  // Black sits at the bottom of bob's board.
  await expect(bob.page.locator("#board [data-square]").first()).toHaveAttribute("data-square", "h1");
  await expect(alice.page.locator("#board [data-square]").first()).toHaveAttribute("data-square", "a8");

  // 1. f3 e5
  await move(alice.page, "f2", "f3");
  await expect(bob.page.locator("#status")).toHaveText("Your move.");
  await expect(bob.page.locator('[data-square="f3"] .piece')).toHaveCount(1);
  await move(bob.page, "e7", "e5");
  await expect(alice.page.locator("#status")).toHaveText("Your move.");

  // The server refuses an illegal move, and nothing changes.
  await move(alice.page, "g2", "g6");
  await expect(alice.page.locator("#notice")).toHaveText("That move is not legal");
  await expect(alice.page.locator('[data-square="g2"] .piece')).toHaveCount(1);

  // Alice reloads. The page starts again from nothing and gets the position, her seat and the moves back.
  await alice.page.reload();
  await expect(alice.page.locator("#role")).toHaveText("You play white");
  await expect(alice.page.locator("#status")).toHaveText("Your move.");
  await expect(alice.page.locator('[data-square="f3"] .piece')).toHaveCount(1);
  await expect(alice.page.locator('[data-square="e5"] .piece')).toHaveCount(1);
  await expect(alice.page.locator('[data-square="e7"] .piece')).toHaveCount(0);
  await expect(alice.page.locator("#moves li")).toHaveCount(1);
  await expect(alice.page.locator("#moves")).toContainText("e5");
  await expect(bob.page.locator('[data-seat="white"] .presence')).toHaveText("online");

  // 2. g4, played from the reloaded page.
  await move(alice.page, "g2", "g4");
  await expect(bob.page.locator("#status")).toHaveText("Your move.");

  // Bob's connection drops. Alice sees "reconnecting"; bob sees that the connection is lost.
  await bob.goOffline();
  await expect(alice.page.locator('[data-seat="black"] .presence')).toHaveText("reconnecting…");
  await expect(bob.page.locator("#banner")).toHaveText("Connection lost. Reconnecting…");
  await expect(bob.page.locator(".table")).toHaveClass(/offline/);

  // He comes back and gets the whole game again, with nobody having to reload.
  bob.goOnline();
  await expect(bob.page.locator("#banner")).toHaveCount(0);
  await expect(bob.page.locator(".table")).not.toHaveClass(/offline/);
  await expect(alice.page.locator('[data-seat="black"] .presence')).toHaveText("online");
  await expect(bob.page.locator("#status")).toHaveText("Your move.");
  await expect(bob.page.locator("#moves li")).toHaveCount(2);

  // 2... Qh4#
  await move(bob.page, "d8", "h4");
  for (const page of [alice.page, bob.page]) {
    await expect(page.locator("#status")).toHaveText("Black wins (checkmate).");
    await expect(page.locator("#moves")).toContainText("Qh4#");
    await expect(page.locator("#resign")).toHaveCount(0);
  }
});

test("a third visitor watches, and a link to a game that does not exist says so", async ({ browser }) => {
  const alice = await player(browser, "alice");
  const bob = await player(browser, "bob");
  const carol = await player(browser, "carol");

  await alice.page.goto("/");
  await alice.page.getByRole("button", { name: "Create a game" }).click();
  await expect(alice.page).toHaveURL(/\/g\/[0-9a-f]{32}$/);
  await bob.page.goto(alice.page.url());
  await expect(bob.page.locator("#role")).toHaveText("You play black");
  await move(alice.page, "e2", "e4");

  await carol.page.goto(alice.page.url());
  await expect(carol.page.locator("#role")).toHaveText("You are watching");
  await expect(carol.page.locator('[data-square="e4"] .piece')).toHaveCount(1);
  await move(bob.page, "c7", "c5");
  await expect(carol.page.locator("#moves li")).toHaveCount(1);
  await expect(carol.page.locator("#moves")).toContainText("c5");

  // Resigning ends the game for everyone: the one who resigned, the opponent and the watcher.
  await bob.page.getByRole("button", { name: "Resign" }).click();
  for (const page of [alice.page, bob.page, carol.page]) {
    await expect(page.locator("#status")).toHaveText("White wins (resignation).");
    await expect(page.locator("#resign")).toHaveCount(0);
  }

  await carol.page.goto("/g/00000000000000000000000000000000");
  await expect(carol.page.locator(".status")).toHaveText("This game does not exist.");
});

test("a piece that is clicked to a square slides there, and one that is dropped is there at once", async ({ browser }) => {
  const alice = await player(browser, "alice");
  const bob = await player(browser, "bob");

  await alice.page.goto("/");
  await alice.page.getByRole("button", { name: "Create a game" }).click();
  await expect(alice.page).toHaveURL(/\/g\/[0-9a-f]{32}$/);
  await bob.page.goto(alice.page.url());

  // 1. e4, with two clicks.
  await expect(alice.page.locator("#status")).toHaveText("Your move.");
  await move(alice.page, "e2", "e4");
  for (const page of [alice.page, bob.page]) {
    await expect(page.locator(".slide")).toHaveCount(1);
    await expect(page.locator('[data-square="e4"] .piece')).toHaveClass(/slide/);
  }

  // 1... d5, dragged.
  await expect(bob.page.locator("#status")).toHaveText("Your move.");
  await bob.page.locator('[data-square="d7"] .piece').dragTo(bob.page.locator('[data-square="d5"]'));
  await expect(alice.page.locator('[data-square="d5"] .piece')).toHaveClass(/slide/);
  await expect(bob.page.locator('[data-square="d5"] .piece')).toHaveCount(1);
  await expect(bob.page.locator(".slide")).toHaveCount(0);

  // 2. exd5 takes the pawn, and leaves one piece on the square.
  await move(alice.page, "e4", "d5");
  await expect(bob.page.locator('[data-square="d5"] .piece')).toHaveClass(/white/);
  await expect(bob.page.locator('[data-square="d5"] .piece')).toHaveCount(1);
  await expect(bob.page.locator('[data-square="d5"] .taken')).toHaveClass(/black/);
});
