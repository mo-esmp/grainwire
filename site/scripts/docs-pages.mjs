/**
 * The docs pages of the site, in the order of the sidebar: files of /docs, and the README of each client. A label is the
 * name in the sidebar where that is not the title. A file of the repository that is not here is linked on GitHub.
 * @type {{ slug: string, source: string, title: string, label?: string, description: string, group: string }[]}
 */
export const pages = [
  { group: "Start", slug: "getting-started", source: "docs/getting-started.md", title: "Getting started", description: "Build a chat room in about fifteen minutes: a server with one room class, and a web page that talks to it." },
  { group: "Start", slug: "agent-skills", source: "docs/agent-skills.md", title: "Agent skills", description: "What a coding assistant needs to use GrainWire and MqttWire, how to add it to your project, and what it brings." },
  { group: "Build", slug: "rooms", source: "docs/rooms.md", title: "Rooms", description: "Commands, hooks, roles, private state, kept events, deadlines and saving in a GrainWire room." },
  { group: "Build", slug: "contracts", source: "docs/contracts.md", title: "Room contracts", description: "Declare a room's commands and events once, for the room, .NET clients and TypeScript clients." },
  { group: "Build", slug: "rules-services", source: "docs/rules-services.md", title: "Rules services", description: "A room whose rules run as an HTTP service, in any language." },
  { group: "Clients", slug: "clients", source: "docs/clients.md", label: "Choose a client", title: "Clients", description: "The eight clients of GrainWire: which one fits your app, how to get it, and what differs." },
  { group: "Clients", slug: "clients/typescript", source: "clients/ts/README.md", label: "TypeScript", title: "The TypeScript client", description: "Rooms in a web page: joining, events, typed rooms, kept events, errors and options." },
  { group: "Clients", slug: "clients/dotnet", source: "docs/dotnet-client.md", label: ".NET", title: "The .NET client", description: "Rooms in a .NET app: desktop, mobile, Blazor WebAssembly, services and bots." },
  { group: "Clients", slug: "clients/dart", source: "clients/dart/README.md", label: "Dart and Flutter", title: "The Dart and Flutter client", description: "Rooms in a Flutter app or a Dart program, and what to do when a phone puts the app to sleep." },
  { group: "Clients", slug: "clients/kotlin", source: "clients/kotlin/README.md", label: "Kotlin and Java", title: "The Kotlin and Java client", description: "Rooms in an Android app, or in a server or desktop app on the JVM, from Kotlin or Java." },
  { group: "Clients", slug: "clients/swift", source: "clients/swift/README.md", label: "Swift", title: "The Swift client", description: "Rooms in an iOS or macOS app, or in a service on Linux." },
  { group: "Clients", slug: "clients/python", source: "clients/python/README.md", label: "Python", title: "The Python client", description: "Rooms in a bot, a service, a tool or a test, on asyncio." },
  { group: "Clients", slug: "clients/go", source: "clients/go/README.md", label: "Go", title: "The Go client", description: "Rooms in a service, a bot, a command-line tool or a load test." },
  { group: "Clients", slug: "clients/rust", source: "clients/rust/README.md", label: "Rust", title: "The Rust client", description: "Rooms in a service, a bot, a game or a desktop app, on Tokio." },
  { group: "Run", slug: "hosting", source: "docs/hosting.md", title: "Hosting", description: "Run GrainWire in one process, in a cluster, or with separate gateways." },
  { group: "Run", slug: "security", source: "docs/security.md", title: "Security", description: "Authentication, limits, and a checklist for going live." },
  { group: "Run", slug: "dashboard", source: "docs/dashboard.md", title: "Dashboard", description: "The live page of a cluster's active rooms: who may open it, what it shows, and its API." },
  { group: "Run", slug: "metrics", source: "docs/metrics.md", title: "Metrics", description: "What a GrainWire server reports, and how to read it." },
  { group: "Reference", slug: "guarantees", source: "docs/guarantees.md", title: "Guarantees", description: "What GrainWire promises about ordering, delivery and commands, and what it does not." },
  { group: "Reference", slug: "api-reference", source: "docs/api-reference.md", title: "API reference", description: "Every room and client API of GrainWire, with its purpose." },
  { group: "Reference", slug: "protocol", source: "docs/protocol.md", title: "Wire protocol", description: "The messages between clients and the gateway, for building other clients." },
  { group: "Reference", slug: "rules-protocol", source: "docs/rules-protocol.md", title: "Rules protocol", description: "The messages between a rules room and its HTTP service, for building a rules service." },
  { group: "Reference", slug: "benchmarks", source: "docs/benchmarks.md", title: "Benchmark reports", description: "Every GrainWire benchmark run, with its machine, workload and method." },
  { group: "Reference", slug: "changelog", source: "CHANGELOG.md", title: "Changelog", description: "What changed in each release of the GrainWire packages." },
];

/**
 * The docs pages of MqttWire, in the same form. The files are copies in site/mqttwire (scripts/mqttwire.mjs). Their titles
 * name MqttWire where a page of GrainWire has the same one, so that they can be told apart in the search.
 * @type {{ slug: string, source: string, title: string, label: string, description: string, group: string }[]}
 */
export const wirePages = [
  { group: "Start", slug: "getting-started", source: "docs/getting-started.md", label: "Getting started", title: "Getting started with MqttWire", description: "Build a small chat in about ten minutes: an ASP.NET Core server whose handler decides who may talk where, and a console client." },
  { group: "Build", slug: "server", source: "docs/server.md", label: "The server", title: "The MqttWire server", description: "The handler, registration and options, sessions, subscription identifiers and enhanced authentication." },
  { group: "Build", slug: "client", source: "docs/client.md", label: "The client", title: "The MqttWire client", description: "Connecting, publishing, sessions, the reconnecting client and Blazor WebAssembly." },
  { group: "Build", slug: "router", source: "docs/router.md", label: "Routing", title: "Routing with MqttTopicRouter", description: "Route messages between clients: exact topics, shared subscriptions and retained messages." },
  { group: "Run", slug: "metrics", source: "docs/metrics.md", label: "Metrics", title: "MqttWire metrics", description: "What a MqttWire server reports: turning it on, the instruments and their tags, and how to read them." },
  { group: "Run", slug: "performance", source: "docs/performance.md", label: "Performance", title: "MqttWire performance", description: "What MqttWire costs in time and memory, how it compares with MQTTnet, and how to run the benchmarks." },
  { group: "Reference", slug: "mqtt-support", source: "docs/mqtt-support.md", label: "MQTT 5 support", title: "MQTT 5 support in MqttWire", description: "What MqttWire does with every packet and property of MQTT 5, its limits and deadlines, and what it leaves out." },
  { group: "Reference", slug: "api-reference", source: "docs/api-reference.md", label: "API reference", title: "MqttWire API reference", description: "Every public type and member of MqttWire and MqttWire.Server, with its purpose." },
  { group: "Reference", slug: "changelog", source: "CHANGELOG.md", label: "Changelog", title: "MqttWire changelog", description: "What changed in each release of the MqttWire packages." },
];
