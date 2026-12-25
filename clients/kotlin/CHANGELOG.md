# Changelog

## 0.1.0 (not yet published)

First version, for version 1 of the wire protocol: rooms with ordered events, catch-up by snapshot, presence, kept
events and their history, the user channel, safe retries, reconnecting with back-off, limits on the size of a message, on
what a server can make the client keep and on what waits for a slow network or a slow handler, and `pause()` and
`resume()` for apps that go to the background. `GrainWireAsyncClient` is the same client for Java, with futures and
listeners.
