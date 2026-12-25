package dev.grainwire.internal

import kotlin.math.max
import kotlin.math.min

/**
 * The times and limits of an [OrderingEngine]. All times are in milliseconds.
 *
 * @property gapWait How long to wait for a missing event before asking the server for a snapshot.
 * @property syncInterval A room that has been silent this long is checked against the server.
 * @property syncRetry Minimum time between two sync requests while the client is still behind.
 * @property maxBuffered Events held while waiting for a missing one.
 * @property maxBufferedBytes The most bytes those events may have. One event is held whatever its size.
 */
internal class OrderingOptions(
    val gapWait: Long = 250,
    val syncInterval: Long = 15_000,
    val syncRetry: Long = 2_000,
    val maxBuffered: Int = 2_000,
    val maxBufferedBytes: Long = 16 * 1_048_576,
)

/** What the client does with something that arrived, or because time has passed. */
internal sealed interface OrderingAction

/**
 * Gives the app a snapshot.
 *
 * @property replayed The kept events of the snapshot's catch-up that the app has not been given, oldest first. They come
 * before the snapshot.
 * @property historyGap True when kept events may have been missed that are not in [replayed].
 * @property place The client's place in the room's history before this snapshot. A caller that does not give the app the
 * snapshot and its replayed events passes it, plus one, to [OrderingEngine.historyNotGiven].
 */
internal class ApplySnapshot(
    val snapshot: SnapshotMessage,
    val replayed: List<KeptEvent>,
    val historyGap: Boolean,
    val place: Long,
) : OrderingAction

/** Gives the app an event. */
internal class ApplyEvent(val event: EventMessage) : OrderingAction

/** Asks the server whether the client is where the room is. */
internal data object SendSync : OrderingAction

/**
 * How far a client has got in a room's stream, as a sync request names it.
 *
 * @property h The client's place in the room's history: the position of the last kept event the app was given. Null when
 * there is nothing to tell the room: the client has seen no kept event and is not asking for a catch-up.
 */
internal data class StreamPosition(val ri: String?, val se: String?, val seq: Long, val h: Long?)

/**
 * Turns what arrives from the network (possibly late, twice, out of order, or not at all) into what the app may see: a
 * snapshot, then that player's events in order, each exactly once. It does no I/O and owns no timers: callers pass in the
 * current time and act on the returned actions. That keeps it testable against any network behaviour.
 *
 * A port of `clients/ts/src/ordering.ts`, with the rules for a queue of handler calls of the .NET client; the traces in
 * `docs/protocol-golden/ordering` hold all of them to the same rules. One room has one engine, used by one caller at a
 * time.
 */
internal class OrderingEngine(private val options: OrderingOptions, now: Long) {
    private data class Stream(val ri: String, val se: String)

    private val retired = ArrayDeque<Stream>()
    private val buffer = ArrayList<EventMessage>()
    private var bufferedBytes = 0L
    private var refused: SnapshotMessage? = null
    private var ri: String? = null
    private var se: String? = null
    private var position = 0L
    private var waitingSince: Long? = null
    private var lastSyncAt = NEVER
    private var lastActivityAt = now

    /**
     * The position of the newest kept event applied, or of the newest snapshot applied, whichever is later. It belongs to
     * the incarnation the client follows.
     */
    private var history = 0L

    /** The lowest position of a kept event that was applied here but never given to the app (see [historyNotGiven]). */
    private var notGivenFrom: Long? = null

    /** A snapshot that was held back because applying it could have skipped kept events (see [receiveSnapshot]). */
    private var held: SnapshotMessage? = null

    /** The client's place in the room's history: the position of the last kept event the app was given. */
    private val place: Long get() = notGivenFrom?.let { min(it - 1, history) } ?: history

    /** What the client has processed so far; sent with a sync request. */
    // A room that keeps nothing never sees a place: the client then sends what it sent before rooms kept events.
    val current: StreamPosition
        get() = StreamPosition(ri, se, position, if (place > 0 || held != null || notGivenFrom != null) place else null)

    /** True once the client has a snapshot of the room. */
    var ready: Boolean = false
        private set

    /** The first moment at which [tick] asks for a sync if nothing arrives before, or null when it will not ask. */
    val nextTick: Long?
        get() {
            val waitsUntil = if (held != null) NEVER else waitingSince?.let { it + options.gapWait }
            val behind = waitsUntil?.let { max(it, lastSyncAt + options.syncRetry) }
            val idle = if (ready) max(lastActivityAt, lastSyncAt) + options.syncInterval else null
            return if (behind == null || idle == null) behind ?: idle else min(behind, idle)
        }

    /**
     * Says that the app was not given the kept events from history position [from] on, although they were applied here: the
     * caller dropped their handler calls. The place the client names to the server goes back to just before them, and stays
     * there until a snapshot's catch-up has brought them again.
     */
    fun historyNotGiven(from: Long) {
        notGivenFrom = min(from, notGivenFrom ?: from)
    }

    /** Call when a snapshot should have arrived (after a successful join) but may have been lost. */
    fun expectBaseline(now: Long) {
        if (!ready) waitingSince = waitingSince ?: now
    }

    fun receiveSnapshot(snapshot: SnapshotMessage, now: Long): List<OrderingAction> {
        lastActivityAt = now
        refused = null
        if (ready) {
            if (snapshot.ri == ri && snapshot.se == se) {
                // An older baseline of the stream we are already following would move the app backwards.
                if (snapshot.at < position) return emptyList()
            } else if (Stream(snapshot.ri, snapshot.se) in retired) {
                // A stream the client has left does not come back, so this snapshot was on its way for a long time.
                // Following it would show the app an old state, and events it already has a second time. It is kept for
                // the one case in which the server says otherwise (see confirmResynced).
                refused = snapshot
                return emptyList()
            }

            if (couldHideKeptEvents(snapshot)) {
                // Held back, and the room is asked with the place; its answer carries the catch-up (see confirmInSync for
                // the other answer).
                held = snapshot
                lastSyncAt = now
                return listOf(SendSync)
            }
        }

        return accept(snapshot, now)
    }

    fun receiveEvent(event: EventMessage, now: Long): List<OrderingAction> {
        lastActivityAt = now

        // Before any snapshot, or from another epoch or incarnation: it can only be placed once a snapshot arrives.
        if (!ready || !event.isCurrent) {
            hold(event)
            waitingSince = waitingSince ?: now
            return emptyList()
        }

        if (event.seq <= position) return emptyList()

        if (event.seq == position + 1) {
            advanceTo(event)
            if (buffer.isEmpty()) {
                waitingSince = null
                return listOf(ApplyEvent(event))
            }

            val actions = mutableListOf<OrderingAction>(ApplyEvent(event))
            drain(actions)
            updateWaiting(now)
            return actions
        }

        // A gap. Hold the event and give the missing ones a moment to arrive.
        hold(event)
        waitingSince = waitingSince ?: now
        return emptyList()
    }

    /**
     * The server answered a sync with "in-sync": this stream is the current one and nothing up to `seq` is missing.
     * Returns what to apply: nothing, unless a snapshot was held back for the answer to this sync and can be applied now.
     */
    fun confirmInSync(now: Long): List<OrderingAction> {
        lastActivityAt = now

        // Anything held from another epoch or incarnation is stale, because the server just confirmed which stream is
        // current. Keeping it would make the client ask for a sync again and again. Later events of this stream were sent
        // after the server answered, so they stay: the ones before them arrive, or the next sync brings a snapshot.
        dropStale()

        // A snapshot was held back because kept events might have been missed. The server says the client has every event
        // sent to it, so none was: the events in between arrived while the sync was on its way. The snapshot's history
        // position is then the client's place, and the snapshot is applied unless it is older than where the client is by
        // now. Not so while the app is owed kept events it was not given (historyNotGiven): "in sync" speaks of what
        // arrived here, not of what reached the app, and applying the snapshot would write the debt off. The held snapshot
        // is dropped, and the caller's next snapshot, asked for with the place, pays it.
        val held = held
        this.held = null
        if (held != null && notGivenFrom == null && held.ri == ri && held.se == se) {
            if (held.at >= position) return accept(held, now)
            history = max(history, held.h ?: 0)
        }

        updateWaiting(now)
        return emptyList()
    }

    /**
     * The server answered a sync with "resynced": just before, it sent a snapshot of the stream that is current, and the
     * reply says which one ([ri], [se], [at]; null where the reply has none). If that very snapshot was refused because it
     * belongs to a stream the client had left, the client was wrong about which of the two streams is over (it had
     * followed a late snapshot of an epoch it had never seen), and the snapshot is applied after all.
     */
    fun confirmResynced(ri: String?, se: String?, at: Long?, now: Long): List<OrderingAction> {
        // That a refused snapshot arrived after the sync was sent does not make it the answer: the answer can be lost, and
        // a late snapshot of the stream that really is over can arrive in its place. So it has to be the snapshot the reply
        // names, and a reply that names none (an older server) overrides nothing. Only the last snapshot to arrive is kept.
        val refused = refused
        if (refused == null || refused.ri != ri || refused.se != se || refused.at != at) return emptyList()
        if (couldHideKeptEvents(refused)) {
            // The sync named no place, since the client has seen no kept event. The next one does, and tick sends it.
            held = refused
            this.refused = null
            return emptyList()
        }

        return accept(refused, now)
    }

    /** Call when [nextTick] has come. Returns a sync action when the client should check itself against the server. */
    fun tick(now: Long): List<OrderingAction> {
        val next = nextTick
        if (next == null || now < next) return emptyList()
        lastSyncAt = now
        return listOf(SendSync)
    }

    private val EventMessage.isCurrent: Boolean get() = ri == this@OrderingEngine.ri && se == this@OrderingEngine.se

    /**
     * True for a snapshot without a catch-up whose history has moved past the client's place: the room did not know that
     * place. Kept events may have been missed, unless the snapshot is of the stream the client follows, at the very
     * position the client has reached, and the app was given all of it: then every event sent to this player is here
     * already.
     */
    private fun couldHideKeptEvents(snapshot: SnapshotMessage): Boolean =
        snapshot.ri == ri &&
            snapshot.after == null &&
            (snapshot.h ?: 0) > place &&
            !(snapshot.se == se && snapshot.at == position && notGivenFrom == null)

    private fun advanceTo(event: EventMessage) {
        position = event.seq
        if (event.h != null && event.h > history) history = event.h
    }

    private fun accept(snapshot: SnapshotMessage, now: Long): List<OrderingAction> {
        // The place belongs to an incarnation: a room created again under the same id starts its history over.
        val known = ready && snapshot.ri == ri
        val place = if (known) place else 0

        // Of the catch-up, the app gets what it does not have yet. Events may be missing between the place and the
        // catch-up when the room says so, or when the catch-up was computed from a later place than the client's.
        val hasCatchUp = snapshot.after != null
        val replayed = if (hasCatchUp) snapshot.missed.filter { it.h > place } else emptyList()
        val historyGap = hasCatchUp && (snapshot.gap || snapshot.after > place)

        // The app is still owed what it was not given beyond the snapshot's own history: a snapshot that was on its way for a
        // long time says nothing of it. Only another incarnation writes it off.
        val covered = snapshot.h ?: 0
        notGivenFrom = notGivenFrom?.takeIf { known && covered < history }?.let { max(it, covered + 1) }
        history = max(if (known) history else 0, covered)
        held = null

        val stream = Stream(snapshot.ri, snapshot.se)
        val left = ri?.let { ri -> se?.let { se -> Stream(ri, se) } }
        if (left != null && left != stream) {
            // The stream the client leaves here is over. Only the last few are remembered: a snapshot is not on its way
            // for as long as it takes a room to restart that often.
            retired.addLast(left)
            if (retired.size > MAX_RETIRED) retired.removeFirst()
        }

        retired.remove(stream)
        refused = null
        ri = snapshot.ri
        se = snapshot.se
        position = snapshot.at
        ready = true
        dropStale()

        val actions = mutableListOf<OrderingAction>(ApplySnapshot(snapshot, replayed, historyGap, place))
        drain(actions)
        updateWaiting(now)
        if (notGivenFrom != null) {
            // Asked at once: the caller takes a snapshot for the end of what it skipped, and would not ask by itself.
            lastSyncAt = now
            actions.add(SendSync)
        }

        return actions
    }

    /** Keeps only the held events that can still follow in the current stream. */
    private fun dropStale() {
        if (buffer.removeAll { !it.isCurrent || it.seq <= position }) bufferedBytes = buffer.sumOf { it.size.toLong() }
    }

    /** Takes one event out of the buffer. */
    private fun take(index: Int): EventMessage = buffer.removeAt(index).also { bufferedBytes -= it.size }

    private fun hold(event: EventMessage) {
        if (buffer.any { it.ri == event.ri && it.se == event.se && it.seq == event.seq }) return
        buffer.add(event)
        bufferedBytes += event.size
        while (buffer.size > options.maxBuffered || (bufferedBytes > options.maxBufferedBytes && buffer.size > 1)) take(0)
    }

    private fun drain(actions: MutableList<OrderingAction>) {
        while (true) {
            val index = buffer.indexOfFirst { it.isCurrent && it.seq == position + 1 }
            if (index < 0) return
            val event = take(index)
            advanceTo(event)
            actions.add(ApplyEvent(event))
        }
    }

    private fun updateWaiting(now: Long) {
        waitingSince = if (buffer.isEmpty()) null else waitingSince ?: now
    }

    private companion object {
        const val MAX_RETIRED = 16
        const val NEVER = -(1L shl 52)
    }
}
