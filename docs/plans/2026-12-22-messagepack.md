# MessagePack as an opt-in wire format (plan, as built)

**Issue:** [#51](https://github.com/mo-esmp/grainwire/issues/51). The measurement gate of the issue is skipped on
the owner's decision (2026-12-21): the format is built as an opt-in feature, and measured afterwards for the report.
The measurement the gate asked for, how much of the gateway's and the clients' time and bytes goes to JSON itself,
was waived with it (2026-12-22) and was not made.

**Status:** built in the pull request for the issue. The plan was written by Fable on 2026-12-21 and implemented by
sub-agents on Opus, reviewed by Fable. [Deviations from the plan](#deviations-from-the-plan) lists where the code
differs from it and what was decided on the way; the text above that section is the plan. The design it amends:
[2026-12-22-messagepack-amendment-design.md](../specs/2026-12-22-messagepack-amendment-design.md).

The measurements are in [the benchmark report](../benchmarks.md#measured-2026-12-22-messagepack).

**Goal:** a connection can ask for MessagePack and then sends and receives every message of the protocol in
MessagePack. JSON stays the default, and JSON and MessagePack clients share a room.

```csharp
builder.Services.AddGrainWireGateway(options => options.MessagePack = true);          // the gateway offers it

GrainWireClient client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions
{
    Url = new Uri("wss://example.com/mqtt"),
    Format = WireFormat.MessagePack,                                                   // the .NET client asks for it
});
```

```ts
const client = await connect({ url: "wss://example.com/mqtt", format: "msgpack" });  // the browser client asks for it
client.format;                                                                         // "msgpack" or "json": what the server granted
```

**Base branch:** `main`. **Tech stack:** .NET 10, C# 14, TypeScript. **No new package dependency in any package**:
the codec is written by hand on both sides (about 400 lines of C#, 200 of TypeScript). Two reference
implementations join the tests only, as MQTTnet does for MQTT: `MessagePack` (MessagePack-CSharp) in
`tests/GrainWire.Tests`, and `@msgpack/msgpack` as a dev dependency of `clients/ts`.

## Decisions

1. **MessagePack carries the same messages, not a second data model.** A MessagePack message is the MessagePack
   encoding of the JSON message that sections 3 and 4 of `docs/protocol.md` define: the same fields, names, order
   and values. Rooms keep producing JSON (`IRoomSerializer` is unchanged), and the gateway converts.
   * Why not "any serializer for a room's payloads" (the other option on the decision card): the .NET client's
     public API is `JsonElement`; `GrainWire.Contracts` writes TypeScript types from what System.Text.Json writes;
     rules services speak JSON; history and the command results a room remembers are stored payload bytes that a
     client of the other format must be able to read. One data model keeps all four true with no change to them.
   * What it costs: MessagePack saves bytes, not CPU. A payload is converted once for each event (not for each
     member) on the gateway, and once for each message on a .NET client.
   * What it saves: `event.json` is 96 bytes in JSON and 65 in MessagePack. Small messages lose about a third;
     payloads that are mostly text lose little; payloads that are mostly fractions can grow (a float is 9 bytes).
     The docs say this as plainly.

2. **Chosen when the connection is made, by a query parameter; confirmed in CONNACK.** The client adds
   `gw-format=msgpack` to the endpoint URL (`wss://host/mqtt?gw-format=msgpack`). A gateway with
   `MessagePack = true` answers with the CONNACK user property `gw-format: msgpack`, and the connection is
   MessagePack in both directions for its lifetime. Without that property the connection is JSON, whatever was
   asked: an older gateway, a gateway that does not offer it, or a value it does not know. A client goes by the
   CONNACK only, so clients and gateways can be rolled out in either order, and a reconnect may get another format.
   * Why not a CONNECT user property, the natural place in MQTT 5: MqttWire's client (0.1.0-preview.7) cannot send
     one (`MqttWireClientOptions` has none), and the .NET client is on it. The gateway side could read one
     (`MqttConnectRequest.UserProperties`), so it can be accepted as well once MqttWire's client has it.
   * The gateway reads the parameter from `MqttConnectRequest.HttpContext` as the first thing in `OnConnectAsync`,
     before any `await`: the HTTP context is the request's own and must not be read after MqttWire stopped waiting.
     It is granted only when there is exactly one `gw-format` value and it is `msgpack` (ordinal).

3. **The gateway refuses what JSON cannot carry, with a reply.** In a client's message: `bin`, `ext` (timestamps
   too), a map key that is not `str`, NaN and the infinities, more than 64 levels (what `JsonDocument` allows the
   JSON path today), or a `d`, `options` or `data` whose JSON form is larger than `MaxPayloadBytes`. When the
   message is otherwise well-formed, the answer is `rejected` with `bad-payload` and a reason, so that the author
   of a client learns why. Malformed MessagePack (cut short, the reserved byte `0xc1`, bytes after the root map,
   a `str` that is not UTF-8, a root that is not a map) is dropped and counted, as malformed JSON is today.

4. **Numbers.** JSON to MessagePack: a number written without fraction and exponent that fits 64 bits becomes an
   integer in its smallest form (`int` family for negatives, `uint` family otherwise); every other number becomes
   float 64. A number with no finite double (`1e400`) cannot be carried: see the failure rule in decision 6.
   MessagePack to JSON: integers as digits; float 32 with the shortest digits that give the same float 32; float 64
   with the shortest that give the same double. So a `decimal` with more than 15 significant digits, or a whole
   number beyond 64 bits, loses precision on a MessagePack connection. A browser loses the same with JSON
   (`JSON.parse`); a .NET client does not. The docs say to send such values as strings.

5. **Internal, with two formats.** `WireFormat` is public only as the client option (`GrainWire.Client.WireFormat`:
   `Json`, `MessagePack`; TypeScript `"json" | "msgpack"`). There is no public interface to add a third format.

6. **A payload that cannot be converted is that connection's loss only.** When a room's serializer wrote something
   that is not valid JSON in valid UTF-8, or a number no double holds, the event, reply or snapshot is not sent to
   MessagePack connections; it is logged once at Error with the room and the event type, JSON connections get it as
   today, the rest of the batch goes on, and the batch counts as published. The MessagePack client sees a gap and
   syncs, as after any lost event.

## The wire format (new section 9 of `docs/protocol.md`)

| JSON | MessagePack |
|---|---|
| object | `map` (fixmap, map 16, map 32), keys `str`, in the same order, duplicates kept |
| array | `array` (fixarray, array 16, array 32) |
| string | `str` (fixstr, str 8, str 16, str 32), UTF-8, unescaped |
| number | decision 4 |
| `true`, `false`, `null` | `true`, `false`, `nil` |

A gateway writes the smallest form of each. A client may send any form of those types (an `int 32` for 1, a
float 32). An empty payload is an empty map, as it is `{}` in JSON. `nil` for an optional field counts as absent.
Envelope fields that are whole numbers (`seq`, `h`, `before`, `limit`, `at`) must be MessagePack integers; a float
there is treated as `3.0` is in JSON today (`seq` unusable, the history numbers `bad-payload`).

Section 1 gets two rows (the query parameter, the CONNACK property); sections 3 and 4 get one sentence each that
points to section 9. Limits (`MaxPayloadBytes`, `MaxOutgoingBytes`, a client's maximum packet size, the 32 KiB of a
catch-up, which is counted in the room on JSON) are stated for both.

**Golden files** (`docs/protocol-golden/msgpack/`), read by the .NET and the TypeScript tests:
* `<name>.hex` for each of the 18 JSON examples: the bytes a gateway or a GrainWire client writes for that
  message, as lowercase hex. Generated once by the new codec, then checked against both reference implementations
  and committed.
* `values.json`: pairs `{ "json": …, "msgpack": "<hex>", "canonical": true|false }` for the value mapping: every
  integer boundary, number spellings (`1.0`, `1e2`, `-0`, `0.1`), string lengths at 31/32/255/256/65535/65536,
  escapes and a surrogate pair, containers at 15/16/65535/65536, nesting. Canonical pairs convert both ways to
  exactly these bytes; the others only from MessagePack to JSON.
* `refused.json`: `{ "msgpack": "<hex>", "why": "malformed" | "not-json" }` for decision 3.

## Design

### Shared codec: `src/Shared/MessagePack/` (linked into `GrainWire.Server` and `GrainWire.Client`)

Linked source, because the two packages share no assembly that could hold it (`GrainWire.Contracts` is attributes
only). The tests see the internals of both, so the namespace follows the assembly (`#if GRAINWIRE_CLIENT` picks
`GrainWire.Client.Internal`, else `GrainWire.Server.Internal`).

* `MessagePackCode`: the format bytes, and span writers for integers and headers (`WriteInteger`, `IntegerLength`,
  `WriteStringHeader`, `WriteMapHeader`, `WriteArrayHeader`).
* `JsonToMessagePack.Convert(ReadOnlySpan<byte> json, ref PooledBytes output)`: one pass with `Utf8JsonReader`
  (`MaxDepth` 512). MessagePack containers carry their count in front, which JSON does not know until the end: a
  container starts with a one-byte header, and when it closes with more than 15 entries its bytes are moved up by
  2 or 4 to make room for the wider header. Containers of 15 or fewer, nearly all of them, cost nothing. The open
  containers are a stack of (offset, count) on the stack up to 64 levels, rented beyond. The whole input is checked
  with `Utf8.IsValid` once (vectorised) instead of string by string. Throws `JsonException` for input that is not
  one JSON value.
* `MessagePackToJson.TryConvert(ReadOnlySpan<byte> messagePack, ref PooledBytes output, int maxOutputBytes, out int consumed)`
  returns `Ok`, `Malformed`, `NotJson` or `TooLarge`. Never throws, never recurses (an explicit stack of remaining
  counts, 64 levels), never reads past the span, and never allocates by a declared length: an `array 32` that
  claims four billion entries fails when the bytes run out. Strings are checked with `Utf8.IsValid` and written
  with the relaxed escaping (non-ASCII as it is). A companion `TrySkip` passes over one value with the same checks,
  so that after `NotJson` in `d` the rest of the envelope can still be read.
* `MessagePackReader` (ref struct): `TryReadMapHeader`, `TryReadString` (the UTF-8 span), `TryReadInteger`
  (every integer form; out of `long` range is a failure), `TryReadBoolean`, `TryReadNil`, `TrySkip`.
* `PooledBytes`: a growable buffer on `ArrayPool<byte>.Shared` with random access (for the header patch), returned
  by `Dispose`.

### Gateway (`src/GrainWire.Server`)

* `GrainWireGatewayOptions.MessagePack` (`bool`, default `false`), documented like `UserChannels`.
* `GatewayConnection.Format` (an internal `WireFormat : byte`), set in the constructor. It must not make the
  object larger (it sits beside the existing flags); checked by reflection as for #50.
* **Events.** `EventTemplate` takes the format. The MessagePack template is built like the JSON one: a head that
  ends with the key `seq`, and a tail with `h` and the converted `d`; `Length(seq)` and `Render(seq)` splice the
  integer in its smallest form. `PublishBatchAsync` makes each format's template on the first target that needs
  it, so a room with only JSON members on this gateway converts nothing and allocates nothing more than today, and
  a room with only MessagePack members makes no JSON template. The cost for the JSON path is one compare for each
  delivery.
* **Replies, snapshots, notices** (`Envelopes`). The JSON is rendered as today into a pooled buffer and converted
  whole. The loops that leave out the oldest events of a catch-up or a page until the message fits measure the
  MessagePack bytes, since the MessagePack form can be the larger one. The JSON path keeps its code and its
  allocations. Notices sent to several connections (`Envelopes.Notice`, the close notice of a lease renewal) are
  made once for each format on first use.
* **Requests.** `ClientMessage.TryParse(payload, format, maxPayloadBytes, out message)` and
  `ClientMessage.ReplyTarget(payload, format)`. The MessagePack path reads the envelope directly with
  `MessagePackReader`, without a document and without copying, and converts `d`, `options` and `data` straight
  into the byte array the room gets (today's JSON path goes through a string). It follows the JSON reader rule for
  rule: unknown fields ignored, the last of a repeated field counts, `cmd` 1 to 128 characters, `ri` and `se` up to
  64, `noreply` and `create` only for `true`, `nil` as absent. The two readers are tested from one table of cases.
  `NotJson` and `TooLarge` set `ClientMessage.BadData` (the reason), which `HandleAsync` answers with
  `bad-payload` before it calls a room.
* **A reply for another connection.** `SendToClient` hands an answer to the same player's newer connection with the
  same client id. It now does so only when that connection has the same format; otherwise the answer is dropped and
  the client's re-sent request gets the recorded outcome, as when there is no such connection.
* **Check while there:** a JSON message whose `cmd` or `d` holds a string that is not UTF-8 makes `GetString` or
  `GetRawText` throw `InvalidOperationException`, which `TryParse` does not catch, so it would reach the request
  pump's Error log. If a test confirms it, `TryParse` catches it and drops the message as malformed, with that test.

### .NET client (`src/GrainWire.Client`)

* `GrainWireClientOptions.Format` and `GrainWireClient.Format` (what the current connection was granted).
* Requests stay JSON bytes inside the client and are converted when they are published, because a request that
  waits for its reply is sent again after a reconnect, and that connection may have another format.
* Each connection attempt has its own message handler that knows that connection's format, set from the CONNACK
  before the inbox is subscribed. A MessagePack message is converted whole into a pooled buffer and given to the
  existing `InboxParser`: the app-facing type is `JsonElement`, so JSON text of the payload has to be made in any
  case, and one parser cannot drift from itself. What cannot be converted is dropped, as malformed JSON is.

### TypeScript client (`clients/ts`)

* `src/msgpack.ts`: `decode(bytes): unknown` and `encode(value): Uint8Array`, no dependency.
  * `decode` gives exactly what `JSON.parse` gives for the JSON form: 64-bit integers as the nearest double, the
    last of a repeated key, and a key named `__proto__` as an own property (`Object.defineProperty`), never the
    prototype. `bin`, `ext` and non-string keys throw, and the message is dropped.
  * `encode` follows `JSON.stringify` step by step (`toJSON`, boxed primitives, `undefined`, functions and symbols
    left out of objects and `null` in arrays, non-finite numbers `null`, `BigInt` and cycles a `TypeError`), so a
    payload means the same in both formats. A number that `JSON.stringify` spells as a whole number of up to 64 bits
    becomes that integer, any other number float 64.
* `ConnectOptions.format`, `client.format`; the URL gets the parameter; the CONNACK decides.
* A pending request keeps its payload in the format it was first sent in and is converted if a reconnect changes
  the format.

### Benchmark (`bench/GrainWire.Bench`)

`run --format msgpack`: the gateways are started with `MessagePack` (set by reflection, as `MaxOutgoingBytes` is,
so the same source builds against older versions; the codec files are linked only when they exist), and the
simulated players ask for it, convert what they send and receive, and count the bytes they receive.

## Performance and memory

| Path | JSON connection | MessagePack connection |
|---|---|---|
| Event fan-out | One more compare for each delivery | One conversion of `d` for each event on a gateway; each member's copy is one array, as in JSON |
| Reply, snapshot | Unchanged | JSON render into a pooled buffer, one conversion pass, one array |
| Request | Unchanged | No document, no string; `d` converted into the one array the room gets |
| Idle connection | No more bytes | No more bytes |
| .NET client | Unchanged | One conversion pass each way, on pooled buffers |

Measured for the pull request, in `docs/benchmarks.md` (commit, machine, method, run counts, every number):
1. **JSON is not slower.** `main` against the branch with JSON clients, default collector, medians of three runs,
   sets in the order main, main, branch, main: latency and CPU. Bytes allocated from runs with
   `DOTNET_GCDynamicAdaptationMode=0`.
2. **What MessagePack costs and saves.** The branch with JSON clients against the branch with `--format msgpack`,
   the same way: bytes received for each event and snapshot, gateway and silo CPU, latency, bytes allocated.
3. A table of message sizes in both formats for the golden examples, since the benchmark's payloads are mostly
   padding text and show the smallest saving.

## Tests

* **Codec (.NET):** the golden files both ways; every first byte `0x00` to `0xff` with its body cut at every
  length; declared lengths beyond the input; depth 64 and 65; the output bound at the bound and one over; seeded
  random bytes (never throws, always ends); random JSON documents round-trip to an equal document; both directions
  agree with MessagePack-CSharp.
* **Gateway, over real MQTT:** negotiation (off and asked, on and asked, on and not asked, unknown value, repeated
  parameter, other parameters present); a JSON and a MessagePack member in one room get the same events, presence,
  kept events, snapshot with catch-up, history page, close notice and replies; the user channel; events held for a
  join; a reply held for a close notice; the rate-limit and too-many-requests replies; every case of decision 3;
  JSON sent on a MessagePack connection and the reverse; an event within `MaxOutgoingBytes` in one format and over
  it in the other; a catch-up cut to fit in MessagePack bytes; decision 6 with a room whose serializer writes
  invalid JSON; a newer connection of another format does not get the older one's reply.
* **.NET client:** the golden files; the main integration scenarios in both formats; a gateway that does not offer
  it; a reconnect that changes the format with a request waiting; malformed MessagePack from the server.
* **TypeScript:** the golden files; fast-check properties (`decode(encode(v))` equals
  `JSON.parse(JSON.stringify(v))`; agreement with `@msgpack/msgpack` both ways); `__proto__`; integration tests in
  MessagePack, a typed contract room among them.
* **Browser:** the chess server offers MessagePack, the web client asks for it when the page URL says so, and one
  Playwright game runs over it, which proves binary publishes in a real browser. All existing browser tests run
  unchanged on JSON.
* Before the pull request: `dotnet build -c Release` with 0 warnings, `dotnet test`, `npm run typecheck` and
  `npm test`, the chess and Blazor browser tests, the Python rules tests.

## Docs in the same pull request

`docs/protocol.md` and `docs/protocol-golden/msgpack/`; a dated amendment design
(`docs/specs/2026-12-22-messagepack-amendment-design.md`, amends the envelope section of the GrainWire design) and
this plan as built (`docs/plans/2026-12-22-messagepack.md`); `docs/rooms.md` (the payload format);
`docs/api-reference.md` (gateway and client options); `docs/security.md` (the new reader's limits and refusals);
`docs/benchmarks.md`; `README.md`, `clients/ts/README.md`; `CHANGELOG.md`; `AGENTS.md` (the map: `src/Shared`).

## What does not change, and what is left out

* **Unchanged:** `IRoomSerializer` (still JSON), `RoomGrain`, the grain contracts, storage, `GrainWire.Contracts`
  and its generator (the TypeScript types are the same in both formats), `GrainWire.Rules` and the rules protocol
  (a rules service always gets JSON), the dashboard, the guarantees. There is no Python client; the Python rules
  sample is a rules service.
* **Left out:** room serializers that write other bytes; binary values and timestamps in payloads; shorter or
  positional envelopes; compression; a public way to add a format; choosing the format in CONNECT; a metric tag
  for the format; the samples other than the one chess browser test.

## Deviations from the plan

**Gateway**

* **Where `bad-payload` comes in.** A well-formed message that JSON cannot carry is answered after the check for an
  unknown room type and before any room is called, for commands and for every `sys` request. The first problem of a
  message counts, and a later field of the same name does not take it back. Such values in a field the gateway does
  not know are ignored. A key of the message itself that is not a string is refused in the same way.
* **Levels.** A payload may have 63 levels, not 64: the message around it is one of the 64 that `JsonDocument` allows.
  This makes the limit the same as for a client in JSON.
* **The integers of the envelope.** The plan says that a float in `seq` or the history numbers is treated as `3.0` is
  in JSON. Built so: `seq` is then unusable, and `h`, `before` and `limit` get `bad-payload`.
* **Decision 6 as built.** An event that cannot be converted is skipped for the MessagePack members only and logged once.
  A reply or a snapshot that cannot be converted is not sent and is logged each time: the request of that client ends
  with its outcome unknown, which is true for it, where an error would say that the command had failed. A close notice
  that cannot be converted still takes the connection out of the room. Half of a surrogate pair, escaped in the JSON,
  cannot be converted either.
* **Kept events, one by one.** At first one kept event that cannot be converted kept back the whole snapshot or page it
  was in, and every retry met it again. Now a catch-up starts after the last such event, with `gap`, and a page leaves
  out that event alone and keeps its `next`. This comes before the cut to `MaxOutgoingBytes`. The gateway logs an error
  for each message it makes this way, with how many events are missing and the type and history position of the newest
  that cannot be converted. The events are looked at one by one only after the conversion of the whole message has failed.
* **`MaxOutgoingBytes`.** An event can be over the limit in one format only. Each connection is judged by the bytes of its
  own format.
* **The bug the plan suspected was there.** A JSON message with bytes that are not UTF-8, or with half of a surrogate pair
  escaped in `cmd`, `ri`, `se` or a field name, made the gateway throw while it read the message. It is now malformed: dropped
  and counted as `bad_payload`.

**Codec**

* The JSON is written by hand, not with `Utf8JsonWriter`: strings are copied as they are, with only the escapes JSON
  requires.
* `PooledBytes` also has `WrittenMemory` (the .NET client publishes from it) and `GetMemory` (a `Utf8JsonWriter` writes
  into it).

**.NET client**

* A request that MessagePack cannot carry, for example with the number `1e400`, fails with `NotSentException` when no
  earlier attempt can have reached the server.
* A URL that names `gw-format` itself is left as it is.
* A message whose JSON would be larger than 8 times `MaxIncomingMessageBytes` is dropped.
* Each connection attempt reads its messages in its own format, so a late message of an old connection is not read in the
  format of the next.

**TypeScript client**

* A pending request keeps its payload in the format it was made in and is converted for each publish on a connection of the
  other format; the original is kept.
* A URL that names `gw-format` itself is left as it is. A `path` in the `mqtt` option replaces the URL's path and query,
  this parameter too. A `format` that is neither value makes `connect` reject with `RangeError`.
* **Whole numbers beyond 2^53.** The plan had only safe integers become integers. A larger one, such as a timestamp in
  nanoseconds, then reached the room as `1.7E+18`, which a handler that takes a `long` cannot read. `encode` now writes
  the integer that `JSON.stringify` spells when it fits 64 bits.
* **The order of getters and `toJSON`.** `encode` writes each value before it reads the next one, as `JSON.stringify`
  does, and moves a map's entries up when its header turns out to need more than a byte.
* `decode` reads text and depth as the JSON path of the browser does: it shows U+FFFD for bytes that are not UTF-8, and
  has no limit of 64 levels.
* Fixed on the way: a message that is the JSON value `null` threw inside the MQTT library's event handler. It is dropped.

**Benchmark, sample and tests**

* `--format msgpack` applies to `run`. `idle` and `drops` stay on JSON.
* The report of `run` also gives the average bytes of an event and of a snapshot as received.
* The chess web client asks for MessagePack when the page's address has `?wire=msgpack`.
* The integration tests of the TypeScript client run as a whole in both formats, and not only a selection.
