# Clients

An app in any of eight languages can join the same room. The clients keep the same promises: events arrive in order, each
once, a client that comes back is caught up, and a command that is sent again never runs twice
([Guarantees](guarantees.md)). What each of them is tested for is [one list](client-conformance.md).

## Choose a client

| Your app | Client | Needs |
|---|---|---|
| A web page | [TypeScript](../clients/ts/README.md) | A browser |
| .NET: desktop, mobile, Blazor, services, bots | [.NET](dotnet-client.md) | .NET 10 or .NET 11 |
| Flutter, and Dart programs | [Dart and Flutter](../clients/dart/README.md) | Dart 3.14, Flutter 3.50 |
| Android, and servers and desktop apps on the JVM | [Kotlin and Java](../clients/kotlin/README.md) | Android 7.0, Java 11 |
| iOS and macOS, and services on Linux | [Swift](../clients/swift/README.md) | iOS 18, macOS 15, Swift 6.2.3 |
| Bots, services, tools and tests in Python | [Python](../clients/python/README.md) | Python 3.11 |
| Services, bots, tools and load tests in Go | [Go](../clients/go/README.md) | Go 1.26 |
| Services, bots, games and desktop apps in Rust | [Rust](../clients/rust/README.md) | Rust 1.85, Tokio |

These are the lowest versions. For another language, the [wire protocol](protocol.md) describes every message.

## Get one

None of the clients is in a package registry yet. The Dart, Python, Go and Rust clients install straight from the
repository, the Kotlin and Swift clients from a clone of it, and each page above says how. The TypeScript and .NET packages
you build yourself, as [Getting started](getting-started.md) shows.

## What every client does

- **Join a room** by its type and id, and get the state of the room at once.
- **Get its events** in order, each once: those for everyone and those for this player together.
- **See who is there**: online, reconnecting or gone.
- **Send a command** and wait for the answer: it was committed, the room refused it, or the outcome is not known.
- **Come back by itself** after a lost connection, with a fresh token, and catch up. Kept events that were missed come first.
- **Read older kept events**, page by page.
- **Get notices for the user** outside any room, when the server has [user channels](rooms.md#a-channel-for-each-user).

## What differs

| | TypeScript, .NET | Dart, Kotlin, Swift, Python, Go, Rust |
|---|---|---|
| [MessagePack](rooms.md#the-payload-format) in place of JSON | Yes | Not yet |
| Types from a [room contract](contracts.md) | Yes | Not yet |
| `pause` and `resume`, for a phone app that goes to the background or a program that stands still | No | Yes |

The names follow each language's habits: `RequestAsync` in .NET is `request` in TypeScript, Dart, Kotlin, Swift, Python and
Rust, and `Request` in Go. In Rust a room's news is one stream, `Updates`, where the other clients call a handler for each
kind.

The [API reference](api-reference.md#the-client-api) lists every member of the .NET and the TypeScript client side by side.
