import { randomBytes } from "node:crypto";
import { expect, test } from "@playwright/test";
import type { Browser, Page } from "@playwright/test";
import { chat } from "./sites";
import { visitor } from "./visitor";
import type { Visitor } from "./visitor";

// The chat sample's Blazor WebAssembly client: sign-in and history through the Web API, live messages through
// GrainWire.Client.

function user(browser: Browser): Promise<Visitor> {
  return visitor(browser, chat, { Chat: { ServerUrl: chat.server, MqttUrl: chat.mqtt } });
}

async function signUp(page: Page, name: string): Promise<void> {
  await page.goto("/");
  await page.locator("#username").fill(name);
  await page.locator("#password").fill("a-test-password");
  await page.getByRole("button", { name: "Create account" }).click();
  await expect(page.locator("#who")).toHaveText(name);
}

async function send(page: Page, text: string): Promise<void> {
  await page.locator("#message").fill(text);
  await page.getByRole("button", { name: "Send" }).click();
}

test("two users chat both ways, one reloads and one drops, and both get the chat back", async ({ browser }) => {
  // The users are new in every test, so a test does not depend on what another one left in the database.
  const run = randomBytes(4).toString("hex");
  const aliceName = `alice-${run}`;
  const bobName = `bob-${run}`;
  const alice = await user(browser);
  const bob = await user(browser);
  await signUp(alice.page, aliceName);
  await signUp(bob.page, bobName);
  await expect(bob.page.locator(".chat-list .hint")).toHaveText("No chats yet. Search for a user to start one.");

  // Alice finds bob and writes to him.
  await alice.page.getByRole("searchbox", { name: "Search users to chat with…" }).fill(bobName);
  await alice.page.locator(".results").getByRole("button", { name: bobName }).click();
  await expect(alice.page).toHaveURL(/\/c\/[0-9a-f]{32}$/);
  await expect(alice.page.locator("#chat-title")).toHaveText(bobName);
  await send(alice.page, "Hello bob");
  await expect(alice.page.locator(".message.mine .text")).toHaveText(["Hello bob"]);

  // Bob has no chat open, so the news reaches him on his user channel: the chat appears with one unread message.
  const row = bob.page.locator(".chat-row");
  await expect(row.locator(".title")).toHaveText(aliceName);
  await expect(row.locator(".badge")).toHaveText("1");
  await expect(row.locator(".last")).toHaveText(`${aliceName}: Hello bob`);

  // He opens it, which marks it read, and answers. Alice gets the answer without doing anything.
  await row.click();
  await expect(bob.page.locator("#chat-title")).toHaveText(aliceName);
  await expect(bob.page.locator(".message .text")).toHaveText(["Hello bob"]);
  await expect(row.locator(".badge")).toHaveCount(0);
  await send(bob.page, "Hello alice");
  await expect(alice.page.locator(".message .text")).toHaveText(["Hello bob", "Hello alice"]);
  await expect(alice.page.locator(".message.mine")).toHaveCount(1);

  // Bob reloads. The page starts again from nothing: he is still signed in, and the chat comes back with its history.
  await bob.page.reload();
  await expect(bob.page.locator("#who")).toHaveText(bobName);
  await expect(bob.page.locator("#chat-title")).toHaveText(aliceName);
  await expect(bob.page.locator(".message .text")).toHaveText(["Hello bob", "Hello alice"]);
  await expect(row.locator(".badge")).toHaveCount(0);

  // The reloaded page is in the room again: a message arrives live, and one sent from it arrives too.
  await send(alice.page, "Still there?");
  await expect(bob.page.locator(".message .text")).toHaveText(["Hello bob", "Hello alice", "Still there?"]);
  await send(bob.page, "Yes");
  await expect(alice.page.locator(".message .text")).toHaveText(["Hello bob", "Hello alice", "Still there?", "Yes"]);

  // Alice's connection drops, and bob writes while she is away.
  await alice.goOffline();
  await expect(alice.page.locator("#banner")).toHaveText("Connection lost. Reconnecting…");
  await send(bob.page, "Are you gone?");
  await expect(bob.page.locator(".message.mine .text")).toHaveText(["Hello alice", "Yes", "Are you gone?"]);

  // She comes back and has what she missed, with nobody having to reload.
  alice.goOnline();
  await expect(alice.page.locator("#banner")).toHaveCount(0);
  await expect(alice.page.locator(".message .text")).toHaveText(
    ["Hello bob", "Hello alice", "Still there?", "Yes", "Are you gone?"]);
  await send(alice.page, "Back again");
  await expect(bob.page.locator(".message .text")).toHaveText(
    ["Hello bob", "Hello alice", "Still there?", "Yes", "Are you gone?", "Back again"]);
});

test("the open chat shows who has it open now, and what came while a person was away", async ({ browser }) => {
  const run = randomBytes(4).toString("hex");
  const aliceName = `alice-${run}`;
  const bobName = `bob-${run}`;
  const alice = await user(browser);
  const bob = await user(browser);
  await signUp(alice.page, aliceName);
  await signUp(bob.page, bobName);
  await alice.page.getByRole("searchbox", { name: "Search users to chat with…" }).fill(bobName);
  await alice.page.locator(".results").getByRole("button", { name: bobName }).click();

  // Bob is a member of the chat from the start, but not in its room until he opens it.
  const seat = alice.page.locator(`[data-seat="${bobName}"]`);
  await expect(alice.page.locator(`[data-seat="${aliceName}"]`)).toHaveClass("here");
  await expect(seat).toHaveClass("out");
  await expect(alice.page.locator("#members")).toHaveText("Not here now. Messages wait in their list.");
  await send(alice.page, "Hello bob");

  // He opens it once the message waits there, and finds where he left off.
  await expect(bob.page.locator(".chat-row .badge")).toHaveText("1");
  await bob.page.locator(".chat-row").click();
  await expect(bob.page.locator("#missed + .message .text")).toHaveText("Hello bob");
  await expect(seat).toHaveClass("here");
  await expect(alice.page.locator("#members")).toHaveText("Has this chat open now");
  await send(bob.page, "Hello alice");
  await expect(bob.page.locator("#missed")).toHaveCount(0);
  await expect(alice.page.locator(".message .text")).toHaveText(["Hello bob", "Hello alice"]);
  await expect(alice.page.locator("#missed")).toHaveCount(0);

  // Alice's connection drops. A message she writes now is not sent, and she has its text back.
  await alice.goOffline();
  await expect(alice.page.locator("#banner")).toBeVisible();
  await expect(alice.page.locator("#members")).toHaveText("Waiting for the connection");
  await send(alice.page, "Can you hear me?");
  await expect(alice.page.locator("#notice")).toHaveText("You are offline. Reconnecting…");
  await expect(alice.page.locator("#message")).toHaveValue("Can you hear me?");
  await expect(alice.page.locator(".sending")).toHaveCount(0);
  await send(bob.page, "Alice?");
  await send(bob.page, "Are you gone?");
  await expect(bob.page.locator(".message.mine")).toHaveCount(3);

  // She comes back: what she missed is marked, and her own text is still there to send.
  alice.goOnline();
  await expect(alice.page.locator(".message .text")).toHaveText(["Hello bob", "Hello alice", "Alice?", "Are you gone?"]);
  await expect(alice.page.locator("#missed + .message .text")).toHaveText("Alice?");
  await expect(alice.page.locator("#banner")).toHaveCount(0);
  await alice.page.getByRole("button", { name: "Send" }).click();
  await expect(bob.page.locator(".message .text").last()).toHaveText("Can you hear me?");
  await expect(alice.page.locator("#missed")).toHaveCount(0);

  // Bob goes back to his list: he is still a member, and no longer here.
  await bob.page.goto("/");
  await expect(bob.page.locator(".chat-row")).toHaveCount(1);
  await expect(seat).not.toHaveClass("here");
});

test("a phone shows the list or the chat, and the members are a list where nothing can be drawn", async ({ browser }) => {
  const run = randomBytes(4).toString("hex");
  const aliceName = `alice-${run}`;
  const bobName = `bob-${run}`;
  const alice = await user(browser);
  const bob = await user(browser);
  await signUp(bob.page, bobName);
  await alice.context.addInitScript(() => {
    HTMLCanvasElement.prototype.getContext = () => null;
  });
  await alice.page.setViewportSize({ width: 390, height: 844 });
  await signUp(alice.page, aliceName);
  await alice.page.getByRole("button", { name: "+ New group" }).click();
  await alice.page.locator("#group-title").fill("Friday game night");
  await alice.page.getByRole("searchbox", { name: "Add people…" }).fill(bobName);
  await alice.page.locator(".dialog .results").getByRole("button", { name: bobName }).click();
  await alice.page.getByRole("button", { name: "Create", exact: true }).click();

  await expect(alice.page.locator("#chat-title")).toHaveText("# Friday game night");
  await expect(alice.page.locator("#members")).toHaveText("1 of 2 members here now");
  await expect(alice.page.locator(".sidebar")).toBeHidden();
  const seats = alice.page.locator("#seats");
  await expect(seats.getByText("You")).toBeInViewport();
  await expect(seats.getByText(bobName)).toBeInViewport();
  await send(alice.page, "Eight o'clock at mine?");
  await expect(alice.page.locator(".message.mine .text")).toHaveText("Eight o'clock at mine?");
  expect(await alice.page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);

  await alice.page.getByRole("link", { name: "Back to your chats" }).click();
  await expect(alice.page.locator(".chat-row .last")).toHaveText("You: Eight o'clock at mine?");
  await expect(alice.page.locator("#message")).toHaveCount(0);

  // Bob's browser can draw: the names are over the lights, each in a place of its own.
  await bob.page.locator(".chat-row").click();
  await expect(bob.page.locator("html")).toHaveClass("lit");
  await expect.poll(async () => {
    const places = await bob.page.locator("#seats li").evaluateAll((all) => all.map((seat) => (seat as HTMLElement).style.transform));
    return places.length === 2 && places.every((place) => /^translate\(\d/.test(place)) && places[0] !== places[1];
  }).toBe(true);
});

test("the dashboard lists the open chat and the users' channels, and shows the chat's members", async ({ browser }) => {
  const run = randomBytes(4).toString("hex");
  const aliceName = `alice-${run}`;
  const bobName = `bob-${run}`;
  const alice = await user(browser);
  const bob = await user(browser);
  await signUp(alice.page, aliceName);
  await signUp(bob.page, bobName);

  // Alice opens a chat with bob, which starts its room; bob has only his user channel open.
  await alice.page.getByRole("searchbox", { name: "Search users to chat with…" }).fill(bobName);
  await alice.page.locator(".results").getByRole("button", { name: bobName }).click();
  await expect(alice.page).toHaveURL(/\/c\/[0-9a-f]{32}$/);
  const chatId = /\/c\/([0-9a-f]{32})$/.exec(alice.page.url())![1]!;
  await send(alice.page, "Hello bob");

  // The server maps the dashboard in Development, with no sign-in: an operator needs no token to open it.
  const operator = await (await browser.newContext()).newPage();
  await operator.goto(`${chat.server}/grainwire/#/rooms?search=${run}`);
  const rooms = operator.locator("#rooms-list");
  // Each signed-in user's channel is a room of the framework's own, $user/<username>, with no state.
  await expect(rooms.getByRole("link", { name: `$user/${aliceName}`, exact: true })).toBeVisible();
  await rooms.getByRole("link", { name: `$user/${bobName}`, exact: true }).click();
  await expect(operator.locator("#members")).toContainText(bobName);
  await expect(operator.locator("#look")).toContainText("shows no state");
  await expect(operator.locator("#state")).toHaveCount(0);

  // The chat's id has nothing of the run in it, so it is found by its own.
  await operator.goto(`${chat.server}/grainwire/#/rooms?type=chat&search=${chatId}`);
  await operator.locator("#rooms-list").getByRole("link", { name: `chat/${chatId}`, exact: true }).click();

  // The state is what the room loaded from the database, both members; only alice has the chat open.
  await expect(operator.locator("#state")).toContainText('"kind": "direct"');
  await expect(operator.locator("#state")).toContainText(aliceName);
  await expect(operator.locator("#state")).toContainText(bobName);
  await expect(operator.locator("#members")).toContainText(aliceName);
  await expect(operator.locator("#members")).not.toContainText(bobName);
  await operator.context().close();
});
