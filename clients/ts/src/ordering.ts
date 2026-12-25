import type { EventEnvelope, KeptEvent, SnapshotEnvelope } from "./protocol.js";

export interface OrderingOptions {
  /** How long to wait for a missing event before asking the server for a snapshot. */
  gapWaitMs: number;
  /** A room that has been silent this long is checked against the server. */
  syncIntervalMs: number;
  /** Minimum time between two sync requests while the client is still behind. */
  syncRetryMs: number;
  /** Events held while waiting for a missing one. */
  maxBuffered: number;
  /** The most bytes those events may have. One event is held whatever its size. */
  maxBufferedBytes: number;
}

export const defaultOrderingOptions: OrderingOptions = {
  gapWaitMs: 250,
  syncIntervalMs: 15_000,
  syncRetryMs: 2_000,
  maxBuffered: 2_000,
  maxBufferedBytes: 16 * 1_048_576,
};

/** An event that waits, and how many bytes its message has. */
interface HeldEvent {
  event: EventEnvelope;
  size: number;
}

export type OrderingAction =
  | {
      kind: "snapshot";
      snapshot: SnapshotEnvelope;
      /** The kept events of the snapshot's catch-up that the app has not been given, oldest first. They come before the snapshot. */
      replayed: KeptEvent[];
      /** True when kept events may have been missed that are not in `replayed`. */
      historyGap: boolean;
    }
  | { kind: "event"; event: EventEnvelope }
  | { kind: "sync" };

export interface StreamPosition {
  ri: string | undefined;
  se: string | undefined;
  seq: number;
  /**
   * The client's place in the room's history: the position of the last kept event the app was given. Undefined when
   * there is nothing to tell the room: the client has seen no kept event and is not asking for a catch-up.
   */
  h?: number | undefined;
}

/** Which snapshot the server sent just before a reply, as that reply names it. Fields the reply lacks are undefined. */
export interface SentSnapshot {
  ri?: string | undefined;
  se?: string | undefined;
  at?: number | undefined;
}

/**
 * Turns what arrives from the network (possibly late, twice, out of order, or not at all) into what the app may see:
 * a snapshot, then that player's events in order, each exactly once. It does no I/O and owns no timers: callers pass
 * in the current time and act on the returned actions. That keeps it testable against any network behaviour.
 */
export class OrderingEngine {
  private static readonly maxRetired = 16;
  private retired: { ri: string; se: string }[] = [];
  private refused: SnapshotEnvelope | undefined;
  private ri: string | undefined;
  private se: string | undefined;
  private position = 0;
  private hasBaseline = false;
  private buffer: HeldEvent[] = [];
  private bufferedBytes = 0;
  private waitingSince: number | undefined;
  private lastSyncAt = Number.NEGATIVE_INFINITY;
  private lastActivityAt: number;
  /**
   * The client's place in the room's history: the position of the newest kept event applied, or of the newest
   * snapshot applied, whichever is later. It belongs to the incarnation the client follows.
   */
  private history = 0;
  /** A snapshot that was held back because applying it could have skipped kept events (see receiveSnapshot). */
  private held: SnapshotEnvelope | undefined;

  constructor(
    private readonly options: OrderingOptions,
    now: number,
  ) {
    this.lastActivityAt = now;
  }

  /** What the client has processed so far; sent with a sync request. */
  get current(): StreamPosition {
    // A room that keeps nothing never sees a place: the client then sends what it sent before rooms kept events.
    return { ri: this.ri, se: this.se, seq: this.position, h: this.history > 0 || this.held ? this.history : undefined };
  }

  get ready(): boolean {
    return this.hasBaseline;
  }

  /** Call when a snapshot should have arrived (after a successful join) but may have been lost. */
  expectBaseline(now: number): void {
    if (!this.hasBaseline) this.waitingSince ??= now;
  }

  receiveSnapshot(snapshot: SnapshotEnvelope, now: number): OrderingAction[] {
    this.lastActivityAt = now;
    this.refused = undefined;
    if (this.hasBaseline) {
      if (snapshot.ri === this.ri && snapshot.se === this.se) {
        // An older baseline of the stream we are already following would move the app backwards.
        if (snapshot.at < this.position) return [];
      } else if (this.retired.some((left) => left.ri === snapshot.ri && left.se === snapshot.se)) {
        // A stream the client has left does not come back, so this snapshot was on its way for a long time. Following
        // it would show the app an old state, and events it already has a second time. It is kept for the one case in
        // which the server says otherwise (see confirmResynced).
        this.refused = snapshot;
        return [];
      }

      if (this.couldHideKeptEvents(snapshot)) {
        // Held back, and the room is asked with the place; its answer carries the catch-up (see confirmInSync for the
        // other answer).
        this.held = snapshot;
        this.lastSyncAt = now;
        return [{ kind: "sync" }];
      }
    }

    return this.accept(snapshot, now);
  }

  /** `size` is how many bytes the event's message has. */
  receiveEvent(event: EventEnvelope, now: number, size = 0): OrderingAction[] {
    this.lastActivityAt = now;

    // Before any snapshot, or from another epoch or incarnation: it can only be placed once a snapshot arrives.
    if (!this.hasBaseline || event.ri !== this.ri || event.se !== this.se) {
      this.hold(event, size);
      this.waitingSince ??= now;
      return [];
    }

    if (event.seq <= this.position) return [];

    if (event.seq === this.position + 1) {
      this.position = event.seq;
      this.reached(event);
      const actions: OrderingAction[] = [{ kind: "event", event }];
      this.drain(actions);
      this.updateWaiting(now);
      return actions;
    }

    // A gap. Hold the event and give the missing ones a moment to arrive.
    this.hold(event, size);
    this.waitingSince ??= now;
    return [];
  }

  /**
   * The server answered a sync with "in-sync": this stream is the current one and nothing up to `seq` is missing.
   * Returns what to apply: nothing, unless a snapshot was held back for the answer to this sync and can be applied now.
   */
  confirmInSync(now: number): OrderingAction[] {
    this.lastActivityAt = now;

    // Anything held from another epoch or incarnation is stale, because the server just confirmed which stream is
    // current. Keeping it would make the client ask for a sync again and again. Later events of this stream were sent
    // after the server answered, so they stay: the ones before them arrive, or the next sync brings a snapshot.
    this.dropUnusable();

    // A snapshot was held back because kept events might have been missed. The server says the client has every
    // event sent to it, so none was: the events in between arrived while the sync was on its way. The snapshot's
    // history position is then the client's place, and the snapshot is applied unless it is older than where the
    // client is by now.
    const held = this.held;
    this.held = undefined;
    if (held && held.ri === this.ri && held.se === this.se) {
      if (held.at >= this.position) return this.accept(held, now);
      this.history = Math.max(this.history, historyOf(held));
    }

    this.updateWaiting(now);
    return [];
  }

  /**
   * The server answered a sync with "resynced": just before, it sent a snapshot of the stream that is current, and the
   * reply says which one (`sent`). If that very snapshot was refused because it belongs to a stream the client had
   * left, the client was wrong about which of the two streams is over (it had followed a late snapshot of an epoch it
   * had never seen), and the snapshot is applied after all.
   */
  confirmResynced(sent: SentSnapshot, now: number): OrderingAction[] {
    // That a refused snapshot arrived after the sync was sent does not make it the answer: the answer can be lost, and
    // a late snapshot of the stream that really is over can arrive in its place. So it has to be the snapshot the reply
    // names, and a reply that names none (an older server) overrides nothing. Only the last snapshot to arrive is kept.
    const refused = this.refused;
    if (!refused || refused.ri !== sent.ri || refused.se !== sent.se || refused.at !== sent.at) return [];
    if (this.couldHideKeptEvents(refused)) {
      // The sync named no place, since the client has seen no kept event. The next one does, and tick sends it.
      this.held = refused;
      this.refused = undefined;
      return [];
    }

    return this.accept(refused, now);
  }

  /** Call regularly. Returns a sync action when the client should check itself against the server. */
  tick(now: number): OrderingAction[] {
    const waiting = this.held !== undefined || (this.waitingSince !== undefined && now - this.waitingSince >= this.options.gapWaitMs);
    const behind = waiting && now - this.lastSyncAt >= this.options.syncRetryMs;
    const idle = this.hasBaseline && now - this.lastActivityAt >= this.options.syncIntervalMs && now - this.lastSyncAt >= this.options.syncIntervalMs;
    if (!behind && !idle) return [];
    this.lastSyncAt = now;
    return [{ kind: "sync" }];
  }

  /**
   * True for a snapshot without a catch-up whose history has moved past the client's place: the room did not know that
   * place. Kept events may have been missed, unless the snapshot is of the stream the client follows, at the very
   * position the client has reached: then every event sent to this player is here already.
   */
  private couldHideKeptEvents(snapshot: SnapshotEnvelope): boolean {
    return (
      snapshot.ri === this.ri &&
      typeof snapshot.after !== "number" &&
      historyOf(snapshot) > this.history &&
      !(snapshot.se === this.se && snapshot.at === this.position)
    );
  }

  private reached(event: EventEnvelope): void {
    if (typeof event.h === "number" && event.h > this.history) this.history = event.h;
  }

  private accept(snapshot: SnapshotEnvelope, now: number): OrderingAction[] {
    // The place belongs to an incarnation: a room created again under the same id starts its history over.
    const known = this.hasBaseline && snapshot.ri === this.ri;
    const place = known ? this.history : 0;

    // Of the catch-up, the app gets what it does not have yet. Events may be missing between the place and the
    // catch-up when the room says so, or when the catch-up was computed from a later place than the client's.
    let replayed: KeptEvent[] = [];
    let historyGap = false;
    if (typeof snapshot.after === "number") {
      historyGap = snapshot.gap === true || snapshot.after > place;
      replayed = keptEvents(snapshot.missed).filter((kept) => kept.h > place);
    }

    this.history = Math.max(known ? this.history : 0, historyOf(snapshot));
    this.held = undefined;

    if (this.hasBaseline && (snapshot.ri !== this.ri || snapshot.se !== this.se)) {
      // The stream the client leaves here is over. Only the last few are remembered: a snapshot is not on its way for
      // as long as it takes a room to restart that often.
      this.retired.push({ ri: this.ri!, se: this.se! });
      if (this.retired.length > OrderingEngine.maxRetired) this.retired.shift();
    }

    this.retired = this.retired.filter((left) => left.ri !== snapshot.ri || left.se !== snapshot.se);
    this.refused = undefined;
    this.ri = snapshot.ri;
    this.se = snapshot.se;
    this.position = snapshot.at;
    this.hasBaseline = true;
    this.dropUnusable();

    const actions: OrderingAction[] = [{ kind: "snapshot", snapshot, replayed, historyGap }];
    this.drain(actions);
    this.updateWaiting(now);
    return actions;
  }

  private hold(event: EventEnvelope, size: number): void {
    if (this.buffer.some(({ event: e }) => e.ri === event.ri && e.se === event.se && e.seq === event.seq)) return;
    this.buffer.push({ event, size });
    this.bufferedBytes += size;
    while (this.buffer.length > this.options.maxBuffered || (this.bufferedBytes > this.options.maxBufferedBytes && this.buffer.length > 1)) this.take(0);
  }

  /** Takes one event out of the buffer. */
  private take(index: number): EventEnvelope {
    const [held] = this.buffer.splice(index, 1);
    this.bufferedBytes -= held!.size;
    return held!.event;
  }

  /** Drops the events that are of another stream than the one the client follows, or that it has already. */
  private dropUnusable(): void {
    this.buffer = this.buffer.filter(({ event: e }) => e.ri === this.ri && e.se === this.se && e.seq > this.position);
    this.bufferedBytes = this.buffer.reduce((bytes, held) => bytes + held.size, 0);
  }

  private drain(actions: OrderingAction[]): void {
    for (;;) {
      const index = this.buffer.findIndex(({ event: e }) => e.ri === this.ri && e.se === this.se && e.seq === this.position + 1);
      if (index < 0) return;
      const event = this.take(index);
      this.position = event.seq;
      this.reached(event);
      actions.push({ kind: "event", event });
    }
  }

  private updateWaiting(now: number): void {
    if (this.buffer.length === 0) this.waitingSince = undefined;
    else this.waitingSince ??= now;
  }
}

/** A snapshot's history position, or 0 when it names none. */
function historyOf(snapshot: SnapshotEnvelope): number {
  return typeof snapshot.h === "number" ? snapshot.h : 0;
}

/** The kept events of a message (a snapshot's `missed`, a reply's `events`), without the entries that have no name or no history position. */
export function keptEvents(value: unknown): KeptEvent[] {
  if (!Array.isArray(value)) return [];
  return value.filter((kept): kept is KeptEvent => {
    const entry = kept as { t?: unknown; h?: unknown } | null;
    return typeof entry === "object" && entry !== null && typeof entry.t === "string" && Number.isSafeInteger(entry.h);
  });
}
