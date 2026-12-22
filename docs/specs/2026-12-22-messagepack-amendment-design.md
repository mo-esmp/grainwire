# MessagePack as an opt-in wire format: amendment to the GrainWire design

Date: 2026-12-22
Status: built in the pull request for issue [#51](https://github.com/mo-esmp/grainwire/issues/51). The plan, with
the decisions and their reasons, is [2026-12-22-messagepack.md](../plans/2026-12-22-messagepack.md).
Amends: section 7.5 (Protocol: topics and envelope) of [the GrainWire design](2026-11-15-grainwire-design.md).

## 1. What changes

A connection can carry its messages in MessagePack in place of JSON. The client asks when it connects, with
`gw-format=msgpack` in the query of the endpoint's URL. A gateway whose option
`GrainWireGatewayOptions.MessagePack` is on grants it with the CONNACK user property `gw-format: msgpack`, and the
connection is then in MessagePack in both directions until it ends. In every other case the connection is in JSON,
as before. No connect is refused over the format.

The messages are the same. A message in MessagePack is the MessagePack form of the JSON message that 7.5 defines,
with the same fields, names, order and values. JSON stays the default, and clients of both formats share a room.

## 2. The GrainWire design

- **7.5, envelope.** "Envelope (JSON by default, via `IRoomSerializer`)" becomes: *envelope (JSON, or MessagePack for a
  connection that asked for it and was granted it)*. The example and the table of fields hold for both.
  `IRoomSerializer` does not choose the envelope's format. It writes and reads the payload, `d`, and must produce
  JSON for every room; the gateway converts between that JSON and MessagePack at the edge. So:
  - rooms, their history, the command results they remember, storage, rules services and the dashboard hold and see
    JSON only, and a payload kept for one client can be sent to a client of the other format;
  - an event is converted once on a gateway, for all the MessagePack connections it goes to there, and not at all
    when there is none;
  - what a client sends in `d`, `options` and `data` reaches the room as JSON. A well-formed value that JSON has no
    form for (binary data, extension types, keys that are not strings, NaN, the infinities, too many levels) is
    answered `bad-payload` before a room is asked. Malformed MessagePack is dropped, as malformed JSON is;
  - a payload that a room wrote and that cannot be converted (not valid JSON, a number no double holds, half of a
    surrogate pair) is lost for the MessagePack connections only, with an error in the log. A kept event of this kind
    does not hold up the others: a catch-up starts after it, with `gap`, and a page of history leaves out that event alone.

- **Numbers.** On a connection in MessagePack a number with a fraction or an exponent, or a whole number beyond 64
  bits, travels as a double. The browser client writes the integer that `JSON.stringify` would spell when it fits 64
  bits, so that a room can read it as a `long` in either format.

- **`docs/protocol.md`** has the whole of it in section 9, and `docs/protocol-golden/msgpack/` the example files that
  the tests of the gateway and both clients read.

The topics of 7.5, the meaning of `ri`, `se`, `seq`, `at` and `cmd`, and the guarantees of 7.6 do not change. The
limits of 7.15 keep their values: `MaxPayloadBytes` is applied to the message as sent and to the JSON of its
payloads, and `MaxOutgoingBytes` to the bytes sent.

## 3. What it is not

- Not a choice of serializer. A room cannot write another format, and there is no public way to add a third one.
- Not a way to send binary data or timestamps: a payload holds what JSON holds.
- Not a gain in processor time. It saves bytes on the wire, and the gateway and the .NET client pay a conversion for it.
- Not compression, and not a shorter envelope: the field names are sent as they are.
