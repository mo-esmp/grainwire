// Takes the still pictures of the scene: the first view of every page, which shows until the scene runs, the banner of
// the docs, and the picture for shared links. Run it after a change to src/scene, on a site that has been built:
// npm run build && npm run pictures && npm run build. CHROMIUM can name another browser than Playwright’s own.
import { mkdir } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "@playwright/test";
import { preview } from "astro";
import sharp from "sharp";

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), "..");
const pages = { home: "/", features: "/features/", mqttwire: "/mqttwire/", "built-with": "/built-with/", "is-it-for-you": "/is-it-for-you/", benchmarks: "/benchmarks/", status: "/status/", 404: "/404.html" };
// The page asks for the tall picture up to a width of 17/20 of the height, as the camera does.
const shapes = { wide: { width: 2000, height: 1000 }, tall: { width: 840, height: 1200 } };

const server = await preview({ root, server: { port: 4331 }, logLevel: "error" });
const browser = await chromium.launch({ executablePath: process.env["CHROMIUM"], args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader", "--ignore-gpu-blocklist"] });
await mkdir(path.join(root, "src/assets/scene"), { recursive: true });

async function open(address, viewport) {
  const page = await browser.newPage({ viewport });
  await page.goto(`http://localhost:4331${address}#test`);
  await page.waitForFunction(() => window.scene);
  await page.evaluate(() => {
    window.scene.stage.paused = true;
  });
  return page;
}
/** Draws the scene as it is two seconds after the page opens, which is where the live one starts. */
const draw = (page) => page.evaluate(() => {
  window.scene.stage.time = 0;
  window.scene.stage.frame(window.scene.field, 2);
});
const only = (page, css = "") => page.addStyleTag({ content: `header, main, footer, .pin, .scene img { display: none !important; } #view { transition: none !important; opacity: 1 !important; } ${css}` });

for (const [name, address] of Object.entries(pages)) {
  for (const [shape, viewport] of Object.entries(shapes)) {
    const page = await open(address, viewport);
    await draw(page);
    await only(page);
    await sharp(await page.screenshot()).webp({ quality: 74 }).toFile(path.join(root, `src/assets/scene/${name}-${shape}.webp`));
    await page.close();
  }
}

const docs = await open("/", { width: 1600, height: 560 });
await draw(docs);
await only(docs);
await sharp(await docs.screenshot()).webp({ quality: 78 }).toFile(path.join(root, "src/assets/scene/docs.webp"));

const share = await open("/", { width: 1200, height: 630 });
await draw(share);
await only(share, `
  main { display: block !important; } main > :not(#top), #top :not(div, h1) { display: none !important; }
  #top { min-height: 630px; padding: 60px 70px 0; } #top > div { width: 560px; display: block; min-height: 0; padding: 0; } #top h1 { font-size: 84px; margin: 0; }
  body > header { display: flex !important; padding: 44px 70px; } nav, .menu { display: none !important; } .mark { font-size: 40px; } .mark svg { width: 56px; height: 56px; }`);
await sharp(await share.screenshot()).png({ palette: true }).toFile(path.join(root, "public/og.png"));

await browser.close();
await server.stop();
