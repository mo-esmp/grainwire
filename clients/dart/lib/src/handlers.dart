// ignore_for_file: public_member_api_docs, not part of the package's API

import 'dart:async';

/// The handlers an app has added for one thing. Each is called in the zone it was added in, and what it throws goes to
/// that zone, so that one handler cannot stop the others or the client.
final class Handlers<F extends Function> {
  // Replaced and never changed, so that a handler can add or remove handlers while they are being called.
  List<_Handler<F>> _all = const [];

  /// Adds a handler. Returns the function that removes it.
  void Function() add(F handler) {
    final added = _Handler(handler, Zone.current);
    _all = [..._all, added];
    return () => _all = [
      for (final other in _all)
        if (!identical(other, added)) other,
    ];
  }

  /// Calls [invoke] with each handler.
  void call(void Function(F handler) invoke) {
    for (final handler in _all) {
      handler.zone.runUnaryGuarded(invoke, handler.function);
    }
  }
}

final class _Handler<F extends Function> {
  _Handler(this.function, this.zone);

  final F function;
  final Zone zone;
}
