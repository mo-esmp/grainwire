import type { Browser, BrowserContext, Page, WebSocketRoute } from "@playwright/test";
import type { Site } from "./sites";

/** One person in their own browser context, so each has their own local storage and their own connection. */
export interface Visitor {
  readonly context: BrowserContext;
  readonly page: Page;
  /** Cuts the person's connection to the server like a network failure, and refuses new ones. */
  goOffline(): Promise<void>;
  /** Lets the client connect again. */
  goOnline(): void;
}

/**
 * Opens a browser context for one person of a sample.
 *
 * @param settings What the client reads from its `appsettings.json`: the test run's server instead of the one the
 * sample names. It is answered here, so the sample's own file stays as its README describes it.
 * @param storage Local storage entries the person arrives with, such as a name.
 */
export async function visitor(
  browser: Browser,
  site: Site,
  settings: Record<string, unknown>,
  storage: Record<string, string> = {},
): Promise<Visitor> {
  const context = await browser.newContext({ baseURL: site.client });
  await context.route("**/appsettings.json", (route) => route.fulfill({ json: settings }));
  await context.addInitScript((entries) => {
    for (const [key, value] of Object.entries(entries)) {
      localStorage.setItem(key, value);
    }
  }, storage);

  // The .NET client's WebSocket in WebAssembly is the browser's own, so it goes through here like any other.
  let offline = false;
  const open = new Set<WebSocketRoute>();
  await context.routeWebSocket(/\/mqtt$/, (socket) => {
    if (offline) {
      void socket.close();
      return;
    }

    const server = socket.connectToServer();
    open.add(socket);
    socket.onClose(() => {
      open.delete(socket);
      void server.close();
    });
  });

  return {
    context,
    page: await context.newPage(),
    goOffline: async () => {
      offline = true;
      await Promise.all([...open].map((socket) => socket.close()));
    },
    goOnline: () => {
      offline = false;
    },
  };
}
