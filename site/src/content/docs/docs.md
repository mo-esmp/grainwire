---
title: Documentation
description: "The GrainWire docs: a chat room in fifteen minutes, then rooms, hosting, security and the protocols."
editUrl: false
---

<div class="banner">

![A field of light points and digits at night, with circles of light in it and four silos full of 0s and 1s behind](../../assets/scene/docs.webp)

</div>

New to GrainWire? [Getting started](/docs/getting-started/) builds a chat room in about fifteen minutes. After that, [Rooms](/docs/rooms/) covers everything a room class can do.

## Build a room

- [Rooms](/docs/rooms/): commands, roles, private state, kept events, deadlines and saving
- [Room contracts](/docs/contracts/): declare commands and events once, and let the build catch a wrong name
- [Rules services](/docs/rules-services/): write the rules in another language, behind HTTP

## Run it

- [Hosting](/docs/hosting/): one process, a cluster, or separate gateways
- [Security](/docs/security/): sign-in, limits, and a checklist before you go live
- [Dashboard](/docs/dashboard/): watch the active rooms
- [Metrics](/docs/metrics/): what a server reports, and how to read it

## Look something up

- [Guarantees](/docs/guarantees/): what is promised about order, delivery and commands
- [API reference](/docs/api-reference/): every room and client API
- [Wire protocol](/docs/protocol/) and [rules protocol](/docs/rules-protocol/): for writing your own client or rules service
- [Benchmark reports](/docs/benchmarks/): every run, with its method. The [short version](/benchmarks/) is one page.
- [Changelog](/docs/changelog/)

## MqttWire

GrainWire's connections run on MqttWire, an MQTT 5 server and client that also works alone. [Its docs](/docs/mqttwire/) are here too.

These pages come from the [docs folder](https://github.com/mo-esmp/grainwire/tree/main/docs) of the repository and describe its main branch.
