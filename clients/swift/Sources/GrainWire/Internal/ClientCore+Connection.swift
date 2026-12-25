#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif
import Synchronization

/// An attempt to connect. What it comes to counts only while the client still holds the attempt with its number.
struct ConnectAttempt {
    let id: Int
    let startedAt: Int
    let timer: any LaneTimer
    let task: Task<Void, Never>
}

/// Asks the server for a sign of life.
struct ConnectionCheck {
    /// The connection that is checked.
    let id: Int
    let timer: any LaneTimer
    let task: Task<Void, Never>
}

extension ClientCore {
    /// MQTT 5's "maximum connect time": the reason code the gateway closes a connection with when its token expires.
    private static let tokenExpired: UInt8 = 0xa0

    /// The longest the gateway allows.
    private static let keepAlive = Duration.seconds(60)

    /// A timer this late (in milliseconds) means that the app was suspended or the device slept.
    static let suspended = 5_000

    /// How long the server may take to answer when the connection is checked after a time away, and how long an attempt to
    /// connect may last before `resume()` gives it up for a new one, in milliseconds.
    private static let checkTimeout = 3_000

    private static let timedOut = GrainWireError.connectFailed("Timed out while connecting.", reasonCode: nil)

    // MARK: - What the app asks for

    /// Makes the first connection.
    func start() async throws {
        try await outcome { (started: Outcome<Void>) in
            starting = started
            started.onCancel = { self.close(CancellationError()) }
            startTimer = post(after: settings.connectTimeout) { core in
                if core.starting != nil { core.close(Self.timedOut) }
            }
            connect()
        }
    }

    func pause() {
        guard state == .connected || state == .reconnecting else { return }
        dropConnection()
        stopWakeTimer()
        change(to: .paused)
    }

    func resume() {
        // Before anything is sent again: the time of a request may have run out while no timer ran.
        expire(now)
        switch state {
        case .disconnected: break
        case .connected: checkConnection()
        case .paused, .reconnecting:
            // An attempt that has just begun goes on. An older one may be waiting for a network that is gone.
            if let attempt, now - attempt.startedAt < Self.checkTimeout { return }
            dropConnection()
            change(to: .reconnecting)
            connect()
            wake(by: now)
        }
    }

    /// Closes the connection for good.
    ///
    /// - Parameter error: What the call that waits for the first connection fails with.
    func close(_ error: any Error = GrainWireError.notConnected) {
        if state == .disconnected, starting == nil { return }
        let started = starting
        starting = nil
        startTimer?.cancel()
        startTimer = nil
        dropConnection()
        // First, so that nothing that ends here starts a new wait.
        change(to: .disconnected)
        stopWakeTimer()
        for request in pendingInOrder {
            // The server may have the command: "not sent" would invite the app to send it again under another id.
            if request.kind == .command, request.mayHaveArrived {
                abandon(request)
            } else {
                finish(request, .failure(GrainWireError.notConnected))
            }
        }
        for room in Array(rooms.values) { finishReadyWaiters(of: room, GrainWireError.notConnected) }
        for operation in Array(joining.values) { finishJoin(operation, GrainWireError.notConnected) }
        // The handlers often hold the client. What is queued for them already is still called.
        for room in rooms.values { room.removeHandlers() }
        userRoom.value(on: self).removeHandlers()
        stateHandlers = []
        started?.fail(error)
    }

    // MARK: - Making a connection

    /// Starts an attempt. Every attempt is a new connection, so nothing of the one before is sent on it.
    private func connect() {
        attemptCount += 1
        let id = attemptCount
        attempt = ConnectAttempt(
            id: id,
            startedAt: now,
            timer: post(after: settings.connectTimeout) { $0.attemptFailed(id, Self.timedOut) },
            task: Task(executorPreference: appExecutor) { await self.establish(id) })
    }

    /// Gets a token, opens a connection, checks that the server speaks this client's protocol, and subscribes to the inbox.
    private func establish(_ id: Int) async {
        do {
            // The attempt may be given up at every wait. It does not matter then how long the app takes for the token.
            let password = try await settings.token?()
            guard attempt?.id == id else { return }
            let connection = transport.makeConnection(
                TransportRequest(
                    url: settings.url,
                    clientID: settings.clientID,
                    username: settings.username,
                    password: password,
                    keepAlive: Self.keepAlive,
                    connectTimeout: .milliseconds(settings.connectTimeout),
                    largestPacket: settings.maxIncomingMessageBytes,
                    onMessages: { payloads, handled in
                        self.post { core in
                            for payload in payloads { core.receive(payload, on: id) }
                            handled()
                        }
                    },
                    onClosed: { reasonCode in self.post { $0.connectionEnded(id, reasonCode) } }))
            self.connection = (id, connection)
            let accepted = try await connection.open(
                inbox: Wire.inboxTopic(settings.clientID), qos: settings.inboxQoS, accept: Self.checkProtocol)
            guard attempt?.id == id else { return }
            connected(accepted)
        } catch {
            attemptFailed(id, error)
        }
    }

    /// Nothing is sent or read in a protocol this client does not know. After a first connection the client keeps trying, with
    /// its back-off: while servers are being updated, the next one may speak this version. A property can come more than once:
    /// every value counts, whatever their order.
    private static func checkProtocol(_ accepted: Accepted) throws {
        for (name, version) in accepted.properties where name == Wire.protocolProperty && version != Wire.protocolVersion {
            throw GrainWireError.connectFailed(
                "The server speaks version \(version) of the GrainWire protocol, and this client speaks version "
                    + "\(Wire.protocolVersion).", reasonCode: nil)
        }
    }

    private func connected(_ accepted: Accepted) {
        endAttempt()
        userChannelOffered = accepted.properties.contains { $0.name == Wire.userChannelProperty }
        serverMaxQoS = accepted.maximumQoS
        let playerID = accepted.properties.first { $0.name == Wire.playerProperty }?.value
        published.withLock {
            $0.playerID = playerID
            $0.userChannelOffered = userChannelOffered
        }

        // The back-off is not started again here: this connection has not shown yet that it lasts.
        connectedAt = now
        // From the first connection that offers it, the channel is one of the rooms the client follows.
        let userRoom = userRoom.value(on: self)
        if userChannelOffered { rooms[userRoom.key] = userRoom }
        change(to: .connected)

        // The first connection is ready once the user channel's join is answered, so that a notice sent from then on reaches
        // it. A join the server refuses ends the wait too: the channel tries again with its back-off.
        resumeRooms {
            guard let started = self.starting else { return }
            self.starting = nil
            self.startTimer?.cancel()
            self.startTimer = nil
            started.succeed()
        }
    }

    /// After a (re)connect: joins every room again. Each sends what has no reply yet once it is back, with the original command
    /// ids. When all have tried, the commands of rooms that are closed go out too, and `done` is called.
    private func resumeRooms(done: @escaping () -> Void) {
        // Joins that were on their way when the last connection ended; the others are made anew here. That of the user channel is
        // given up when this server does not offer one.
        for request in pendingInOrder where request.kind == .join {
            if !userChannelOffered, rooms[request.room]?.isPermanent == true { abandon(request) } else { publish(request) }
        }

        let rejoining = rooms.values.filter(\.needsRejoin)
        var left = rejoining.count + 1
        let joined = {
            left -= 1
            if left == 0 {
                self.sendWaitingCommands()
                done()
            }
        }
        for room in rejoining { rejoin(room, done: joined) }
        joined()
    }

    private func endAttempt() {
        attempt?.timer.cancel()
        attempt?.task.cancel()
        attempt = nil
    }

    private func attemptFailed(_ id: Int, _ error: any Error) {
        guard attempt?.id == id else { return }
        if starting != nil { return close(error) }

        // Whatever went wrong, the token provider's own errors included: another try, a little later.
        let delay = reconnectDelay
        dropConnection()
        reconnectDelay = delay
        scheduleReconnect()
    }

    // MARK: - The end of a connection

    /// The connection ended without the client asking for it.
    private func connectionEnded(_ id: Int, _ reasonCode: UInt8?) {
        guard connection?.id == id else { return }
        if starting != nil {
            return close(GrainWireError.connectFailed("The connection ended while connecting.", reasonCode: reasonCode))
        }
        if attempt != nil {
            return attemptFailed(id, GrainWireError.notConnected)
        }
        lostConnection(startOver: reasonCode == Self.tokenExpired)
        scheduleReconnect()
    }

    /// Starts the back-off again only when the connection that just ended lasted at least `maxReconnectDelay`, or when
    /// `startOver` says so: the server closed it because its token expired, a planned end, after which the client reconnects at
    /// once with a token from the provider. A connection can be made and still be of no use: the server may end it as soon as a
    /// room is joined again. Were the back-off started again on every connect, such a client would reconnect at the shortest
    /// delay for ever. An attempt that never connected changes nothing here.
    private func lostConnection(startOver: Bool) {
        let lasted = connectedAt.map { now - $0 >= settings.maxReconnectDelay } ?? false
        let delay = startOver || lasted ? settings.reconnectDelay : reconnectDelay
        dropConnection()
        reconnectDelay = delay
        change(to: .reconnecting)
    }

    /// Ends the connection and whatever was going to make a new one, and starts the back-off again.
    private func dropConnection() {
        let connection = connection
        self.connection = nil
        connectedAt = nil
        endAttempt()
        endCheck()
        reconnectTimer?.cancel()
        reconnectTimer = nil
        reconnectDelay = settings.reconnectDelay
        connection?.1.close()
    }

    private func scheduleReconnect() {
        guard state == .reconnecting, reconnectTimer == nil else { return }
        let wait = spread(reconnectDelay)
        reconnectDelay = min(reconnectDelay * 2, settings.maxReconnectDelay)
        reconnectTimer = post(after: wait) { core in
            core.reconnectTimer = nil
            core.connect()
        }
    }

    private func change(to state: ClientState) {
        guard state != self.state else { return }
        self.state = state
        published.withLock { $0.state = state }
        if state == .connected {
            wake(by: now)
        } else {
            for room in rooms.values { disconnected(room) }
            // A sync says nothing about the next connection, and must not end one that is made there.
            for request in pendingInOrder where request.kind == .sync { finish(request, .failure(GrainWireError.notConnected)) }
        }

        for handler in stateHandlers { handlers.add(handler) { try await $0(state) } }
    }

    // MARK: - Checking a connection

    /// Compares the rooms with the server, and connects anew when the server does not answer. For a connection that may have
    /// died unnoticed.
    private func checkConnection() {
        guard connectionCheck == nil, let (id, connection) = connection else { return }
        for room in Array(rooms.values) { sync(room) }
        connectionCheck = ConnectionCheck(
            id: id,
            timer: post(after: Self.checkTimeout) { $0.checkOver(id, answered: false) },
            task: Task(executorPreference: appExecutor) {
                do {
                    try await connection.probe()
                    await self.checkOver(id, answered: true)
                } catch {
                    await self.checkOver(id, answered: false)
                }
            })
    }

    private func checkOver(_ id: Int, answered: Bool) {
        guard connectionCheck?.id == id else { return }
        endCheck()
        if !answered {
            lostConnection(startOver: true)
            connect()
        }
    }

    private func endCheck() {
        connectionCheck?.timer.cancel()
        connectionCheck?.task.cancel()
        connectionCheck = nil
    }
}
