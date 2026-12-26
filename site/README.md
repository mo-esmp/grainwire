# The GrainWire website

The source of grainwire.dev: a static site on [Astro](https://astro.build) and
[Starlight](https://starlight.astro.build). It needs Node.js 22.23 or later.

```bash
cd site && npm ci
npm run dev        # http://localhost:4321, without search
npm run build      # writes dist/ and checks every link
npm run typecheck
npm run e2e        # builds, then runs the browser tests (npx playwright install chromium once first)
```

## Where things are

| Path | What it holds |
|---|---|
| `src/pages` | The home page and the pages about features, MqttWire, apps, fit, benchmarks and status |
| `src/scene` | The 3D field behind every page, on Three.js: rooms are circles of light, servers are silos. `world.ts` plays what happens in it, `views.ts` says where the camera stands at each `data-stop` of a page. No server is involved |
| `src/trial.ts`, `src/components/Trial.astro` | The chat room to try on the home page: its code, an app that joins it in each language that has a client, and a message that runs through both. The field follows it |
| `src/levels.ts`, `src/components/Levels.astro` | MQTT's three levels of delivery to try on the page about MqttWire: what travels, and what a lost connection does to it |
| `src/match.ts`, `src/opponent.ts`, `src/components/Match.astro` | The chess sample to play on the page about apps: two boards and the room between them, drawn like the sample's own board. `src/opponent.ts` answers for the player the visitor does not play. The rules come from [chess.js](https://github.com/jhlywa/chess.js) |
| `src/assets/scene`, `public/og.png` | Pictures of the field: the first view of each page until the scene runs, the banner of the docs, and the picture for shared links |
| `scripts/pictures.mjs` | Takes those pictures. After a change to the scene: `npm run build && npm run pictures && npm run build` |
| `src/content/docs/docs.md`, `src/content/mqttwire.md` | The start pages of the docs, of GrainWire and of MqttWire |
| `scripts/docs-pages.mjs` | Which files of `/docs`, which clients' READMEs, and which of MqttWire's docs are pages of the site, with their titles and order |
| `mqttwire` | A copy of MqttWire's docs at one of its releases. Edit them in [their own repository](https://github.com/mo-esmp/mqttwire), not here |
| `scripts/mqttwire.mjs` | Makes that copy |
| `src/docs-menu.ts`, `src/components/DocsMenu.astro` | The menu beside the docs: one for each of the two products, and the way between them |
| `scripts/docs.mjs` | Writes those pages from `/docs`, the clients' READMEs, `CHANGELOG.md` and `site/mqttwire` before each build. Edit those files, not what it writes |
| `scripts/check-links.mjs` | Fails the build on a link, a picture or an anchor that does not exist |

A link in `/docs` to another docs page becomes a link inside the site; a link to any other file becomes a link to
GitHub. The pictures in `src/assets/shots` are of the samples and the dashboard, running.

## MqttWire's docs

The site shows the docs of one release of MqttWire: the one that the gateway and the .NET client run on
(`Directory.Packages.props`), which is also what `dotnet add package` installs. When GrainWire moves to a newer release,
copy its docs and commit what changed:

```bash
npm run mqttwire -- v0.1.0-preview.7
npm run build      # fails if a page was renamed or a link no longer leads anywhere
```

## Publishing

`.github/workflows/site.yml` builds the site for every pull request that changes it. It publishes nothing until these
steps are done once:

1. In the settings of the GitHub account, under Pages, verify the domain `grainwire.dev`.
2. In the settings of the repository, under Pages, choose **GitHub Actions** as the source and enter `grainwire.dev` as
   the custom domain.
3. At the domain's registrar, point `grainwire.dev` to GitHub Pages with four `A` records: `185.199.108.153`,
   `185.199.109.153`, `185.199.110.153` and `185.199.111.153`. Add a `CNAME` record from `www` to
   `mo-esmp.github.io`.
4. In the settings of the repository, under Secrets and variables, Actions, Variables, add `PUBLISH_SITE` with the
   value `true`.
5. Run the **Site** workflow on `main`. When GitHub has issued the certificate, turn on **Enforce HTTPS** under Pages.

After that, each merge to `main` that changes `site`, `docs`, a client's README or the changelog publishes the site.
