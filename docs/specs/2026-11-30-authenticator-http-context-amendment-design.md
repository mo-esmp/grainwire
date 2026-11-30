# The WebSocket request's HttpContext for authenticators: amendment to "GrainWire on MqttWire"

Date: 2026-11-30
Status: approved by the owner on 2026-11-30, for [issue #12](https://github.com/mo-esmp/grainwire/issues/12).
The owner decided section 4 (the origin check is documented, not built); the rest was proposed by Claude.
Changed on 2026-11-30 after the owner's review of
[pull request 24](https://github.com/mo-esmp/grainwire/pull/24): the context is also taken away when the
call is cancelled (sections 2, 5 and 7), and section 5 says what a CONNECT allocates.
Plan: [The WebSocket request's HttpContext for authenticators](../plans/2026-11-30-authenticator-http-context-plan.md)
Amends: [GrainWire on MqttWire](2026-11-19-grainwire-on-mqttwire-design.md), section 5.10 (the row of
`GrainWire.Server`) and point 10 of section 10, which left this for later.

## 1. Intent

An authenticator sees only what the MQTT CONNECT carries. An app whose users sign in with a cookie, or that sits
behind a proxy that sets a header, has to fetch a token and send it as the MQTT password although the WebSocket
request already says who the user is. With this change an authenticator can read the WebSocket request: its
cookies, its headers, its `User`, and the services of its scope.

**Goals**

- `ConnectionAuthContext` gives the authenticator the `HttpContext` of the WebSocket request.
- It can be used only while the authenticator runs and the gateway still waits for it, and a use after that
  fails loudly.
- An authenticator that does not use it is not slowed down, and an open connection holds nothing more.
- `docs/security.md` says what an authenticator that trusts cookies or headers must check.

**Non-goals**

- No origin check in GrainWire, and no new gateway option (section 4).
- No change to either client, to the wire format or to the chat and chess samples. Both clients already
  connect without a token, and a browser sends its cookies with the WebSocket request on its own.
- MQTT 5 enhanced authentication ([mo-esmp/mqttwire#46](https://github.com/mo-esmp/mqttwire/issues/46)) is
  not needed for this and is not part of it.

**Anti-goal:** an authenticator that reads a request that is over. The web server reuses an `HttpContext`
once its request has ended, so a kept one can show another user's request.

## 2. Constraints

- `MqttWire.Server`, at the pinned version (`0.1.0-preview.4`; `0.1.0-preview.3` when this was written, and
  the same in this respect), already passes the context to the gateway as `MqttConnectRequest.HttpContext`.
  No new MqttWire release and no new package are needed.
- MqttWire holds the request until `OnConnectAsync` returns **or the token it gave the call is cancelled**,
  whichever comes first. The token is cancelled when the request is aborted (the client has gone), at the
  authentication deadline and when the server stops. MqttWire then closes the connection and only observes
  the call's late result
  ([the code](https://github.com/mo-esmp/mqttwire/blob/v0.1.0-preview.4/src/MqttWire.Server/MqttWireConnection.Connect.cs)).
  An authenticator that awaits work that does not take the token therefore goes on after the request has
  ended.
- `GrainWire.Server` already has ASP.NET Core on its public surface (`MapGrainWire(WebApplication)`), so
  `HttpContext` adds no dependency. No MqttWire type becomes public.
- Nothing has been published, so the change needs only its entry in `CHANGELOG.md`.

## 3. Approaches

1. **The `HttpContext` itself, taken away when the authenticator returns (chosen).** One property. Everything
   ASP.NET Core offers works: `User`, `AuthenticateAsync` for a named scheme, `RequestServices`, forwarded
   headers. Cost: two references on an object that already exists for the call (section 5).
2. **A narrow view** (headers, cookies, user, services) on GrainWire's own type. It keeps authenticators away
   from the response and from `Abort`, but it is a second API to design, document and keep in step, and it
   cannot offer `AuthenticateAsync` or features without growing into `HttpContext`. A copy would also allocate
   for every CONNECT, whether or not the authenticator reads it.
3. **Nothing in the context; the authenticator injects `IHttpContextAccessor`.** It needs no API, but it works
   only as long as the request's execution context flows into MqttWire's call of the handler, which nothing
   promises, and the accessor costs every request of the app an `AsyncLocal`.

## 4. The origin check (decided by the owner: document only)

A browser sends cookies with a WebSocket request from any site, so an authenticator that trusts a cookie must
know which sites may connect. ASP.NET Core already has that check: `WebSocketOptions.AllowedOrigins`, which
`MapGrainWire`'s `UseWebSockets()` honours when the host sets it with `AddWebSockets`. GrainWire documents it
and adds no option of its own: a second check would duplicate it, and a default that refuses other origins
would break apps that sign in with a token from another origin, which a cross-site request cannot steal.

## 5. Design

**`ConnectionAuthContext.HttpContext`** (public, type `Microsoft.AspNetCore.Http.HttpContext`, `get; init;`):

- The gateway sets it from `MqttConnectRequest.HttpContext` for every CONNECT.
- The gateway takes it away as soon as `AuthenticateAsync` has returned, whether it succeeded, failed or
  threw. From then on the getter throws `InvalidOperationException`, with a message that says the context may
  be used only during the call.
- The getter throws in the same way from the moment the call's cancellation token is cancelled, also while
  the authenticator still runs (section 2). The context carries the token (internal), and the getter asks it
  on every read. A callback registered on the token would not do: the callbacks of a cancellation run one
  after another, and the one that makes MqttWire end the request can run before ours. The token's own state
  changes before any of them runs. A registration would also be allocated for every CONNECT.
- A reference the getter returned before the cancellation cannot be taken back. The documentation says so,
  and what follows from it: pass the token to everything the authenticator awaits, and read the property
  again after an `await`.
- The getter also throws `InvalidOperationException` on a context that was created without one. That is the
  case only in a test that builds a `ConnectionAuthContext` by hand; such a test sets
  `HttpContext = new DefaultHttpContext()` when its authenticator reads it. The property is not `required`, so
  existing tests of authenticators that do not read it keep compiling.
- Its documentation says: it is the request's own object; use it only during the call and only from the call's
  own flow (`HttpContext` is not safe for use from several threads); take out what is needed later (a claim, a
  header value) and return it in `AuthenticationResult.Claims`.

Everything else in `ConnectionAuthContext`, `IConnectionAuthenticator` and `AuthenticationResult` is unchanged.

**What it costs.** Two different things:

- *For each CONNECT that reaches authentication, refused ones included:* no new object, but the
  `ConnectionAuthContext` the gateway already allocates is 16 bytes larger. It gets two fields of one
  reference each, the `HttpContext` and the cancellation token: 8 bytes each in a 64-bit process. Measured
  on .NET 10.0.15, ARM64, as the bytes the thread allocated over 100,000 instances after a warm-up
  (`GC.GetAllocatedBytesForCurrentThread`): 56 bytes for an instance before this change, 72 bytes now. With
  the `HttpContext` alone it was 64 (the owner's measurement, same method). The object is garbage once the
  call returns. The gateway writes the `HttpContext` field twice (set, clear), and the getter reads the
  token's state once for each read of the property.
- *For an established connection:* nothing. No field is added to `GatewayConnection`, which is what a
  connection holds while it is open, so an open connection is the size it was. MqttWire holds the request's
  `HttpContext` for as long as the connection lives in any case, so passing it keeps nothing alive longer.

## 6. Documentation

- `docs/security.md`, a new part of "Authentication" on cookies, headers and the request's user:
  - an example authenticator that takes the player from `HttpContext.User`, with the registration, and
    `AuthenticateAsync(scheme)` for a scheme that is not the default;
  - **allow only your own origins** with `AddWebSockets(o => o.AllowedOrigins.Add(...))`, why (cross-site
    WebSocket requests carry cookies), and that the check applies to requests that carry an `Origin` header,
    which every browser sends;
  - a header a proxy sets is to be trusted only when clients cannot reach the gateway past the proxy, and the
    proxy removes that header from what clients send;
  - a scoped service taken from `HttpContext.RequestServices` lives until the connection ends, not until the
    authenticator returns, so an authenticator creates its own scope for anything that should be released;
  - the identity is checked once, at the connect: signing out does not close an open connection (the same
    rule the page already states for an expired token);
  - the context must not be kept.
- A line in the "Before you go live" list for apps whose authenticator trusts cookies.
- `CHANGELOG.md`: an entry under `GrainWire.Server`.

## 7. Tests

On one test node of its own (a silo with a gateway, cookie authentication, an allowed origin and an
authenticator that takes the player from the request), with MQTTnet's client as in the other gateway tests:

1. A client that signed in over HTTP and connects with the cookie is the player the cookie names, with no
   MQTT password.
2. An authenticator reads a header of the WebSocket request.
3. A connection without the cookie is refused (`0x86`).
4. After the authenticator has returned, reading `HttpContext` from the context it kept throws.
5. A WebSocket request from an origin that is not allowed is answered with HTTP 403 and the authenticator is
   not asked; one from the allowed origin, and one with no `Origin` header, connect.
6. The context is also taken away when the authenticator throws, and when the client leaves while the
   authenticator is still waiting.
7. An authenticator that awaits work that does not take its token is held while the client leaves: reading
   `HttpContext` throws before the authenticator has returned, and also for the authenticator itself when it
   goes on.

Without a server: a `ConnectionAuthContext` created without an `HttpContext` throws when it is read, one
created with a `DefaultHttpContext` returns it, and one whose token is cancelled throws from then on.

## 8. Proposed by Claude (owner to check)

1. The getter throws after the call instead of returning `null`. A nullable property would make every
   authenticator handle a `null` that cannot happen while it runs.
2. No run of `bench/GrainWire.Bench`. The change makes no claim that a run could show: a CONNECT allocates
   16 bytes more in an object it allocates already (section 5), and a connection's state is untouched. `idle`
   can be run before and after if the owner wants the numbers.
3. The samples keep signing in as they do. The cookie example lives in `docs/security.md` only.
4. Test 5 checks ASP.NET Core's origin check through `MapGrainWire`, because `docs/security.md` promises that
   the recipe works with it.

## 9. Left to the builder

- How the gateway takes the context away (an internal method on `ConnectionAuthContext`), and whether the
  field is `volatile` so that a thread the authenticator leaked the context to sees the change.
- The exact wording of the exception messages and of the documentation.
- How `TestNode` lets a test add services and middleware to its host.
