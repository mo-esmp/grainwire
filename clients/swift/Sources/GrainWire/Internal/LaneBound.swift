/// Something that belongs to the lane of a client, in the hands of code that may run anywhere: it can only be reached from the
/// client's actor.
struct LaneBound<Value>: @unchecked Sendable {
    private let value: Value

    init(_ value: Value) {
        self.value = value
    }

    func value(on core: isolated ClientCore) -> Value { value }
}

extension LaneBound<RoomState> {
    /// What may be read of the room from anywhere.
    var published: PublishedRoom { value.published }
}
