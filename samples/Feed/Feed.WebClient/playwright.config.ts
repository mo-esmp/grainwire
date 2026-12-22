import { defineConfig } from "@playwright/test";

const port = 5410;

// `npm run e2e` builds the site into ../Feed.Server/wwwroot first, then this starts the feed server and drives it
// with real browsers. The grace period is 3 seconds, so a test can be away long enough to be removed from a feed.
export default defineConfig({
  testDir: "e2e",
  timeout: 90_000,
  expect: { timeout: 15_000 },
  use: { baseURL: `http://127.0.0.1:${port}` },
  webServer: {
    command: `dotnet run --project ../Feed.Server --no-launch-profile -- --urls http://127.0.0.1:${port} --Orleans:SiloPort=11611 --Orleans:GatewayPort=30611 --Feed:GraceSeconds=3`,
    url: `http://127.0.0.1:${port}/`,
    env: { ASPNETCORE_ENVIRONMENT: "Development" },
    reuseExistingServer: false,
    timeout: 240_000,
  },
});
