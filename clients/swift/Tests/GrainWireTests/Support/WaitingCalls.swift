@testable import GrainWire

extension Room {
    /// How many calls wait for a sync or for the first snapshot.
    var waitingCalls: Int {
        get async { await core.waitingCalls(in: state) }
    }
}

extension ClientCore {
    fileprivate func waitingCalls(in room: LaneBound<RoomState>) -> Int {
        let room = room.value(on: self)
        return room.syncWaiters.count + room.readyWaiters.count
    }
}
