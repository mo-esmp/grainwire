// The heist's clock in this browser. The server says what the clock read when it sent something, and that took a while
// to get here: so this clock runs behind the server's by the time of the quickest message so far, and never ahead of it.
// Two browsers are then apart by the difference between their connections, whatever their own clocks say.

export class HeistClock {
  /** The heist's clock minus this computer's, or undefined before the first message. */
  private offset: number | undefined;
  private stopped: number | undefined = 0;

  /** @param now This computer's clock, in milliseconds. It must never jump, so it is not the time of day. */
  constructor(private readonly now: () => number = () => performance.now()) {}

  /** What the heist's clock reads. */
  get time(): number {
    return this.stopped ?? this.now() + (this.offset ?? 0);
  }

  get running(): boolean {
    return this.stopped === undefined;
  }

  /** The heist begins or goes on: the clock starts from what the server says. */
  start(time: number): void {
    this.offset = time - this.now();
    this.stopped = undefined;
  }

  /** The heist stands still. */
  stop(time: number): void {
    this.stopped = time;
  }

  /** Something that happened at this moment has got here, so it cannot be earlier than that. */
  heard(time: number): void {
    if (this.running && this.offset !== undefined) this.offset = Math.max(this.offset, time - this.now());
  }
}
