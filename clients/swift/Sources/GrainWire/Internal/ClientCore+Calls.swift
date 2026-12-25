#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif

/// The calls of ``Room`` and ``UserChannel``.
extension ClientCore {
    /// The most events a page of history can have.
    private static let maxPage = 100

    func request(_ bound: LaneBound<RoomState>, _ name: String, _ data: RawJSON?, timeout: Duration?) async throws -> RawJSON {
        try requireName(name, "name")
        let timeout = try timeout?.patience(for: "timeout") ?? settings.requestTimeout
        let room = bound.value(on: self)
        return try await outcome { (outcome: Outcome<RawJSON>) in
            let request = request(
                .command, room: room.key, path: "cmd/\(name)", body: try command(data, in: room), timeout: timeout
            ) { result in
                outcome.complete(result.flatMap { self.interpret($0, in: room) })
            }
            outcome.onCancel = { self.abandon(request) }
        }
    }

    func send(_ bound: LaneBound<RoomState>, _ name: String, _ data: RawJSON?) throws {
        try requireName(name, "name")
        let room = bound.value(on: self)
        try send(in: room, path: "cmd/\(name)", body: command(data, in: room))
    }

    private func command(_ data: RawJSON?, in room: RoomState) throws -> JSONBody {
        try requireOpen(room)
        var body = JSONBody()
        body.put("ri", room.engine.current.ri)
        body.put("d", data)
        return body
    }

    func sync(_ bound: LaneBound<RoomState>) async throws {
        let room = bound.value(on: self)
        try await outcome { (synced: Outcome<Void>) in
            try requireOpen(room)
            sync(room, for: synced)
            // Without this, calls that were given up would pile up here until the sync is over.
            synced.onCancel = { room.syncWaiters.removeAll { $0 === synced } }
        }
    }

    func leave(_ bound: LaneBound<RoomState>) async throws {
        let room = bound.value(on: self)
        try await outcome { (left: Outcome<Void>) in
            let isOpen = !room.isClosed
            close(room, ClosedInfo(reason: .left), notify: false)
            guard isOpen, isConnected else { return left.succeed() }
            // Whatever the outcome: the connection may be gone, and the seat goes with the grace period then.
            request(.leave, room: room.key, path: "sys/leave", timeout: Self.leaveTimeout) { _ in left.succeed() }
        }
    }

    /// Waits for the user channel's first snapshot: pages without a position continue from where it starts. Where the server
    /// offers no channel, none would come.
    func waitUntilReady(_ bound: LaneBound<RoomState>) async throws {
        let room = bound.value(on: self)
        try await outcome { (ready: Outcome<Void>) in
            if !isConnected || !userChannelOffered { throw GrainWireError.notConnected }
            whenReady(room, commandID: "", call: ready) { error in
                if let error { ready.fail(error) } else { ready.succeed() }
            }
            ready.onCancel = { room.readyWaiters.removeAll { $0.call === ready } }
        }
    }

    func history(_ bound: LaneBound<RoomState>, limit: Int?, before: Int?) async throws -> HistoryPage {
        if let limit, !(1...Self.maxPage ~= limit) {
            throw GrainWireError.invalidArgument("limit must be 1 to \(Self.maxPage), not \(limit)")
        }
        if let before, before < 1 {
            throw GrainWireError.invalidArgument("before must be positive, not \(before)")
        }
        let room = bound.value(on: self)
        return try await outcome { (page: Outcome<HistoryPage>) in
            try requireOpen(room)
            // A page from a position the app names depends on no other page.
            if let before { return readPage(of: room, page, limit: limit, before: before) {} }

            // Pages without a position follow one another, so the calls take turns: each starts when the one before it is over,
            // whatever its outcome.
            if room.pages.count >= Self.maxPending {
                throw GrainWireError.notSent("\(Self.maxPending) pages are waiting already. This one was not asked for.")
            }
            room.pages.append {
                // The caller may have been cancelled meanwhile.
                if page.isComplete { return self.nextPage(of: room) }
                do {
                    try self.requireOpen(room)
                    self.readPage(of: room, page, limit: limit, before: nil) { self.nextPage(of: room) }
                } catch {
                    page.fail(error)
                    self.nextPage(of: room)
                }
            }
            if room.pages.count == 1 { room.pages[0]() }
        }
    }

    private func nextPage(of room: RoomState) {
        room.pages.removeFirst()
        if room.pages.isEmpty { return }
        // Not called from here: when a thousand pages fail one after the other, each would start the next on top of its own stack.
        let room = LaneBound(room)
        post { core in room.value(on: core).pages.first?() }
    }

    private func readPage(
        of room: RoomState, _ page: Outcome<HistoryPage>, limit: Int?, before: Int?, over: @escaping () -> Void
    ) {
        // Sent like a command: again under the same id until it is answered, and held back while the room is not joined.
        let ri = room.engine.current.ri
        let continues = before == nil && ri != nil && room.pageIncarnation == ri
        let resets = room.pageResets
        var body = JSONBody()
        body.put("ri", ri)
        body.put("before", continues ? room.pageBefore : before)
        body.put("limit", limit)
        let request = request(
            .command, room: room.key, path: "sys/history", body: body, timeout: settings.requestTimeout
        ) { result in
            page.complete(
                result.flatMap { reply in
                    self.interpret(reply, in: room).map { _ in
                        let events = reply.events.map { HistoryEvent(name: $0.name, position: $0.h, data: $0.data) }
                        // A snapshot that set the starting point anew while this page was on its way wins: the page is
                        // returned, and does not move where the next ones continue.
                        if continues, room.pageResets == resets {
                            room.pageBefore = reply.next ?? events.first?.position ?? room.pageBefore
                        }
                        return HistoryPage(events: events, more: reply.next != nil)
                    }
                })
            over()
        }
        page.onCancel = { self.abandon(request) }
    }

    /// What a command's reply stands for. Some errors also mean that the room is gone.
    private func interpret(_ reply: ReplyMessage, in room: RoomState) -> Result<RawJSON, any Error> {
        if reply.status == .error {
            switch reply.code {
            case "room-not-found", "stale-room": close(room, ClosedInfo(reason: .lost))
            case "not-member": close(room, ClosedInfo(reason: .removed))
            default: break
            }
        }
        return reply.result
    }

    private func requireOpen(_ room: RoomState) throws {
        if let reason = room.closedReason { throw GrainWireError.roomClosed(reason) }
        guard isConnected else { throw GrainWireError.notConnected }
    }

    // MARK: - Handlers

    nonisolated func add<Function>(
        _ function: Function,
        to list: any ReferenceWritableKeyPath<RoomState, [Handler<Function>]> & Sendable,
        of room: LaneBound<RoomState>,
        added: @escaping @Sendable (isolated ClientCore, RoomState, Handler<Function>) -> Void = { _, _, _ in }
    ) -> HandlerRegistration {
        let handler = Handler(function)
        post { core in
            let room = room.value(on: core)
            room[keyPath: list].append(handler)
            added(core, room, handler)
        }
        return HandlerRegistration {
            handler.remove()
            self.post { room.value(on: $0)[keyPath: list].removeAll { $0 === handler } }
        }
    }

    /// A room that has a snapshot already calls the handler with it first.
    nonisolated func addSnapshotHandler(
        _ function: @escaping RoomState.SnapshotFunction, of room: LaneBound<RoomState>
    ) -> HandlerRegistration {
        add(function, to: \.snapshotHandlers, of: room) { core, room, handler in
            let now = room.published.values
            guard let you = now.you else { return }
            let info = SnapshotInfo(members: now.members, you: you, historyGap: room.historyGap)
            core.handlers.add(handler) { try await $0(now.view, info) }
        }
    }

    nonisolated func onStateChange(_ function: @escaping StateFunction) -> HandlerRegistration {
        let handler = Handler(function)
        post { $0.stateHandlers.append(handler) }
        return HandlerRegistration {
            handler.remove()
            self.post { $0.stateHandlers.removeAll { $0 === handler } }
        }
    }

    // MARK: - The app's data

    nonisolated func encode(_ value: any Encodable) throws -> RawJSON {
        try RawJSON(encoding: value, using: settings.encoder)
    }

    nonisolated func decode<Value: Decodable>(_ type: Value.Type, _ json: RawJSON) throws -> Value {
        try json.decode(type, using: settings.decoder)
    }
}
