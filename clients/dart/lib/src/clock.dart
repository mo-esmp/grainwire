// ignore_for_file: public_member_api_docs, not part of the package's API

/// The time in milliseconds, from any starting point. It never goes back.
typedef Clock = int Function();

/// A clock that goes on while the device sleeps.
///
/// Dart's [Stopwatch] stands still while a phone or a laptop is suspended, and the time of day does not, but the time of
/// day can be set. So this counts with the stopwatch, and adds what the time of day moved ahead of it by. Setting the
/// time of day forward looks like sleep; the client then checks its connection for nothing, which does no harm.
Clock systemClock() {
  final watch = Stopwatch()..start();
  final startedAt = DateTime.now().millisecondsSinceEpoch;
  var asleep = 0;
  // How far the time of day was ahead of the stopwatch when they were last compared.
  var ahead = 0;
  return () {
    final awake = watch.elapsedMilliseconds;
    final nowAhead = DateTime.now().millisecondsSinceEpoch - startedAt - awake;
    // Less than this is the time of day being corrected in small steps.
    if (nowAhead - ahead > 1000) asleep += nowAhead - ahead;
    ahead = nowAhead;
    return awake + asleep;
  };
}
