import { defineConfig } from "@playwright/test";

const port = 5211;
const rulesPort = 5311;
const python = process.env.PYTHON ?? "python";
// The projects are built for net10.0 and net11.0, and "dotnet run" has to be told which to run.
const framework = process.env.GRAINWIRE_TEST_FRAMEWORK ?? "net11.0";
// Both sides get the same secret, so the games run with signed requests: the room signs every call and
// server.py refuses one whose signature is missing or wrong. A test secret, for this run only.
const secret = "e2e-only-secret-for-the-rules-service-0123456789";

// `npm run e2e:bridge` plays the same games as `npm run e2e`, against Chess.BridgeServer with the rules in Python.
// It needs a Python with python-chess installed (see ../rules-python/README.md); set PYTHON to pick one.
export default defineConfig({
  testDir: "e2e",
  // The bridge server has no dashboard and offers no MessagePack; those tests run against Chess.Server in `npm run e2e`.
  testIgnore: ["dashboard.spec.ts", "messagepack.spec.ts"],
  timeout: 90_000,
  expect: { timeout: 15_000 },
  use: { baseURL: `http://127.0.0.1:${port}` },
  webServer: [
    {
      command: `${python} ../rules-python/server.py --port ${rulesPort}`,
      env: { RULES_SECRET: secret },
      url: `http://127.0.0.1:${rulesPort}/health`,
      reuseExistingServer: false,
      timeout: 30_000,
    },
    {
      command:
        `dotnet run -f ${framework} --project ../Chess.BridgeServer --no-launch-profile -- --urls http://127.0.0.1:${port} ` +
        `--Orleans:SiloPort=11512 --Orleans:GatewayPort=30512 --Rules:Url=http://127.0.0.1:${rulesPort}/decide --Rules:Secret=${secret}`,
      url: `http://127.0.0.1:${port}/`,
      env: { ASPNETCORE_ENVIRONMENT: "Development" },
      reuseExistingServer: false,
      timeout: 240_000,
    },
  ],
});
