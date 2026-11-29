# The client on MqttWire: amendment to "GrainWire on MqttWire"

Date: 2026-11-29
Status: decided by the owner on 2026-11-29, with [issue #8](https://github.com/mo-esmp/grainwire/issues/8)
Amends: [GrainWire on MqttWire](2026-11-19-grainwire-on-mqttwire-design.md), sections 5.6, 5.7, 5.10 and 7.
Sections 5 to 7 were added in the review of [pull request 18](https://github.com/mo-esmp/grainwire/pull/18):
the owner asked for the behaviour; its shape (the name `NotSentException`, `MaxReconnectDelay` as the measure of
a connection that lasts) is proposed by Claude for the owner to check.
Plan: [Step 3: GrainWire.Client on MqttWire's client](../plans/2026-11-29-step-3-client-on-mqttwire-plan.md)

The design was written before MqttWire's client existed. Building `GrainWire.Client` on it, as published in
`MqttWire 0.1.0-preview.3`, settled four things the design left open or did not foresee, and the review of the
change added three more. Everything else in the design stands.

## 1. The QoS enum (amends 5.6 and 5.10)

5.6 asks for "a small public enum for the three levels" and does not name it. It is
`GrainWire.Client.QosLevel`: `AtMostOnce = 0`, `AtLeastOnce = 1`, `ExactlyOnce = 2`. Its values are MQTT's
own numbers, so it maps onto MqttWire's `MqttQoS` by value, and no MqttWire type is on the public surface of
`GrainWire.Client`.

## 2. A limit on the size of an incoming message (amends 5.6 and 5.10)

MqttWire's client ends the connection when a packet arrives that is larger than its `MaxIncomingPacketBytes`,
1 MiB by default, and announces that limit to the server. MQTTnet's client had no such limit. The size of a
view, an event or a result is the app's, so GrainWire cannot promise that none reaches 1 MiB.

**New option:** `GrainWireClientOptions.MaxIncomingMessageBytes`, from 4,096 to 268,435,460 bytes, default
1,048,576, checked when the client is created and passed to MqttWire. The default is the same as the default
of the gateway's `MaxOutgoingBytes` (5.8, row 13), so a gateway and a client at their defaults agree. A packet
over the limit ends the connection, and the client reconnects as after any other loss.

This is the one change of behaviour of the step: before, the .NET client accepted a message of any size.

## 3. `ConnectTimeout` and MqttWire's connect deadline (amends 5.6)

MqttWire's `ConnectAsync` gives up after ten seconds on its own. `GrainWireClientOptions.ConnectTimeout`
(default 10 s) keeps accepting any positive value and keeps bounding the whole connection attempt: getting the
access token, connecting, and subscribing to the inbox. A value above 10 s therefore gives only the token
provider and the subscription more time. The option's documentation says so; no cap is checked.

## 4. `ScriptedGateway` is rebuilt in the client step (amends 5.7 and 7)

Section 7 puts the rebuilding of `ScriptedGateway` on MqttWire's server in the gateway step, and leaves the
client step a choice between serving the MQTTnet broker over WebSockets and holding `ClientProtocolTests`.
MqttWire's server was published before the client step started, so `ScriptedGateway` is rebuilt in the client
step, as 5.7 item 2 describes it. `MqttWire.Server` is referenced by the test project only. The assertions of
`ClientProtocolTests` do not change.

`MQTTnet.Server` and `MQTTnet.AspNetCore` still leave `Directory.Packages.props` in the gateway step: the
gateway and the test host use them until then.

## 5. A publish that is refused before it is sent (amends 5.6)

5.6 says "a publish that fails at once is treated as not sent, and the existing retry timer re-sends the
request". That is right for a refusal that passes (not connected, the server's Receive Maximum reached, the send
queue full, no free packet identifier). It is wrong for one that cannot pass on the connection: the QoS of
`CommandQoS` is above the server's Maximum QoS, or the packet is over the server's Maximum Packet Size. Such a
request was re-sent in vain until `RequestTimeout`, and its caller was then told that the outcome is unknown,
although it is known: nothing was sent.

**New:** `NotSentException`. A request that this connection will never take is failed with it at once, **if no
earlier attempt can have reached the server**. A request that was handed to a connection before, and is refused
on a later one, keeps the rules of 5.6: it stays pending until its reply or its deadline, and then ends as
`OutcomeUnknownException`, because the first attempt may have arrived. `Room.Send`, which has no reply to wait
for, throws `NotSentException` for the same refusals.

The TypeScript client publishes at QoS 1 only. It gets the same rule with `commandQos`, in the gateway step.

## 6. When the reconnect back-off starts again (amends 5.6)

Both clients started the back-off again on every successful connect. A connection can be made and be of no
use: the server ends it as soon as a room is joined again, because that room's snapshot is larger than the
client accepts (section 2), or larger than the gateway's `MaxOutgoingBytes` (5.8, row 13). The handshake and
the inbox subscription succeed every time, so such a client reconnected at the shortest delay for ever, and
took its other rooms down with it each time.

**Changed, in both clients:** the back-off starts again only when the connection that ended had lasted at
least `MaxReconnectDelay` (`maxReconnectDelayMs`). A connection that ends sooner keeps the delay it had
reached. Connections that keep ending early are then made no more often than about once per
`MaxReconnectDelay`, whatever ends them; and no new option is needed.

## 7. The acknowledgement of a publish nobody waits for (open: mo-esmp/mqttwire#53)

`GrainWireClient` does not await `PublishAsync`: it waits for the room's reply, not for the PUBACK. In
`MqttWire 0.1.0-preview.3` the object that completes a QoS 1 or 2 publish goes back to its pool only when the
result is read, so every such publish allocates a new one. Reading the result in GrainWire would cost a
continuation on the thread pool for every acknowledgement, which is no better. The fix is MqttWire's: a publish
that returns its immediate status and recycles its completion on the acknowledgement when no caller wants the
result. That is [mo-esmp/mqttwire#53](https://github.com/mo-esmp/mqttwire/issues/53). GrainWire moves to it
when a package with it exists (issue #8: a fault in MqttWire is fixed in MqttWire, never patched around here).

## Left as the design has it

- The TypeScript client's `commandQos` and `inboxQos` (5.6, 5.10) come with the gateway step, where the
  gateway starts to honour QoS (5.8, rows 11 and 12). Until then they would change nothing a client sees.
- The rows of `protocol.md` about QoS, and ADR 0003 (5.11), come with the gateway step and the write-up.
