// Plays how a message is delivered at each of MQTT's three levels, packet by packet. It is a picture of the protocol; no
// server is involved. A drop comes at the moment that tells the levels apart: while the message travels at QoS 0, and
// while the first answer travels at QoS 1 and 2. What follows it is what MQTT 5 says for a client that keeps a session.

interface Packet {
  name: string;
  /** Whether it goes from the sender to the receiver, or back. */
  way: "there" | "back";
  /** The connection breaks while it travels. */
  lost?: true;
  /** The receiver's app is given the message. */
  given?: true;
}
type Row = Packet | "break";

const publish: Packet = { name: "PUBLISH", way: "there", given: true };
const again: Packet = { name: "PUBLISH again", way: "there" };
const puback: Packet = { name: "PUBACK", way: "back" };
const pubrec: Packet = { name: "PUBREC", way: "back" };
const rest: Packet[] = [{ name: "PUBREL", way: "there" }, { name: "PUBCOMP", way: "back" }];

const plays: { whole: Row[]; cut: Row[]; wholeText: string; cutText: string }[] = [
  {
    whole: [publish],
    cut: [{ name: "PUBLISH", way: "there", lost: true }, "break"],
    wholeText: "It arrived. The sender is never told.",
    cutText: "It is lost, and nobody sends it again.",
  },
  {
    whole: [publish, puback],
    cut: [publish, { ...puback, lost: true }, "break", { ...again, given: true }, puback],
    wholeText: "It arrived, and the sender knows.",
    cutText: "It arrived twice. The first answer was lost, so the sender tried again.",
  },
  {
    whole: [publish, pubrec, ...rest],
    cut: [publish, { ...pubrec, lost: true }, "break", again, pubrec, ...rest],
    wholeText: "It arrived once, and both sides know it.",
    cutText: "It arrived once. The receiver knew the message by its number and didn’t take it a second time.",
  },
];
const PAUSE = 650;

export function levels(root: HTMLElement): void {
  const form = root.querySelector("form")!;
  const button = root.querySelector("button")!;
  const list = root.querySelector("ol")!;
  const outcome = root.querySelector<HTMLElement>(".outcome")!;
  const still = matchMedia("(prefers-reduced-motion: reduce)");
  /** Which message is being played: a newer one ends the one before it. */
  let turn = 0;

  const draw = (row: Row, given: number) => {
    const item = document.createElement("li");
    if (row === "break") {
      item.className = "break";
      item.textContent = "The connection breaks, and comes back";
    } else {
      item.className = row.lost ? `${row.way} lost` : row.way;
      const name = document.createElement("span");
      name.textContent = row.lost ? `${row.name}, lost` : row.name;
      item.append(name);
      if (row.given) {
        const mark = document.createElement("b");
        mark.textContent = `Arrived${given > 1 ? " again" : ""}`;
        item.append(mark);
      }
    }
    list.append(item);
  };

  const clear = () => {
    turn++;
    list.replaceChildren();
    delete root.dataset["given"];
    outcome.textContent = "Send a message to see what travels.";
  };

  const send = async () => {
    clear();
    const mine = turn;
    const chosen = new FormData(form);
    const play = plays[Number(chosen.get("level"))]!;
    const cut = chosen.has("cut");
    outcome.textContent = "On its way.";
    let given = 0;
    for (const row of cut ? play.cut : play.whole) {
      if (row !== "break" && row.given) given++;
      draw(row, given);
      if (!still.matches) await new Promise((resolve) => setTimeout(resolve, PAUSE));
      if (mine !== turn) return;
    }
    root.dataset["given"] = String(given);
    outcome.textContent = cut ? play.cutText : play.wholeText;
  };

  form.addEventListener("submit", (event) => {
    event.preventDefault();
    void send();
  });
  form.addEventListener("change", clear);
  button.disabled = false;
}
