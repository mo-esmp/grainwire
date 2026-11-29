# Security Policy

## Supported Versions

| Version | Supported |
|---------|-----------|
| `main` and the latest 0.x pre-release | Yes |
| Earlier pre-releases | No |

GrainWire is in preview, and no package has been published yet. `GrainWire.Abstractions`,
`GrainWire.Server`, `GrainWire.Client` and `@grainwire/client` ship together at one version. A
fix lands on `main` and is released in the next pre-release of all four; it is not backported to
an earlier one.

## Reporting a Vulnerability

If you discover a security vulnerability, please report it responsibly:

1. **Do not** open a public issue, discussion or pull request.
2. Use [GitHub's private vulnerability reporting](https://github.com/mo-esmp/grainwire/security/advisories/new).
3. Include a description of the vulnerability, the version or commit, the part it is in (a room
   grain, the gateway, the .NET client or the browser client), the hosting mode (the gateway
   inside the silo, or separate gateway processes), steps to reproduce (the MQTT packets or the
   messages a client sends are the most useful), and its potential impact.

We will acknowledge receipt within 48 hours and aim to release a fix within 7 days for critical
issues. Once a fix is released, the advisory is published with credit to the reporter, unless
they ask not to be named.

## Security Model

GrainWire connects clients to rooms. The gateway decides what a connection may send and receive
on the MQTT side; the room grain decides what a command may do. The host decides who a player is
and what a room's rules are. [docs/security.md](docs/security.md) has the details and a checklist
for going live.

- **Identity comes from the connection.** The host's `IConnectionAuthenticator` turns what the
  client sent at CONNECT (the token arrives in the MQTT password field) into a `PlayerId`.
  Nothing in a message can change it. Without an authenticator, the `DevelopmentAuthenticator`
  trusts any user name; it logs a warning and refuses to start in the `Production` environment,
  unless the host sets `AllowDevelopmentAuthenticatorInProduction`. A host with that option set
  starts and trusts any user name: check that it is off in every deployment.
- **A connection subscribes only to its own inbox.** Wildcards, shared subscriptions and other
  players' inboxes are refused.
- **Clients cannot publish to each other.** A client may publish only commands to rooms, which
  go to the room grain and are never routed to another client. Retained messages are refused,
  and a Will message is treated like any other publish.
- **The room is the authority.** It re-checks membership, role and room identity on every
  command, so a kicked player's commands are refused even before every gateway has caught up.
  Rooms process one operation at a time, and send nothing until their state is committed.
- **Client ids are not shared.** A client id names an inbox, so the server never sends one
  player's client id to another.
- **Every connection is bounded.** The payload size, connections per player, rooms per
  connection, the command rate, pending requests, the outgoing queue, room creations per player
  and the members of a room all have limits, listed in
  [docs/security.md](docs/security.md#limits). A connection whose outgoing queue overflows is
  disconnected, and catches up from a snapshot when it comes back.

What GrainWire leaves to the host, and is not a vulnerability in GrainWire:

- **Authentication.** Validating tokens is the authenticator's job. A token is checked only when
  a connection is made: a connection that is open stays open after its token expires. A kick
  (`RoomGrain.Kick`) removes the player from that one room and sends them its closed notice; the
  connection stays open, and so does its access to the other rooms it has joined. GrainWire has
  no API that closes a connection, so a host that must cut someone off (at token expiry, for
  example) kicks them from every room they are in and makes its authenticator refuse their next
  connect.
- **Who may create and join a room.** By default every authenticated player may do both. Decide
  it in `OnCreate`, `OnJoin` and `OnRejoin`, and use unguessable ids for private rooms: anyone who
  knows a room's id can ask to join it.
- **What a player may see.** `GetSnapshot(viewer)` must return only what that player may see,
  and private events go through `SendTo`.
- **What a command carries.** GrainWire checks who sends a command, not its payload. Room
  handlers validate it.
- **Transport security.** GrainWire adds no encryption of its own. Tokens are sent as they are:
  serve the endpoint over HTTPS (`wss://`) only.
- **The origin of browser requests.** The gateway does not check the `Origin` header. A host that
  authenticates with cookies should check it in middleware before `MapGrainWire`.
- **Limits across processes.** The gateway's quotas (connections per player, rooms per
  connection, the command rate, pending requests and room creations per player) are per gateway
  process: a player connected to several gateways gets the allowance on each. A room's
  `RoomOptions.MaxMembers` is not: the room checks it before `OnJoin`, and members who arrive
  through every gateway count toward it. Enforce a hard global quota in `OnCreate` or `OnJoin`, and
  limit how many connections arrive and how fast with Kestrel's limits, ASP.NET Core rate
  limiting or a proxy in front.
- **The Orleans cluster and its storage.** Grain calls inside the cluster are trusted: anything
  that can reach the silos' ports can call room grains without going through the gateway. Keep
  silo-to-silo and client-to-silo traffic on a private network, and secure the storage provider
  that holds saved rooms.
- **What room code does** with the state, the payloads and the identities it accepts. The
  chess and chat samples are examples and are not hardened for production.
