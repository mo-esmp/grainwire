# Dashboard

`GrainWire.Dashboard` is a live page of the rooms that are active in a cluster, and the HTTP API behind it. It opens
with an overview: how much the rooms do, how fast, what fails, and which commands stand out. It lists the rooms of
every silo and what each one is doing, puts the rooms that need attention first, shows the latest problems, and opens
one room to show its state, members and deadlines. It asks the silos while someone looks, and
keeps nothing but its answers, for a second. It changes no room, and it wakes no room that has gone to sleep.

The rooms keep what it shows in every silo that calls `AddGrainWire()`. That costs at most 256 bytes for each active
room, a few counters for each command a room class declares, and at most about 8 MB for the problems of a silo,
whether a dashboard is mapped or not.

## Adding it

Add the package `GrainWire.Dashboard` to an ASP.NET Core host that is a silo or an Orleans client of the cluster
(see [Where it runs](#where-it-runs)). Then:

```csharp
using GrainWire.Dashboard;

builder.Services.AddGrainWireDashboard();
...
WebApplication app = builder.Build();
app.MapGrainWireDashboard("/grainwire").RequireAuthorization("staff");
```

### It shows all of a room's state

**The dashboard shows all of a room's state.** By default that is the whole `State`: every player's hand in a card
game, and the private messages of a chat room that keeps them in its state. A room that holds what an operator must
not see overrides `GetInspectedState()`, and returns a copy without it, or `null` to show no state
([Private state](rooms.md#private-state)):

```csharp
protected override object? GetInspectedState() =>
    new { State.Table, Hands = State.Hands.ToDictionary(h => h.Key, h => h.Value.Count) };
```

### The page's address

The page is at `/grainwire/`; a request without the trailing slash is redirected there. The API is under
`/grainwire/api/v1/`. The path is `/grainwire` when you give none, and it must begin with a slash.
`MapGrainWireDashboard` throws `InvalidOperationException` when `AddGrainWireDashboard` was not called.
`RequireAuthorization("staff")` names your app's own authorization policy; [Who may open it](#who-may-open-it)
says what the dashboard needs.

## Who may open it

The dashboard is closed by default. In the `Development` environment it skips its own check: anyone who can reach
it may open it, unless the app adds a requirement of its own, which still applies there. Anywhere else every request
to it, the page and the API, is answered `403`, unless:

- **its endpoints carry an authorization requirement**: `RequireAuthorization(...)` on the builder that
  `MapGrainWireDashboard` returns or on a route group around it, or any other `IAuthorizeData`, such as an
  `AuthorizeAttribute` added to them. Your app's authorization middleware then decides who passes. Or:
- **`AllowAnonymousAccess` is set** in its options, for a page that is protected in another way.

These do not open it:

- **A fallback policy of your app** (`AuthorizationOptions.FallbackPolicy`). It is no requirement on the
  dashboard's endpoints.
- **An `AuthorizationPolicy` or an `IAuthorizationRequirementData` added as raw metadata** (`WithMetadata(...)`).
  Only `IAuthorizeData` counts, because ASP.NET Core refuses to run an endpoint that has it when no authorization
  middleware ran. With only a policy as metadata, an app on .NET 10 without that middleware would let anyone in. On
  .NET 11 ASP.NET Core refuses such an endpoint too: the request fails with a `500` that names the missing middleware,
  before the dashboard answers its `403`.
- **A requirement voided by `AllowAnonymous`.** `AllowAnonymous` on the endpoints, or on a group around them,
  lets anyone through the middleware, so the dashboard stays closed.

The first request it refuses logs a warning in the category `GrainWire.Dashboard` that says how to open it. It is
logged once for each host, so a page left open does not fill the log.

### An authorization policy

```csharp
using GrainWire.Dashboard;
using Microsoft.AspNetCore.Authentication.Cookies;

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options => options.LoginPath = "/sign-in");
builder.Services.AddAuthorization(options => options.AddPolicy("staff", policy => policy.RequireRole("staff")));
builder.Services.AddGrainWireDashboard();

WebApplication app = builder.Build();
app.MapGrainWireDashboard().RequireAuthorization("staff");
```

A `WebApplication` adds the authentication and authorization middleware itself when they are registered. The
sign-in page is your app's own. An operator who opens the dashboard without being signed in is sent to it.

### A cookie next to bearer tokens

An app whose API takes bearer tokens, for example with `AddJwtBearer`, cannot use them for the page: a browser
that opens it sends no token. Add a cookie scheme for the operators next to the bearer scheme, and name it in
the policy:

```csharp
builder.Services.AddAuthentication()   // next to the app's bearer scheme
    .AddCookie("staff", options => options.LoginPath = "/staff/sign-in");
builder.Services.AddAuthorization(options => options.AddPolicy("staff", policy => policy
    .AddAuthenticationSchemes("staff")
    .RequireAuthenticatedUser()
    .RequireRole("staff")));
```

When the cookie runs out while the page is open, the page's next question is redirected to the sign-in page, and
the page says "You are signed out".

### A proxy or a private network

```csharp
builder.Services.AddGrainWireDashboard(options => options.AllowAnonymousAccess = true);
```

Set it only when nobody but the operators can reach the page: a host of its own that listens only on a private
network, or a proxy that authenticates every request and that nobody can get around. `RequireHost(...)` does not
keep the page on a private port: it matches the `Host` header, which the client chooses.

## Where it runs

In any ASP.NET Core host that is part of the cluster:

- **A silo's host** (`UseOrleans`), as in the [one-process setup](hosting.md#one-process-the-default).
- **A host that is only an Orleans client** (`UseOrleansClient`), such as a [separate gateway](hosting.md#separate-gateways)
  or a host for the dashboard alone:

```csharp
using GrainWire;
using GrainWire.Dashboard;

builder.UseOrleansClient(client =>
{
    client.UseLocalhostClustering();   // or the cluster's clustering provider
    client.AddGrainWireClient();
});
builder.Services.AddGrainWireDashboard();
```

Every silo that hosts rooms needs `AddGrainWire()`, and nothing more. A silo without it starts and serves its rooms,
but the dashboard shows it as a silo that did not answer.

The host asks each silo for its part and merges the answers. It finds the silos in its own copy of the cluster's
manifest, and each silo that answers names the silos it knows to be active, so a client's copy, which can be up to a
minute old, is corrected. A silo without room types is not asked and not listed. [Hosting](hosting.md#the-dashboard)
covers each setup and a rolling upgrade.

## What it shows

The page asks each question again 2 seconds after its last answer, and never while its tab is hidden; shown again,
it asks at once. It has four places, each with its own address, so that a link to a room can be sent to a
colleague:

| Address | Shows |
|---|---|
| `/grainwire/#/` | The overview |
| `/grainwire/#/rooms?type=&search=&attention=&sort=` | The rooms |
| `/grainwire/#/rooms/{type}/{id}` | One room |
| `/grainwire/#/problems?type=` | The latest problems |

Beside each is the cluster: its id and how many silos answered. The silos that did not, and those on an older version,
are named above the place.

The page loads nothing from another site. It writes what comes from a room as text, never as HTML: player ids, room
ids, state and exception messages can hold what a player typed. It is dark, and it works with the keyboard and on a
narrow screen.

### The overview

At the top are the cluster's numbers: its rooms, members online, commands a second, the average time of a command, the
share of commands that failed, and the rooms that need attention. The average and the share are of the last minute.
Members online is the sum of each room's, not a count of people: a person in two rooms, such as a chat and their inbox,
is counted twice. While a silo is missing, the totals are marked as partial.

Below them:

- **Two charts** of the last 5 minutes: commands a second with those that failed, and the average time of a command.
  The pointer, or the arrow keys once a chart has the focus, reads the numbers of one moment. The same numbers are in a
  table at the end of the page.
- **Three lists of commands** of the last minute, at most five each: the most used, those that failed most, and the
  slowest on average. A command is named with its room type.
- **The rooms by type and the silos**, with members online and commands a second. A type opens the list of its rooms.
- **The latest problems**, the newest five.

A command's time runs from the start of its operation in the room to its commit, the save included. The wait for the
room's turn and the way through the gateway are not in it: those are in the [metrics](metrics.md). **Failed** means
that the room's code or the save threw. A command that the room refused is not a failure, as it is not a
[problem](#rooms-that-need-attention). Only commands that ran are in the average, the share and the lists; the rate
also counts those refused before they ran, such as one from a player who is not a member.

**The history is the page's own.** It begins when the page is opened and is gone when it is closed or reloaded: neither
the silos nor the host keep one. For days or weeks, and for alerts, collect the [metrics](metrics.md). The page works
out its rates for each silo, from two of its answers: a silo that is new, has restarted or was missing from the last
answer is left out until the next one.

### The rooms

The list can be filtered by room type, by a part of the room's id (ASCII letters in any case, other characters as
they are), and to the rooms that need attention, and sorted by attention, members, commands or the newest first. It shows at most 100 rooms, and how many
matched: "2 of 10,000 rooms". There are no further pages; with more rooms than that, filter. The problems place
likewise shows the latest 50 problems of all silos, newest first, and how many the silos keep.

Each user channel ([Rooms](rooms.md#a-channel-for-each-user)) is a room too, listed as `$user/<player id>` while the
player has it open, with its members and no state. Its id is the player id, whatever its characters.

A room is listed while it is active: from its activation, or from when a join starts to create it, until it closes,
goes to sleep or its silo stops. A room that is asleep is not listed. A room listed by two silos for a moment, after
a failover, is shown once, as the silo where it became active later has it.

Each row has the room's members online and members, how long it has been active, its commands, and what has been
running too long or its latest problem. Its commands, rejections and problems are counted since it became active. A
silo's totals do not go down when a room ends.

### Rooms that need attention

A room is **stuck** when one call has had its turn for more than 5 seconds: a command, a join, a deadline, a read
of its history, work it runs through `ExecuteAsync`, a look from the dashboard, or any other operation. What the
app's own grain methods and timers do outside `ExecuteAsync` is not seen; such a room does not answer when it is
opened. Being stuck is worked out when the list is asked for, and is in no counter.

A **problem** is something the developer or the operator should look at. A rejection is not one: refusing an illegal
move is the room doing its job, so rejections are only counted, and so is a payload the room cannot read
(`bad-payload`). The kinds are those of the metric `grainwire.room.problems` ([Metrics](metrics.md#problems)):

| Kind | When |
|---|---|
| `command` | A command handler or `OnCommand` threw, or its result could not be serialized |
| `hook` | `OnCreate`, `OnJoin`, `OnRejoin`, `OnPresenceChanged`, `OnPlayerLeft` or `OnDeadline` threw |
| `execute` | Work that the room's own code ran through `ExecuteAsync` threw |
| `snapshot` | `GetSnapshot` threw, or its result could not be serialized |
| `save` | A write of the room's record, or of a block it stores, failed |
| `reload` | The saved state could not be read back after a failure |

A problem has its time, kind, the name of the command or hook, the player who sent the command, and the exception's
type, message (at most 500 characters) and stack trace (the rest of 4,000 characters). Each silo keeps the latest
1,000 problems of all its rooms in memory, and at most 10 of one room, so that one failing room cannot push out the
others. A problem stays when its room closes, until newer ones push it out, and is gone when its silo stops. A room's
count of problems can therefore be higher than those that can still be read; the page shows both.

The attention order puts stuck rooms first, the longest stuck first; then rooms with a problem since they became
active, the latest first; then the rest, the last active first. "Needs attention" shows the first two groups.

### One room

A room shows its summary and silo, whether it is stored or in memory, its state as JSON, its members with role,
presence, time of joining and connections, its deadlines, how many kept events it has (not the events), and its
problems. It also says how the host's log lines name it, "logged as chess/#3f9a1c0e7b2d4a65", so that its lines can
be found although they do not hold its id ([Logs](security.md#logs)); with `GrainWireLogOptions.RawIds` that is its
id.

**A look is a turn of its own in the room.** It runs between the room's operations, never at the same time as one,
and starts none: it renews no lease, attaches no connection, changes nothing and does not count as activity. It is
queued on the room's activation as it is, so it never wakes a room that has gone to sleep and never keeps one awake;
a room that closes or goes to sleep meanwhile is "not active". While `GetInspectedState()` and the room's serializer run for it,
the look has the room's turn (`inspect`), so a look that hangs shows the room as stuck.

| What came of the look | The page shows |
|---|---|
| `ok` | The state |
| `no-answer` | The summary alone, and what has the room's turn: the room did not get to the look within 2 seconds |
| `state-failed` | Why the state could not be read or serialized, or is not JSON (at most 500 characters) |
| `state-too-large` | The size of the state: over 256 KB, it is not sent |
| `state-hidden` | That `GetInspectedState()` returned `null` |

One look waits in a room at a time, for the whole cluster: whoever asks while it waits gets the same one, so
refreshing the page adds nothing to a stuck room's queue. After a state over 256 KB, the room's state is not
serialized for a look again for 1 minute; the serializer makes the whole state before its size is known, and the room
waits while it does. A room with a large state returns something smaller from `GetInspectedState()`.

The state's numbers are shown as the room wrote them, however many digits they have. A browser older than Chrome
114, Firefox 135 or Safari 18.4 reads them as JavaScript numbers, so there a whole number beyond 2^53 or one with
more than about 17 digits may be shown rounded, and the page says so above the state. The API's answer has them
exactly.

The rest of the answer is bounded too. It lists the first 500 members and the 100 deadlines due first, with how many
there are; a text over 256 characters is cut, and the texts of the members and deadlines together take at most
256 KB, the deadlines first. The page says when something was left out.

The page asks for a room by its type and id in the query string, not the path, so any id comes back as it was: `.`
and `..`, which a browser would take out of a path, and a player id with a slash, which a server would leave encoded
there.

### When the page cannot answer

- **Signed out.** A redirect, a `401`, a `403`, or an answer below `500` that is not JSON, such as a sign-in page:
  the page says "You are signed out" and stops asking until it is reloaded.
- **A failure on the way.** When the host cannot be reached, or answers `500` or more with a body that is not JSON,
  as a proxy does while the host restarts, the numbers are marked as old, with the time of the last answer, and the
  page asks again 2 seconds later. So does any other answer the page cannot show, such as a `503` for too many
  questions. A room that is not active, or may be on a silo that did not answer, is said in words.
- **A question that is not valid.** After a `400` for the list, the page stops asking it until the filters or the
  place change.

## Silos that did not answer

Every answer names the silos missing from it, and the page says that its lists and totals are incomplete. A silo is
missing when:

- **it did not answer**: it was asked and failed, or did not answer within 3 seconds from when it was asked;
- **it is active, but no silo could say yet whether it has rooms**, because its description has not reached any of
  them; it is not asked;
- **it runs an older version** of GrainWire, as during a rolling upgrade; it has rooms but cannot be asked, and is
  listed apart.

A silo that the host knows of but no silo that answered knows is gone, and is not named. When no silo answered at
all, nothing corrects the host's own list: every silo the host knows that has rooms is named, as one that did not
answer or as one on an older version, and so is every silo of which the host cannot yet say whether it has rooms, as
one that did not answer.

**One question can take about 6 seconds**, not 3. Each silo has 3 seconds from when it is asked, and a silo first
named in another silo's answer is asked only when that answer arrives. For one room, the first silo that has it
answers, and the others are not waited for.

**A host that is only a client reaches the cluster through its silos.** Its calls go through the silos it is
connected to as Orleans gateways, so a silo that hangs can hold up the questions to others, and those look silent
too. The page cannot tell them apart. The dashboard of a silo's host, or the silos' own logs, can.

## The HTTP API

Under the mapped path, `GET` only, JSON with names in camelCase and values of enums in kebab-case. Times are in UTC,
in ISO 8601, and a silo is its address as Orleans writes it (`10.0.0.4:11111@500`). Text is UTF-8, written as its own
characters, not as `\u` escapes, and a state's numbers as the room's serializer wrote them. The version is part of
the path.

| Path | Returns |
|---|---|
| `api/v1/overview` | `cluster`; `silos`, each with `silo`, `at` (when it answered), `attention`, `commands`, `rejections`, `problems`, `types` (each with `type`, `rooms` and `online`) and `byCommand`, the commands that ran since the silo started (each with `type`, `name`, `count`, `rejections`, `failures` and `milliseconds`, the time of all of them together); `missing` |
| `api/v1/rooms?type=&search=&attention=&sort=&limit=` | `matched`, how many rooms matched; `rooms`, the best of them; `missing` |
| `api/v1/room?type=&id=` | `room`; `look`; `state`, `stateBytes`, `stateError`; `members` and `memberCount`; `deadlines` and `deadlineCount`; `truncated`; `keptEvents`; `problems`; `logId`, what this host's log lines write for the room's id; `missing` |
| `api/v1/problems?type=&limit=` | `matched`; `problems`, newest first; `missing` |

| Parameter | Values |
|---|---|
| `type` | A room type: only its rooms or problems; for `room`, the room's type, needed |
| `id` | For `room`, the room's id, needed. It is in the query string, not the path, since in a path ASP.NET Core leaves an encoded slash as it is and decodes the rest, and a user channel's id, the player id, can hold anything |
| `search` | A part of the room's id: ASCII letters in any case, other characters as they are |
| `attention` | `true` or `false` (the default), in any case and with spaces around it allowed: only the rooms that need attention |
| `sort` | `attention` (the default), `members`, `commands` or `newest` |
| `limit` | A whole number. Rooms: 1 to 500, 100 by default. Problems: 1 to 200, 50 by default |

The names in `byCommand` are those a room class declares a handler for. Every other name, which only a room that
overrides `OnCommand` takes, is counted under `_OTHER`, because clients choose those names. A silo on a version without
these counts sends an empty list. Two answers of one silo give what happened between them.

A room in a list (`room`, `rooms`) has `type`, `id`, `silo`, `incarnation`, `createdAt`, `activeSince`, `stored`,
`creating`, `members`, `online`, `commands`, `rejections`, `problems`, `lastActivity`, `running` (`kind`, `name`,
`seconds`, or null), `stuck`, and `latestProblem` (`kind`, `name`, `at`, or null). A problem has `at`, `kind`, `type`,
`id`, `incarnation`, `name`, `player`, `exception` (its type), `message` and `stackTrace`. A member has `player`,
`role`, `presence` (`online` or `reconnecting`), `joinedAt` and `connections`; a deadline has `name` and `dueAt`.
`missing` has `noAnswer` and `olderVersion`, each a list of silos.

| Status | When |
|---|---|
| `200` | The answer. One room is `200` when a silo has it, even if another silo did not answer. |
| `400` | The question is not valid: a `limit` that is not a whole number from 1 to the most, an unknown `sort`, an `attention` other than `true` or `false`, or a parameter given twice. |
| `403` | The dashboard is [closed](#who-may-open-it). |
| `404` | One room: every silo answered, and none has it. It is not active. |
| `503` | One room: none of the silos that answered has it, and a silo did not answer or runs an older version, so it may be there. Or 100 questions are being asked at once ("Too many questions at once."). Or the question failed on this host ("The cluster could not be asked."); the first such failure is logged at warning level. Or the host is stopping ("The host is stopping."), which is not logged. |

Every answer of the API other than `200` is `application/problem+json`, with `title`, `status` and, where there
is one, `detail`. A `404` or `503` for one room also has `missing`. Every answer of the API is marked `no-store`,
and the page's files `no-cache`. Every response of the dashboard's own endpoints, the page's files and its redirect
included, has a content security policy that allows nothing from another site and no inline script, and `nosniff`.
What the app answers before a request reaches them does not: its authentication and authorization (a `401`, a
`403` or a redirect to its sign-in page), and routing's `404` and `405`. The page's redirect has no body.

**Viewers of the same thing cost what one costs.** The host keeps each answer for 1 second under its question, and
then drops it, whether anyone asks again or not; a request for a question that is being asked waits for that answer.
It keeps at most 100 questions, those being asked included, and drops the oldest answer first. A question that fails
is not kept. A viewer who leaves stops waiting, and the question goes on for the others.
