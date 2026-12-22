import { rmSync } from "node:fs";
import { join } from "node:path";
import { defineConfig } from "@playwright/test";
import type { Site } from "./e2e/sites";
import { chat, chess } from "./e2e/sites";

const samples = "../../samples";
// The projects are built for net10.0 and net11.0, and "dotnet run" has to be told which to run.
const framework = process.env.GRAINWIRE_TEST_FRAMEWORK ?? "net11.0";

// `npm run e2e` builds the four projects first, one after another, so the servers below only have to start. Nothing
// here then depends on how four builds that share GrainWire's libraries get on when they run side by side.
function run(project: string, url: string, settings: string = ""): string {
  return `dotnet run -f ${framework} --project ${samples}/${project} --no-build --no-launch-profile -- --urls ${url} ${settings}`;
}

function orleans(site: Site): string {
  return `--Orleans:SiloPort=${site.siloPort} --Orleans:GatewayPort=${site.gatewayPort}`;
}

const development = { ASPNETCORE_ENVIRONMENT: "Development" };
const startTimeout = 120_000;

// The chat server's database is a file next to this one: SQLite drops an in-memory database when its last connection
// closes, and the server opens one for each request. It is removed before the server starts, so that every run starts
// empty. A worker process loads this file too, while the server has the database open, and must leave it alone.
const chatDatabase = join(import.meta.dirname, "chat-e2e.db");
if (process.env.TEST_WORKER_INDEX === undefined) {
  for (const suffix of ["", "-shm", "-wal"]) {
    rmSync(chatDatabase + suffix, { force: true });
  }
}

// The chess and chat servers, and the development server that hands each Blazor WebAssembly client to the browser.
export default defineConfig({
  testDir: "e2e",
  timeout: 120_000,
  expect: { timeout: 20_000 },
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  reporter: process.env.CI ? [["list"], ["github"]] : "list",
  // CI keeps the trace of a failed test and uploads it; nobody can look at the pages there.
  use: { trace: process.env.CI ? "retain-on-failure" : "off" },
  webServer: [
    {
      // The page is not at this address unless the TypeScript client was built into wwwroot; the GrainWire endpoint
      // always answers, and refuses a request that is not a WebSocket.
      command: run("Chess/Chess.Server", chess.server, orleans(chess)),
      url: `${chess.server}/mqtt`,
      env: development,
      reuseExistingServer: false,
      timeout: startTimeout,
    },
    {
      command: run("Chess/Chess.BlazorClient", chess.client),
      url: `${chess.client}/`,
      env: development,
      reuseExistingServer: false,
      timeout: startTimeout,
    },
    {
      // The API answers 401 to a request without a token, which is enough to know the server is up. The settings
      // with a path or an address in them go in through the environment, where they need no quoting.
      command: run("Chat/Chat.Server", chat.server, orleans(chat)),
      url: `${chat.server}/api/chats`,
      env: {
        ...development,
        Chat__Database: `Data Source=${chatDatabase}`,
        Chat__ClientOrigins__0: chat.client,
      },
      reuseExistingServer: false,
      timeout: startTimeout,
    },
    {
      command: run("Chat/Chat.BlazorClient", chat.client),
      url: `${chat.client}/`,
      env: development,
      reuseExistingServer: false,
      timeout: startTimeout,
    },
  ],
});
