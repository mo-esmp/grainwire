// The default import works in both of MQTT.js's builds; its browser bundle has no named exports.
import mqtt from "mqtt";
import type { IClientOptions, MqttClient } from "mqtt";
import { ConnectError, NotConnectedError, NotSentError, OutcomeUnknownError, RejectedError, RoomClosedError, RoomError } from "./errors.js";
import { decode, encode } from "./msgpack.js";
import { defaultOrderingOptions, keptEvents, OrderingEngine } from "./ordering.js";
import type { OrderingAction } from "./ordering.js";
import { largestPacket, PacketSizes } from "./packet-size.js";
import { inboxTopic, isClosed, isReply, isSnapshot, Types } from "./protocol.js";
import type { ClosedEnvelope, ClosedReason, EventEnvelope, Member, PresenceData, ReplyEnvelope, SnapshotEnvelope } from "./protocol.js";

export type ConnectionState = "connected" | "reconnecting" | "disconnected";

/**
 * How the messages between a client and its server are written: `"json"`, which every server speaks, or `"msgpack"`
 * (MessagePack), which is smaller, most of all for small messages. Both carry the same messages, and an app sees no
 * difference in its data, but for one thing: half of a surrogate pair in a string is sent as U+FFFD in MessagePack.
 * See `ConnectOptions.format`.
 */
export type WireFormat = "json" | "msgpack";

export interface ConnectOptions {
  /** The gateway's WebSocket endpoint, for example `wss://example.com/mqtt`. */
  url: string;
  /**
   * Access token, sent as the MQTT password. A function is called again before every reconnect. A server that closes
   * the connection because its token has expired (MQTT reason code 0xA0) is reconnected to after `reconnectDelayMs`,
   * with the token the function returns then.
   */
  token?: string | (() => string | Promise<string>);
  /** MQTT user name. What it means is up to the server's authenticator. */
  username?: string;
  /** Defaults to a random id kept per browser tab, so a reconnect is recognised as the same tab. */
  clientId?: string;
  /** A room that has been silent this long is checked against the server. Default 15 s. */
  syncIntervalMs?: number;
  /** How long to wait for a missing event before asking for a snapshot. Default 250 ms. */
  gapWaitMs?: number;
  /**
   * How long `request()` waits for a reply before failing with OutcomeUnknownError. Default 15 s, at most 5 minutes: it
   * is sent again until then, and the server remembers a command for 10 minutes only.
   */
  requestTimeoutMs?: number;
  /** A request without a reply is re-sent this often, with the same command id. Default 3 s. */
  retryIntervalMs?: number;
  /**
   * First reconnect delay; it doubles with every attempt, up to `maxReconnectDelayMs`. It starts from here again once
   * a connection has lasted as long as `maxReconnectDelayMs`: a connection that ends sooner keeps the delay it had
   * reached. It also starts from here again, however long the connection lasted, when the server closes it because
   * its token has expired. Default 500 ms.
   */
  reconnectDelayMs?: number;
  /**
   * The longest wait before a reconnect attempt, and how long a connection has to last before the delay starts from
   * `reconnectDelayMs` again. Default 15 s.
   */
  maxReconnectDelayMs?: number;
  /** How long the first connection may take. Default 10 s. */
  connectTimeoutMs?: number;
  /**
   * The largest MQTT packet the client accepts, which bounds the largest snapshot, event or reply: 4,096 to 268,435,460
   * bytes. Default 1,048,576 (1 MiB). The server is told the limit. A larger packet ends the connection, and the client
   * reconnects as after any other loss. A browser has read the whole WebSocket message by then. The events of a room
   * that wait for a missing one have 16 times as many bytes at most.
   */
  maxIncomingMessageBytes?: number;
  /**
   * The MQTT quality of service that requests (joins, commands, syncs) are published with: 1 or 2. Default 1.
   * A level holds inside one connection only. QoS 2 costs two more packets for every request and adds no guarantee
   * across reconnects: those come from the command id, which makes a request safe to send again, whatever the level.
   * When the server's maximum QoS is below this, nothing is published: a request fails with NotSentError.
   */
  commandQos?: 1 | 2;
  /**
   * The MQTT quality of service the inbox is subscribed with: the highest level the server may deliver events,
   * snapshots and replies at. 0, 1 or 2. Default 0. The server may grant a lower level, and deliveries then come at
   * that. A higher level costs more packets and adds no guarantee across reconnects: a missing event is found by its
   * sequence number and made up for with a snapshot, whatever the level.
   */
  inboxQos?: 0 | 1 | 2;
  /**
   * The format to ask the server for. Default `"json"`. The client asks and the server decides, anew for every
   * connection: a server that does not offer MessagePack (`GrainWireGatewayOptions.MessagePack` is off there) leaves
   * the connection on JSON, and everything works as it does with it. `client.format` says what the current connection
   * has.
   *
   * The client asks with `gw-format=msgpack` in the query of `url`. A URL that has a `gw-format` of its own is left as
   * it is. A `path` in `mqtt` takes the place of the URL's path and query, and so of this parameter too.
   */
  format?: WireFormat;
  /**
   * Adds the handlers of the user channel (`client.user`) before the client connects. Called once, with the channel,
   * inside `connect()` and before the first connection is made, whether or not the server offers the channel. When it
   * does, the client joins the channel as part of every connection, so the notices of that first join, the ones kept
   * for the user while nothing was open among them, reach only handlers added here.
   */
  onUserChannel?: (user: UserChannel) => void;
  /** Extra options passed to MQTT.js. */
  mqtt?: Partial<IClientOptions>;
}

export interface JoinOptions {
  /** Create the room if it does not exist. Default false. */
  create?: boolean;
  /** Room settings, used only when the room is created. */
  options?: unknown;
  /** App-defined join data, such as a requested role or an invite code. */
  data?: unknown;
}

export interface RequestOptions {
  /** How long to wait for the reply, at most 5 minutes; the client's `requestTimeoutMs` when it is not given. */
  timeoutMs?: number;
}

export interface SnapshotInfo {
  members: readonly Member[];
  you: Member;
  /**
   * True when events the room keeps may have been missed and were not replayed before this snapshot: more were missed
   * than one catch-up carries, or the room no longer keeps them. `room.history()` pages back to the ones still kept.
   */
  historyGap: boolean;
}

export interface HistoryOptions {
  /** The most events to return, 1 to 100. The server returns 50 when it is left out, and fewer when their payloads are large. */
  limit?: number;
  /** Return events before this history position (`meta.h`). Left out: continue where the last call without it ended. */
  before?: number;
}

/** An event the room keeps, as a page of history returns it. */
export interface HistoryEvent<TData = unknown> {
  name: string;
  /** The event's position in the room's history. */
  h: number;
  /**
   * The event's payload, as `TData` says it is. Like the `data` of an `on` handler it is not checked, and it is
   * undefined for an event the room sent without a payload: name a `TData` that allows undefined for such events.
   */
  data: TData;
}

export interface HistoryPage<TData = unknown> {
  /** The kept events that were sent to this player, oldest first. */
  events: HistoryEvent<TData>[];
  /** True when older kept events may still be read with another call. */
  more: boolean;
}

export interface ClosedInfo {
  reason: ClosedReason;
  message?: string;
}

export interface EventMeta {
  /** The event's position in this player's stream for the room. 0 for a replayed event, which is not part of the stream. */
  seq: number;
  /** The event's position in the room's history when the room keeps it (`keep: true` on the server). The same for every member, and it only grows. */
  h?: number;
  /** True when the event was missed while this client was away and arrives now, with the snapshot that follows it. */
  replayed?: boolean;
}

type Unsubscribe = () => void;

/**
 * What a room's contract declares: its view, its commands and its events. A contract is a type only, usually one the
 * server's build wrote from the room's .NET contract (`GrainWireTypeScriptFile`), with a `RoomDefinition` beside it.
 */
export interface RoomContract {
  /** What a snapshot of the room carries. */
  view: unknown;
  /** The commands by name: the payload a member sends, and what the room's handler returns. `void` stands for none. */
  commands: { [name: string]: { data: unknown; result: unknown } };
  /** The events by name: the data the room sends with each. `void` stands for none. */
  events: { [name: string]: unknown };
}

/** A room type together with its contract. `client.join` takes it in place of the room type, and returns a `TypedRoom`. */
export interface RoomDefinition<C extends RoomContract> {
  /** The room type, as in `[RoomType("chess")]` on the server. */
  readonly type: string;
  /** Never set. It carries the contract's type to `join`. */
  readonly contract?: C;
}

/** The arguments that follow a command's name: its payload, required when the contract declares one that is never null. */
type CommandArguments<TData, TRest extends unknown[]> = [TData] extends [void]
  ? [data?: undefined, ...rest: TRest]
  : null extends TData
    ? [data?: TData, ...rest: TRest]
    : [data: TData, ...rest: TRest];

/**
 * Every call of a command the contract allows, each as the list of its arguments: the name, then what goes with that
 * name. One list for each command, so that a name and a payload are taken together: a name that may be one of two
 * commands fits none of them, where a payload looked up by such a name would be either command's.
 */
type CommandCall<C extends RoomContract, TRest extends unknown[]> = {
  [K in keyof C["commands"] & string]: [name: K, ...args: CommandArguments<C["commands"][K]["data"], TRest>];
}[keyof C["commands"] & string];

/** The result of the command a call names. */
type CommandResult<C extends RoomContract, TName> = TName extends keyof C["commands"] ? C["commands"][TName]["result"] : never;

/**
 * A room whose commands and events are checked against its contract: `request`, `send` and `on` take only the names
 * the contract declares, with its payload, result and event types. It is the same object as the `Room`, and behaves
 * the same; only the types differ. A name the contract does not declare can still be sent through the untyped room:
 * `room as unknown as Room`.
 */
export interface TypedRoom<C extends RoomContract> extends Omit<Room<C["view"]>, "on" | "request" | "send"> {
  /** Called for every event with this name, in order. See `Room.on`. */
  on<K extends keyof C["events"] & string>(name: K, handler: (data: C["events"][K], meta: EventMeta) => void): Unsubscribe;
  /** Sends a command and waits for the outcome: the name, its payload if it has one, then the options. See `Room.request`. */
  request<A extends CommandCall<C, [options?: RequestOptions]>>(...call: A): Promise<CommandResult<C, A[0]>>;
  /** Sends a command without waiting for a reply: the name, then its payload if it has one. See `Room.send`. */
  send(...call: CommandCall<C, []>): void;
}

/** A message as it is published: JSON text or MessagePack bytes. */
type Payload = string | Uint8Array;

/** A "leave" is over once the room is joined anew. */
type RequestKind = "join" | "sync" | "leave" | "command";

interface Pending {
  cmd: string;
  kind: RequestKind;
  roomKey: string;
  topic: string;
  /** The message in the format it was first made in; see `inFormat`. */
  payload: Payload;
  deadline: number;
  lastSentAt: number;
  /** True once the request was handed to a connection: the server may have it, whatever happened to that connection. */
  mayHaveArrived: boolean;
  /**
   * The number of the connection the request was last sent on. Undefined when it was not sent, or when the gateway said
   * that it did nothing with it: it is then to be sent as soon as its room is joined.
   */
  sentOn: number | undefined;
  resolve: (reply: ReplyEnvelope) => void;
  reject: (error: Error) => void;
}

interface Settings {
  syncIntervalMs: number;
  gapWaitMs: number;
  requestTimeoutMs: number;
  retryIntervalMs: number;
  reconnectDelayMs: number;
  maxReconnectDelayMs: number;
  maxIncomingMessageBytes: number;
  commandQos: 1 | 2;
  inboxQos: 0 | 1 | 2;
}

/** How large a message the client must at least accept. */
const leastIncomingBytes = 4_096;

/** What a WebSocket message may have beyond the largest packet, since it can hold more than one. */
const morePacketsBytes = 1_048_576;

/**
 * The most messages of the app that wait for a slow connection. The client's own, a join say, have as many places
 * again, so that the app cannot take all of them.
 */
const maxUnsent = 1_000;

/** MQTT 5's "maximum connect time": the reason code the gateway closes a connection with when its token expires. */
const tokenExpired = 0xa0;

/**
 * The CONNACK user property that names the version of the protocol the server speaks, and the version this client speaks.
 * A server that sends no such property speaks version 1 too: the property came after the first servers.
 */
const protocolProperty = "gw-protocol";
const protocolVersion = "1";

/** The CONNACK user property with which the server offers a user channel, and the channel's room as a client names it. */
const userChannelProperty = "gw-user-channel";
const userChannelType = "$user";
const userChannelId = "me";

/**
 * The query parameter a client asks for a format with, and the CONNACK user property that says the connection has it;
 * and the value of both for MessagePack.
 */
const formatName = "gw-format";
const messagePackFormat = "msgpack";

const namePattern = /^[A-Za-z0-9_.~-]{1,128}$/;

/** Room types and ids follow the same rule as in the .NET client; anything else the server would refuse. */
function ensureName(value: string, name: string): void {
  if (typeof value !== "string" || !namePattern.test(value)) {
    throw new RangeError(`${name} must be 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' or '-'.`);
  }
}

/** The longest a request may wait for its reply. */
const longestPatienceMs = 300_000;

/**
 * Refuses a wait after which the server may have forgotten the id of a command: sent again then, the command would run a
 * second time.
 */
function ensurePatience(value: number | undefined, name: string): void {
  if (value !== undefined && !(value <= longestPatienceMs)) throw new RangeError(`${name} must be at most ${longestPatienceMs}.`);
}

/**
 * The address to connect to: `url`, with the parameter that asks for `format` added to its query. An address that names
 * a format itself is left as it is, since a server grants nothing to a client that names two. It works on the text,
 * because MQTT.js also takes an address without a host in a browser, which `URL` does not.
 */
function endpoint(url: string, format: WireFormat): string {
  if (format === "json") return url;
  const hash = url.indexOf("#");
  const address = hash < 0 ? url : url.slice(0, hash);
  const mark = address.indexOf("?");
  const query = mark < 0 ? "" : address.slice(mark + 1);

  // ASP.NET Core reads the names of a query without regard to case.
  for (const name of new URLSearchParams(query).keys()) {
    if (name.toLowerCase() === formatName) return url;
  }

  const separator = mark < 0 ? "?" : query === "" ? "" : "&";
  return `${address}${separator}${formatName}=${messagePackFormat}${url.slice(address.length)}`;
}

/** Writes a message in a format. Throws TypeError in both for data with a bigint or a cycle in it. */
function write(message: Record<string, unknown>, format: WireFormat): Payload {
  return format === "msgpack" ? encode(message) : JSON.stringify(message);
}

/** The same message in the format of the connection it goes out on now, which can differ from the one it was made for. */
function inFormat(payload: Payload, format: WireFormat): Payload {
  if (typeof payload === "string") return format === "msgpack" ? encode(JSON.parse(payload)) : payload;
  return format === "msgpack" ? payload : JSON.stringify(decode(payload));
}

/**
 * Connects to a GrainWire gateway. Resolves once the connection is up and the inbox is subscribed, and, when the
 * server offers a user channel, once the channel's join is answered.
 */
export function connect(options: ConnectOptions): Promise<GrainWireClient> {
  return GrainWireClient.open(options);
}

export class GrainWireClient {
  /** The MQTT client id of this tab. */
  readonly clientId: string;

  private readonly settings: Settings;
  private readonly rooms = new Map<string, Room<unknown>>();
  private readonly joining = new Map<string, Promise<Room<unknown>>>();
  private readonly pending = new Map<string, Pending>();
  private readonly listeners = new Set<(state: ConnectionState) => void>();
  private mqtt!: MqttClient;
  private ticker: ReturnType<typeof setInterval> | undefined;
  private reconnectTimer: ReturnType<typeof setTimeout> | undefined;
  private reconnectDelay: number;
  /** When the current connection was made; undefined while there is none. */
  private connectedAt: number | undefined;
  /** The reason code of the DISCONNECT the server sent on the current connection, if it sent one. */
  private serverReasonCode: number | undefined;
  private closedByUser = false;
  /** Counts the connections, so that a request knows on which one it was sent. */
  private connections = 0;
  /** The highest QoS the server of the current connection takes, as its CONNACK said; 2 when it said nothing. */
  private serverMaxQos = 2;
  /** The messages of the current connection that the server has not acknowledged yet. */
  private unacknowledged = 0;
  /**
   * What the last CONNACK granted. It stays when that connection ends: MQTT.js can still hand over messages that had
   * arrived on it, and it drops them once the next connection is started, so that none is read in the next one's format.
   */
  private grantedFormat: WireFormat = "json";
  private _state: ConnectionState = "disconnected";
  private _playerId: string | undefined;
  /**
   * Whether the server of the current connection offers a user channel, and the channel. It exists from the start, so
   * that the app can add its handlers before the first connection; it is in `rooms` from the first connection whose
   * server offers it.
   */
  private userChannelOffered = false;
  private readonly userRoom: Room<unknown>;
  private readonly _user: UserChannel;

  private constructor(private readonly options: ConnectOptions) {
    // Checked here and not left to MQTT.js: a value from plain JavaScript or from configuration is not held to the types.
    const commandQos: number = options.commandQos ?? 1;
    const inboxQos: number = options.inboxQos ?? 0;
    if (commandQos !== 1 && commandQos !== 2) throw new RangeError("commandQos must be 1 or 2.");
    if (inboxQos !== 0 && inboxQos !== 1 && inboxQos !== 2) throw new RangeError("inboxQos must be 0, 1 or 2.");
    if (options.format !== undefined && options.format !== "json" && options.format !== "msgpack") throw new RangeError('format must be "json" or "msgpack".');
    ensurePatience(options.requestTimeoutMs, "requestTimeoutMs");
    const maxIncomingMessageBytes = options.maxIncomingMessageBytes ?? 1_048_576;
    if (!Number.isSafeInteger(maxIncomingMessageBytes) || maxIncomingMessageBytes < leastIncomingBytes || maxIncomingMessageBytes > largestPacket) {
      throw new RangeError(`maxIncomingMessageBytes must be a whole number from ${leastIncomingBytes} to ${largestPacket}.`);
    }

    this.clientId = options.clientId ?? defaultClientId();
    this.settings = {
      syncIntervalMs: options.syncIntervalMs ?? defaultOrderingOptions.syncIntervalMs,
      gapWaitMs: options.gapWaitMs ?? defaultOrderingOptions.gapWaitMs,
      requestTimeoutMs: options.requestTimeoutMs ?? 15_000,
      retryIntervalMs: options.retryIntervalMs ?? 3_000,
      reconnectDelayMs: options.reconnectDelayMs ?? 500,
      maxReconnectDelayMs: options.maxReconnectDelayMs ?? 15_000,
      maxIncomingMessageBytes,
      commandQos,
      inboxQos,
    };
    this.reconnectDelay = this.settings.reconnectDelayMs;
    this.userRoom = new Room<unknown>(this, userChannelType, userChannelId, undefined, this.settings, true);
    this._user = new UserChannel(this.userRoom);
  }

  /** @internal */
  static async open(options: ConnectOptions): Promise<GrainWireClient> {
    const client = new GrainWireClient(options);
    // Before anything can arrive: the handlers see the channel's first join.
    options.onUserChannel?.(client._user);
    await client.start();
    return client;
  }

  get state(): ConnectionState {
    return this._state;
  }

  /** The player id the server derived from the credentials. */
  get playerId(): string | undefined {
    return this._playerId;
  }

  /**
   * The format the server granted the current connection, which can differ from the one asked for in
   * `ConnectOptions.format`, and from one connection to the next. `"json"` while the client is not connected.
   */
  get format(): WireFormat {
    return this._connected ? this.grantedFormat : "json";
  }

  /**
   * This user's channel: notices the server sends the user outside any room. Undefined when the server of the current
   * connection does not offer one (`UserChannels` is off there); the channel and its handlers stay, and come back with a
   * connection to a server that offers it. The client joins the channel as part of every such connection: `connect()`
   * resolves once it is joined. Handlers added here miss the notices of the first join, those kept while the user had
   * nothing open; add them in `onUserChannel` to get those too.
   */
  get user(): UserChannel | undefined {
    return this.userChannelOffered ? this._user : undefined;
  }

  /** Called whenever the connection state changes. Returns a function that removes the listener. */
  onStateChange(listener: (state: ConnectionState) => void): Unsubscribe {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  /**
   * Joins a room (creating it when `create` is set). Resolves once the first snapshot has been processed, so the
   * returned Room has its `view`, `members` and `you`. Joining a room this client is already in returns the same Room.
   *
   * Rejects with OutcomeUnknownError when no reply arrived in time, or the server accepted the join but no snapshot
   * followed. The player may then be a member of the room; joining again is safe. Rejects with NotSentError when
   * the server does not take requests at the QoS of `commandQos`; nothing was sent. Rejects with RangeError when `type`
   * or `id` is not 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' or '-'.
   *
   * Called with a `RoomDefinition` in place of the room type, it joins that room type and returns the room typed by
   * the definition's contract. It is the same room, and the same join.
   */
  join<C extends RoomContract>(room: RoomDefinition<C>, id: string, options?: JoinOptions): Promise<TypedRoom<C>>;
  join<TView = unknown>(type: string, id: string, options?: JoinOptions): Promise<Room<TView>>;
  async join<TView = unknown>(typeOrRoom: string | RoomDefinition<RoomContract>, id: string, options: JoinOptions = {}): Promise<unknown> {
    const type = typeof typeOrRoom === "string" ? typeOrRoom : typeOrRoom?.type;

    // Checked first, so that a name the server would refuse, such as the user channel's, never finds a room here.
    ensureName(type, "type");
    ensureName(id, "id");
    const key = `${type}/${id}`;

    // A second call while the first is still joining waits for the same outcome, so it never gets a half-joined room.
    const inFlight = this.joining.get(key);
    if (inFlight) return inFlight as Promise<Room<TView>>;
    const existing = this.rooms.get(key);
    if (existing) return existing as Room<TView>;
    if (this._state !== "connected") throw new NotConnectedError();

    const joining = this.joinNew<TView>(key, type, id, options);
    this.joining.set(key, joining as Promise<Room<unknown>>);
    try {
      return await joining;
    } finally {
      this.joining.delete(key);
    }
  }

  private async joinNew<TView>(key: string, type: string, id: string, options: JoinOptions): Promise<Room<TView>> {
    const room = new Room<TView>(this, type, id, options.data, this.settings);
    this.rooms.set(key, room as Room<unknown>);

    // A leave of this room must not go out again from here on, whether the app asked for it or it cleans up after an
    // earlier join. The server cannot tell which join a leave belongs to, so a second copy that arrives after this join
    // would end this membership, while the room here believes it is joined. The copy already sent is ahead of this join
    // and does no harm.
    for (const pending of [...this.pending.values()]) {
      if (pending.kind === "leave" && pending.roomKey === key) this.settle(pending, undefined, undefined);
    }

    try {
      const reply = await this.request("join", key, "sys/join", { create: options.create === true, options: options.options, data: options.data });
      interpret(reply);
      room._joined(Date.now());

      // The reply and the snapshot can arrive in either order, and the snapshot can be lost. If it is, the room asks
      // for one with a sync (see OrderingEngine.expectBaseline); this waits for whichever arrives.
      await room._whenReady(this.settings.requestTimeoutMs, reply.cmd ?? "");
      return room;
    } catch (error) {
      if (this.rooms.get(key) === (room as Room<unknown>)) this.rooms.delete(key);
      const outcomeUnknown = error instanceof OutcomeUnknownError && !room.closed;
      room._close("removed", undefined, false);

      // The server may have this connection in the room all the same: the reply was lost, or no snapshot followed
      // it. Stop the room's events from coming here. A gateway that never saw the join answers "left" as well.
      if (outcomeUnknown && this._connected) void this.request("leave", key, "sys/leave", {}, 5_000).catch(() => undefined);
      throw error;
    }
  }

  /**
   * Closes the connection. Rooms stop receiving events. A request that was sent and has no reply yet fails with
   * OutcomeUnknownError, everything else that waits with NotConnectedError.
   */
  async close(): Promise<void> {
    this.closedByUser = true;
    if (this.ticker) clearInterval(this.ticker);
    if (this.reconnectTimer) clearTimeout(this.reconnectTimer);
    for (const pending of [...this.pending.values()]) {
      // The server may have the command: "not sent" would invite the app to send it again under another id.
      const mayHaveRun = pending.kind === "command" && pending.mayHaveArrived;
      this.settle(pending, undefined, mayHaveRun ? new OutcomeUnknownError(pending.cmd) : new NotConnectedError());
    }
    this.setState("disconnected");
    for (const room of this.rooms.values()) room._failReadyWaiters(new NotConnectedError());
    await this.mqtt.endAsync(true).catch(() => undefined);
  }

  // ---------------------------------------------------------------- used by Room

  /** @internal */
  get _connected(): boolean {
    return this._state === "connected";
  }

  /** @internal Whether the server of the current connection offers a user channel. */
  get _userChannelOffered(): boolean {
    return this.userChannelOffered;
  }

  /** @internal */
  _forget(room: Room<unknown>): void {
    if (this.rooms.get(room.key) === room) this.rooms.delete(room.key);
    // Commands in flight keep waiting for their own reply: the notice that closed the room can overtake the reply
    // to the very command that closed it. Only the room's housekeeping requests are abandoned, and the commands that
    // were still waiting to be sent.
    for (const pending of [...this.pending.values()]) {
      if (pending.roomKey !== room.key || pending.kind === "leave") continue;
      if (pending.kind !== "command" || !pending.mayHaveArrived) {
        this.settle(pending, undefined, new RoomClosedError(room.closedReason ?? "left"));
      }
    }
  }

  /** @internal Sends a request and resolves with its reply, whatever its status. */
  request(kind: RequestKind, roomKey: string, path: string, body: Record<string, unknown>, timeoutMs?: number): Promise<ReplyEnvelope> {
    if (this._state !== "connected" && kind !== "join") return Promise.reject(new NotConnectedError());
    const cmd = newId();
    const now = Date.now();
    return new Promise<ReplyEnvelope>((resolve, reject) => {
      const pending: Pending = {
        cmd,
        kind,
        roomKey,
        topic: `rooms/${roomKey}/${path}`,
        payload: write({ ...body, cmd }, this.format),
        deadline: now + (timeoutMs ?? this.settings.requestTimeoutMs),
        lastSentAt: now,
        mayHaveArrived: false,
        sentOn: undefined,
        resolve,
        reject,
      };
      this.pending.set(cmd, pending);
      // A command this connection will never take is not kept waiting: publishing it says so.
      if (!this.waitsForRoom(pending) || this._neverSent()) this.publish(pending);
    });
  }

  /** @internal Fire-and-forget. */
  send(room: Room<unknown>, path: string, body: Record<string, unknown>): void {
    if (this._state !== "connected") throw new NotConnectedError();
    const notSent = this._neverSent();
    if (notSent) throw notSent;

    // The gateway would refuse it, and nobody would hear of that: there is no reply to a command sent this way.
    if (!room._takesCommands) throw new NotConnectedError("The room has not been joined again yet.");
    if (this.unacknowledged >= maxUnsent) throw queueIsFull();
    this.publishNow(`rooms/${room.key}/${path}`, write({ ...body, cmd: newId(), noreply: true }, this.format));
  }

  /**
   * @internal Sends the commands that wait for a reply and were not sent on this connection yet, under their original
   * command ids: all of them, or only those of one room. Commands of a room that is not joined at the moment stay back
   * (see waitsForRoom).
   */
  _sendWaitingCommands(roomKey?: string): void {
    if (this._state !== "connected") return;
    for (const pending of [...this.pending.values()]) {
      if (pending.kind !== "command" || pending.sentOn === this.connections) continue;
      if ((roomKey === undefined || pending.roomKey === roomKey) && !this.waitsForRoom(pending)) this.publish(pending);
    }
  }

  /**
   * True for a command whose room is not joined on the server just now, as far as the client knows. Sending it would
   * only bring back "not-joined"; it is sent once the room is back (see Room._joined). A command of a room that has
   * closed has no room to wait for and is sent, so that its own reply can still arrive.
   */
  private waitsForRoom(pending: Pending): boolean {
    if (pending.kind !== "command") return false;
    const room = this.rooms.get(pending.roomKey);
    return room !== undefined && !room._takesCommands;
  }

  // ---------------------------------------------------------------- connection

  private async start(): Promise<void> {
    const password = await this.resolveToken();
    await new Promise<void>((resolve, reject) => {
      let settled = false;
      const timeout = setTimeout(() => fail(new ConnectError("Timed out while connecting.", undefined)), this.options.connectTimeoutMs ?? 10_000);
      const fail = (error: Error): void => {
        if (settled) return;
        settled = true;
        clearTimeout(timeout);
        this.closedByUser = true;
        this.mqtt.end(true);
        reject(error);
      };
      const ready = (): void => {
        if (settled) return;
        settled = true;
        clearTimeout(timeout);
        resolve();
      };

      const largest = this.settings.maxIncomingMessageBytes;
      this.mqtt = mqtt.connect(endpoint(this.options.url, this.options.format ?? "json"), {
        ...this.options.mqtt,
        clientId: this.clientId,
        username: this.options.username ?? "token",
        password,
        protocolVersion: 5,
        clean: true,
        properties: { sessionExpiryInterval: 0, maximumPacketSize: largest },
        // In Node.js. A browser reads a message whatever its size.
        wsOptions: { maxPayload: largest + morePacketsBytes, ...this.options.mqtt?.wsOptions },
        reconnectPeriod: 0, // reconnecting is done here, so the token can be refreshed and the delay can back off
        resubscribe: false,
        queueQoSZero: false,
        connectTimeout: this.options.connectTimeoutMs ?? 10_000,
      });

      const watchSizes = (): void => {
        const sizes = new PacketSizes(largest);
        const stream = this.mqtt.stream;
        stream.on("data", (bytes: Uint8Array) => {
          const size = sizes.tooLarge(bytes);
          if (size === undefined) return;
          fail(new ConnectError(`The server sent a message of ${size} bytes, and maxIncomingMessageBytes is ${largest}.`, undefined));
          stream.destroy();
        });
      };

      // Every attempt to connect has a new stream. The first one is there already, and the others are when their
      // CONNECT goes out.
      watchSizes();
      this.mqtt.on("packetsend", (packet) => {
        if (packet.cmd === "connect") watchSizes();
      });

      this.mqtt.on("connect", (connack) => {
        this.serverReasonCode = undefined;
        // Nothing is sent or read in a protocol this client does not know. After a first connection the client keeps
        // trying, with its back-off: while servers are being updated, the next one may speak this version.
        // A property can come more than once: every value counts, whatever their order.
        const protocol = connack.properties?.userProperties?.[protocolProperty] ?? [];
        const unknown = (Array.isArray(protocol) ? protocol : [protocol]).find((version) => version !== protocolVersion);
        if (unknown !== undefined) {
          fail(new ConnectError(`The server speaks version ${unknown} of the GrainWire protocol, and this client speaks version ${protocolVersion}.`, undefined));
          if (settled) this.mqtt.end(true);
          return;
        }

        const player = connack.properties?.userProperties?.["gw-player"];
        this._playerId = Array.isArray(player) ? player[0] : player;
        this.userChannelOffered = connack.properties?.userProperties?.[userChannelProperty] !== undefined;
        this.serverMaxQos = connack.properties?.maximumQoS ?? 2;
        // Whatever was asked: the server has decided, and writes and reads this connection so. No message can have
        // come on it yet, since the inbox is subscribed below.
        const format = connack.properties?.userProperties?.[formatName];
        const granted = Array.isArray(format) ? format.includes(messagePackFormat) : format === messagePackFormat;
        this.grantedFormat = granted ? "msgpack" : "json";
        this.mqtt.subscribe(inboxTopic(this.clientId), { qos: this.settings.inboxQos }, (error, granted) => {
          if (error || !granted || granted.some((g) => g.qos > 2)) {
            fail(new ConnectError("The server refused the inbox subscription.", undefined));
            if (settled) this.mqtt.end(true);
            return;
          }

          // The back-off is not started again here: this connection has not shown yet that it lasts.
          this.connectedAt = Date.now();
          // From the first connection that offers it, the channel is one of the rooms the client follows.
          if (this.userChannelOffered) this.rooms.set(this.userRoom.key, this.userRoom);
          this.connections++;
          this.unacknowledged = 0;
          this.setState("connected");
          if (settled) {
            void this.resume();
            return;
          }

          // The first connection is ready once the user channel's join is answered, so that a notice sent from then on
          // reaches it. A join the server refuses ends the wait too: the channel tries again with its back-off.
          void this.resume().then(ready, ready);
        });
      });

      this.mqtt.on("message", (_topic, payload) => this.receive(payload));

      this.mqtt.on("error", (error) => {
        // Before the first successful connect, an error (a refused CONNACK, usually) is final.
        const code = (error as { code?: unknown }).code;
        fail(new ConnectError(error.message, typeof code === "number" ? code : undefined));
      });

      // The server says why it ends the connection; "close" follows.
      this.mqtt.on("disconnect", (packet) => {
        this.serverReasonCode = packet.reasonCode;
      });

      this.mqtt.on("close", () => {
        const expired = this.serverReasonCode === tokenExpired;
        this.serverReasonCode = undefined;
        if (this.closedByUser) return;
        if (!settled) return; // still in the first attempt; the timeout or the error handler decides
        this.connectionEnded(expired);
        this.setState("reconnecting");
        this.scheduleReconnect();
      });
    });

    this.ticker = setInterval(() => this.tick(Date.now()), 100);
  }

  /**
   * Starts the back-off again only when the connection that just ended lasted at least `maxReconnectDelayMs`, or
   * when the server closed it because its token expired: a planned end, after which the client reconnects at once
   * with a token from the provider. A connection can be made and still be of no use: the server may end it as soon
   * as a room is joined again. Were the back-off started again on every connect, such a client would reconnect at
   * the shortest delay for ever. An attempt that never connected changes nothing here.
   */
  private connectionEnded(expired: boolean): void {
    if (this.connectedAt === undefined) return;
    if (expired || Date.now() - this.connectedAt >= this.settings.maxReconnectDelayMs) {
      this.reconnectDelay = this.settings.reconnectDelayMs;
    }

    this.connectedAt = undefined;
  }

  private scheduleReconnect(): void {
    if (this.reconnectTimer || this.closedByUser) return;
    const delay = this.reconnectDelay * (0.75 + Math.random() * 0.5);
    this.reconnectDelay = Math.min(this.reconnectDelay * 2, this.settings.maxReconnectDelayMs);
    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = undefined;
      void this.reconnect();
    }, delay);
  }

  private async reconnect(): Promise<void> {
    if (this.closedByUser) return;
    try {
      this.mqtt.options.password = await this.resolveToken();
      // Without arguments, mqtt.js starts with empty stores, so the publishes that had no acknowledgement are not sent
      // again on connect. Commands are re-sent by resume() alone, after the rejoin, once each, as in the .NET client.
      // Passing the old stores here would send each of them twice.
      this.mqtt.reconnect();
    } catch {
      this.scheduleReconnect();
    }
  }

  private async resolveToken(): Promise<string | undefined> {
    const token = this.options.token;
    return typeof token === "function" ? await token() : token;
  }

  /**
   * After a reconnect: join every room again. Each sends what has no reply yet once it is back, with the original
   * command ids. When all have tried, the commands of rooms that are closed go out too.
   */
  private async resume(): Promise<void> {
    // A join of the user channel that was on its way when the last connection ended is given up when this server does not
    // offer the channel. The other joins go out again on this connection.
    if (!this.userChannelOffered) {
      for (const pending of [...this.pending.values()]) {
        if (pending.kind === "join" && pending.roomKey === this.userRoom.key) this.settle(pending, undefined, new OutcomeUnknownError(pending.cmd));
      }
    }

    const rooms = [...this.rooms.values()].filter((room) => room._needsRejoin);
    await Promise.allSettled(rooms.map((room) => room._rejoin()));
    this._sendWaitingCommands();
  }

  private setState(state: ConnectionState): void {
    if (this._state === state) return;
    this._state = state;
    if (state !== "connected") {
      for (const room of this.rooms.values()) room._disconnected();
      // A sync says nothing about the next connection, and must not end one that is made there.
      for (const pending of [...this.pending.values()]) {
        if (pending.kind === "sync") this.settle(pending, undefined, new NotConnectedError());
      }
    }

    for (const listener of [...this.listeners]) listener(state);
  }

  // ---------------------------------------------------------------- messages

  private publish(pending: Pending): void {
    const now = Date.now();
    if (this._state !== "connected") return; // it stays pending and is sent after the reconnect

    // Timers can be late: they stand still while a device sleeps. The server remembers a command id for 10 minutes
    // only, so a command that is sent again long after its time was up could run twice.
    if (now >= pending.deadline) {
      this.settle(pending, undefined, new OutcomeUnknownError(pending.cmd));
      return;
    }

    pending.lastSentAt = now;
    const places = pending.kind === "command" ? maxUnsent : 2 * maxUnsent;
    const notSent = this._neverSent() ?? (this.unacknowledged >= places ? queueIsFull() : undefined);
    if (!notSent) {
      this.publishNow(pending.topic, inFormat(pending.payload, this.format));
      pending.mayHaveArrived = true;
      pending.sentOn = this.connections;
      return;
    }

    // Nothing was sent. When no earlier attempt can have reached the server, the outcome is known: tell the caller
    // now, instead of sending in vain until the request times out. A request that may have arrived already still waits
    // for its reply or its deadline.
    if (!pending.mayHaveArrived) this.settle(pending, undefined, notSent);
  }

  private publishNow(topic: string, payload: Payload): void {
    const connection = this.connections;
    this.unacknowledged++;
    // MQTT.js takes any Uint8Array, in Node and in a browser, although its types name Node's Buffer.
    this.mqtt.publish(topic, payload as Parameters<MqttClient["publish"]>[1], { qos: this.settings.commandQos }, () => {
      if (this.connections === connection) this.unacknowledged--;
    });
  }

  /**
   * The error for a message this connection will never take: the server said in its CONNACK that it takes no
   * message at the QoS of `commandQos`. Publishing it all the same would only make the server close the connection.
   * @internal
   */
  _neverSent(): NotSentError | undefined {
    if (this.settings.commandQos <= this.serverMaxQos) return undefined;
    return new NotSentError(`The server does not take messages at MQTT QoS ${this.settings.commandQos}, which commandQos asks for. The request was not sent.`);
  }

  private receive(payload: Uint8Array): void {
    let envelope: { t?: unknown; room?: unknown } | null;
    try {
      envelope = (this.grantedFormat === "msgpack" ? decode(payload) : JSON.parse(new TextDecoder().decode(payload))) as typeof envelope;
    } catch {
      return;
    }

    if (envelope === null || typeof envelope.t !== "string" || typeof envelope.room !== "string") return;
    const message = envelope as { t: string; room: string };
    if (isReply(message)) {
      this.receiveReply(message);
      return;
    }

    this.rooms.get(message.room)?._receive(message as EventEnvelope | SnapshotEnvelope | ClosedEnvelope, Date.now(), payload.length);
  }

  private receiveReply(reply: ReplyEnvelope): void {
    const pending = reply.cmd === undefined ? undefined : this.pending.get(reply.cmd);
    if (!pending) return;

    if (reply.status === "error" && pending.kind === "command") {
      // The room could not be reached: the outcome is unknown, so keep the request and let the retry timer re-send it.
      if (reply.code === "unavailable") return;

      // This gateway does not know the connection is in the room (it reconnected elsewhere): join again, then re-send.
      if (reply.code === "not-joined") {
        const room = this.rooms.get(pending.roomKey);
        if (room) {
          // If the join fails for now, the room tries again later and sends its commands once it is back.
          pending.sentOn = undefined;
          room._notJoined();
          return;
        }
      }
    }

    this.settle(pending, reply, undefined);
  }

  private settle(pending: Pending, reply: ReplyEnvelope | undefined, error: Error | undefined): void {
    if (!this.pending.delete(pending.cmd)) return;
    if (reply) pending.resolve(reply);
    else pending.reject(error ?? new OutcomeUnknownError(pending.cmd));
  }

  private tick(now: number): void {
    for (const pending of [...this.pending.values()]) {
      if (now >= pending.deadline) this.settle(pending, undefined, new OutcomeUnknownError(pending.cmd));
      else if (this._state === "connected" && now - pending.lastSentAt >= this.settings.retryIntervalMs && !this.waitsForRoom(pending)) this.publish(pending);
    }

    if (this._state !== "connected") return;
    for (const room of [...this.rooms.values()]) room._tick(now);
  }
}

/**
 * A room this client has joined. Events arrive in order, each exactly once; after a reconnect or a lost message the
 * room catches up through a fresh snapshot.
 */
export class Room<TView = unknown> {
  readonly key: string;

  private readonly engine: OrderingEngine;
  private readonly eventHandlers = new Map<string, Set<(data: unknown, meta: EventMeta) => void>>();
  private readonly anyHandlers = new Set<(name: string, data: unknown, meta: EventMeta) => void>();
  private readonly snapshotHandlers = new Set<(view: TView, info: SnapshotInfo) => void>();
  private readonly presenceHandlers = new Set<(presence: PresenceData) => void>();
  private readonly closedHandlers = new Set<(info: ClosedInfo) => void>();
  private _view: TView | undefined;
  private _members: Member[] = [];
  /** The least those members take in a message. */
  private membersSize = 0;
  private _you: Member | undefined;
  private _closedReason: ClosedReason | "left" | undefined;
  private attached = false;

  /** A snapshot came while the connection was not joined yet: the server has accepted the join, and its reply is next. */
  private accepted = false;
  private joinedOnce = false;
  /** The user channel was taken away on the server: its place is no use in the channel that replaces it. */
  private placeLost = false;
  private syncing = false;
  private rejoining: Promise<void> | undefined;
  private rejoinDelay: number;
  private nextRejoinAt: number | undefined;
  /**
   * Where history() continues without a position: the page ends before this history position. It is the oldest kept
   * event the app has been given in the incarnation named beside it.
   */
  private pageBefore = 0;
  private pageIncarnation: string | undefined;
  /** Counts the times a snapshot set pageBefore anew. A page asked for before such a reset does not move it afterwards. */
  private pageResets = 0;
  /**
   * The end of the line of history() calls that page without a position. Each one waits for the one before it, so
   * that it reads pageBefore after that one has moved it: two at once would ask for the same page.
   */
  private paging: Promise<unknown> = Promise.resolve();
  /** Whether the last snapshot applied told of a gap in the kept events. A handler added later is told too. */
  private historyGap = false;
  /**
   * The engine asked for a sync while this connection was not joined (a snapshot was held back in the middle of a
   * join). The sync goes out as soon as the join is over.
   */
  private syncOnceJoined = false;
  private readonly readyWaiters = new Set<{ resolve: () => void; reject: (error: Error) => void }>();

  /** @internal */
  constructor(
    private readonly client: GrainWireClient,
    readonly type: string,
    readonly id: string,
    private readonly joinData: unknown,
    private readonly settings: { gapWaitMs: number; syncIntervalMs: number; reconnectDelayMs: number; maxReconnectDelayMs: number; requestTimeoutMs: number; maxIncomingMessageBytes: number },
    /**
     * True for the user channel: a room that never ends for the client. Whatever takes it away on the server, the
     * client joins it again, and the server creates it anew if it has to.
     */
    private readonly permanent = false,
  ) {
    this.key = `${type}/${id}`;
    this.rejoinDelay = settings.reconnectDelayMs;
    const { gapWaitMs, syncIntervalMs, maxIncomingMessageBytes } = settings;
    this.engine = new OrderingEngine({ ...defaultOrderingOptions, gapWaitMs, syncIntervalMs, maxBufferedBytes: 16 * maxIncomingMessageBytes }, Date.now());
  }

  /** The latest snapshot of the room as this player may see it. Events are not applied to it: that is the app's job. */
  get view(): TView | undefined {
    return this._view;
  }

  /** The members of the room, kept up to date from presence events. */
  get members(): readonly Member[] {
    return this._members;
  }

  /** This player's own membership (role, status). */
  get you(): Member | undefined {
    return this._you;
  }

  get closed(): boolean {
    return this._closedReason !== undefined;
  }

  get closedReason(): ClosedReason | "left" | undefined {
    return this._closedReason;
  }

  /** Called with every snapshot: after joining, after a reconnect, and whenever the room had to catch up. */
  onSnapshot(handler: (view: TView, info: SnapshotInfo) => void): Unsubscribe {
    this.snapshotHandlers.add(handler);
    if (this._view !== undefined && this._you) handler(this._view, { members: this._members, you: this._you, historyGap: this.historyGap });
    return () => this.snapshotHandlers.delete(handler);
  }

  /** Called for every app event with this name, in order. */
  on<TData = unknown>(name: string, handler: (data: TData, meta: EventMeta) => void): Unsubscribe {
    let handlers = this.eventHandlers.get(name);
    if (!handlers) this.eventHandlers.set(name, (handlers = new Set()));
    const wrapped = handler as (data: unknown, meta: EventMeta) => void;
    handlers.add(wrapped);
    return () => handlers.delete(wrapped);
  }

  /** Called for every app event, in order. */
  onAny(handler: (name: string, data: unknown, meta: EventMeta) => void): Unsubscribe {
    this.anyHandlers.add(handler);
    return () => this.anyHandlers.delete(handler);
  }

  /** Called when a member joins, drops ("reconnecting"), comes back ("online"), leaves, or changes role. */
  onPresence(handler: (presence: PresenceData) => void): Unsubscribe {
    this.presenceHandlers.add(handler);
    return () => this.presenceHandlers.delete(handler);
  }

  /** Called once when the room ends for this client: closed, kicked, removed, or lost on the server. */
  onClosed(handler: (info: ClosedInfo) => void): Unsubscribe {
    this.closedHandlers.add(handler);
    return () => this.closedHandlers.delete(handler);
  }

  /**
   * Sends a command and waits for the outcome. Resolves with the handler's return value once the command has
   * committed. Rejects with RejectedError when the room refused it, RoomError when it could not be processed, and
   * OutcomeUnknownError when no reply arrived in time or before the client was closed (it is re-sent with the same
   * command id until then, so it cannot run twice).
   */
  async request<TResult = unknown>(name: string, data?: unknown, options: RequestOptions = {}): Promise<TResult> {
    this.ensureOpen();
    ensurePatience(options.timeoutMs, "timeoutMs");
    const reply = await this.client.request("command", this.key, `cmd/${name}`, { ri: this.engine.current.ri, d: data }, options.timeoutMs);
    return this.interpret(reply) as TResult;
  }

  /**
   * Sends a command without waiting for a reply. Throws NotConnectedError when it was not sent: there is no connection,
   * or there is a new one and the room has not been joined again on it yet. That can be so while the client's `state`
   * is "connected", also in a handler of `onStateChange`. A `request` waits for the room instead.
   */
  send(name: string, data?: unknown): void {
    this.ensureOpen();
    this.client.send(this as Room<unknown>, `cmd/${name}`, { ri: this.engine.current.ri, d: data });
  }

  /**
   * Reads a page of the events the room keeps (`keep: true` on the server), backwards. A page holds the kept events
   * that were sent to this player, oldest first; they are returned, not passed to the event handlers.
   *
   * Without `before` the pages follow one another: the first call returns the kept events just before the ones this
   * room has given the app since it joined, and each further call the page before that, so nothing is returned
   * twice. After a snapshot with `historyGap` the calls start again just before the events that were replayed with it.
   *
   * Rejects like `request`: RoomError when the room could not answer, OutcomeUnknownError when no reply arrived in
   * time. Throws RangeError when `limit` is not 1 to 100 or `before` is less than 1.
   */
  async history<TData = unknown>(options: HistoryOptions = {}): Promise<HistoryPage<TData>> {
    const { limit, before } = options;
    if (limit !== undefined && (!Number.isSafeInteger(limit) || limit < 1 || limit > 100)) throw new RangeError("limit must be a whole number from 1 to 100.");
    if (before !== undefined && (!Number.isSafeInteger(before) || before < 1)) throw new RangeError("before must be a whole number, 1 or more.");
    this.ensureOpen();

    // A page from a position the app names depends on no other page.
    if (before !== undefined) return this.readPage<TData>(limit, before);

    // Pages without a position follow one another, so the calls take turns: each starts when the one before it is
    // over, whatever its outcome.
    const turn = this.paging.then(() => this.readPage<TData>(limit, undefined));
    this.paging = turn.catch(() => undefined);
    return turn;
  }

  private async readPage<TData>(limit: number | undefined, before: number | undefined): Promise<HistoryPage<TData>> {
    this.ensureOpen();

    // Sent like a command: again under the same id until it is answered, and held back while the room is not joined.
    const ri = this.engine.current.ri;
    const continues = before === undefined && ri !== undefined && this.pageIncarnation === ri;
    const resets = this.pageResets;
    const reply = await this.client.request("command", this.key, "sys/history", { ri, before: continues ? this.pageBefore : before, limit });
    this.interpret(reply);
    const events = keptEvents(reply.events);
    const next = typeof reply.next === "number" ? reply.next : undefined;

    // A snapshot that set the starting point anew while this page was on its way wins: the page is returned, and
    // does not move where the next ones continue.
    if (continues && this.pageResets === resets) this.pageBefore = next ?? events[0]?.h ?? this.pageBefore;
    return { events: events.map((kept) => ({ name: kept.t, h: kept.h, data: kept.d as TData })), more: next !== undefined };
  }

  /** Checks this room against the server now, instead of waiting for the next automatic check. */
  async sync(): Promise<void> {
    this.ensureOpen();
    await this.runSync();
  }

  /** Stops following the room on this connection. The player stays a member until the server's grace period ends. */
  async leave(): Promise<void> {
    if (this.closed) return;
    this._close("left", undefined, false);
    if (this.client._connected) await this.client.request("leave", this.key, "sys/leave", {}, 5_000).catch(() => undefined);
  }

  // ---------------------------------------------------------------- driven by the client

  /**
   * @internal True once the server has accepted a join, also while the first snapshot is still on its way. The user
   * channel is joined on every connection from the moment the app has asked for it.
   */
  get _needsRejoin(): boolean {
    return !this.closed && !this.attached && (this.joinedOnce || this.permanent);
  }

  /**
   * @internal True when the server takes a command from this connection now, as far as the client knows. A handler that
   * is given the snapshot of a join can send at once: the snapshot comes before the reply.
   */
  get _takesCommands(): boolean {
    return this.attached || this.accepted;
  }

  /** @internal */
  _joined(now: number): void {
    this.attached = true;
    this.placeLost = false;
    this.joinedOnce = true;
    this.rejoinDelay = this.settings.reconnectDelayMs;
    this.nextRejoinAt = undefined;
    this.engine.expectBaseline(now);
    // What waited for the room goes out now, under its original command ids.
    this.client._sendWaitingCommands(this.key);
    if (this.syncOnceJoined) {
      this.syncOnceJoined = false;
      void this.runSync();
    }
  }

  /**
   * @internal Resolves once the first snapshot has been processed. Rejects with RoomClosedError when the room closes
   * first, and with OutcomeUnknownError when no snapshot arrives within `timeoutMs`.
   */
  _whenReady(timeoutMs: number, commandId: string): Promise<void> {
    if (this.engine.ready) return Promise.resolve();
    if (this._closedReason !== undefined) return Promise.reject(new RoomClosedError(this._closedReason));
    return new Promise<void>((resolve, reject) => {
      const waiter = {
        resolve: (): void => {
          clearTimeout(timer);
          resolve();
        },
        reject: (error: Error): void => {
          clearTimeout(timer);
          reject(error);
        },
      };
      const timer = setTimeout(() => {
        this.readyWaiters.delete(waiter);
        reject(new OutcomeUnknownError(commandId));
      }, timeoutMs);
      this.readyWaiters.add(waiter);
    });
  }

  /**
   * @internal For the user channel. Resolves once the first snapshot has been processed, so that a page of history
   * asked for next continues from it. Rejects at once with NotConnectedError when there is no connection or its server
   * offers no channel, and with OutcomeUnknownError (command id "") when no snapshot arrives within the request timeout.
   */
  _whenFirstSnapshot(): Promise<void> {
    if (!this.client._connected) return Promise.reject(new NotConnectedError());
    if (!this.client.user) return Promise.reject(new NotConnectedError("This server does not offer the user channel."));
    return this._whenReady(this.settings.requestTimeoutMs, "");
  }

  /** @internal */
  _failReadyWaiters(error: Error): void {
    for (const waiter of [...this.readyWaiters]) waiter.reject(error);
    this.readyWaiters.clear();
  }

  /** @internal */
  _disconnected(): void {
    this.detach();
    this.nextRejoinAt = undefined; // the reconnect joins again
    this.syncOnceJoined = false; // and that join names the place
  }

  /** @internal Joins again after a reconnect. The server keeps the seat and sends a fresh snapshot. */
  _rejoin(): Promise<void> {
    // A server that does not offer the user channel would refuse its join: the channel waits for one that does.
    if (this.closed || (this.permanent && !this.client._userChannelOffered)) return Promise.resolve();
    if (this.rejoining) return this.rejoining;

    // Cleared in a continuation, which always runs after the assignment below, even when the attempt fails at once.
    const attempt: Promise<void> = this.rejoinOnce().finally(() => {
      if (this.rejoining === attempt) this.rejoining = undefined;
    });
    this.rejoining = attempt;
    return attempt;
  }

  /**
   * @internal The gateway answered a command with "not-joined": it does not know this connection is in the room. Joins
   * again, unless a join is already waiting for its next try. The room's commands are sent again once it is back.
   */
  _notJoined(): void {
    if (!this.closed) {
      // Detached, so that a join which fails for a passing reason is tried again (see retryRejoinLater).
      this.detach();
      if (this.nextRejoinAt !== undefined) return;
    }

    void this._rejoin();
  }

  private async rejoinOnce(): Promise<void> {
    try {
      // The room is told where this client is in its history, so that the snapshot of the join carries the kept
      // events it missed. A client that has seen no kept event names no place.
      const position = this.engine.current;
      let place: { ri?: string; h?: number } = position.h === undefined ? {} : { ri: position.ri, h: position.h };
      if (this.permanent) {
        // The user channel always names a place, so that it gets every notice kept while it was away. Without one (a
        // new client, or a channel that was taken away) it is 0: everything the channel still keeps.
        place = this.placeLost || position.ri === undefined ? { h: 0 } : { ri: position.ri, h: position.h ?? 0 };
      }

      const reply = await this.client.request("join", this.key, "sys/join", { create: false, data: this.joinData, ...place });
      if (reply.status === "ok") {
        this._joined(Date.now());
      } else if (reply.code === "room-not-found") {
        this._close("lost", undefined, true);
      } else if (reply.status === "rejected" || reply.code === "not-member") {
        this._close("removed", reply.reason, true);
      } else {
        // "unavailable" and the like: the room could not be reached just now (a silo is recovering, say).
        this.retryRejoinLater();
      }
    } catch (error) {
      // This connection will never take the join: its QoS is more than the server accepts. Another try on it could
      // not succeed, and each one would make a new request only to fail it. The room stays as it is, and the next
      // connection, whose server may accept more, joins again.
      if (this.client._neverSent()) return;

      // No reply in time. If the connection is gone, the reconnect joins again; if it is up, the next tick does.
      this.retryRejoinLater();
    }
  }

  /** @internal `size` is how many bytes the message has. */
  _receive(envelope: EventEnvelope | SnapshotEnvelope | ClosedEnvelope, now: number, size: number): void {
    if (this.closed) return;
    if (isClosed(envelope)) {
      this._close(envelope.d.reason, envelope.d.message, true);
      return;
    }

    if (isSnapshot(envelope) && this.client._connected) this.accepted = true;
    const actions = isSnapshot(envelope) ? this.engine.receiveSnapshot(envelope, now) : this.engine.receiveEvent(envelope, now, size);
    this.apply(actions);
  }

  /** @internal */
  _tick(now: number): void {
    if (this.closed) return;
    if (!this.attached) {
      // A join that failed for a passing reason is tried again while the connection stays up. Without this the room
      // would stay detached, and silently stale, until the connection happened to drop.
      if (this.nextRejoinAt !== undefined && now >= this.nextRejoinAt) {
        this.nextRejoinAt = undefined;
        void this._rejoin();
      }

      return;
    }

    if (this.engine.tick(now).length > 0) void this.runSync();
  }

  /** @internal */
  _close(reason: ClosedReason | "left", message: string | undefined, notify: boolean): void {
    if (this.closed) return;
    if (this.permanent) {
      // Every player has a channel, so one that is gone (lost with its silo, say) is joined again, which creates it
      // anew. Its handlers stay. Its place belonged to the channel that is gone: the next join asks for the new one's
      // kept notices from the start.
      this.detach();
      this.placeLost = true;
      this.retryRejoinLater();
      return;
    }

    this._closedReason = reason;
    this.detach();
    this.client._forget(this as Room<unknown>);
    this._failReadyWaiters(new RoomClosedError(reason));
    if (notify && reason !== "left") {
      for (const handler of [...this.closedHandlers]) handler({ reason, message });
    }
  }

  private detach(): void {
    this.attached = false;
    this.accepted = false;
  }

  /** Schedules another join, a little later each time (with jitter, so many clients do not all return at once). */
  private retryRejoinLater(): void {
    if (this.closed || this.attached) return;
    this.nextRejoinAt = Date.now() + this.rejoinDelay * (0.75 + Math.random() * 0.5);
    this.rejoinDelay = Math.min(this.rejoinDelay * 2, this.settings.maxReconnectDelayMs);
  }

  private async runSync(): Promise<void> {
    if (this.syncing || this.closed || !this.attached) return;
    this.syncing = true;
    try {
      const position = this.engine.current;
      const reply = await this.client.request("sync", this.key, "sys/sync", { ri: position.ri, se: position.se, seq: this.engine.ready ? position.seq : -1, h: position.h }, 5_000);
      if (reply.status === "ok") {
        if (reply.code === "in-sync") this.apply(this.engine.confirmInSync(Date.now()));
        else if (reply.code === "resynced") this.apply(this.engine.confirmResynced({ ri: reply.ri, se: reply.se, at: reply.at }, Date.now()));
      } else if (reply.code === "room-not-found") {
        this._close("lost", undefined, true);
      } else if (reply.code === "not-member") {
        this._close("removed", undefined, true);
      } else if (reply.code === "not-joined") {
        this.detach();
        void this._rejoin();
      }
    } catch {
      // No reply: the engine asks again.
    } finally {
      this.syncing = false;
    }
  }

  private apply(actions: OrderingAction[]): void {
    for (const action of actions) {
      if (action.kind === "snapshot") {
        const snapshot = action.snapshot;
        this._view = snapshot.d as TView;
        this._members = [...snapshot.members];
        this.membersSize = this._members.reduce((size, member) => size + sizeOf(member), 0);
        this._you = snapshot.you;
        for (const waiter of [...this.readyWaiters]) waiter.resolve();
        this.readyWaiters.clear();

        // Pages of history asked for without a position end before what the app has been given: after a first
        // snapshot, a new incarnation or a gap, that is where this snapshot's events begin.
        if (this.pageIncarnation !== snapshot.ri || action.historyGap) {
          this.pageResets++;
          this.pageIncarnation = snapshot.ri;
          this.pageBefore = action.replayed[0]?.h ?? (typeof snapshot.h === "number" ? snapshot.h : 0) + 1;
        }

        this.historyGap = action.historyGap;

        // The kept events the app missed come first, then the state as it is now.
        for (const kept of action.replayed) this.dispatch(kept.t, kept.d, { seq: 0, h: kept.h, replayed: true });
        for (const handler of [...this.snapshotHandlers]) handler(this._view, { members: this._members, you: this._you, historyGap: action.historyGap });
      } else if (action.kind === "event") {
        this.deliver(action.event);
      } else {
        // The engine held a snapshot back and wants the room asked now. If a sync is already on its way, the engine
        // asks again on a later tick. In the middle of a join the gateway would refuse a sync, so it waits for the
        // join to end.
        if (this.attached) void this.runSync();
        else this.syncOnceJoined = true;
      }
    }
  }

  private deliver(event: EventEnvelope): void {
    if (event.t === Types.presence) {
      const presence = event.d as PresenceData;
      // Checked, since the size of a member is that of its player and role, and nothing else of the event is kept.
      if (typeof presence.player !== "string") return;
      const changed: Member = {
        player: presence.player,
        role: typeof presence.role === "string" ? presence.role : undefined,
        status: presence.status === "reconnecting" || presence.status === "left" ? presence.status : "online",
      };
      this.keepMember(changed);
      if (this._you && changed.player === this._you.player) this._you = { ...this._you, ...changed };
      for (const handler of [...this.presenceHandlers]) handler(changed);
      return;
    }

    if (event.t.startsWith("$")) return;
    this.dispatch(event.t, event.d, typeof event.h === "number" ? { seq: event.seq, h: event.h } : { seq: event.seq });
  }

  /**
   * Takes a member's new state into the list. A snapshot lists every member, so a list that would not fit in the
   * largest message the client accepts is none that a room can have: the member is left out of it then, until a
   * snapshot has them.
   */
  private keepMember(changed: Member): void {
    const members = this._members.filter((member) => {
      if (member.player !== changed.player) return true;
      this.membersSize -= sizeOf(member);
      return false;
    });

    if (changed.status !== "left" && this.membersSize + sizeOf(changed) <= this.settings.maxIncomingMessageBytes) {
      this.membersSize += sizeOf(changed);
      members.push(changed);
    }

    this._members = members;
  }

  private dispatch(name: string, data: unknown, meta: EventMeta): void {
    for (const handler of [...(this.eventHandlers.get(name) ?? [])]) handler(data, meta);
    for (const handler of [...this.anyHandlers]) handler(name, data, meta);
  }

  private interpret(reply: ReplyEnvelope): unknown {
    if (reply.status === "error") {
      if (reply.code === "room-not-found" || reply.code === "stale-room") this._close("lost", undefined, true);
      else if (reply.code === "not-member") this._close("removed", undefined, true);
    }

    return interpret(reply);
  }

  private ensureOpen(): void {
    if (this._closedReason !== undefined) throw new RoomClosedError(this._closedReason);
    if (!this.client._connected) throw new NotConnectedError();
  }
}

function queueIsFull(): NotSentError {
  return new NotSentError(`${maxUnsent} messages are waiting for the connection already. This one was not sent.`);
}

/** The least a member takes in a message: 20 bytes and the texts, in any format. */
function sizeOf(member: Member): number {
  return 20 + member.player.length + (member.role?.length ?? 0);
}

function interpret(reply: ReplyEnvelope): unknown {
  if (reply.status === "ok") return reply.d;
  if (reply.status === "rejected") throw new RejectedError(reply.code ?? "rejected", reply.reason);
  throw new RoomError(reply.code ?? "error", reply.reason);
}

function newId(): string {
  const crypto = globalThis.crypto;
  if (typeof crypto?.randomUUID === "function") return crypto.randomUUID().replaceAll("-", "");
  return randomHex(16);
}

function randomHex(bytes: number): string {
  const buffer = new Uint8Array(bytes);
  globalThis.crypto.getRandomValues(buffer);
  return Array.from(buffer, (b) => b.toString(16).padStart(2, "0")).join("");
}

/** One id per browser tab, so a reconnect is recognised as the same tab. Outside a browser: a new random id. */
function defaultClientId(): string {
  const key = "grainwire.clientId";
  try {
    const storage = typeof window === "undefined" ? undefined : window.sessionStorage;
    if (storage) {
      let id = storage.getItem(key);
      if (!id) {
        id = randomHex(16);
        storage.setItem(key, id);
      }

      return id;
    }
  } catch {
    // Storage is blocked: fall through.
  }

  return randomHex(16);
}

/**
 * This user's channel: notices the server sends the user outside any room (`IRoomCommands.SendToUserAsync` on the
 * server), such as an invite or a message in a chat the user does not have open. Every connection of the user that has
 * the channel open gets them, in order, each once. Get it from `client.user` or `onUserChannel`; there is nothing to
 * join or leave.
 *
 * The client joins the channel as part of every connection to a server that offers it: `connect()` resolves once it is
 * joined. Every join catches up: a new client gets the notices the server still keeps for the user, and a client that
 * comes back gets those kept since it left, marked as replayed, before newer ones. One catch-up carries at most 100
 * notices; `historyGap` then says so, and `history()` reads older ones. Handlers added in `onUserChannel` see the
 * catch-up of the first join; handlers added later see what arrives after them. The channel never closes for the
 * client: if the server loses it, the client joins it again.
 */
export class UserChannel {
  /** @internal */
  constructor(private readonly room: Room<unknown>) {}

  /** Called for every notice with this name, in order. */
  on<TData = unknown>(name: string, handler: (data: TData, meta: EventMeta) => void): Unsubscribe {
    return this.room.on(name, handler);
  }

  /** Called for every notice, in order. */
  onAny(handler: (name: string, data: unknown, meta: EventMeta) => void): Unsubscribe {
    return this.room.onAny(handler);
  }

  /**
   * Called each time the client has (re)joined the channel and caught up: after the first join, after a reconnect, and
   * whenever it had to catch up. Notices may have been missed before it; when `historyGap` is true, kept notices were,
   * and `history()` reads them. If the channel has caught up already, the handler is called at once.
   */
  onSnapshot(handler: (info: SnapshotInfo) => void): Unsubscribe {
    return this.room.onSnapshot((_view, info) => handler(info));
  }

  /**
   * Reads a page of the notices the server kept for this user (`keep: true`), backwards, oldest first in the page. They
   * are returned, not passed to the handlers. See `Room.history`. Waits for the channel's first snapshot: pages without
   * `before` continue from where it starts. Rejects with NotConnectedError when there is no connection, or when its
   * server does not offer the channel.
   */
  async history<TData = unknown>(options: HistoryOptions = {}): Promise<HistoryPage<TData>> {
    await this.room._whenFirstSnapshot();
    return this.room.history<TData>(options);
  }

  /** Checks the channel against the server now, instead of waiting for the next automatic check. */
  sync(): Promise<void> {
    return this.room.sync();
  }
}
