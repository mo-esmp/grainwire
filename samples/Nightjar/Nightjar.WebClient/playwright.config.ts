import { defineConfig } from "@playwright/test";

const port = 5510;
// The projects are built for net10.0 and net11.0, and "dotnet run" has to be told which to run.
const framework = process.env.GRAINWIRE_TEST_FRAMEWORK ?? "net11.0";

// `npm run e2e` builds the page into ../Nightjar.Server/wwwroot first, then this starts the server and plays heists with
// two real browsers. One at a time: each draws two 3D views, and a machine without a graphics card draws them slowly.
export default defineConfig({
  testDir: "e2e",
  workers: 1,
  timeout: 180_000,
  expect: { timeout: 30_000 },
  use: { baseURL: `http://127.0.0.1:${port}`, viewport: { width: 640, height: 480 }, actionTimeout: 30_000 },
  webServer: {
    command: `dotnet run -f ${framework} --project ../Nightjar.Server --no-launch-profile -- --urls http://127.0.0.1:${port} --Orleans:SiloPort=11711 --Orleans:GatewayPort=30711`,
    url: `http://127.0.0.1:${port}/`,
    reuseExistingServer: false,
    timeout: 240_000,
  },
});
