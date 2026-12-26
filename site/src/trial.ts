// Plays the chat room of the home page: a message goes to the grain, runs through the handler line by line, and
// comes out as an event. It is a picture of what GrainWire does; no server is involved.

export type Step = "send" | "check" | "reject" | "change" | "commit" | "done";

declare global {
  interface DocumentEventMap {
    /** Sent with each step, so that the scene behind the page can follow. */
    trial: CustomEvent<Step>;
  }
}

/** What runs in each step: a line of the room's class, and in the app of the one who sends the line that has this. */
const lines: Record<Step, { server: number; app: "request" | "refused" | "event" }> = {
  send: { server: 4, app: "request" },
  check: { server: 7, app: "request" },
  reject: { server: 8, app: "refused" },
  change: { server: 11, app: "request" },
  commit: { server: 12, app: "request" },
  done: { server: 11, app: "event" },
};
const PAUSE = 850;

const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

/** The first bytes of the message as it travels, in 0s and 1s. */
const bits = (text: string) => [...new TextEncoder().encode(JSON.stringify(text)).slice(0, 2)].map((byte) => byte.toString(2).padStart(8, "0")).join("");

export function trial(root: HTMLElement): void {
  const find = <T extends Element>(selector: string) => root.querySelector<T>(selector)!;
  const input = find<HTMLInputElement>("#message");
  const buttons = [...root.querySelectorAll("button")];
  const status = find<HTMLElement>(".status");
  const hops = [...root.querySelectorAll<HTMLElement>(".hop b")];
  /** The code of the room, and the same app in each language. src/components/Trial.astro says which of its lines do what. */
  const sources = [...root.querySelectorAll<HTMLElement>(".source")].map((source) => ({ data: source.dataset, code: [...source.querySelectorAll(".line")] }));

  /** Shows a step; without one, the room as it was before the first message. */
  const show = (step?: Step, text = "") => {
    for (const { data, code } of sources) {
      const runs = step && (data["side"] === "server" ? lines[step].server : Number(data[lines[step].app]));
      for (const [i, line] of code.entries()) line.classList.toggle("now", i + 1 === runs);
    }
    if (step) root.dataset["step"] = step;
    else delete root.dataset["step"];
    status.textContent = text;
    if (step) document.dispatchEvent(new CustomEvent("trial", { detail: step }));
  };

  const send = async (text: string) => {
    for (const button of buttons) button.disabled = true;
    for (const hop of hops) hop.textContent = bits(text);
    show("send", "Your message is on its way to the grain.");
    await wait(PAUSE);
    show("check", "The grain runs your handler. Is there any text?");
    await wait(PAUSE);
    if (text.trim() === "") {
      show("reject", "Rejected: “Say something first.” Only you are told, and nothing has changed.");
    } else {
      show("change", "The state has changed. The event waits for the commit.");
      await wait(PAUSE);
      show("commit", "Committed. Now the event goes out to everyone.");
      await wait(PAUSE);
      show("done", `All 3 members have “${text.trim()}”.`);
    }
    for (const button of buttons) button.disabled = false;
  };

  find<HTMLFormElement>("form").addEventListener("submit", (event) => {
    event.preventDefault();
    if (!buttons[0]!.disabled) void send(input.value);
  });
  find<HTMLButtonElement>(".empty").onclick = () => {
    input.value = "";
    void send("");
  };
  find<HTMLButtonElement>(".reset").onclick = () => {
    input.value = input.defaultValue;
    show();
  };
  for (const button of buttons) button.disabled = false;
}
