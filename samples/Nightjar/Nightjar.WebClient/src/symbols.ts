// The symbols on the vault's lock and on the hacker's note.
const GLYPH: Record<string, string> = {
  moon: "M15 3a9 9 0 1 0 6 13A8 8 0 0 1 15 3Z",
  key: "M8 3a5 5 0 1 0 1.6 9.7L17 20h4v-4h-3v-3h-3l-2.3-2.3A5 5 0 0 0 8 3Zm-1 3.4a1.6 1.6 0 1 1 0 3.2 1.6 1.6 0 0 1 0-3.2Z",
  bird: "M2 8c5-1 7 1 9 3 1-5 5-7 8-6l3 2-3 1c0 7-4 11-11 11l-4 2 2-4C4 15 3 12 2 8Z",
  wave: "M2 9c3-5 6-5 10 0s7 5 10 0v4c-3 5-6 5-10 0s-7-5-10 0Zm0 7c3-5 6-5 10 0s7 5 10 0v3c-3 5-6 5-10 0s-7-5-10 0Z",
  eye: "M1 12C6 4 18 4 23 12 18 20 6 20 1 12Zm11-4a4 4 0 1 0 0 8 4 4 0 0 0 0-8Z",
  star: "M12 1l3 8 8 3-8 3-3 8-3-8-8-3 8-3Z",
};
/** The picture of a symbol, as markup. */
export const icon = (name: string) =>
  `<svg viewBox="0 0 24 24" aria-hidden="true"><path fill-rule="evenodd" d="${GLYPH[name] ?? ""}"/></svg>`;
