"""The state of a client, and everything that changes it. ``GrainWireClient`` is what the app sees of it.

Everything here runs on one event loop and never waits, except in the calls the app waits for.
"""

import asyncio
import inspect
import random
from collections.abc import Callable
from dataclasses import dataclass, field
from typing import Any

from ._clock import system_clock
from ._errors import (
    ConnectError,
    GrainWireError,
    NotConnectedError,
    NotSentError,
    OutcomeUnknownError,
    RoomClosedError,
)
from ._handlers import Handler, HandlerQueue
from ._model import ClientState, ClosedInfo, ClosedReason
from ._protocol import (
    PLAYER_PROPERTY,
    PROTOCOL_PROPERTY,
    PROTOCOL_VERSION,
    USER_CHANNEL_ID,
    USER_CHANNEL_PROPERTY,
    USER_CHANNEL_TYPE,
    Json,
    ReplyMessage,
    inbox_topic,
    read_message,
    write_body,
)
from ._requests import LEAVE_TIMEOUT, MAX_PENDING, Kind, PendingRequest, outcome, settle
from ._room_core import RoomCore
from ._settings import Settings, new_id
from ._transport import Accepted, Connection, Transport, TransportRequest

_MAX_UNSENT = 1000
"""How many of the app's messages a connection takes while the ones before them wait for the network or the server."""

_TOKEN_EXPIRED = 0xA0
"""MQTT 5's "maximum connect time": the reason code the gateway closes a connection with when its token expires."""

_KEEP_ALIVE = 60
"""In seconds. The longest the gateway allows."""

_SUSPENDED = 5_000
"""A timer this late (in milliseconds) means that the computer slept, or that the program stood still."""

_CHECK_TIMEOUT = 3_000
"""How long the server may take to answer when the connection is checked, and how long an attempt to connect may last
before ``resume()`` gives it up for a new one, in milliseconds."""


@dataclass(eq=False, slots=True)
class JoinOperation:
    """A join that is not over. Everyone who asks for the same room meanwhile waits for the same outcome."""

    room: RoomCore
    waiters: list[asyncio.Future[None]] = field(default_factory=list)
    is_over: bool = False


@dataclass(eq=False, slots=True)
class _Attempt:
    """An attempt to connect. What it comes to counts only while the client still holds it."""

    id: int
    started_at: int
    timer: asyncio.TimerHandle
    task: asyncio.Task[None]


@dataclass(eq=False, slots=True)
class _Check:
    """Asks the server for a sign of life."""

    timer: asyncio.TimerHandle
    task: asyncio.Task[None]


class ClientCore:
    def __init__(
        self,
        settings: Settings,
        transport: Transport,
        clock: Callable[[], int] = system_clock,
        jitter: Callable[[], float] = random.random,
    ) -> None:
        self.settings = settings
        self._transport = transport
        self.now = clock
        # A number from 0 up to 1, for the spread of the reconnects.
        self._jitter = jitter
        self._loop = asyncio.get_running_loop()
        self.handlers = HandlerQueue(
            settings.max_pending_handler_calls,
            settings.max_waiting_bytes,
            settings.on_handler_error,
            self._handlers_caught_up,
        )
        self.state = ClientState.DISCONNECTED
        self.state_handlers: list[Handler] = []
        self.player_id: str | None = None

        self.rooms: dict[str, RoomCore] = {}
        self._joining: dict[str, JoinOperation] = {}
        # Oldest first.
        self._pending: dict[str, PendingRequest] = {}
        self._pending_commands = 0

        # The user channel. It exists from the start, so that the app can add its handlers before the first connection;
        # it is in `rooms` from the first connection whose server offers it.
        self.user_room = RoomCore(self, f"{USER_CHANNEL_TYPE}/{USER_CHANNEL_ID}", is_permanent=True)
        self.user_channel_offered = False

        # The connection there is, or that is being made, and the number of the attempt that makes it. What arrives on
        # another is left out.
        self._connection: Connection | None = None
        self._connection_id = 0
        self._starting: asyncio.Future[None] | None = None
        self._start_timer: asyncio.TimerHandle | None = None
        self._attempt: _Attempt | None = None
        self._attempt_count = 0
        # The wait before the next attempt; None when there is none.
        self._reconnect_timer: asyncio.TimerHandle | None = None
        self._reconnect_delay = settings.reconnect_delay
        # When the current connection was made; None while there is none.
        self._connected_at: int | None = None
        # The highest QoS the server of the current connection takes.
        self._server_max_qos = 2
        self._check: _Check | None = None

        # The one timer for everything that waits (requests, rooms), and the moment it is set for.
        self._wake_timer: asyncio.TimerHandle | None = None
        self._wake_at = 0

    @property
    def is_connected(self) -> bool:
        return self.state is ClientState.CONNECTED

    def soon(self, work: Callable[[], object]) -> None:
        """Runs ``work`` from the event loop, and not on top of the caller's stack."""
        self._loop.call_soon(work)

    def _after(self, milliseconds: int, work: Callable[..., object], *arguments: Any) -> asyncio.TimerHandle:
        return self._loop.call_later(milliseconds / 1000, work, *arguments)

    # Requests

    def request(
        self,
        kind: Kind,
        room: str,
        path: str,
        timeout: int,
        done: Callable[[ReplyMessage | GrainWireError], None],
        **body: Any,
    ) -> PendingRequest:
        """Sends a request, and calls ``done`` once when it is over; that can be before this returns. A command is held
        back until its room is joined."""
        cmd = new_id()
        now = self.now()
        request = PendingRequest(
            cmd, kind, room, f"rooms/{room}/{path}", write_body(cmd=cmd, **body), now + timeout, now, done
        )
        if not self.is_connected and kind is not Kind.JOIN:
            done(NotConnectedError())
            return request
        if kind is Kind.COMMAND:
            if self._pending_commands >= MAX_PENDING:
                done(NotSentError(f"{MAX_PENDING} requests are waiting for a reply already. This one was not sent."))
                return request
            self._pending_commands += 1

        self._pending[cmd] = request
        self.wake(request.deadline)
        # A command this connection will never take is not kept waiting: publishing it says so.
        if not self._waits_for_room(request) or self._never_sent():
            self._publish(request)
        return request

    def abandon(self, request: PendingRequest) -> None:
        """Stops waiting for a request, which may have reached the server."""
        self._finish(request, OutcomeUnknownError(request.cmd))

    def _finish(self, request: PendingRequest, result: ReplyMessage | GrainWireError) -> None:
        if self._pending.pop(request.cmd, None) is None:
            return
        if request.kind is Kind.COMMAND:
            self._pending_commands -= 1
        request.done(result)

    def _pending_of(self, kind: Kind, room: str | None = None) -> list[PendingRequest]:
        """The requests of a kind that wait for a reply, oldest first: all of them, or those of one room."""
        return [
            request
            for request in self._pending.values()
            if request.kind is kind and (room is None or request.room == room)
        ]

    def send(self, room: RoomCore, path: str, **body: Any) -> None:
        """Sends a command without waiting for a reply."""
        if error := self._never_sent():
            raise error

        # The gateway would refuse it, and nobody would hear of that: there is no reply to a command sent this way.
        if not room.takes_commands:
            raise NotConnectedError
        payload = write_body(cmd=new_id(), **body, noreply=True)
        if not self._hand_over(f"rooms/{room.key}/{path}", payload, Kind.COMMAND):
            raise self._queue_is_full()

    def _hand_over(self, topic: str, payload: bytes, kind: Kind, is_late: Callable[[], bool] | None = None) -> bool:
        """Hands a message to the connection. Returns False when too many wait there already. The client's own messages,
        a join say, have as many places again, so that the app cannot take all of them."""
        limit = _MAX_UNSENT if kind is Kind.COMMAND else 2 * _MAX_UNSENT
        connection = self._connection
        return connection is None or connection.publish(topic, payload, self.settings.command_qos, limit, is_late)

    @staticmethod
    def _queue_is_full() -> NotSentError:
        return NotSentError(f"{_MAX_UNSENT} messages are waiting for the connection already. This one was not sent.")

    def send_waiting_commands(self, room: str | None = None) -> None:
        """Sends the commands that wait for a reply and were not sent on this connection yet, under their original
        command ids: all of them, or only those of one room. Commands of a room that is not joined at the moment stay
        back (see ``_waits_for_room``)."""
        if not self.is_connected:
            return
        for request in self._pending_of(Kind.COMMAND, room):
            if request.sent_on != self._connection_id and not self._waits_for_room(request):
                self._publish(request)

    def _waits_for_room(self, request: PendingRequest) -> bool:
        """True for a command whose room is not joined on the server just now, as far as the client knows. Sending it
        would only bring back "not-joined"; it is sent once the room is back (see ``RoomCore.joined``). A command of a
        room that has closed has no room to wait for and is sent, so that its own reply can still arrive."""
        if request.kind is not Kind.COMMAND:
            return False
        room = self.rooms.get(request.room)
        return room is not None and not room.takes_commands

    def _publish(self, request: PendingRequest) -> None:
        if not self.is_connected:
            return  # it stays pending and is sent after the reconnect
        now = self.now()

        # Timers can be late, so this is checked here too. The server remembers a command id for 10 minutes only: a
        # command that is sent again long after its time was up could run twice.
        if now >= request.deadline:
            self.abandon(request)
            return
        request.last_sent_at = now
        error = self._never_sent()
        if error is None:
            self.wake(now + self.settings.retry_interval)
            # It may have to wait for the network, or for the server to take it. Its time can be up by then.
            if self._hand_over(request.topic, request.payload, request.kind, lambda: self.now() >= request.deadline):
                request.may_have_arrived = True
                request.sent_on = self._connection_id
                return
            # There may be room when it is tried again. The app's own request does not wait for that.
            if request.kind is Kind.COMMAND:
                error = self._queue_is_full()

        # Nothing was sent. When no earlier attempt can have reached the server, the outcome is known: tell the caller
        # now, instead of sending in vain until the request times out. A request that may have arrived earlier still
        # waits for its reply or its deadline.
        if error is not None and not request.may_have_arrived:
            self._finish(request, error)

    def _never_sent(self) -> NotSentError | None:
        """The error for a message this connection will never take: the server said in its CONNACK that it takes no
        message at the QoS of ``command_qos``. Publishing it all the same would only make the server close the
        connection."""
        qos = self.settings.command_qos
        if qos <= self._server_max_qos:
            return None
        return NotSentError(
            f"The server does not take messages at MQTT QoS {qos}, which command_qos asks for. This was not sent."
        )

    # Messages

    def _receive(self, connection_id: int, payload: bytes) -> None:
        if self._connection is None or connection_id != self._connection_id:
            return
        read = read_message(payload)
        if read is None:
            return
        key, message = read
        if isinstance(message, ReplyMessage):
            self._receive_reply(message)
        elif room := self.rooms.get(key):
            room.receive(message)

    def _receive_reply(self, reply: ReplyMessage) -> None:
        request = self._pending.get(reply.cmd or "")
        if request is None:
            return
        if reply.status == "error" and request.kind is Kind.COMMAND:
            # The room could not be reached: the outcome is unknown, so keep the request and let it be sent again.
            if reply.code == "unavailable":
                return

            # This gateway does not know the connection is in the room (it reconnected elsewhere): join again, then send
            # it again. If the join fails for now, the room tries again later and sends its commands once it is back.
            if reply.code == "not-joined" and (room := self.rooms.get(request.room)):
                request.sent_on = None
                room.not_joined()
                return

        self._finish(request, reply)

    # Time

    def wake(self, moment: int) -> None:
        """Makes sure the client looks at what waits at ``moment`` at the latest. The moment is rounded up to a tenth of
        a second, so that things that wait for nearly the same moment wake the computer once."""
        if self.state is ClientState.PAUSED or (self.state is ClientState.DISCONNECTED and self._starting is None):
            return
        moment = -(-moment // 100) * 100
        now = self.now()
        if self._wake_timer is not None:
            # Timers can stand still while the computer sleeps: one that is overdue says so when it fires, which may be
            # long after. This notices it as soon as the app does something.
            if now - self._wake_at > _SUSPENDED:
                self._set_wake_timer(0)
                return
            if self._wake_at <= moment:
                return

        self._wake_at = moment
        self._set_wake_timer(max(0, moment - now))

    def _set_wake_timer(self, wait: int) -> None:
        self._stop_wake_timer()
        self._wake_timer = self._after(wait, self._awake)

    def _stop_wake_timer(self) -> None:
        if self._wake_timer is not None:
            self._wake_timer.cancel()
            self._wake_timer = None

    def _awake(self) -> None:
        self._wake_timer = None
        # A timer can fire a moment early by this clock.
        now = max(self.now(), self._wake_at)
        if now - self._wake_at > _SUSPENDED:
            self.resume()
        self._tick(now)
        moment = self._next_deadline()
        if moment is not None:
            self.wake(max(moment, now + 1))

    def _expire(self, now: int) -> None:
        """Ends the requests whose time is up."""
        for request in list(self._pending.values()):
            if now >= request.deadline:
                self.abandon(request)

    def _tick(self, now: int) -> None:
        self._expire(now)
        retry = self.settings.retry_interval
        for request in list(self._pending.values()):
            if self.is_connected and now >= request.last_sent_at + retry and not self._waits_for_room(request):
                self._publish(request)

        for room in list(self.rooms.values()):
            room.tick(now)

    def _next_deadline(self) -> int | None:
        moments = [request.deadline for request in self._pending.values()]
        if self.is_connected:
            retry = self.settings.retry_interval
            moments += [r.last_sent_at + retry for r in self._pending.values() if not self._waits_for_room(r)]
        moments += [moment for room in self.rooms.values() if (moment := room.next_deadline()) is not None]
        return min(moments, default=None)

    def spread(self, delay: int) -> int:
        """A delay with up to 25% more or less, so that many clients do not all return at once."""
        return round(delay * (0.75 + self._jitter() * 0.5))

    def _handlers_caught_up(self) -> None:
        """The app has worked off enough of the handler calls that waited."""
        now = self.now()
        for room in list(self.rooms.values()):
            if room.is_skipping:
                room.tick(now)

    # Joining

    async def join(
        self, key: str, create: bool, options: Json | None, data: Json | None, prepare: Callable[[RoomCore], None]
    ) -> RoomCore:
        """Joins a room, and waits until it has its first snapshot. ``prepare`` adds the app's handlers.

        Calls for the same room share one join, made with what the first of them gave.
        """
        room = self.rooms.get(key)
        waiter: asyncio.Future[None] = self._loop.create_future()
        if room is not None:
            prepare(room)
            if self.state is ClientState.DISCONNECTED:
                raise NotConnectedError  # the app has closed the client meanwhile
            operation = self._joining.get(key)
            if operation is None:
                return room
            operation.waiters.append(waiter)
        else:
            if not self.is_connected:
                raise NotConnectedError
            room = RoomCore(self, key, join_data=data)
            prepare(room)
            if self.state is ClientState.DISCONNECTED:
                room.close(ClosedInfo(ClosedReason.REMOVED), notify=False)
                raise NotConnectedError
            operation = JoinOperation(room, [waiter])
            self.rooms[key] = room
            self._joining[key] = operation
            self._start_join(operation, create, options)

        await outcome(waiter, lambda: self._abandon_join(operation, waiter))
        return room

    def _start_join(self, operation: JoinOperation, create: bool, options: Json | None) -> None:
        room = operation.room

        # A leave of this room must not go out again from here on, whether the app asked for it or it cleans up after an
        # earlier join. The server cannot tell which join a leave belongs to, so a second copy that arrives after this
        # join would end this membership, while the room here believes it is joined. The copy already sent is ahead of
        # this join and does no harm.
        for request in self._pending_of(Kind.LEAVE, room.key):
            self.abandon(request)

        def answered(result: ReplyMessage | GrainWireError) -> None:
            if operation.is_over:
                return
            error = result.error if isinstance(result, ReplyMessage) else result
            if error is not None:
                self._finish_join(operation, error)
                return
            room.joined()

            # The reply and the snapshot can arrive in either order, and the snapshot can be lost. If it is, the room
            # asks for one with a sync (see OrderingEngine.expect_baseline); this waits for whichever arrives.
            room.when_ready(request.cmd, lambda error: self._finish_join(operation, error))

        request = self.request(
            Kind.JOIN,
            room.key,
            "sys/join",
            self.settings.request_timeout,
            answered,
            create=create,
            options=options,
            data=room.join_data,
        )

    def _finish_join(self, operation: JoinOperation, error: GrainWireError | None) -> None:
        if operation.is_over:
            return
        operation.is_over = True
        room = operation.room
        if self._joining.get(room.key) is operation:
            del self._joining[room.key]
        waiters, operation.waiters = operation.waiters, []
        if error is not None:
            if self.rooms.get(room.key) is room:
                del self.rooms[room.key]
            is_unknown = isinstance(error, OutcomeUnknownError) and not room.is_closed
            room.close(ClosedInfo(ClosedReason.REMOVED), notify=False)

            # The server may have this connection in the room all the same: the reply was lost, or no snapshot followed
            # it. Stop the room's events from coming here. A gateway that never saw the join answers "left" as well.
            if is_unknown and self.is_connected:
                self.request(Kind.LEAVE, room.key, "sys/leave", LEAVE_TIMEOUT, lambda _: None)

        for waiter in waiters:
            settle(waiter, error)

    def _abandon_join(self, operation: JoinOperation, waiter: asyncio.Future[None]) -> None:
        """One who waited for a join waits no longer. When nobody else does, the join is given up."""
        if waiter in operation.waiters:
            operation.waiters.remove(waiter)
        if not operation.waiters:
            self._finish_join(operation, OutcomeUnknownError(""))

    def forget(self, room: RoomCore) -> None:
        """The room has closed.

        Commands in flight keep waiting for their own reply: the notice that closed the room can overtake the reply to
        the very command that closed it. Only the room's housekeeping requests are abandoned, and the commands that were
        still waiting to be sent.
        """
        if self.rooms.get(room.key) is room:
            del self.rooms[room.key]
        for request in list(self._pending.values()):
            if request.room != room.key or request.kind is Kind.LEAVE:
                continue
            if request.kind is not Kind.COMMAND or not request.may_have_arrived:
                self._finish(request, RoomClosedError(room.closed_reason or ClosedReason.CLOSED))

    # What the app asks of the connection

    async def start(self) -> None:
        """Makes the first connection."""
        self._starting = self._loop.create_future()
        self._start_timer = self._after(self.settings.connect_timeout, lambda: self.close(self._timed_out()))
        self._connect()
        await outcome(self._starting, self.close)

    def pause(self) -> None:
        if self.state not in (ClientState.CONNECTED, ClientState.RECONNECTING):
            return
        self._drop_connection()
        self._stop_wake_timer()
        self._change_to(ClientState.PAUSED)

    def resume(self) -> None:
        now = self.now()
        # Before anything is sent again: the time of a request may have run out while no timer ran.
        self._expire(now)
        if self.state is ClientState.CONNECTED:
            self._check_connection()
        elif self.state is not ClientState.DISCONNECTED:
            # An attempt that has just begun goes on. An older one may be waiting for a network that is gone.
            if self._attempt is not None and now - self._attempt.started_at < _CHECK_TIMEOUT:
                return
            self._drop_connection()
            self._change_to(ClientState.RECONNECTING)
            self._connect()
            self.wake(now)

    def close(self, error: Exception | None = None) -> None:
        """Closes the connection for good.

        :param error: What the call that waits for the first connection fails with.
        """
        started = self._finish_starting()
        if self.state is ClientState.DISCONNECTED and started is None:
            return
        self._drop_connection()
        # First, so that nothing that ends here starts a new wait.
        self._change_to(ClientState.DISCONNECTED)
        self._stop_wake_timer()
        for request in list(self._pending.values()):
            # The server may have the command: "not sent" would invite the app to send it again under another id.
            if request.kind is Kind.COMMAND and request.may_have_arrived:
                self.abandon(request)
            else:
                self._finish(request, NotConnectedError())
        for room in list(self.rooms.values()):
            room.finish_ready_waiters(NotConnectedError())
        for operation in list(self._joining.values()):
            self._finish_join(operation, NotConnectedError())
        # The handlers often hold the client. What is queued for them already is still called.
        for room in (*self.rooms.values(), self.user_room):
            room.remove_handlers()
        self.state_handlers = []
        if started is not None:
            settle(started, error or NotConnectedError())

    # Making a connection

    def _connect(self) -> None:
        """Starts an attempt. Every attempt is a new connection, so nothing of the one before is sent on it."""
        self._attempt_count += 1
        number = self._attempt_count
        self._attempt = _Attempt(
            number,
            self.now(),
            self._after(self.settings.connect_timeout, lambda: self._attempt_failed(number, self._timed_out())),
            self._loop.create_task(self._establish(number)),
        )

    @staticmethod
    def _timed_out() -> ConnectError:
        return ConnectError("Timed out while connecting.")

    async def _establish(self, number: int) -> None:
        """Gets a token, opens a connection, checks that the server speaks this client's protocol, and subscribes to the
        inbox."""
        settings = self.settings
        # A task factory of the app can run a task at once, before `_connect` has noted it.
        await asyncio.sleep(0)
        try:
            # The attempt may be given up at every wait. It does not matter then how long the app takes for the token.
            password = settings.token() if settings.token else None
            if inspect.isawaitable(password):
                password = await password
            if not self._is_trying(number):
                return
            connection = self._transport(
                TransportRequest(
                    url=settings.url,
                    client_id=settings.client_id,
                    keep_alive=_KEEP_ALIVE,
                    max_packet=settings.max_incoming_message_bytes,
                    ssl_context=settings.ssl_context,
                    on_message=lambda payload: self._receive(number, payload),
                    on_closed=lambda reason_code: self._connection_ended(number, reason_code),
                )
            )
            self._connection, self._connection_id = connection, number
            accepted = await connection.open(settings.username, password)
            _check_protocol(accepted)
            await connection.subscribe(inbox_topic(settings.client_id), settings.inbox_qos)
        except Exception as error:
            self._attempt_failed(number, error)
        else:
            if self._is_trying(number):
                self._connected(accepted)

    def _is_trying(self, number: int) -> bool:
        return self._attempt is not None and self._attempt.id == number

    def _connected(self, accepted: Accepted) -> None:
        self._end_attempt()
        properties = dict(reversed(accepted.properties))  # the first of a name counts
        self.user_channel_offered = USER_CHANNEL_PROPERTY in properties
        self.player_id = properties.get(PLAYER_PROPERTY)
        self._server_max_qos = accepted.maximum_qos

        # The back-off is not started again here: this connection has not shown yet that it lasts.
        self._connected_at = self.now()
        # From the first connection that offers it, the channel is one of the rooms the client follows.
        if self.user_channel_offered:
            self.rooms[self.user_room.key] = self.user_room
        self._change_to(ClientState.CONNECTED)

        # The first connection is ready once the user channel's join is answered, so that a notice sent from then on
        # reaches it. A join the server refuses ends the wait too: the channel tries again with its back-off.
        def resumed() -> None:
            if started := self._finish_starting():
                settle(started, None)

        self._resume_rooms(resumed)

    def _finish_starting(self) -> asyncio.Future[None] | None:
        started, self._starting = self._starting, None
        if self._start_timer is not None:
            self._start_timer.cancel()
            self._start_timer = None
        return started

    def _resume_rooms(self, done: Callable[[], None]) -> None:
        """After a (re)connect: joins every room again. Each sends what has no reply yet once it is back, with the
        original command ids. When all have tried, the commands of rooms that are closed go out too, and ``done`` is
        called."""
        # Joins that were on their way when the last connection ended; the others are made anew here. That of the user
        # channel is given up when this server does not offer one.
        for request in self._pending_of(Kind.JOIN):
            if not self.user_channel_offered and request.room == self.user_room.key:
                self.abandon(request)
            else:
                self._publish(request)

        rejoining = [room for room in self.rooms.values() if room.needs_rejoin]
        left = len(rejoining) + 1

        def joined() -> None:
            nonlocal left
            left -= 1
            if left == 0:
                self.send_waiting_commands()
                done()

        for room in rejoining:
            room.rejoin(joined)
        joined()

    def _end_attempt(self) -> None:
        attempt, self._attempt = self._attempt, None
        if attempt is not None:
            attempt.timer.cancel()
            _stop(attempt.task)

    def _attempt_failed(self, number: int, error: Exception) -> None:
        if not self._is_trying(number):
            return
        if self._starting is not None:
            self.close(error)
            return

        # Whatever went wrong, the token provider's own errors included: another try, a little later.
        delay = self._reconnect_delay
        self._drop_connection()
        self._reconnect_delay = delay
        self._schedule_reconnect()

    # The end of a connection

    def _connection_ended(self, number: int, reason_code: int | None) -> None:
        """The connection ended without the client asking for it."""
        if self._connection is None or number != self._connection_id:
            return
        error = ConnectError("The connection ended while connecting.", reason_code)
        if self._starting is not None:
            self.close(error)
        elif self._attempt is not None:
            self._attempt_failed(number, error)
        else:
            self._lost_connection(start_over=reason_code == _TOKEN_EXPIRED)
            self._schedule_reconnect()

    def _lost_connection(self, start_over: bool) -> None:
        """Starts the back-off again only when the connection that just ended lasted at least ``max_reconnect_delay``,
        or when ``start_over`` says so: the server closed it because its token expired, a planned end, after which the
        client reconnects at once with a token from the provider. A connection can be made and still be of no use: the
        server may end it as soon as a room is joined again. Were the back-off started again on every connect, such a
        client would reconnect at the shortest delay for ever. An attempt that never connected changes nothing here."""
        longest = self.settings.max_reconnect_delay
        lasted = self._connected_at is not None and self.now() - self._connected_at >= longest
        delay = self.settings.reconnect_delay if start_over or lasted else self._reconnect_delay
        self._drop_connection()
        self._reconnect_delay = delay
        self._change_to(ClientState.RECONNECTING)

    def _drop_connection(self) -> None:
        """Ends the connection and whatever was going to make a new one, and starts the back-off again."""
        connection, self._connection = self._connection, None
        self._connected_at = None
        self._end_attempt()
        self._end_check()
        if self._reconnect_timer is not None:
            self._reconnect_timer.cancel()
            self._reconnect_timer = None
        self._reconnect_delay = self.settings.reconnect_delay
        if connection is not None:
            connection.close()

    def _schedule_reconnect(self) -> None:
        if self.state is not ClientState.RECONNECTING or self._reconnect_timer is not None:
            return
        wait = self.spread(self._reconnect_delay)
        self._reconnect_delay = min(self._reconnect_delay * 2, self.settings.max_reconnect_delay)

        def reconnect() -> None:
            self._reconnect_timer = None
            self._connect()

        self._reconnect_timer = self._after(wait, reconnect)

    def _change_to(self, state: ClientState) -> None:
        if state is self.state:
            return
        self.state = state
        if state is ClientState.CONNECTED:
            self.wake(self.now())
        else:
            for room in self.rooms.values():
                room.disconnected()
            # A sync says nothing about the next connection, and must not end one that is made there.
            for request in self._pending_of(Kind.SYNC):
                self._finish(request, NotConnectedError())

        for handler in self.state_handlers:
            self.handlers.add(handler, state)

    # Checking a connection

    def _check_connection(self) -> None:
        """Compares the rooms with the server, and connects anew when the server does not answer. For a connection that
        may have died unnoticed."""
        connection = self._connection
        if self._check is not None or connection is None:
            return
        for room in list(self.rooms.values()):
            room.sync()

        async def probe() -> None:
            await asyncio.sleep(0)  # see `_establish`
            try:
                await connection.probe()
            except Exception:
                self._check_over(check, answered=False)
            else:
                self._check_over(check, answered=True)

        check = _Check(
            self._after(_CHECK_TIMEOUT, lambda: self._check_over(check, answered=False)),
            self._loop.create_task(probe()),
        )
        self._check = check

    def _check_over(self, check: _Check, answered: bool) -> None:
        if self._check is not check:
            return
        self._end_check()
        if not answered:
            self._lost_connection(start_over=True)
            self._connect()

    def _end_check(self) -> None:
        check, self._check = self._check, None
        if check is not None:
            check.timer.cancel()
            _stop(check.task)


def _stop(task: asyncio.Task[None]) -> None:
    """Cancels a task, unless it is the one that is running: that one is at its end."""
    if task is not asyncio.current_task():
        task.cancel()


def _check_protocol(accepted: Accepted) -> None:
    """Nothing is sent or read in a protocol this client does not know. After a first connection the client keeps
    trying, with its back-off: while servers are being updated, the next one may speak this version. A property can come
    more than once: every value counts, whatever their order."""
    for name, version in accepted.properties:
        if name == PROTOCOL_PROPERTY and version != PROTOCOL_VERSION:
            raise ConnectError(
                f"The server speaks version {version} of the GrainWire protocol, and this client speaks version "
                f"{PROTOCOL_VERSION}."
            )
