import { expect, test } from "@playwright/test";
import type { Page } from "@playwright/test";

const pages = ["/", "/features/", "/mqttwire/", "/built-with/", "/is-it-for-you/", "/benchmarks/", "/status/", "/docs/", "/docs/getting-started/", "/docs/agent-skills/", "/docs/rooms/", "/docs/clients/", "/docs/clients/kotlin/", "/docs/mqttwire/", "/docs/mqttwire/mqtt-support/", "/404.html"];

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

  await room.getByText("TypeScript", { exact: true }).click();
  await expect(room.locator('[data-side="typescript"] .now')).toContainText('room.on("said"');
  await expect(running).toBeHidden();
});

test("the code of the room can be read as an app in every language that has a client", async ({ page }) => {
  await openHome(page);
  const room = page.locator("#trial");
  await room.getByRole("button", { name: "Try an empty message" }).click();
  await expect(room.locator(".status")).toContainText("Rejected:");

  const names = ["TypeScript", ".NET", "Dart", "Kotlin", "Swift", "Python", "Go", "Rust"];
  await expect(room.getByRole("radio")).toHaveCount(names.length + 1);
  for (const name of names) {
    await room.getByText(name, { exact: true }).click();
    await expect(room.locator(".source:visible .now")).toContainText(/warn\(/i);
  }

  await room.getByRole("link", { name: "The Rust client in the docs" }).click();
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("The Rust client");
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

async function openChess(page: Page, side: "Ada" | "Ben" | "Both" = "Both") {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto("/built-with/");
  const demo = page.locator("#match");
  await expect(demo.getByRole("button", { name: "New game" })).toBeEnabled();
  await demo.getByRole("radio", { name: side }).check();
  const press = (name: string) => demo.getByRole("button", { name }).click();
  /** The middle of a square of a player's board, in the window. */
  const at = async (player: "ada" | "ben", square: string) => {
    const box = (await demo.locator(`.${player} .board`).boundingBox())!;
    const file = square.charCodeAt(0) - 97;
    const rank = Number(square[1]) - 1;
    const [x, y] = player === "ada" ? [file, 7 - rank] : [7 - file, rank];
    return { x: box.x + ((x + 0.5) * box.width) / 8, y: box.y + ((y + 0.5) * box.height) / 8 };
  };
  const click = async (player: "ada" | "ben", ...squares: string[]) => {
    for (const square of squares) {
      const { x, y } = await at(player, square);
      await page.mouse.click(x, y);
    }
  };
  const drag = async (player: "ada" | "ben", from: string, to: string) => {
    await demo.locator(".stage").scrollIntoViewIfNeeded();
    const a = await at(player, from);
    const z = await at(player, to);
    await page.mouse.move(a.x, a.y);
    await page.mouse.down();
    await page.mouse.move((a.x + z.x) / 2, (a.y + z.y) / 2, { steps: 4 });
    await page.mouse.move(z.x, z.y, { steps: 4 });
    await page.mouse.up();
  };
  await demo.locator(".stage").evaluate((stage) => stage.scrollIntoView({ block: "start" }));
  return { demo, press, click, drag, told: demo.locator(".told"), events: demo.locator(".event"), bad: demo.locator(".bad"), state: (name: string) => demo.locator(`.${name} p span`) };
}

test("the board shows how the last piece came, and yellow is only for the piece the visitor picks", async ({ page }) => {
  const { demo, click, told, state } = await openChess(page, "Ada");
  await expect(state("ada")).toHaveText("your move");
  await expect(demo.locator(".picked")).toHaveCount(0);
  // From the middle of g4 to the middle of f3, and the other way around on Ben's board.
  await expect(demo.locator(".ada .trail path")).toHaveAttribute("d", "M6.5 4.5L5.5 5.5");
  await expect(demo.locator(".ben .trail path")).toHaveAttribute("d", "M1.5 3.5L2.5 2.5");
  await click("ada", "g2");
  await expect(demo.locator(".picked")).toHaveCount(1);
  await click("ada", "f3");
  await expect(told).toContainText(/^Ben played .+: event 10, and both players have it\. Your move, Ada\.$/);
  await expect(demo.locator(".picked")).toHaveCount(0);
});

test("a player who was cut off gets the game back with one snapshot", async ({ page }) => {
  const { press, drag, told, events, state } = await openChess(page);
  await press("Cut Ben’s connection");
  await expect(told).toContainText("Ben is reconnecting, and keeps his seat");
  await drag("ada", "d1", "f3");
  await expect(told).toContainText("Ada has Qxf3. Ben is offline");
  await expect(state("ben")).toHaveText("1 behind");
  await expect(events.last().locator(".has")).toHaveCount(1);
  await press("Reconnect Ben");
  await expect(told).toContainText("One snapshot of the game brought his board up to date");
  await expect(state("ben")).toHaveText("your move");
  await expect(events.last().locator(".has")).toHaveCount(2);
});

test("the chess room refuses an illegal move, and plays a legal one that is clicked", async ({ page }) => {
  const { demo, press, click, told, events, bad } = await openChess(page);
  await press("Try an illegal move");
  await expect(told).toContainText("“That move is not legal.” Nothing changed");
  await expect(bad).toContainText("rejected");
  await expect(events.last()).toContainText("Bxf3");

  await click("ada", "g2");
  await expect(told).toContainText("Ada picks g2");
  await expect(demo.locator(".goal")).toHaveCount(3);
  await click("ada", "f3");
  await expect(told).toContainText("Both players have event 9, gxf3");
  await expect(bad).toHaveCount(0);
  await press("New game");
  await expect(events).toHaveCount(0);
  await expect(demo.locator(".ada .board svg")).toHaveCount(32);
});

test("a visitor plays Ada by dragging, and the page answers for Ben", async ({ page }) => {
  const { press, click, drag, told, events, state } = await openChess(page, "Ada");
  await press("New game");
  await drag("ada", "e2", "e4");
  await expect(events).toHaveCount(2);
  await expect(events.first()).toContainText("e4");
  await expect(state("ada")).toHaveText("your move");

  await click("ben", "a7");
  await expect(told).toContainText("The page plays Ben");
  await drag("ada", "f1", "f5");
  await expect(told).toContainText("“That move is not legal.”");
  await expect(events).toHaveCount(2);

  // The bishop is back on its square, so it can still go from there.
  await drag("ada", "f1", "e2");
  await expect(events).toHaveCount(4);
});

test("a visitor who plays Ben gets a move from Ada first, and she plays on alone only until it is his turn", async ({ page }) => {
  const { press, events, state } = await openChess(page, "Ben");
  await expect(events.last()).toContainText("9");
  await expect(state("ben")).toHaveText("your move");
  await press("Cut Ben’s connection");
  await expect(state("ben")).toHaveText("offline");
  await expect(events.last()).toContainText("9");
  await press("Reconnect Ben");
  await expect(state("ben")).toHaveText("your move");
});

test("both sides play to checkmate, and a pawn becomes the piece the visitor chooses", async ({ page }) => {
  const { demo, press, click, drag, told, state } = await openChess(page);
  await press("New game");
  const play = async (player: "ada" | "ben", from: string, to: string) => {
    await click(player, from, to);
    await expect(state(player)).not.toHaveText("your move");
  };
  for (const [from, to] of [["a2", "a4"], ["b7", "b5"], ["a4", "b5"], ["a7", "a6"], ["b5", "a6"], ["b8", "c6"], ["a6", "a7"], ["f7", "f6"]] as const) {
    await play((await state("ada").textContent()) === "your move" ? "ada" : "ben", from, to);
  }
  await drag("ada", "a7", "b8");
  await expect(told).toContainText("not legal");
  await click("ada", "a7", "a8");
  await expect(told).toContainText("not legal");
  await click("ada", "e2", "e3");
  await expect(state("ben")).toHaveText("your move");
  await click("ben", "a8", "b8");
  await expect(state("ada")).toHaveText("your move");
  await click("ada", "a7", "b8");
  await demo.getByRole("button", { name: "Rook" }).click();
  await expect(told).toContainText("axb8=R");
  await play("ben", "g7", "g5");
  await play("ada", "d1", "h5");
  await expect(told).toContainText("Checkmate, Ada wins.");
  await expect(state("ben")).toHaveText("checkmate");
  await expect(demo.getByRole("button", { name: "Play a move for me" })).toBeDisabled();
});

test("the chess boards can be played with the keyboard", async ({ page }) => {
  const { demo, press, told, events } = await openChess(page);
  await press("New game");
  await demo.locator(".ada .board").focus();
  for (const key of ["Enter", "ArrowUp", "ArrowUp", "Enter"]) await page.keyboard.press(key);
  await expect(told).toContainText("Both players have event 1, e4");
  await expect(events).toHaveCount(1);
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

test("a message that is cut off arrives never, twice or once, as its level of delivery says", async ({ page }) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto("/mqttwire/");
  const demo = page.locator("#levels");
  const packets = demo.locator("li");
  const arrived = demo.locator("li b");
  const send = async (level: string) => {
    await demo.getByText(level).click();
    await demo.getByRole("button", { name: "Send a message" }).click();
  };

  await send("At most once");
  await expect(demo.locator(".outcome")).toContainText("It is lost");
  await expect(arrived).toHaveCount(0);
  await send("At least once");
  await expect(demo.locator(".outcome")).toContainText("It arrived twice.");
  await expect(arrived).toHaveCount(2);
  await send("Exactly once");
  await expect(demo.locator(".outcome")).toContainText("It arrived once.");
  await expect(arrived).toHaveCount(1);

  await demo.getByRole("checkbox").uncheck();
  await expect(packets).toHaveCount(0);
  await send("Exactly once");
  await expect(packets).toHaveText(["PUBLISHArrived", "PUBREC", "PUBREL", "PUBCOMP"]);
});

test("the docs of MqttWire have a menu of their own, one step from the docs of GrainWire", async ({ page }) => {
  await page.goto("/docs/metrics/");
  const menu = page.getByRole("navigation", { name: "Main" });
  const products = page.getByRole("navigation", { name: "Docs of" });
  await expect(products.locator("[aria-current]")).toHaveText("GrainWire");
  await expect(menu.getByRole("link", { name: "Room contracts" })).toBeVisible();

  await products.getByRole("link", { name: "MqttWire" }).click();
  await expect(page).toHaveURL(/\/docs\/mqttwire\/$/);
  await expect(page.locator("main")).toContainText("These pages describe MqttWire 0.1.0-preview.");
  await expect(menu.getByRole("link", { name: "Room contracts" })).toHaveCount(0);
  await menu.getByRole("link", { name: "Metrics" }).click();
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("MqttWire metrics");
  await expect(products.locator("[aria-current]")).toHaveText("MqttWire");

  // The pages of one product follow each other, and the last one does not lead into the other product.
  await page.goto("/docs/changelog/");
  await expect(page.locator("a[rel=prev]")).toHaveCount(1);
  await expect(page.locator("a[rel=next]")).toHaveCount(0);
  await page.goto("/docs/mqttwire/");
  await expect(page.locator("a[rel=prev]")).toHaveCount(0);
  await expect(page.locator("a[rel=next]")).toHaveAttribute("href", "/docs/mqttwire/getting-started/");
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
