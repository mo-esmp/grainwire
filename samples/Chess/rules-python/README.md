# Chess rules in Python

The rules of the chess sample, written in Python and run as a small HTTP service. The rules room in
[`Chess.BridgeServer`](../Chess.BridgeServer) calls it for every room operation and applies what it decides.
The contract between them is [the rules protocol](../../../docs/rules-protocol.md); this page says what is
particular to chess and to this service.

- [`chess_rules.py`](chess_rules.py): the game. One function, `decide(request) -> decision`. The rules of chess
  come from [python-chess](https://python-chess.readthedocs.io).
- [`server.py`](server.py): `POST /decide` and `GET /health`, on Python's standard library. It checks the
  signature of every request when `RULES_SECRET` is set.
- [`test_chess_rules.py`](test_chess_rules.py): the rules tested without a server or a room.
- [`test_server.py`](test_server.py): the signature check, against the example in
  [`docs/rules-golden/signature.json`](../../../docs/rules-golden/signature.json).

## Run it

You need Python 3.11 or later.

```bash
cd samples/Chess/rules-python
```

```bash
python -m venv .venv
```

Activate it (`.venv\Scripts\activate` on Windows, `source .venv/bin/activate` elsewhere), then:

```bash
pip install -r requirements.txt
```

```bash
python server.py
```

It listens on <http://127.0.0.1:5310>, and the room posts to `http://localhost:5310/decide`. Then start the
server: see [the chess sample's README](../README.md#rules-in-python).

Tests:

```bash
python -m unittest
```

## Signed requests

With the environment variable `RULES_SECRET` set, the service answers only requests signed with that secret:
it checks `GrainWire-Signature` over the bytes it received, and refuses a `GrainWire-Timestamp` more than five
minutes from its own clock. Anything else gets `401`, and the room undoes the operation. Give the server the same
secret as `Rules:Secret`; it must be at least 32 characters.

```bash
RULES_SECRET=a-secret-of-at-least-32-characters-0123 python server.py
```

Without `RULES_SECRET`, the service answers anyone who can reach it. It listens on `127.0.0.1` only by default;
keep it so, or set a secret, when it is reachable from other machines.

## What chess decides

- **Seats.** The first player to join is `white`, the second `black`, everyone after them a `spectator`. The
  second join starts the game and the white clock (`schedule` of the deadline `flag`).
- **Commands.** Only `move` and `resign` exist, and only `white` and `black` may send them, going by `input.role`;
  others get the code `forbidden`. Any other name gets `unknown-command`. An illegal move gets `illegal-move`, a
  move out of turn `not-your-turn`, and either command outside a game `not-playing`.
- **Clocks.** The mover's clock is charged from the time in `now` of the request, never from this machine's clock.
  The deadline `flag` ends the game on time.
- **Leaving.** A player whose grace period runs out (`left`) loses the game. A spectator leaving changes nothing.
- **Views.** Chess hides nothing, so the state is everyone's view (`"stateIsPublicView": true`, `"views": {}`).
  The state has a `serverNow` field for the clients' clocks, and the decision says `"clockField": "serverNow"` so
  that the room sets it to its own clock in each snapshot it sends.
- **Rejoin and presence** change nothing: a returning player keeps their seat.

## How it fits

The service keeps nothing between calls: the state comes with every request, so any copy of the service can
answer any call, and it can be restarted at any time. It never reads the clock and never talks to players; it
returns effects, which the room sends only after the operation commits.

The room keeps at most 16 connections open to the service (`Rules:MaxConcurrentCalls`) and closes idle ones after
15 seconds; `server.py` closes a connection idle for 30. So the service never holds more than that many workers per
server, and a burst of traffic does not leave idle threads behind.

## In another language

Anything that serves [the rules protocol](../../../docs/rules-protocol.md) works: Java, Go, Node.js. Point
`Rules:Url` at it. The room does not change.
