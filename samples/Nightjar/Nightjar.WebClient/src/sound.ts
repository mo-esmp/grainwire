// Everything that is heard. Like the pictures it is made in code: there are no sound files. It is made from what this browser
// was told and no more, and no sound says something a player needs that is not on their screen.
import { suspicionAt } from "./heist";
import type { World } from "./heist";
import type { Side } from "./howto";
import type { HeistView } from "./nightjar.contract";

/** A sound that is over by itself. */
export type Cue = keyof ReturnType<typeof createCues>;

/** Where a sound goes: the context, what is heard directly, and the echo of a large room. */
interface Out {
  ctx: BaseAudioContext;
  dry: AudioNode;
  echo: AudioNode;
  noise: AudioBuffer;
}

interface Tone {
  /** Hertz at the start, and at the end if it glides. */
  hz: number;
  to?: number;
  /** Seconds from now, and until it is gone. */
  at?: number;
  long: number;
  loud: number;
  type?: OscillatorType;
  /** How much of it goes into the echo. */
  echo?: number;
  /** From -1, left, to 1, right. */
  pan?: number;
}

interface Hiss extends Omit<Tone, "type"> {
  filter?: BiquadFilterType;
  sharp?: number;
  /** Seconds until it is loudest. */
  rise?: number;
}

const SILENT = 0.0001;

function send(out: Out, node: AudioNode, echo: number, pan: number): void {
  let last = node;
  if (pan) {
    last = new StereoPannerNode(out.ctx, { pan: Math.max(-1, Math.min(1, pan)) });
    node.connect(last);
  }
  last.connect(out.dry);
  if (echo) last.connect(new GainNode(out.ctx, { gain: echo })).connect(out.echo);
}

/** One note that dies away. */
function tone(out: Out, { hz, to = hz, at = 0, long, loud, type = "sine", echo = 0, pan = 0 }: Tone): void {
  const from = out.ctx.currentTime + at,
    osc = new OscillatorNode(out.ctx, { type, frequency: hz }),
    level = new GainNode(out.ctx, { gain: 0 });
  osc.frequency.setValueAtTime(hz, from);
  if (to !== hz) osc.frequency.exponentialRampToValueAtTime(to, from + long);
  level.gain.setValueAtTime(0, from);
  level.gain.linearRampToValueAtTime(loud, from + 0.005);
  level.gain.exponentialRampToValueAtTime(SILENT, from + long);
  osc.connect(level);
  send(out, level, echo, pan);
  osc.start(from);
  osc.stop(from + long);
}

/** A piece of noise through a filter: a step, a click, paper, metal. */
function hiss(out: Out, { hz, to = hz, at = 0, long, loud, echo = 0, pan = 0, filter = "bandpass", sharp = 1, rise = 0.002 }: Hiss): void {
  const from = out.ctx.currentTime + at,
    source = new AudioBufferSourceNode(out.ctx, { buffer: out.noise, loop: true }),
    band = new BiquadFilterNode(out.ctx, { type: filter, frequency: hz, Q: sharp }),
    level = new GainNode(out.ctx, { gain: 0 });
  band.frequency.setValueAtTime(hz, from);
  if (to !== hz) band.frequency.exponentialRampToValueAtTime(to, from + long);
  level.gain.setValueAtTime(0, from);
  level.gain.linearRampToValueAtTime(loud, from + rise);
  level.gain.exponentialRampToValueAtTime(SILENT, from + long);
  source.connect(band).connect(level);
  send(out, level, echo, pan);
  source.start(from, Math.random() * out.noise.duration);
  source.stop(from + long);
}

// ---------------------------------------------------------------- the Lark's tune

/** A note as its half tones above the A below middle C, and how many beats it lasts. */
const TUNE: [note: number, beats: number][] = [
  [12, 1],
  [17, 1],
  [20, 1],
  [19, 2],
  [15, 1],
  [17, 1],
  [20, 1],
  [24, 1],
  [22, 3],
  [20, 1],
  [19, 1],
  [17, 1],
  [16, 2],
  [19, 1],
  [17, 1],
  [12, 1],
  [16, 1],
  [17, 3],
];
/** What goes with each of its bars: a low note, and two that answer it. */
const CHORDS = [
  [-7, 5, 8],
  [0, 7, 3],
  [-7, 5, 8],
  [-9, 3, 7],
  [-11, 5, 8],
  [0, 7, 4],
  [0, 7, 4],
  [-7, 5, 8],
];
const hertz = (note: number) => 220 * 2 ** (note / 12);
/** The same tune when it ends well: in D major. */
const bright = (note: number) => ([1, 3, 8].includes(((note % 12) + 12) % 12) ? note + 1 : note);

/** One tooth of the music box. */
function tooth(out: Out, note: number, loud: number, at = 0): void {
  const hz = hertz(note + 12);
  tone(out, { hz, at, long: 1.7, loud, echo: 0.5 });
  tone(out, { hz: hz * 2.004, at, long: 0.7, loud: loud * 0.28, echo: 0.3 });
  tone(out, { hz: hz * 5.42, at, long: 0.12, loud: loud * 0.12 });
}

/** The first bars of the tune, or all eight. The clockwork can run down towards the end. */
function tune(out: Out, bars: number, { loud = 0.07, beat = 0.42, slower = 0, happy = false, at = 0 } = {}): void {
  const key = happy ? bright : (note: number) => note;
  const time = (beats: number) => at + beats * beat * (1 + (slower * beats) / (bars * 3));
  let beats = 0;
  for (const [note, long] of TUNE) {
    if (beats >= bars * 3) break;
    tooth(out, key(note), loud, time(beats));
    beats += long;
  }

  CHORDS.slice(0, bars).forEach((chord, bar) =>
    chord.forEach((note, i) => tooth(out, key(note), loud * (i ? 0.3 : 0.5), time(bar * 3 + i))),
  );
}

// ---------------------------------------------------------------- what can happen

/** The sounds, each a function of how loud it is and where: 1 is beside you. */
function createCues(out: Out) {
  /** Something heavy that falls into place. */
  const thud = (loud: number, at = 0, hz = 95) => {
    tone(out, { hz, to: 38, at, long: 0.38, loud: loud * 0.5, echo: 0.6 });
    hiss(out, { hz: 420, at, long: 0.12, loud: loud * 0.4, echo: 0.5, filter: "lowpass" });
  };
  const click = (loud: number, at = 0, hz = 2600) => hiss(out, { hz, at, long: 0.035, loud, sharp: 1.6 });
  const clink = (loud: number, at: number, hz: number) => {
    tone(out, { hz, at, long: 0.35, loud: loud * 0.5, echo: 0.35, type: "triangle" });
    tone(out, { hz: hz * 2.76, at, long: 0.16, loud: loud * 0.3, echo: 0.2 });
  };
  /** What says that something is solved. */
  const chime = (at = 0) => [17, 20, 24].forEach((note, i) => tooth(out, note, 0.05, at + i * 0.11));

  return {
    /** A soft sole on the floor. */
    sneak: (loud = 1, pan = 0) => hiss(out, { hz: 520, long: 0.1, loud: 0.26 * loud, pan, filter: "lowpass", rise: 0.02 }),
    /** A guard's hard heel. */
    heel(loud = 1, pan = 0) {
      const hz = 105 + Math.random() * 14;
      tone(out, { hz, to: 52, long: 0.12, loud: 0.6 * loud, pan, echo: 0.7, type: "triangle" });
      hiss(out, { hz: 1500, long: 0.035, loud: 0.7 * loud, pan, echo: 0.7 });
      hiss(out, { hz: 2100, at: 0.07, long: 0.035, loud: 0.25 * loud, pan, echo: 0.5 });
    },
    tick: (loud = 1) => hiss(out, { hz: 3100, long: 0.04, loud: 0.7 * loud, echo: 0.5, sharp: 5 }),
    tock: (loud = 1) => hiss(out, { hz: 2300, long: 0.05, loud: 0.7 * loud, echo: 0.5, sharp: 5 }),
    /** A heart, or a drum far away. */
    beat(loud = 1) {
      tone(out, { hz: 66, to: 44, long: 0.2, loud: 0.55 * loud, type: "triangle" });
      tone(out, { hz: 58, to: 40, at: 0.17, long: 0.24, loud: 0.38 * loud, type: "triangle" });
    },

    // the page
    partner() {
      clink(0.18, 0, hertz(24));
      clink(0.18, 0.16, hertz(29));
    },
    ready: () => clink(0.2, 0, hertz(29)),
    begin() {
      thud(0.8);
      tone(out, { hz: 73, long: 2.6, loud: 0.12, type: "triangle", echo: 0.8 });
    },

    // the desk
    /** A switch or a button under the hacker's finger. */
    press() {
      click(1.1);
      click(0.7, 0.045, 1500);
    },
    /** The tape of the camera's loop runs back. */
    tape() {
      hiss(out, { hz: 900, to: 2600, long: 0.45, loud: 0.2, sharp: 4, rise: 0.1 });
      tone(out, { hz: 420, to: 1300, at: 0.03, long: 0.4, loud: 0.02, type: "sawtooth" });
      click(0.9, 0.45);
    },
    /** The bolt of the corridor's door. */
    bolt(loud = 1) {
      hiss(out, { hz: 700, to: 1500, long: 0.14, loud: 0.12 * loud, sharp: 3, rise: 0.05 });
      thud(0.45 * loud, 0.13, 130);
      clink(0.05 * loud, 0.13, 640);
    },
    /** The lights of a whole room go out. */
    dark(loud = 1) {
      thud(0.7 * loud);
      tone(out, { hz: 118, to: 40, at: 0.02, long: 0.8, loud: 0.07 * loud, type: "sawtooth", echo: 0.4 });
    },
    /** They come on again, one after the other. */
    light(loud = 1) {
      for (const at of [0, 0.13, 0.31]) {
        thud(0.35 * loud, at, 140);
        clink(0.025 * loud, at + 0.02, 1900 + at * 900);
      }
    },
    /** The wrong breaker. */
    jam() {
      tone(out, { hz: 98, long: 0.5, loud: 0.16, type: "square" });
      tone(out, { hz: 104, long: 0.5, loud: 0.16, type: "sawtooth" });
      hiss(out, { hz: 3600, long: 0.3, loud: 0.3, sharp: 0.7 });
    },

    // the agent's hands
    paper: () => [0, 0.07, 0.16].forEach((at) => hiss(out, { hz: 3800, at, long: 0.12, loud: 0.14, sharp: 0.6, rise: 0.02 })),
    /** The agent comes to a thing. */
    reach: () => hiss(out, { hz: 900, to: 420, long: 0.18, loud: 0.22, sharp: 0.7, rise: 0.05 }),
    dial: () => click(1.6, 0, 1900 + Math.random() * 300),
    /** Hangers knock against each other: that was the wrong coat. */
    hangers: () => [0, 0.06, 0.15, 0.21, 0.33].forEach((at, i) => clink(0.2 - i * 0.02, at, 1250 + ((i * 7) % 5) * 170)),
    /** A frame knocks against the wall. */
    knock() {
      thud(0.5, 0, 170);
      thud(0.3, 0.14, 150);
    },
    /** The handle of the vault does not turn. */
    stuck() {
      thud(0.7, 0, 120);
      clink(0.1, 0.01, 330);
      clink(0.06, 0.16, 330);
    },

    // what is solved
    card() {
      hiss(out, { hz: 1300, to: 2600, long: 0.2, loud: 0.18, sharp: 0.7, rise: 0.08 });
      chime(0.15);
    },
    door() {
      tone(out, { hz: 1480, long: 0.09, loud: 0.05, type: "square" });
      tone(out, { hz: 1976, at: 0.1, long: 0.14, loud: 0.05, type: "square" });
      thud(0.5, 0.3, 130);
      chime(0.42);
    },
    fake() {
      hiss(out, { hz: 260, to: 520, long: 0.5, loud: 0.12, sharp: 9, rise: 0.2 });
      chime(0.4);
    },
    vault() {
      for (let i = 0; i < 7; i++) click(0.7, i * 0.085, 1100 + i * 90);
      hiss(out, { hz: 130, to: 75, at: 0.6, long: 1.7, loud: 0.5, sharp: 3, rise: 0.4, echo: 0.6 });
      thud(1, 0.62, 80);
      chime(1);
    },
    lark: () => tune(out, 2, { loud: 0.09, beat: 0.26 }),

    // the way out
    /** Four shutters come down, each further away. */
    shutters() {
      [1, 0.6, 0.35, 0.2].forEach((loud, i) => {
        hiss(out, { hz: 520, to: 240, at: 0.35 + i * 0.3, long: 0.45, loud: 0.22 * loud, sharp: 1.2, rise: 0.25, echo: 0.6 });
        thud(1.1 * loud, 0.72 + i * 0.3, 85);
        clink(0.08 * loud, 0.73 + i * 0.3, 390);
      });
    },
    /** One of them goes up. */
    shutter(loud = 1) {
      for (let i = 0; i < 6; i++) hiss(out, { hz: 480 + i * 60, at: i * 0.09, long: 0.08, loud: 0.2 * loud, sharp: 2, echo: 0.5 });
      thud(0.7 * loud, 0.56, 110);
      tooth(out, 24, 0.04 * loud, 0.6);
    },

    // how it goes on
    /** Somebody saw the agent. */
    caught() {
      thud(1.2);
      for (const hz of [73.4, 77.8, 110]) tone(out, { hz, long: 1.9, loud: 0.1, type: "sawtooth", echo: 0.7 });
    },
    won: () => tune(out, 8, { loud: 0.09, beat: 0.3, happy: true, at: 0.5 }),
    lost() {
      thud(1.1);
      thud(0.7, 0.35);
      [17, 16, 12, 5].forEach((note, i) => tooth(out, note, 0.07, 0.9 + i * 0.55));
    },

    // the introduction
    /** The Lark is wound up, sings, and runs down. */
    wind() {
      for (let i = 0; i < 9; i++) click(0.6, i * 0.09, 1500 + (i % 3) * 200);
      tune(out, 4, { loud: 0.09, beat: 0.36, slower: 0.5, at: 1 });
    },
    /** A door of steel falls shut. */
    slam() {
      thud(1.2, 0.1, 80);
      clink(0.1, 0.12, 210);
      hiss(out, { hz: 200, at: 0.1, long: 1.2, loud: 0.2, filter: "lowpass", echo: 0.8 });
    },
  };
}

/** A guard on the radio. It is no language: what they say is written on the desk. It gives back what cuts it off. */
function speak(out: Out, text: string): () => void {
  const { ctx } = out,
    now = ctx.currentTime + 0.12,
    syllables = Math.min(16, Math.max(3, text.match(/[aeiouy]+/gi)?.length ?? 3)),
    // Every post has a voice of its own.
    pitch = { "2": 104, "3": 138 }[/Post (\d)/.exec(text)?.[1] ?? ""] ?? 88,
    throat = new OscillatorNode(ctx, { type: "sawtooth", frequency: pitch }),
    mouth = new GainNode(ctx, { gain: 0 }),
    level = new GainNode(ctx, { gain: 0.55 }),
    set = new BiquadFilterNode(ctx, { type: "bandpass", frequency: 1300, Q: 0.7 }),
    vowels = [
      [330, 2100],
      [560, 1750],
      [710, 1200],
      [460, 900],
      [350, 720],
    ] as const,
    formants = [5, 9].map((Q) => new BiquadFilterNode(ctx, { type: "bandpass", frequency: 500, Q }));
  for (const formant of formants) throat.connect(formant).connect(mouth);
  mouth.connect(set).connect(level).connect(out.dry);
  let at = now;
  for (let i = 0; i < syllables; i++) {
    const long = 0.1 + Math.random() * 0.09,
      vowel = vowels[Math.floor(Math.random() * vowels.length)]!;
    formants.forEach((formant, f) => formant.frequency.setTargetAtTime(vowel[f]!, at, 0.02));
    throat.frequency.setTargetAtTime(pitch * (1.12 - (i / syllables) * 0.25 + Math.random() * 0.12), at, 0.03);
    mouth.gain.setTargetAtTime(1, at, 0.012);
    mouth.gain.setTargetAtTime(0.05, at + long * 0.75, 0.018);
    at += long + (Math.random() < 0.16 ? 0.12 : 0.02);
  }

  mouth.gain.setTargetAtTime(0, at, 0.02);
  throat.start(now);
  throat.stop(at + 0.2);
  // The set opens with a crackle, and closes with one and a beep.
  const long = at - now;
  hiss(out, { hz: 1900, long: 0.09, loud: 0.3, sharp: 0.6 });
  const air = new AudioBufferSourceNode(ctx, { buffer: out.noise, loop: true });
  air.connect(new GainNode(ctx, { gain: 0.05 })).connect(set);
  air.start(now - 0.06);
  air.stop(now + long + 0.1);
  hiss(out, { hz: 1900, at: long + 0.2, long: 0.07, loud: 0.24, sharp: 0.6 });
  return () => {
    level.gain.setTargetAtTime(0, ctx.currentTime, 0.02);
    throat.stop(ctx.currentTime + 0.15);
    air.stop(ctx.currentTime + 0.15);
  };
}

/** What goes on all the time. Each has a level, which stands at 0 until it is heard. */
function createBeds(out: Out) {
  const { ctx, dry, echo, noise } = out;
  const bed = (source: AudioNode, room = 0): AudioParam => {
    const level = new GainNode(ctx, { gain: 0 });
    source.connect(level).connect(dry);
    if (room) level.connect(new GainNode(ctx, { gain: room })).connect(echo);
    return level.gain;
  };
  const osc = (type: OscillatorType, frequency: number) => {
    const node = new OscillatorNode(ctx, { type, frequency });
    node.start();
    return node;
  };
  const air = (type: BiquadFilterType, frequency: number, Q: number) => {
    const source = new AudioBufferSourceNode(ctx, { buffer: noise, loop: true });
    source.start();
    return source.connect(new BiquadFilterNode(ctx, { type, frequency, Q }));
  };
  /** A siren: a voice that goes up and down, `swing` hertz to both sides. */
  const siren = (type: OscillatorType, middle: number, swing: number, shape: OscillatorType, rate: number, dull: number) => {
    const voice = osc(type, middle);
    osc(shape, rate)
      .connect(new GainNode(ctx, { gain: swing }))
      .connect(voice.frequency);
    return voice.connect(new BiquadFilterNode(ctx, { type: "lowpass", frequency: dull }));
  };

  return {
    /** A large room with nobody in it. */
    room: bed(air("lowpass", 150, 0.6)),
    /** Rain on the gallery's windows. */
    rain: bed(air("bandpass", 4200, 0.35), 0.3),
    /** The desk under the hacker's hands. */
    mains: bed(osc("sawtooth", 50).connect(new BiquadFilterNode(ctx, { type: "lowpass", frequency: 170 }))),
    alarm: bed(siren("sawtooth", 700, 95, "square", 1.1, 1900), 0.7),
    police: bed(siren("triangle", 820, 260, "sine", 0.32, 1100), 0.8),
  };
}

/** The low notes under the way out, an eighth each. */
const RUN = [-19, -19, -7, -19, -16, -19, -12, -9];

/** Walls far apart, as noise that dies away. */
function hallOf(ctx: BaseAudioContext): AudioBuffer {
  const length = Math.round(ctx.sampleRate * 2.4),
    buffer = new AudioBuffer({ length, numberOfChannels: 2, sampleRate: ctx.sampleRate });
  for (const channel of [0, 1]) {
    const data = buffer.getChannelData(channel);
    let dull = 0;
    for (let i = 0; i < length; i++) {
      const t = i / length;
      // It gets duller as it dies away, as in a real room.
      dull += (Math.random() * 2 - 1 - dull) * (0.6 - 0.5 * t);
      data[i] = dull * (1 - t) ** 3.2;
    }
  }
  return buffer;
}

/** Everything that makes a sound, on one context. */
export function createInstruments(ctx: BaseAudioContext, end: AudioNode) {
  const noise = new AudioBuffer({ length: ctx.sampleRate * 2, sampleRate: ctx.sampleRate }),
    data = noise.getChannelData(0);
  for (let i = 0; i < data.length; i++) data[i] = Math.random() * 2 - 1;
  const echo = new ConvolverNode(ctx, { buffer: hallOf(ctx) });
  echo.connect(new GainNode(ctx, { gain: 0.55 })).connect(end);
  const out: Out = { ctx, dry: end, echo, noise };
  return { out, cues: createCues(out), beds: createBeds(out), say: (text: string) => speak(out, text) };
}

const VOLUME = "nightjar.volume";

export type Sound = ReturnType<typeof createSound>;

/** The sound of the page. Nothing is heard, and nothing is made, before the player has clicked something. */
export function createSound() {
  const kept = Number(localStorage.getItem(VOLUME) ?? 0.6);
  let volume = kept >= 0 && kept <= 1 ? kept : 0.6,
    before = volume || 0.6,
    ctx: AudioContext | undefined,
    play: ReturnType<typeof createInstruments> | undefined,
    master: GainNode,
    veil: BiquadFilterNode,
    hush: (() => void) | undefined,
    last: HeistView | undefined,
    next = 0,
    note = 0,
    second = -1;
  /** How far each guard and the agent have walked since their last step. */
  const walked = new Map<string, { x: number; z: number; far: number }>();
  /** The last sounds, for the tests. */
  const heard: string[] = [];
  const levels = new Map<AudioParam, number>();

  /** Moves a level there gently, if it is not on its way there already. */
  const set = (param: AudioParam, value: number, slow = 0.15) => {
    if (levels.get(param) === value) return;
    levels.set(param, value);
    param.setTargetAtTime(value, ctx!.currentTime, slow);
  };

  /** Call it on a click or a key: no browser lets a page make a sound before that. */
  function wake(): void {
    if (volume === 0 && !ctx) return;
    if (!ctx) {
      // Beside a call, and not instead of it, where the browser knows the difference (Safari).
      if ("audioSession" in navigator) (navigator.audioSession as { type: string }).type = "ambient";
      ctx = new AudioContext({ latencyHint: "interactive" });
      master = new GainNode(ctx, { gain: volume ** 2 });
      veil = new BiquadFilterNode(ctx, { type: "lowpass", frequency: 20_000 });
      veil
        .connect(master)
        .connect(new DynamicsCompressorNode(ctx, { threshold: -16, ratio: 6 }))
        .connect(ctx.destination);
      play = createInstruments(ctx, veil);
    }

    if (ctx.state !== "running" && !document.hidden) void ctx.resume().catch(() => {});
  }

  document.addEventListener("visibilitychange", () => {
    if (!ctx) return;
    void (document.hidden ? ctx.suspend() : ctx.resume()).catch(() => {});
  });

  /** Notes a sound, and says whether there is anything to be heard now. What cannot be heard is not kept for later. */
  function sounds(name: string): boolean {
    heard.push(name);
    if (heard.length > 12) heard.shift();
    return volume > 0 && ctx?.state === "running";
  }

  /** Makes a sound. */
  function cue<C extends Cue>(name: C, loud = 1, pan = 0): void {
    if (sounds(name) && play) (play.cues[name] as (loud?: number, pan?: number) => void)(loud, pan);
  }

  /** Someone walks: a step for every so many metres. */
  function step(who: string, x: number, z: number, stride: number, take: () => void): void {
    const was = walked.get(who);
    if (!was) return void walked.set(who, { x, z, far: 0 });
    const way = Math.hypot(x - was.x, z - was.z);
    was.x = x;
    was.z = z;
    // Nobody walks so far between two pictures: they were put there.
    was.far = way > 1.5 ? 0 : was.far + way;
    if (was.far < stride) return;
    was.far %= stride;
    take();
  }

  /** How tense it is, from 0 to 1. */
  function tension(side: Side, world: World, view: HeistView): number {
    if (side === "hacker") return view.desk ? suspicionAt(view.desk.suspicion, world.clock) : 0;
    const near = Math.min(...world.guards.map((guard) => Math.hypot(guard.x - world.agent.x, guard.z - world.agent.z)));
    return Math.max(0, Math.min(1, 1.25 - near / 8));
  }

  /** The beat under it all: a heart while a guard is near, and a bass on the way out. */
  function pulse(side: Side, world: World, view: HeistView): void {
    const now = ctx!.currentTime,
      { out, cues } = play!;
    if (next < now) next = now + 0.05;
    while (next < now + 0.25) {
      if (view.stage === "escape") {
        const left = ((view.escape?.until ?? 0) - world.clock) / 90_000;
        const hz = hertz(RUN[note % RUN.length]!);
        tone(out, { hz, at: next - now, long: 0.24, loud: 0.17, type: "triangle" });
        tone(out, { hz: hz * 2, at: next - now, long: 0.15, loud: 0.035 + 0.03 * (1 - left), type: "sawtooth" });
        hiss(out, { hz: 6500, at: next - now, long: 0.04, loud: note % 2 ? 0.035 : 0.018, sharp: 0.8 });
        if (note % 4 === 0) tone(out, { hz: 100, to: 42, at: next - now, long: 0.2, loud: 0.34 });
        note++;
        next += left < 0.25 ? 0.19 : 0.22;
        continue;
      }

      const tense = view.stage === "playing" ? tension(side, world, view) : 0;
      if (tense > 0.3) cues.beat(0.25 + tense * 0.6);
      next += 1.25 - 0.6 * tense;
    }
  }

  return {
    wake,
    cue,
    heard,

    /** Whether the player has clicked something yet. */
    get isAwake(): boolean {
      return ctx !== undefined;
    },

    get volume(): number {
      return volume;
    },

    set volume(value: number) {
      volume = value;
      if (value > 0) before = value;
      localStorage.setItem(VOLUME, String(value));
      wake();
      if (ctx) set(master.gain, value ** 2, 0.02);
    },

    /** Silent, or as loud as before. */
    toggle(): void {
      this.volume = volume > 0 ? 0 : before;
    },

    /** Something arrived from the room: it is heard by what changed with it. */
    changed(event: string, side: Side, view: HeistView): void {
      const { hands, escape, done, ready = [] } = view,
        was = last;
      // What `Heist` keeps in its view is changed in place, so this keeps a copy of its own.
      last = { ...view };
      if (event === "briefing") return cue(ready?.length ? "ready" : "partner");
      if (event === "scene" && was?.stage === "briefing") return cue("begin");
      if (!was || event === "scene" || event === "snapshot") return;
      switch (event) {
        case "switched":
          if (view.loop.on && !was.loop.on && side === "hacker") cue("tape");
          if (view.door.on !== was.door.on) cue("bolt", side === "hacker" ? 0.7 : 0.3);
          for (const name of ["lights", "hall"] as const) {
            if (view[name].on !== was[name].on) cue(view[name].on ? "light" : "dark", side === "hacker" ? 0.5 : 1);
          }
          break;
        case "hands":
          if (hands?.memo && !was.hands?.memo) cue("paper");
          else if (hands?.at && hands.at !== was.hands?.at) cue("reach");
          break;
        case "done": {
          const step = done.at(-1);
          if (step === "card" || step === "door" || step === "fake" || step === "vault" || step === "lark") cue(step);
          break;
        }
        case "escape":
          if (!was.escape) cue("shutters", side === "hacker" ? 0.6 : 1);
          else if (escape && escape.open > was.escape.open) cue("shutter", side === "hacker" ? 0.6 : 1);
          else if (escape?.jamUntil && escape.jamUntil !== was.escape.jamUntil) cue("jam");
          break;
        case "radio":
          hush?.();
          hush = undefined;
          if (sounds("radio") && play && view.desk) hush = play.say(view.desk.radio);
          break;
        case "alarm":
          cue("caught");
          break;
        case "over":
          cue(view.stage === "won" ? "won" : "lost");
          break;
      }
    },

    /** Everything that goes on, for one picture. Without a side it is the page around the heist. */
    frame(side: Side | undefined, world: World, view: HeistView): void {
      if (!play || ctx!.state !== "running") return;
      const { beds, cues } = play,
        on = side !== undefined && !view.paused,
        { agent } = world,
        inside = side !== "hacker" || world.shot !== undefined;
      set(veil.frequency, view.paused ? 380 : 20_000, 0.1);
      set(beds.room, inside ? 0.3 : 0, 0.6);
      set(beds.rain, inside && world.room === "gallery" ? 0.03 : inside ? 0.006 : 0, 0.4);
      set(beds.mains, inside ? 0 : 0.035, 0.4);
      set(beds.alarm, !on ? 0 : world.alarm ? (inside ? 0.13 : 0.06) : view.stage === "escape" && inside ? 0.02 : 0, 0.05);
      const left = view.stage === "escape" ? ((view.escape?.until ?? 0) - world.clock) / 1000 : 99;
      set(
        beds.police,
        on && left < 45
          ? Math.round((1 - left / 45) * 12) * 0.005
          : view.stage === "lost" && world.clock - (view.overAt ?? 0) < 6000
            ? 0.06
            : 0,
        0.5,
      );
      if (!on) return;

      if (view.stage === "playing" || view.stage === "escape") pulse(side, world, view);
      if (!inside) return;
      step("agent", agent.x, agent.z, agent.crouch > 0.5 ? 0.55 : 0.8, () => cues.sneak(world.escape ? 2.5 : 1));
      for (const guard of world.guards) {
        step(`post ${guard.post}`, guard.x, guard.z, 0.72, () => {
          const dx = guard.x - agent.x,
            dz = guard.z - agent.z;
          // Right in the picture is east and a little north.
          cues.heel(1.3 / (1 + Math.hypot(dx, dz) / 3), (dx * 0.8 - dz * 0.6) / 9);
        });
      }

      // A tall clock somewhere in the house, once a second, and the Lark's own works beside it.
      const now = Math.floor(world.clock / 1000);
      if (now === second || view.stage !== "playing") return;
      second = now;
      cues[now % 2 ? "tick" : "tock"](world.room === "hall" ? 1 : 0.4);
      if (world.room === "vault") tooth(play.out, TUNE[now % TUNE.length]![0], 0.022);
    },
  };
}
