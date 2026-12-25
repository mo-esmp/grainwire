"""The user channel, against a gateway the test scripts."""

import asyncio

from scripted_gateway import JOINED, UNAVAILABLE, Json, Published, ScriptedGateway

from grainwire import ClientState, ConnectError, EventMeta, GrainWireClient, NotConnectedError, UserChannel

CHANNEL = "$user/me"


def channel_snapshot(
    *,
    ri: str = "i1",
    se: str = "e1",
    h: int = 0,
    after: int | None = None,
    missed: list[tuple[int, str]] | None = None,
    gap: bool = False,
) -> Json:
    message: Json = {"t": "$snapshot", "room": CHANNEL, "ri": ri, "se": se, "at": 0, "h": h, "d": None}
    message |= {"members": [], "you": {"player": "alice", "status": "online"}}
    if after is not None:
        message["after"] = after
    if missed is not None:
        message["missed"] = [{"t": "invite", "h": h, "d": {"game": game}} for h, game in missed]
    if gap:
        message["gap"] = True
    return message


def invite(seq: int, game: str, *, h: int, ri: str = "i1", se: str = "e1") -> Json:
    return {"t": "invite", "room": CHANNEL, "ri": ri, "se": se, "seq": seq, "h": h, "d": {"game": game}}


def watch(user: UserChannel) -> list[str]:
    """Records what the channel shows the app: "g1#2" is a notice with sequence number 2, "g1r" a replayed one, "S!" a
    snapshot that tells of a gap."""
    seen: list[str] = []

    def on_invite(data: Json, meta: EventMeta) -> None:
        seen.append(f"{data['game']}r" if meta.replayed else f"{data['game']}#{meta.seq}")

    user.on_snapshot(lambda info: seen.append("S!" if info.history_gap else "S"))
    user.on("invite", on_invite)
    return seen


async def answer_join(gateway: ScriptedGateway, count: int, first: Json | None = None) -> Published:
    """Waits for join number ``count`` of the channel and answers it with a snapshot and a reply."""
    join = await gateway.until_sent("me/sys/join", count)
    await gateway.deliver(first or channel_snapshot())
    await gateway.reply(join, JOINED)
    return join


async def offered(gateway: ScriptedGateway) -> tuple[GrainWireClient, UserChannel]:
    """A client whose gateway offers the channel, with its first join answered."""
    connecting = await gateway.connecting()
    await gateway.connection.accept(user_channel=True)
    await answer_join(gateway, 1)
    client = connecting.result()
    assert client.user is not None
    return client, client.user


async def test_the_channel_is_not_there_when_the_gateway_offers_none(gateway: ScriptedGateway) -> None:
    given: list[UserChannel] = []
    connecting = await gateway.connecting(on_user_channel=given.append)
    await gateway.connection.accept()
    assert len(given) == 1
    assert connecting.result().user is None
    await gateway.wait(500)
    assert gateway.published == []


async def test_C38_a_page_of_its_history_fails_at_once_when_the_gateway_offers_none(gateway: ScriptedGateway) -> None:
    given: list[UserChannel] = []
    await gateway.connecting(on_user_channel=given.append)
    await gateway.connection.accept()
    [user] = given
    pages = [await gateway.start(user.history()), await gateway.start(user.history(before=5))]
    assert [type(page.exception()) for page in pages] == [NotConnectedError] * 2
    assert gateway.published == []


async def test_C38_a_page_fails_at_once_too_when_a_later_gateway_offers_none(gateway: ScriptedGateway) -> None:
    _, user = await offered(gateway)
    await gateway.reconnected()
    refused = await gateway.start(user.history())
    assert isinstance(refused.exception(), NotConnectedError)
    assert gateway.sent("sys/history") == []

    # From one that does it gets its page.
    await gateway.reconnected(user_channel=True)
    await answer_join(gateway, 2)
    page = await gateway.start(user.history())
    await gateway.reply(await gateway.until_sent("sys/history", 1), {"status": "ok", "code": "history", "ri": "i1"})
    assert page.result().events == ()


async def test_the_channel_is_joined_as_part_of_connecting_and_early_handlers_get_what_was_kept(
    gateway: ScriptedGateway,
) -> None:
    given: list[UserChannel] = []
    seen: list[list[str]] = []

    def follow(user: UserChannel) -> None:
        given.append(user)
        seen.append(watch(user))

    connecting = await gateway.connecting(on_user_channel=follow)
    await gateway.connection.accept(user_channel=True)

    # A new client names the start of the channel's history: every notice it still keeps.
    join = await gateway.until_sent("me/sys/join", 1)
    assert join.body == {"cmd": join.cmd, "create": False, "h": 0}
    await gateway.wait(1000)
    assert not connecting.done()

    # Two invites were kept while the user had nothing open: they come with the snapshot, before anything live.
    await gateway.deliver(channel_snapshot(h=2, after=0, missed=[(1, "g1"), (2, "g2")]))
    await gateway.reply(join, JOINED)
    assert connecting.result().user is given[0]
    await gateway.deliver(invite(1, "g3", h=3))
    assert seen == [["g1r", "g2r", "S", "g3#1"]]
    assert len(gateway.sent("me/sys/join")) == 1


async def test_a_refused_join_does_not_hold_up_connecting_and_is_tried_again(gateway: ScriptedGateway) -> None:
    connecting = await gateway.connecting()
    await gateway.connection.accept(user_channel=True)
    await gateway.reply(await gateway.until_sent("me/sys/join", 1), UNAVAILABLE)
    assert connecting.result().state is ClientState.CONNECTED
    await answer_join(gateway, 2)


async def test_connecting_fails_when_the_join_gets_no_answer_in_time(gateway: ScriptedGateway) -> None:
    connecting = await gateway.connecting(connect_timeout=2000)
    await gateway.connection.accept(user_channel=True)
    await gateway.until_sent("me/sys/join", 1)
    await gateway.wait(2000)
    assert isinstance(connecting.exception(), ConnectError)
    assert gateway.connection.closed_by_client


async def test_connecting_fails_when_the_connection_ends_before_the_join_is_answered(gateway: ScriptedGateway) -> None:
    connecting = await gateway.connecting()
    await gateway.connection.accept(user_channel=True)
    await gateway.connection.end(0x8B)
    assert isinstance(error := connecting.exception(), ConnectError)
    assert error.reason_code == 0x8B


async def test_the_channel_is_joined_again_with_its_place_after_a_reconnect(gateway: ScriptedGateway) -> None:
    _, user = await offered(gateway)
    seen = watch(user)
    await gateway.deliver(invite(1, "g1", h=1))
    await gateway.reconnected(user_channel=True)
    assert seen == ["S", "g1#1"]
    rejoin = await answer_join(gateway, 2, channel_snapshot(h=1))
    assert rejoin.body == {"cmd": rejoin.cmd, "create": False, "ri": "i1", "h": 1}


async def test_the_channel_names_the_start_of_its_history_when_it_has_seen_no_kept_notice(
    gateway: ScriptedGateway,
) -> None:
    await offered(gateway)
    await gateway.reconnected(user_channel=True)
    rejoin = await answer_join(gateway, 2)
    assert rejoin.body == {"cmd": rejoin.cmd, "create": False, "ri": "i1", "h": 0}


async def test_the_channel_is_joined_again_from_the_start_when_it_is_taken_away(gateway: ScriptedGateway) -> None:
    _, user = await offered(gateway)
    seen = watch(user)
    # The channel is lost (with its silo, say). Its place was in the channel that is gone.
    await gateway.deliver(
        invite(1, "g1", h=1), {"t": "$closed", "room": CHANNEL, "ri": "i1", "d": {"reason": "removed"}}
    )
    rejoin = await answer_join(gateway, 2, channel_snapshot(ri="i2", se="e2", h=1, after=0, missed=[(1, "g2")]))
    assert rejoin.body == {"cmd": rejoin.cmd, "create": False, "h": 0}
    await gateway.deliver(invite(1, "g3", ri="i2", se="e2", h=2))
    assert seen == ["S", "g1#1", "g2r", "S", "g3#1"]


async def test_the_channel_pages_its_history_from_where_its_first_snapshot_starts_however_early_the_app_asks(
    gateway: ScriptedGateway,
) -> None:
    # The join's reply comes first; the snapshot is late.
    connecting = await gateway.connecting()
    await gateway.connection.accept(user_channel=True)
    await gateway.reply(await gateway.until_sent("me/sys/join", 1), JOINED)
    user = connecting.result().user
    assert user is not None
    pages = [await gateway.start(user.history(limit=1)) for _ in range(2)]
    await gateway.wait(200)
    assert gateway.sent("sys/history") == []

    # Three invites are kept; the catch-up carries the newest alone.
    await gateway.deliver(channel_snapshot(h=3, after=0, missed=[(3, "g3")], gap=True))
    for index, page in enumerate(pages):
        request = await gateway.until_sent("sys/history", index + 1)
        assert request.body == {"cmd": request.cmd, "ri": "i1", "before": 3 - index, "limit": 1}
        answer: Json = {"status": "ok", "code": "history", "ri": "i1", "events": [{"t": "invite", "h": 2 - index}]}
        await gateway.reply(request, answer | ({"next": 2} if index == 0 else {}))
        assert [event.position for event in page.result().events] == [2 - index]


async def test_C40_a_join_that_was_under_way_is_not_sent_to_a_gateway_that_offers_no_channel(
    gateway: ScriptedGateway,
) -> None:
    client, user = await offered(gateway)
    seen = watch(user)
    await gateway.deliver(invite(1, "g1", h=1))
    # The connection ends while the channel is being joined again.
    await gateway.reconnected(user_channel=True)
    assert len(gateway.sent("me/sys/join")) == 2
    await gateway.reconnected()
    await gateway.wait(20_000)
    assert client.user is None
    assert len(gateway.sent("me/sys/join")) == 2

    # The next gateway offers it: the channel catches up from its place.
    await gateway.reconnected(user_channel=True)
    rejoin = await answer_join(gateway, 3, channel_snapshot(se="e2", h=2, after=1, missed=[(2, "g2")]))
    assert rejoin.body == {"cmd": rejoin.cmd, "create": False, "ri": "i1", "h": 1}
    assert seen == ["S", "g1#1", "g2r", "S"]


async def test_the_channel_follows_the_offer_of_the_current_connection_and_keeps_its_handlers(
    gateway: ScriptedGateway,
) -> None:
    client, user = await offered(gateway)
    seen = watch(user)
    await gateway.deliver(invite(1, "g1", h=1))
    await gateway.reconnected()
    assert client.user is None
    await gateway.wait(5000)
    assert len(gateway.sent("me/sys/join")) == 1

    # The next gateway offers it: the same channel is back, joined with its place, and its handlers get what follows.
    await gateway.reconnected(user_channel=True)
    assert client.user is user
    rejoin = await answer_join(gateway, 2, channel_snapshot(se="e2", h=2, after=1, missed=[(2, "g2")]))
    assert rejoin.body == {"cmd": rejoin.cmd, "create": False, "ri": "i1", "h": 1}
    assert seen == ["S", "g1#1", "g2r", "S"]


async def test_a_page_that_is_given_up_while_it_waits_for_the_first_snapshot_leaves_nothing_behind(
    gateway: ScriptedGateway,
) -> None:
    connecting = await gateway.connecting()
    await gateway.connection.accept(user_channel=True)
    await gateway.reply(await gateway.until_sent("me/sys/join", 1), JOINED)
    user = connecting.result().user
    assert user is not None
    given_up, waiting = await gateway.start(user.history()), await gateway.start(user.history())
    given_up.cancel()
    await gateway.settle()
    assert given_up.cancelled()
    assert len(user._core._ready_waiters) == 1

    await gateway.deliver(channel_snapshot())
    page = await gateway.until_sent("sys/history", 1)
    await gateway.reply(page, {"status": "ok", "code": "history", "ri": "i1"})
    assert not waiting.result().events
    assert len(gateway.sent("sys/history")) == 1


async def test_a_page_that_waits_for_the_first_snapshot_ends_with_the_client(gateway: ScriptedGateway) -> None:
    connecting = await gateway.connecting()
    await gateway.connection.accept(user_channel=True)
    await gateway.reply(await gateway.until_sent("me/sys/join", 1), JOINED)
    client = connecting.result()
    assert client.user is not None
    page: asyncio.Task[object] = await gateway.start(client.user.history())
    client.close()
    await gateway.settle()
    assert isinstance(page.exception(), NotConnectedError)
