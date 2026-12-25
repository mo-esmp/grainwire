#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif

/// A join that is not over. Everyone who asks for the same room meanwhile waits for the same outcome. It belongs to the lane.
final class JoinOperation {
    let room: RoomState
    let create: Bool
    let options: RawJSON?
    var waiters: [Outcome<Void>] = []
    /// How many who asked for the room are still adding their handlers.
    var expected = 0
    var isStarted = false
    var isOver = false

    init(_ room: RoomState, create: Bool, options: RawJSON?) {
        self.room = room
        self.create = create
        self.options = options
    }
}

extension ClientCore {
    /// How long a sync waits for its answer, in milliseconds.
    private static let syncTimeout = 5_000

    /// How long a room that skipped events waits for its snapshot before it asks again, in milliseconds.
    private static let snapshotRetry = 2_000

    // MARK: - Joining

    /// The room to join: the one there is, or a new one. `isFirst` is true for the caller who asked for a new one: the join is
    /// made with what this caller gave, and waits until this caller has added its handlers.
    func roomToJoin(
        _ key: String, create: Bool, options: RawJSON?, data: RawJSON?
    ) throws -> (room: LaneBound<RoomState>, isFirst: Bool) {
        if let room = rooms[key] {
            joining[key]?.expected += 1
            return (LaneBound(room), false)
        }
        guard isConnected else { throw GrainWireError.notConnected }
        let room = RoomState(key: key, joinData: data, settings: settings, now: now)
        rooms[key] = room
        let operation = JoinOperation(room, create: create, options: options)
        operation.expected = 1
        joining[key] = operation
        return (LaneBound(room), true)
    }

    /// Joins a room from `roomToJoin`, once its first caller has added its handlers, and waits until it has its first snapshot.
    func join(_ bound: LaneBound<RoomState>, isFirst: Bool) async throws {
        let room = bound.value(on: self)
        guard let operation = joining[room.key], operation.room === room else {
            if let reason = room.closedReason { throw GrainWireError.roomClosed(reason) }
            return
        }

        operation.expected -= 1
        do {
            try await outcome { (joined: Outcome<Void>) in
                operation.waiters.append(joined)
                joined.onCancel = { self.abandonJoin(operation, joined) }
                if isFirst { startJoin(operation) }
            }
        } catch {
            // One who was cancelled before waiting for the join leaves it to the others.
            abandonJoin(operation)
            if isFirst { startJoin(operation) }
            throw error
        }
    }

    private func startJoin(_ operation: JoinOperation) {
        if operation.isStarted || operation.isOver { return }
        operation.isStarted = true
        let room = operation.room
        guard isConnected else { return finishJoin(operation, GrainWireError.notConnected) }

        // A leave of this room must not go out again from here on, whether the app asked for it or it cleans up after an earlier
        // join. The server cannot tell which join a leave belongs to, so a second copy that arrives after this join would end
        // this membership, while the room here believes it is joined. The copy already sent is ahead of this join and does no
        // harm.
        for request in pendingInOrder where request.kind == .leave && request.room == room.key { abandon(request) }

        var body = JSONBody()
        body.put("create", operation.create)
        body.put("options", operation.options)
        body.put("data", room.joinData)
        request(.join, room: room.key, path: "sys/join", body: body, timeout: settings.requestTimeout) { result in
            if operation.isOver { return }
            do {
                let reply = try result.get()
                _ = try reply.result.get()
                self.joined(room)

                // The reply and the snapshot can arrive in either order, and the snapshot can be lost. If it is, the room asks
                // for one with a sync (see OrderingEngine.expectBaseline); this waits for whichever arrives.
                self.whenReady(room, commandID: reply.cmd ?? "") { self.finishJoin(operation, $0) }
            } catch {
                self.finishJoin(operation, error)
            }
        }
    }

    func finishJoin(_ operation: JoinOperation, _ error: (any Error)?) {
        if operation.isOver { return }
        operation.isOver = true
        let room = operation.room
        if joining[room.key] === operation { joining[room.key] = nil }
        guard let error else { return operation.waiters.forEach { $0.succeed() } }

        if rooms[room.key] === room { rooms[room.key] = nil }
        let isUnknown = if case GrainWireError.outcomeUnknown = error { !room.isClosed } else { false }
        close(room, ClosedInfo(reason: .removed), notify: false)

        // The server may have this connection in the room all the same: the reply was lost, or no snapshot followed it. Stop
        // the room's events from coming here. A gateway that never saw the join answers "left" as well.
        if isUnknown, isConnected, operation.isStarted {
            request(.leave, room: room.key, path: "sys/leave", timeout: Self.leaveTimeout) { _ in }
        }

        for waiter in operation.waiters { waiter.fail(error) }
    }

    /// One who waited for a join waits no longer. When nobody else does, the join is given up.
    private func abandonJoin(_ operation: JoinOperation, _ waiter: Outcome<Void>? = nil) {
        operation.waiters.removeAll { $0 === waiter }
        guard operation.waiters.isEmpty, operation.expected == 0 else { return }
        finishJoin(operation, GrainWireError.outcomeUnknown(commandID: ""))
    }

    /// The server has accepted a join.
    private func joined(_ room: RoomState) {
        room.attach()
        room.placeLost = false
        room.joinedOnce = true
        room.rejoinDelay = settings.reconnectDelay
        room.nextRejoinAt = nil
        room.engine.expectBaseline(now: now)
        watchEngine(of: room)
        // What waited for the room goes out now, under its original command ids.
        sendWaitingCommands(of: room.key)
        if room.syncOnceJoined {
            room.syncOnceJoined = false
            sync(room)
        }
    }

    /// Calls `done` once the first snapshot has been processed: with nil, with `roomClosed` when the room closes first, or with
    /// `outcomeUnknown` when no snapshot arrives within the request timeout.
    func whenReady(_ room: RoomState, commandID: String, call: Outcome<Void>? = nil, _ done: @escaping ((any Error)?) -> Void) {
        if room.engine.isReady { return done(nil) }
        if let reason = room.closedReason { return done(GrainWireError.roomClosed(reason)) }
        let deadline = now + settings.requestTimeout
        room.readyWaiters.append(.init(deadline: deadline, commandID: commandID, call: call, done: done))
        wake(by: deadline)
    }

    func finishReadyWaiters(of room: RoomState, _ error: (any Error)?) {
        let waiters = room.readyWaiters
        room.readyWaiters = []
        for waiter in waiters { waiter.done(error) }
    }

    // MARK: - Joining again

    func disconnected(_ room: RoomState) {
        room.detach()
        room.nextRejoinAt = nil  // the reconnect joins again
        room.syncOnceJoined = false  // and that join names the place
    }

    /// Joins again after a reconnect, and calls `done` when that attempt is over, whatever its outcome. The server keeps the
    /// seat and sends a fresh snapshot.
    func rejoin(_ room: RoomState, done: @escaping () -> Void = {}) {
        // A server that does not offer the user channel would refuse its join: the channel waits for one that does.
        if room.isClosed || (room.isPermanent && !userChannelOffered) { return done() }
        if room.rejoinWaiters != nil {
            room.rejoinWaiters?.append(done)
            return
        }

        room.rejoinWaiters = [done]

        // The room is told where this client is in its history, so that the snapshot of the join carries the kept events it
        // missed. A client that has seen no kept event names no place.
        let position = room.engine.current
        var ri = position.h == nil ? nil : position.ri
        var h = position.h
        if room.isPermanent {
            // The user channel always names a place, so that it gets every notice kept while it was away. Without one (a new
            // client, or a channel that was taken away) it is 0: everything the channel still keeps.
            ri = room.placeLost ? nil : position.ri
            h = ri == nil ? 0 : position.h ?? 0
        }

        var body = JSONBody()
        body.put("create", false)
        body.put("data", room.joinData)
        body.put("ri", ri)
        body.put("h", h)
        request(.join, room: room.key, path: "sys/join", body: body, timeout: settings.requestTimeout) { result in
            self.rejoinAnswered(room, result)
            let waiters = room.rejoinWaiters ?? []
            room.rejoinWaiters = nil
            for waiter in waiters { waiter() }
        }
    }

    private func rejoinAnswered(_ room: RoomState, _ result: Result<ReplyMessage, any Error>) {
        switch result {
        // This connection will never take the join: its QoS is more than the server accepts. Another try on it could not
        // succeed, and each one would make a new request only to fail it. The room stays as it is, and the next connection,
        // whose server may accept more, joins again.
        case .failure(GrainWireError.notSent): break

        // No reply in time. If the connection is gone, the reconnect joins again; if it is up, the room tries again later.
        case .failure: rejoinLater(room)
        case .success(let reply) where reply.status == .ok: joined(room)
        case .success(let reply) where reply.code == "room-not-found": close(room, ClosedInfo(reason: .lost))
        case .success(let reply) where reply.status == .rejected || reply.code == "not-member":
            close(room, ClosedInfo(reason: .removed, message: reply.reason))

        // "unavailable" and the like: the room could not be reached just now (a silo is recovering, say).
        case .success: rejoinLater(room)
        }
    }

    /// Schedules another join, a little later each time.
    private func rejoinLater(_ room: RoomState) {
        if room.isClosed || room.isAttached || !isConnected { return }
        let moment = now + spread(room.rejoinDelay)
        room.nextRejoinAt = moment
        room.rejoinDelay = min(room.rejoinDelay * 2, settings.maxReconnectDelay)
        wake(by: moment)
    }

    /// The gateway answered a command with "not-joined": it does not know this connection is in the room. Joins again,
    /// unless a join is already waiting for its next try. The room's commands are sent again once it is back.
    func notJoined(_ room: RoomState) {
        if !room.isClosed {
            // Detached, so that a join which fails for a passing reason is tried again (see `rejoinLater`).
            room.detach()
            if room.nextRejoinAt != nil { return }
        }

        rejoin(room)
    }

    // MARK: - The end of a room

    func close(_ room: RoomState, _ info: ClosedInfo, notify: Bool = true) {
        if room.isClosed { return }
        if room.isPermanent {
            // Every player has a channel, so one that is gone (lost with its silo, say) is joined again, which creates it anew.
            // Its handlers stay. Its place belonged to the channel that is gone: the next join asks for the new one's kept
            // notices from the start.
            room.detach()
            room.placeLost = true
            rejoinLater(room)
            return
        }

        room.closedReason = info.reason
        room.published.change { $0.closedReason = info.reason }
        room.detach()
        if rooms[room.key] === room { rooms[room.key] = nil }

        // Commands in flight keep waiting for their own reply: the notice that closed the room can overtake the reply to the
        // very command that closed it. Only the room's housekeeping requests are abandoned, and the commands that were still
        // waiting to be sent.
        for request in pendingInOrder where request.room == room.key && request.kind != .leave {
            if request.kind == .command, request.mayHaveArrived { continue }
            finish(request, .failure(GrainWireError.roomClosed(info.reason)))
        }
        finishReadyWaiters(of: room, GrainWireError.roomClosed(info.reason))
        if notify {
            for handler in room.closedHandlers { handlers.add(handler) { try await $0(info) } }
        }
        room.removeHandlers()
    }

    // MARK: - What arrives

    func receive(_ message: InboxMessage, in room: RoomState) {
        if room.isClosed { return }
        switch message {
        case .event(let event): apply(room.engine.receive(event, now: now), to: room)
        case .snapshot(let snapshot):
            if isConnected { room.accept() }
            apply(room.engine.receive(snapshot, now: now), to: room)
        case .closed(let info): close(room, info)
        case .reply: break  // answers a request, not the room
        }
    }

    private func apply(_ actions: [OrderingAction], to room: RoomState) {
        for action in actions {
            switch action {
            case .give(let event): give(event, to: room)
            case .apply(let snapshot): show(snapshot, in: room)
            // The engine wants the room asked now. If a sync is already on its way, it asks again on a later tick. In the
            // middle of a join the gateway would refuse a sync, so it waits for the join to end.
            case .sync: if room.isAttached { sync(room) } else { room.syncOnceJoined = true }
            }
        }

        watchEngine(of: room)
    }

    /// The engine may want to be asked sooner than before.
    private func watchEngine(of room: RoomState) {
        if room.isAttached, let next = room.engine.nextTick { wake(by: next) }
    }

    private func show(_ applied: AppliedSnapshot, in room: RoomState) {
        let snapshot = applied.snapshot
        room.show(snapshot)
        finishReadyWaiters(of: room, nil)

        // Pages of history asked for without a position end before what the app has been given: after a first snapshot, a new
        // incarnation or a gap, that is where this snapshot's events begin.
        if room.pageIncarnation != snapshot.ri || applied.historyGap {
            room.pageResets += 1
            room.pageIncarnation = snapshot.ri
            room.pageBefore = applied.replayed.first?.h ?? (snapshot.h ?? 0) + 1
        }

        room.historyGap = applied.historyGap

        // The kept events the app missed come first, then the state as it is now. They are queued together or not at all.
        let calls = applied.replayed.reduce(room.snapshotHandlers.count) { $0 + handlerCount(of: $1.name, in: room) }
        room.isSkipping = !handlers.hasRoom(for: max(calls, 1), size: snapshot.size)
        if room.isSkipping {
            // Only what this snapshot brought and the app did not get is owed. A snapshot that replayed nothing and told of no
            // gap leaves no debt: naming an older place for it would replay events the client never missed.
            if !applied.replayed.isEmpty || applied.historyGap { room.engine.historyNotGiven(from: applied.place + 1) }
            startSkipping(room)
            return
        }

        room.snapshotAskedAt = nil
        let share = HandlerQueue.share(of: snapshot.size, among: calls)
        for kept in applied.replayed {
            queue(kept.name, kept.data, EventMeta(seq: 0, historyPosition: kept.h, replayed: true), share, in: room)
        }
        let info = SnapshotInfo(members: snapshot.members, you: snapshot.you, historyGap: applied.historyGap)
        for handler in room.snapshotHandlers { handlers.add(handler, size: share) { try await $0(snapshot.view, info) } }
    }

    private func give(_ event: EventMessage, to room: RoomState) {
        if event.name == Wire.presence {
            guard let member = Member(event.data) else { return }
            room.show(member)
            if canCallHandlers(room.presenceHandlers.count, size: event.size, of: room) {
                let share = HandlerQueue.share(of: event.size, among: room.presenceHandlers.count)
                for handler in room.presenceHandlers { handlers.add(handler, size: share) { try await $0(member) } }
            }
        } else if !event.name.hasPrefix("$") {
            let calls = handlerCount(of: event.name, in: room)
            if canCallHandlers(calls, size: event.size, of: room) {
                let share = HandlerQueue.share(of: event.size, among: calls)
                queue(event.name, event.data, EventMeta(seq: event.seq, historyPosition: event.h), share, in: room)
            } else if let h = event.h {
                // The app does not get this event, and is owed it, because the room keeps it: the engine then names a place
                // before it, and the snapshot the room carries on from replays it.
                room.engine.historyNotGiven(from: h)
            }
        }
    }

    // MARK: - Calling the app's handlers

    private func handlerCount(of event: String, in room: RoomState) -> Int {
        room[handlersOf: event].count + room[handlersOf: nil].count
    }

    /// Queues the handler calls of one event. `share` is what each of them counts for in the queue.
    private func queue(_ name: String, _ data: RawJSON, _ meta: EventMeta, _ share: Int, in room: RoomState) {
        for handler in room[handlersOf: name] { handlers.add(handler, size: share) { try await $0(name, data, meta) } }
        for handler in room[handlersOf: nil] { handlers.add(handler, size: share) { try await $0(name, data, meta) } }
    }

    /// Whether the handler calls of one event, of `size` bytes, may be queued. When the app's handlers are so far behind that
    /// they may not, the room starts skipping: it keeps following its stream, so its members and its view stay current, but
    /// calls no handlers until a snapshot can be handed to the app. What the app sees is what it sees after a reconnect:
    /// events, then a snapshot that carries the effects of the events it missed, then the events after it.
    private func canCallHandlers(_ calls: Int, size: Int, of room: RoomState) -> Bool {
        if room.isSkipping { return false }
        if calls == 0 || handlers.hasRoom(for: calls, size: size) { return true }
        room.isSkipping = true
        startSkipping(room)
        return false
    }

    /// Makes sure that `tick` is called once the app has caught up.
    private func startSkipping(_ room: RoomState) {
        if let askedAt = room.snapshotAskedAt {
            wake(by: askedAt + Self.snapshotRetry)
        } else if handlers.hasCaughtUp() {
            wake(by: now)
        }
    }

    /// The app has worked off enough of the handler calls that waited.
    func handlersCaughtUp() {
        for room in Array(rooms.values) where room.isSkipping { tick(room, now) }
    }

    // MARK: - Time

    func tick(_ room: RoomState, _ now: Int) {
        let late = room.readyWaiters.filter { now >= $0.deadline }
        if !late.isEmpty {
            room.readyWaiters.removeAll { now >= $0.deadline }
            for waiter in late { waiter.done(GrainWireError.outcomeUnknown(commandID: waiter.commandID)) }
        }

        if room.isClosed || !isConnected { return }
        if room.isAttached {
            // The app has caught up with what was queued: get the state as it is now, and carry on from there. Until then, the
            // queue of handler calls says when that is.
            if room.isSkipping, !room.isSyncing, room.snapshotAskedAt.map({ now >= $0 + Self.snapshotRetry }) ?? true {
                room.snapshotAskedAt = handlers.hasCaughtUp() ? now : nil
                if room.snapshotAskedAt != nil {
                    wake(by: now + Self.snapshotRetry)
                    sync(room, fresh: true)
                }
            }

            apply(room.engine.tick(now: now), to: room)
            return
        }

        // A join that failed for a passing reason is tried again while the connection stays up. Without this the room would stay
        // detached, and silently stale, until the connection happened to drop.
        guard let next = room.nextRejoinAt, now >= next else { return }
        room.nextRejoinAt = nil
        rejoin(room)
    }

    /// When `tick` has something to do next, if nothing arrives before.
    func nextDeadline(of room: RoomState) -> Int? {
        var moments = room.readyWaiters.map(\.deadline)
        if !room.isClosed, isConnected {
            if room.isAttached {
                if let next = room.engine.nextTick { moments.append(next) }
                // Before the first try, the queue of handler calls says when the app has caught up. A sync says when it is
                // over.
                if room.isSkipping, !room.isSyncing, let askedAt = room.snapshotAskedAt {
                    moments.append(askedAt + Self.snapshotRetry)
                }
            } else if let next = room.nextRejoinAt {
                moments.append(next)
            }
        }
        return moments.min()
    }

    // MARK: - Syncing

    /// Asks the server whether the client is where the room is.
    ///
    /// - Parameters:
    ///   - fresh: Ask for a snapshot even when the client has every event.
    ///   - call: Succeeds when the sync is over, whatever its outcome.
    func sync(_ room: RoomState, fresh: Bool = false, for call: Outcome<Void>? = nil) {
        if room.isClosed || !room.isAttached {
            call?.succeed()
            return
        }
        if let call { room.syncWaiters.append(call) }
        if room.isSyncing { return }
        room.isSyncing = true
        let position = room.engine.current
        var body = JSONBody()
        body.put("ri", position.ri)
        body.put("se", position.se)
        body.put("seq", room.engine.isReady && !fresh ? position.seq : -1)
        body.put("h", position.h)
        request(.sync, room: room.key, path: "sys/sync", body: body, timeout: Self.syncTimeout) { result in
            // Without a reply, the engine asks again.
            if case .success(let reply) = result { self.syncAnswered(room, reply) }
            room.isSyncing = false
            let waiters = room.syncWaiters
            room.syncWaiters = []
            for waiter in waiters { waiter.succeed() }
            // It may have to ask again (see `nextDeadline`).
            if room.isSkipping { self.startSkipping(room) }
        }
    }

    private func syncAnswered(_ room: RoomState, _ reply: ReplyMessage) {
        switch reply.code {
        case "in-sync" where reply.status == .ok:
            apply(room.engine.confirmInSync(now: now), to: room)
        case "resynced" where reply.status == .ok:
            apply(room.engine.confirmResynced(ri: reply.ri, se: reply.se, at: reply.at, now: now), to: room)
        case "room-not-found": close(room, ClosedInfo(reason: .lost))
        case "not-member": close(room, ClosedInfo(reason: .removed))
        case "not-joined":
            room.detach()
            rejoin(room)
        default: break
        }
    }
}
