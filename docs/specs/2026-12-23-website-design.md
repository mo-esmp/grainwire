# The website, grainwire.dev

Date: 2026-12-23. Status: the look of the home page approved by the owner; the hosting is proposed here.

## What it is for

A developer who has not heard of GrainWire should learn in a minute what it does, see it, and decide whether it fits.
Someone who already uses it should find the docs, with search.

## Decisions

* **The site lives in this repository, in `site`.** Its docs pages are written from `docs/*.md` at each build, so there
  is one copy of every guide, and a pull request that changes behaviour changes the site with it.
* **Static, on Astro and Starlight.** Starlight brings the docs navigation, search without a service, and dark mode.
  Its version and every other are pinned in `site/package.json`. Nothing in `site` ships in a package.
* **The site takes place in a picture of GrainWire's architecture.** A dark field of light points and digits: a circle of
  light is a room, the lights in it are its people, a silo is a server, and the streams between them are the MQTT
  connections. Scrolling moves the camera through it, into the wire and into a silo. Visitors can send a move through a
  room and strike a server. It runs in the page and needs no server.
* **The code sample runs.** A visitor sends a message to a chat room, and the lines of the room's class, or of the page
  that uses it, light up as they run, up to the commit and the event. An empty message shows a rejection. It is marked as
  a simulation. The room is the one from the getting started guide, shortened.
* **The chess sample is there to play, in place of a picture of it.** Two boards are connected to one room by wires. A
  visitor plays one side, by dragging, clicking or with the keyboard, and the page answers for the other; or they play
  both. They try an illegal move, or cut a player's connection and bring them back with one snapshot. It runs in the
  page, with the rules from chess.js and an opponent that looks two moves ahead, and says that it connects to no
  server. The sample's own clients draw the same board and pieces.
* **The page works without the field.** Each page starts with a still picture of its first view, which stays when the
  browser has no WebGL. With reduced motion set, the camera jumps instead of travelling. A slow device gets fewer pixels.
* **The site is dark only; the docs are dark or light**, as the reader's system asks.
* **MqttWire has one page, and its docs are beside GrainWire's.** They are nine pages under `/docs/mqttwire/` with a menu
  of their own. The site is built from a copy of them (`site/mqttwire`) at the release that GrainWire runs on, so that they
  describe what people install, and so that a build needs no other repository. (Until 2026-12-23 the page linked to
  MqttWire's repository for the rest.)
* **Every client is shown** (added 2026-12-25, asked for by the owner). The docs have a page to choose a client and one for
  each, made from the clients' own READMEs. The panel on the home page has the same small app in each language beside the
  room's class, and marks the line that runs in whichever is open.
* **The page about MqttWire says why MQTT** (added 2026-12-25, asked for by the owner): what the protocol brings, next to a
  WebSocket alone, and its three levels of delivery to try, with a connection that breaks at the worst moment.
* **It says what GrainWire is not for**, and that the packages are not published yet.
* **The build fails on a broken link**, to a page, an anchor or a file of the repository.
* **GitHub Pages serves it.** `site.yml` publishes from `main` only when the repository variable `PUBLISH_SITE` is
  `true`, so merging the site puts nothing online. The steps are in [the site's README](../../site/README.md).

## Left out

* Samples that visitors can use live. They need a server; the plan is a small one at `demo.grainwire.dev`, later.
* A blog, a newsletter, analytics and testimonials.
