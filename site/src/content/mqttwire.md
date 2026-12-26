---
title: MqttWire documentation
description: "The MqttWire docs: a small MQTT 5 chat in ten minutes, then the server, the client, routing and what the protocol support covers."
editUrl: false
---

<div class="banner wide">

![Streams of orange and blue light run to one point above four silos at night](../../../../assets/scene/mqttwire-wide.webp)

</div>

New to MqttWire? [Getting started](/docs/mqttwire/getting-started/) builds a small chat in about ten minutes: a server that decides who may talk where, and a console client.

MqttWire is a connection server for MQTT 5 over WebSockets, not a broker. [What it is for](/mqttwire/) is one page, and it helps you choose between MqttWire and GrainWire.

## Build with it

- [The server](/docs/mqttwire/server/): the handler, options, sessions and enhanced authentication
- [The client](/docs/mqttwire/client/): connecting, publishing, reconnecting and Blazor WebAssembly
- [Routing](/docs/mqttwire/router/): pass messages between clients, with shared subscriptions and retained messages
- [Agent skills](/docs/agent-skills/): what a coding assistant needs to use MqttWire, for its server and its client

## Run it

- [Metrics](/docs/mqttwire/metrics/): what a server reports, and how to read it
- [Performance](/docs/mqttwire/performance/): time and memory, beside MQTTnet

## Look something up

- [MQTT 5 support](/docs/mqttwire/mqtt-support/): every packet and property, the limits, and what is left out
- [API reference](/docs/mqttwire/api-reference/): every public type and member
- [Changelog](/docs/mqttwire/changelog/)

These pages describe MqttWire {version}. They come from the [docs folder](https://github.com/mo-esmp/mqttwire/tree/{ref}/docs) of its own repository.
