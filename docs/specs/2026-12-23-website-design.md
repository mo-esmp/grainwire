# The website, grainwire.dev

Date: 2026-12-23. Status: the look and the pages approved by the owner; the hosting is proposed here.

## What it is for

A developer who has not heard of GrainWire should learn in a minute what it does, see it, and decide whether it fits.
Someone who already uses it should find the docs, with search.

## Decisions

* **The site lives in this repository, in `site`.** Its docs pages are written from `docs/*.md` at each build, so there
  is one copy of every guide, and a pull request that changes behaviour changes the site with it.
* **Static, on Astro and Starlight.** Starlight brings the docs navigation, search without a service, and dark mode.
  Its version and every other are pinned in `site/package.json`. Nothing in `site` ships in a package.
* **The home page shows a room instead of describing one.** Two chess boards share a room: cut a player's connection,
  play on, and reconnect. It is a demonstration that runs in the page, says so, and needs no server. Without WebGL the
  page shows a message and the rest works.
* **MqttWire has one page**, which links to its own repository for the rest.
* **It says what GrainWire is not for**, and that the packages are not published yet.
* **The build fails on a broken link**, to a page, an anchor or a file of the repository.
* **GitHub Pages serves it.** `site.yml` publishes from `main` only when the repository variable `PUBLISH_SITE` is
  `true`, so merging the site puts nothing online. The steps are in [the site's README](../../site/README.md).

## Left out

* Samples that visitors can use live. They need a server; the plan is a small one at `demo.grainwire.dev`, later.
* A blog, a newsletter, analytics and testimonials.
