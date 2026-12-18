// Numbers, sizes and times as the page writes them. The page is in English, so its numbers are too.

const whole = new Intl.NumberFormat("en", { maximumFractionDigits: 0 });
const oneDecimal = new Intl.NumberFormat("en", { maximumFractionDigits: 1 });
const timeOfDay = new Intl.DateTimeFormat(undefined, { hour: "2-digit", minute: "2-digit", second: "2-digit" });

/** A whole number with separators: 10,000. */
export function count(value) {
  return whole.format(value);
}

/** A number and its noun: "1 member", "2 members". */
export function counted(value, one, many = `${one}s`) {
  return `${count(value)} ${value === 1 ? one : many}`;
}

/** "2 of 10,000" when a list was cut, or the whole count when it was not. */
export function shownOf(shown, all, one, many = `${one}s`) {
  return shown < all ? `${count(shown)} of ${counted(all, one, many)}` : counted(all, one, many);
}

/** A rate a second: "–" when it is not known, one decimal below 10. */
export function rate(perSecond) {
  if (perSecond === null || !Number.isFinite(perSecond)) {
    return "–";
  }

  return (perSecond < 10 ? oneDecimal : whole).format(perSecond);
}

/** A length of time, rounded down to its largest unit: "14 s", "6 min", "3 h", "3 days". */
export function duration(seconds) {
  const s = Math.max(0, Math.floor(seconds));
  if (s < 60) {
    return `${s} s`;
  }

  if (s < 3600) {
    return `${Math.floor(s / 60)} min`;
  }

  if (s < 86_400) {
    return `${Math.floor(s / 3600)} h`;
  }

  return counted(Math.floor(s / 86_400), "day");
}

/** A size in bytes: "900 bytes", "400 KB", "1.5 MB". */
export function size(bytes) {
  if (bytes < 1024) {
    return counted(bytes, "byte");
  }

  if (bytes < 1024 * 1024) {
    return `${oneDecimal.format(bytes / 1024)} KB`;
  }

  return `${oneDecimal.format(bytes / (1024 * 1024))} MB`;
}

/** The time of day of a moment on this computer's clock, for "last answered at". */
export function clock(milliseconds) {
  return timeOfDay.format(new Date(milliseconds));
}
