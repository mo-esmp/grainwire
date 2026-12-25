import { defineConfig } from "@playwright/test";

const port = 5410;
// The projects are built for net10.0 and net11.0, and "dotnet run" has to be told which to run.
const framework = process.env.GRAINWIRE_TEST_FRAMEWORK ?? "net11.0";
// A faster city with fewer people in it, a shop that has to answer sooner, a phone that is gone sooner, and couriers who
// do not wait long at the door of a customer whose test is over.
const settings = "--Delivery:Pace=20 --Delivery:Couriers=5 --Delivery:Customers=2 --Delivery:ShopSeconds=12 --Delivery:GraceSeconds=4 --Delivery:DoorSeconds=25";

// `npm run e2e` builds the page into ../Delivery.Server/wwwroot first, then this starts the delivery server with its
// simulated city and drives it with real browsers.
export default defineConfig({
  testDir: "e2e",
  fullyParallel: true,
  workers: 2,
  timeout: 120_000,
  expect: { timeout: 20_000 },
  use: { baseURL: `http://127.0.0.1:${port}` },
  // The courier's test comes before the others: whoever gets the food in it has to tell the code. The customers of the
  // other tests have orders of their own in the same city, and some close their page.
  projects: [
    { name: "courier", grep: /@first/ },
    { name: "customers and shops", grepInvert: /@first/, dependencies: ["courier"] },
  ],
  webServer: {
    command: `dotnet run -f ${framework} --project ../Delivery.Server --no-launch-profile -- --urls http://127.0.0.1:${port} --Orleans:SiloPort=11611 --Orleans:GatewayPort=30611 ${settings}`,
    url: `http://127.0.0.1:${port}/`,
    env: { ASPNETCORE_ENVIRONMENT: "Development" },
    reuseExistingServer: false,
    timeout: 240_000,
  },
});
