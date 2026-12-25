/// A handler the app has added. It stays until ``remove()``, or as long as the client; letting go of this value does not
/// remove it.
public struct HandlerRegistration: Sendable {
    private let onRemove: @Sendable () -> Void

    init(onRemove: @escaping @Sendable () -> Void) {
        self.onRemove = onRemove
    }

    /// Removes the handler. It is not called again, not even for what waits for it already.
    public func remove() { onRemove() }
}
