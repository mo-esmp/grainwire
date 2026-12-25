// A line chart over time, drawn as SVG by hand: one measure to a chart, so it has one scale. The numbers under the pointer,
// or at the place the arrow keys moved to, are said in the note above the chart's lines; the overview has a table of them too.

import { h, setText } from "./dom.js";
import { clock } from "./format.js";

const space = "http://www.w3.org/2000/svg";
const height = 190;
const left = 58;
const right = 10;
const top = 10;
const bottom = 24;

/** The shortest time the chart is wide, so that the first answers do not fill it. */
const shortest = 60_000;

/** The distances the marks of the time axis can have, in milliseconds. */
const steps = [10_000, 15_000, 30_000, 60_000, 120_000];

function s(tag, attributes = {}) {
  const element = document.createElementNS(space, tag);
  for (const [name, value] of Object.entries(attributes)) {
    element.setAttribute(name, value);
  }

  return element;
}

/** The top of a scale from 0: the next of 1, 2, 2.5, 5 and 10 times a power of ten, so that its half is a short number too. */
export function scaleTop(value) {
  if (!(value > 0)) {
    return 1;
  }

  const power = 10 ** Math.floor(Math.log10(value));
  return [1, 2, 2.5, 5, 10].map((step) => step * power).find((step) => step >= value * 0.999) ?? 10 * power;
}

export class TimeChart {
  #samples = [];
  #lines;
  #format;
  #width = 0;
  #place = null;
  #span;

  /**
   * title names the measure with its unit. lines are the chart's, each { name, of, className, area }: of gives its value in a
   * sample, or null where it has none. format writes a value.
   */
  constructor(id, title, lines, format, span) {
    this.#lines = lines;
    this.#format = format;
    this.#span = span;
    this.values = lines.map(() => h("span", { className: "value" }, "–"));
    const legend = h("p", { className: "legend" }, ...lines.map((line, i) => h("span", {}, h("span", { className: `key ${line.className}`, ariaHidden: "true" }), this.values[i], ` ${line.name}`)));
    this.when = h("span", { className: "when" }, "now");
    this.svg = s("svg", { class: "plot", height, role: "img", tabindex: 0, "aria-label": `${title}, over time. The arrow keys move through it.` });
    this.empty = h("p", { className: "empty" }, "Measuring…");
    this.element = h("section", { className: "card chart", id }, h("h2", {}, title), legend, h("div", { className: "plot-box" }, this.svg, this.empty, this.when));
    this.svg.addEventListener("pointermove", (event) => this.#point(event.clientX - this.svg.getBoundingClientRect().left));
    this.svg.addEventListener("pointerleave", () => this.#show(null));
    this.svg.addEventListener("blur", () => this.#show(null));
    this.svg.addEventListener("keydown", (event) => this.#key(event));
    this.resize = new ResizeObserver(([entry]) => {
      const width = Math.round(entry.contentRect.width);
      if (width !== this.#width) {
        this.#width = width;
        this.#draw();
      }
    });
    this.resize.observe(this.svg);
  }

  /** Stops following the chart's width, when its place is left. */
  dispose() {
    this.resize.disconnect();
  }

  /** Shows these samples, the oldest first; each has the time it was taken, at. */
  show(samples) {
    // A place in the chart is kept by its sample, which moves to the left with the others.
    this.#samples = samples.slice();
    if (this.#place && !this.#samples.includes(this.#place)) {
      this.#place = null;
    }

    this.#draw();
  }

  #range() {
    const end = this.#samples.at(-1).at;
    return [Math.min(end - shortest, Math.max(this.#samples[0].at, end - this.#span)), end];
  }

  #x(at) {
    const [start, end] = this.#range();
    return left + ((at - start) / (end - start)) * (this.#width - left - right);
  }

  #point(x) {
    let nearest = null;
    for (const sample of this.#samples) {
      if (nearest === null || Math.abs(this.#x(sample.at) - x) < Math.abs(this.#x(nearest.at) - x)) {
        nearest = sample;
      }
    }

    this.#show(nearest);
  }

  #key(event) {
    const move = { ArrowLeft: -1, ArrowRight: 1 }[event.key];
    if (event.key === "Escape") {
      this.#show(null);
    } else if (move && this.#samples.length) {
      event.preventDefault();
      const now = this.#place ? this.#samples.indexOf(this.#place) : this.#samples.length - 1;
      this.#show(this.#samples[Math.min(this.#samples.length - 1, Math.max(0, now + move))]);
    }
  }

  #show(sample) {
    this.#place = sample;
    this.#draw();
  }

  #draw() {
    const shown = this.#place ?? this.#samples.at(-1);
    this.#lines.forEach((line, i) => {
      const value = shown ? line.of(shown) : null;
      setText(this.values[i], value === null ? "–" : this.#format(value));
    });
    setText(this.when, this.#place ? clock(this.#place.at) : "now");
    this.when.classList.toggle("past", this.#place !== null);
    this.empty.hidden = this.#samples.length > 1;
    if (this.#width < left + right + 20) {
      return;
    }

    this.svg.setAttribute("viewBox", `0 0 ${this.#width} ${height}`);
    const values = this.#samples.flatMap((sample) => this.#lines.map((line) => line.of(sample))).filter((value) => value !== null);
    const most = scaleTop(Math.max(0, ...values));
    const y = (value) => top + (1 - value / most) * (height - top - bottom);
    const parts = [];
    for (const value of [0, most / 2, most]) {
      const label = s("text", { class: "tick", x: left - 8, y: y(value) + 4, "text-anchor": "end" });
      label.textContent = this.#format(value);
      parts.push(s("line", { class: value === 0 ? "base" : "grid", x1: left, x2: this.#width - right, y1: y(value), y2: y(value) }), label);
    }

    if (this.#samples.length > 1) {
      parts.push(...this.#times(), ...this.#lines.flatMap((line) => this.#line(line, y)));
    }

    if (this.#place) {
      const x = this.#x(this.#place.at);
      parts.push(s("line", { class: "cross", x1: x, x2: x, y1: top, y2: height - bottom }));
      for (const line of this.#lines) {
        const value = line.of(this.#place);
        if (value !== null) {
          parts.push(s("circle", { class: `dot ${line.className}`, cx: x, cy: y(value), r: 4.5 }));
        }
      }
    }

    this.svg.replaceChildren(...parts);
  }

  #times() {
    const [start, end] = this.#range();
    const most = Math.max(2, Math.floor((this.#width - left - right) / 95));
    const step = steps.find((each) => (end - start) / each <= most) ?? steps.at(-1);
    const parts = [];
    for (let at = Math.ceil(start / step) * step; at <= end; at += step) {
      const x = this.#x(at);
      if (x >= left + 24 && x <= this.#width - right - 24) {
        const label = s("text", { class: "tick", x, y: height - 6, "text-anchor": "middle" });
        label.textContent = clock(at);
        parts.push(label);
      }
    }

    return parts;
  }

  /** A line, in pieces where it has no value; an area under it when it has one. */
  #line(line, y) {
    const pieces = [];
    let piece = [];
    for (const sample of this.#samples) {
      const value = line.of(sample);
      if (value === null) {
        pieces.push(piece);
        piece = [];
      } else {
        piece.push([this.#x(sample.at).toFixed(1), y(value).toFixed(1)]);
      }
    }

    pieces.push(piece);

    // A line of nothing but zeros would lie on the axis, as if there was something to see.
    if (pieces.flat().every((point) => point[1] === y(0).toFixed(1)) && !line.area) {
      return [];
    }

    return pieces.filter((points) => points.length > 0).flatMap((points) => {
      const path = `M${points.map((point) => point.join(" ")).join("L")}`;
      // A value alone between two gaps is a dot, since a line needs two.
      if (points.length === 1) {
        return [s("circle", { class: `dot ${line.className}`, cx: points[0][0], cy: points[0][1], r: 2 })];
      }

      const drawn = s("path", { class: `line ${line.className}`, d: path });
      return line.area ? [s("path", { class: `area ${line.className}`, d: `${path}L${points.at(-1)[0]} ${y(0)}L${points[0][0]} ${y(0)}Z` }), drawn] : [drawn];
    });
  }
}
