// What the cluster's commands did over the last minutes, for the overview's charts and lists. The API gives totals that
// never go down while a silo runs; what happened between two answers is their difference. As with the rate (rates.js), each
// silo is compared with itself alone and by its own clock, and one that is new, has restarted or was missing from the last
// answer is left out for one round. The history is the page's own: it starts when the page is opened, and no silo keeps it.

/** How long the history is, in milliseconds. */
export const span = 5 * 60_000;

/** What the lists and the averages look back on, in milliseconds. */
export const recent = 60_000;

const counts = ["count", "rejections", "failures", "milliseconds"];

function zero() {
  return { count: 0, rejections: 0, failures: 0, milliseconds: 0 };
}

function add(total, part) {
  for (const name of counts) {
    total[name] += part[name];
  }
}

function keyOf(command) {
  return `${command.type}/${command.name}`;
}

export class Activity {
  /** The last answer of each silo that answered last time, by its address: { at, commands, byCommand }. */
  #last = new Map();

  /**
   * What happened between two answers, the oldest first: { at, seconds, perSecond, total, commands, silos }, with the
   * commands by their key, and each silo's commands a second by its address.
   */
  #samples = [];

  /** The history, the oldest first. Each has what a chart shows: failed a second, and the average time or null. */
  get samples() {
    return this.#samples;
  }

  /**
   * Takes an overview that was answered at a time of this computer's clock. perSecond is the cluster's rate then
   * (rates.js), or null when it is not known: then there is nothing to compare, and no sample is made.
   */
  update(overview, perSecond, at) {
    const next = new Map();
    const commands = new Map();
    const silos = new Map();
    const total = zero();
    let seconds = 0;
    let failedPerSecond = 0;
    for (const silo of overview.silos) {
      const now = { at: Date.parse(silo.at), commands: silo.commands, byCommand: new Map((silo.byCommand ?? []).map((command) => [keyOf(command), command])) };
      const before = this.#last.get(silo.silo);
      const passed = before ? (now.at - before.at) / 1000 : 0;
      if (before && passed <= 0) {
        // The same answer again: the older one stays the one to compare with.
        next.set(silo.silo, before);
        continue;
      }

      next.set(silo.silo, now);
      if (!before || now.commands < before.commands) {
        continue;
      }

      seconds = Math.max(seconds, passed);
      silos.set(silo.silo, (now.commands - before.commands) / passed);
      for (const [key, command] of now.byCommand) {
        const was = before.byCommand.get(key) ?? zero();
        const part = zero();
        for (const name of counts) {
          part[name] = Math.max(0, command[name] - was[name]);
        }

        if (part.count === 0) {
          continue;
        }

        const sum = commands.get(key) ?? { type: command.type, name: command.name, ...zero() };
        add(sum, part);
        commands.set(key, sum);
        add(total, part);
        failedPerSecond += part.failures / passed;
      }
    }

    this.#last = next;
    if (seconds > 0 && perSecond !== null) {
      this.#samples.push({ at, seconds, perSecond, failedPerSecond, average: average(total), total, commands, silos });
    }

    while (this.#samples.length && this.#samples[0].at < at - span) {
      this.#samples.shift();
    }
  }

  /**
   * The last minute, or as much of it as the page has seen: { seconds, total, commands }, with what each command did, in no
   * order. seconds is 0 when nothing was compared yet.
   */
  recent() {
    const newest = this.#samples.at(-1)?.at ?? 0;
    const total = zero();
    const commands = new Map();
    let seconds = 0;
    for (const sample of this.#samples) {
      if (sample.at <= newest - recent) {
        continue;
      }

      seconds += sample.seconds;
      add(total, sample.total);
      for (const [key, command] of sample.commands) {
        const sum = commands.get(key) ?? { type: command.type, name: command.name, ...zero() };
        add(sum, command);
        commands.set(key, sum);
      }
    }

    return { seconds, total, commands: [...commands.values()] };
  }

  /** A silo's commands a second between its last two answers, or null when they cannot be compared. */
  ofSilo(silo) {
    return this.#samples.at(-1)?.silos.get(silo) ?? null;
  }
}

/** The average time of a command, in milliseconds; null when none ran. */
export function average(sum) {
  return sum.count > 0 ? sum.milliseconds / sum.count : null;
}
