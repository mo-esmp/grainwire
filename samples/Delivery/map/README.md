# The map of the delivery sample

Two files with the middle of Amsterdam, taken from [OpenStreetMap](https://www.openstreetmap.org) on 2026-12-23. They are
in the repository, so the sample needs no map service, no API key and no connection to anyone.

| File | What is in it | Who reads it |
|---|---|---|
| `amsterdam.json` | 3,970 pieces of street, the water, the parks and the rails | The server, which finds a bicycle's way through the streets, and the page, which draws them |
| `buildings.json` | The outlines of 16,488 houses | The page |

**The data has its own licence.** It is © OpenStreetMap contributors and available under the
[Open Database License](https://www.openstreetmap.org/copyright) (ODbL) 1.0, not under the licence of this repository.
Whoever uses these files, or a map made from them, has to say where the data comes from; the page does so in its corner.

The shops, the people and the orders of the sample are made up.

## The format

Coordinates are whole numbers, in units of 1/100,000 degree (about a metre) east and north of the south-west corner of
`box`.

- `nodes`: `x, y, x, y, …`, the corners of all streets. Streets that meet share a node.
- `streets`: each is `[kind, flags, name, node, node, …]`. `kind` is a place in `kinds`, `name` one in `names`, where 0 is
  no name. `flags` adds up 1 for a one-way street (also for bicycles), 2 for a bridge, 4 for a street that bicycles may
  not use, and 8 for a tunnel.
- `water`, `parks`: each is a list of rings, the border first and then its holes.
- `rails`: lines.
- `buildings`: rings without holes.

A ring or a line is its first point and then the step from each point to the next one: `x, y, dx, dy, dx, dy, …`.

## Making the files again

With Node.js 20 or later, from this folder:

```bash
node fetch.mjs /tmp/map     # asks the public Overpass API three times, and writes what it says
node pack.mjs /tmp/map      # leaves out what the sample does not need, and writes the two files here
```

For another city, change `box` in `fetch.mjs`, the same box in `Delivery.Server/Cities/CityMap.cs`, and the places of the
shops in `Delivery.Server/Orders/ShopCatalog.cs`. The tests of the map (`DeliveryRulesTests`) say when a shop is not
beside a street.
