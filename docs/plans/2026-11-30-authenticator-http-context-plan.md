# The WebSocket request's HttpContext for authenticators: implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An `IConnectionAuthenticator` can read the `HttpContext` of the WebSocket request while it runs, and
not after.

**Architecture:** `ConnectionAuthContext` gets one property. The gateway sets it from MqttWire's
`MqttConnectRequest.HttpContext` and takes it away in a `finally` around the call to the authenticator. Nothing
is added to a connection's state. The origin check is ASP.NET Core's, documented in `docs/security.md`.

**Tech stack:** .NET 10, C# 14, ASP.NET Core, `MqttWire.Server 0.1.0-preview.3`, xUnit, MQTTnet's client in
the tests.

**Spec:** [the amendment design](../specs/2026-11-30-authenticator-http-context-amendment-design.md)
([issue #12](https://github.com/mo-esmp/grainwire/issues/12))

## Global constraints

- No new package, no new gateway option, no MqttWire type on the public API.
- No change to `clients/ts`, `src/GrainWire.Client`, the wire format or the samples.
- No object is allocated for a CONNECT that was not allocated before (the context itself grows; see the
  design, section 5), and `GatewayConnection` gets no field.
- `AGENTS.md` and `.editorconfig`: no `var`, target-typed `new`, braces everywhere, XML documentation on every
  public member, test names are sentences, every wait in a test is bounded.
- `dotnet build -c Release` with 0 warnings and `dotnet test -c Release` green before every commit. A commit
  message is one imperative sentence ending with a period, with no co-author trailer.

## Review focus

1. **An authenticator that throws.** The context is taken away all the same, and the client gets `0x88`.
   Test in task 2.
2. **A client that goes away while the authenticator is still waiting.** The context is taken away when the
   call ends. Test in task 2.
3. **A context built by hand, without an `HttpContext`.** Reading it throws `InvalidOperationException`, not
   `NullReferenceException`. Test in task 1.
4. **`HttpContext = null` in an initializer.** `ArgumentNullException` at once. Test in task 1.
5. **An `Origin` that differs only in scheme or port from the allowed one.** It is refused: ASP.NET Core
   compares the whole value. `docs/security.md` says to write the origin exactly as the browser sends it
   (task 3); the test in task 2 refuses another origin.

---

### Task 1: `ConnectionAuthContext.HttpContext`

**Files:**
- Modify: `src/GrainWire.Server/Authentication/ConnectionAuthContext.cs`
- Create: `tests/GrainWire.Tests/ConnectionAuthContextTests.cs`

**Interfaces (produces):**
- `public HttpContext HttpContext { get; init; }` on `ConnectionAuthContext`. The getter throws
  `InvalidOperationException` when no context was set or it has been taken away; the `init` accessor throws
  `ArgumentNullException` for `null`.
- `internal void ReleaseHttpContext()`: takes the context away; may be called more than once.

- [ ] **Step 1: write the failing tests** in `ConnectionAuthContextTests`:
  - `A_context_created_with_the_requests_http_context_returns_it`: `Assert.Same(http, context.HttpContext)`
    for a `DefaultHttpContext`.
  - `A_context_created_without_an_http_context_throws_when_it_is_read`: `Assert.Throws<InvalidOperationException>`.
  - `The_http_context_cannot_be_read_once_it_has_been_taken_away`: after `ReleaseHttpContext()` (called twice)
    the getter throws `InvalidOperationException`.
  - `A_null_http_context_is_refused`: `Assert.Throws<ArgumentNullException>` for `HttpContext = null!`.
- [ ] **Step 2: run them and see them fail to compile** (`dotnet test tests/GrainWire.Tests -c Release --filter "FullyQualifiedName~ConnectionAuthContextTests"`).
- [ ] **Step 3: implement.** A `volatile HttpContext?` field, so that a thread the authenticator leaked the
  context to sees that it is gone. XML documentation as section 5 of the design asks, and for the members of
  the class that have none.
- [ ] **Step 4: run the tests and see them pass.**

### Task 2: the gateway passes the context on and takes it away

**Files:**
- Modify: `src/GrainWire.Server/Internal/Gateway.cs` (`OnConnectAsync`)
- Modify: `tests/GrainWire.Tests/Support/TestNodes.cs`
- Create: `tests/GrainWire.Tests/AuthenticatorHttpContextTests.cs`

**Interfaces:**
- Consumes: `ConnectionAuthContext.HttpContext`, `ReleaseHttpContext()` (task 1).
- Produces: `TestNode.StartSiloWithGateway(TestClusterInfo cluster, bool primary, Action<GrainWireGatewayOptions>? gateway = null, Action<IServiceCollection>? services = null, Action<WebApplication>? app = null)`.
  `services` runs after `AddGrainWireGateway`, `app` after `MapGrainWire` and before the host starts.

The test class has its own node (`IAsyncLifetime`, one silo with a gateway in its own `TestClusterInfo`):

- cookie authentication (`AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie()`),
  and `GET /sign-in/{player}` that signs the player in with the claim `ClaimTypes.NameIdentifier`;
- `AddWebSockets(o => o.AllowedOrigins.Add("https://app.example"))`;
- an authenticator that keeps every `ConnectionAuthContext` by client id, counts its calls, and decides in
  this order: the header `X-Test-Throw` throws `InvalidOperationException`; the header `X-Test-Wait` waits
  on `Task.Delay(Timeout.Infinite, cancellationToken)`; an authenticated `HttpContext.User` succeeds as its
  name identifier; the header `X-Test-Player` succeeds as its value; anything else fails with `"Sign in first."`.

- [ ] **Step 1: write the failing tests** (MQTTnet's client through `TestClient.ConnectAsync`, headers with
  `WithWebSocketServer(o => o.WithUri(url).WithRequestHeaders(...))`, no MQTT password that means anything):
  - `A_client_that_signed_in_with_a_cookie_is_the_player_the_cookie_names`: sign in as `alice` with
    `HttpClient`, connect with the `Cookie` header and the MQTT user name `someone-else`; the CONNACK's
    `gw-player` is `alice`.
  - `An_authenticator_reads_a_header_of_the_websocket_request`: `X-Test-Player: bob` gives `gw-player` `bob`.
  - `A_connection_that_the_request_does_not_identify_is_refused`: `ConnectRefusedException` with
    `MqttClientConnectResultCode.BadUserNameOrPassword` and the reason `Sign in first.`.
  - `The_http_context_is_taken_away_when_the_authenticator_returns`: after a successful connect, and after a
    refused one, reading `HttpContext` on the kept context throws `InvalidOperationException`.
  - `The_http_context_is_taken_away_when_the_authenticator_throws`: refused with `ServerUnavailable`; the
    kept context throws.
  - `The_http_context_is_taken_away_when_the_client_leaves_while_the_authenticator_waits`: a client with a
    1 s timeout gives up; within a bounded wait the kept context throws.
  - `A_websocket_request_from_another_origin_is_refused_before_the_authenticator_is_asked` (a theory:
    `https://evil.example`, and the allowed origin with another scheme, with a port and with a slash at the
    end): a `ClientWebSocket` with the sub-protocol `mqtt`, that `Origin` and `CollectHttpResponseDetails`
    fails with HTTP 403, and the authenticator's call count is unchanged.
  - `A_websocket_request_from_the_allowed_origin_or_with_no_origin_connects`.
- [ ] **Step 2: add the `services` and `app` parameters to `TestNode`**, run the tests and see the ones that
  read `HttpContext` fail with `InvalidOperationException` reaching the gateway as `0x88`.
- [ ] **Step 3: implement in `Gateway.OnConnectAsync`:** build the context before the `try`, with
  `HttpContext = request.HttpContext`; call `ReleaseHttpContext()` in a `finally`.
- [ ] **Step 4: run `AuthenticatorHttpContextTests` and `GatewayTests` and see them pass.**
- [ ] **Step 5: `dotnet build -c Release` with 0 warnings; commit tasks 1 and 2** with the design and this
  plan: `Pass the WebSocket request's HttpContext to authenticators.`

### Task 3: documentation

**Files:**
- Modify: `docs/security.md`, `CHANGELOG.md`

- [ ] **Step 1: `docs/security.md`.** A line in "Before you go live" for an authenticator that trusts
  cookies. A new part of "Authentication", "Cookies, headers and the signed-in user", with every point of
  section 6 of the design; the example authenticator and its registration compile against the API of task 1
  and use the same calls as the test node of task 2. The origin is written exactly as the browser sends it:
  scheme, host and port, with no slash at the end.
- [ ] **Step 2: `CHANGELOG.md`.** An entry under `GrainWire.Server` of `0.1.0-preview.1`.
- [ ] **Step 3: commit:** `Document cookie and header sign-in for the gateway.`

### Task 4: verify and open the pull request

- [ ] **Step 1:** `dotnet build -c Release` (0 warnings) and `dotnet test -c Release`.
- [ ] **Step 2:** `cd clients/ts && npm ci && npm run typecheck && npm test` (its tests run against the
  gateway through `tests/GrainWire.TestHost`), and the chess sample's browser test.
- [ ] **Step 3:** push `feat/authenticator-http-context` and open the pull request
  `#12 - Pass the WebSocket request's HttpContext to authenticators` with `Closes #12`. Check CI on Linux.
