import { defineConfig } from "@playwright/test";

const port = 4330;

// `npm run e2e` builds the site first; this serves what was built. The scene needs WebGL, which the flags give a
// browser without a graphics card.
export default defineConfig({
  testDir: "e2e",
  timeout: 60_000,
  expect: { timeout: 20_000 },
  use: {
    baseURL: `http://localhost:${port}`,
    launchOptions: { args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader", "--ignore-gpu-blocklist"] },
  },
  webServer: { command: `npx astro preview --ignore-lock --port ${port}`, url: `http://localhost:${port}/`, reuseExistingServer: false },
});
