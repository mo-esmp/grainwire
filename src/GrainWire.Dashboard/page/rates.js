// The cluster's commands a second (design 6.8). The API gives totals that never go down while a silo runs; the rate
// comes from two answers of the same silo and the time between them by that silo's own clock, never the browser's.
// A silo is known by its address with its generation, so a silo that restarted is a new one. A new silo, a restarted
// one, and one that was missing from the last answer start over and are left out of the rate for one round, so a silo
// that comes or goes never shows as a jump or a negative rate.

export class Rates {
  /** The last answer of each silo that answered last time, by its address: { at, commands, perSecond }. */
  #last = new Map();

  /**
   * Takes an overview and gives the rate of the silos that can be compared.
   * perSecond is null when no silo can be compared with an answer of its own. partial is true when silos did not
   * answer, or when a silo that answered was left out of a rate that is known.
   */
  update(overview) {
    const next = new Map();
    let total = 0;
    let known = false;
    let leftOut = false;
    for (const silo of overview.silos) {
      const now = { at: Date.parse(silo.at), commands: silo.commands, perSecond: null };
      const before = this.#last.get(silo.silo);
      if (before) {
        const seconds = (now.at - before.at) / 1000;
        if (seconds <= 0) {
          // The same answer again, as the host keeps one for a second: nothing has moved, so the last rate stands,
          // and the older answer stays the one to compare with.
          Object.assign(now, before);
        } else if (now.commands >= before.commands) {
          now.perSecond = (now.commands - before.commands) / seconds;
        }

        // Fewer commands than before at the same address: the totals started over. Left out, as a new silo is.
      }

      next.set(silo.silo, now);
      if (now.perSecond === null) {
        leftOut = true;
      } else {
        total += now.perSecond;
        known = true;
      }
    }

    this.#last = next;
    const missing = (overview.missing?.noAnswer?.length ?? 0) + (overview.missing?.olderVersion?.length ?? 0);
    return { perSecond: known ? total : null, partial: missing > 0 || (known && leftOut) };
  }
}
