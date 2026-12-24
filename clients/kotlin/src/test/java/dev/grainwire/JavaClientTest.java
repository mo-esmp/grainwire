package dev.grainwire;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertInstanceOf;
import static org.junit.jupiter.api.Assertions.assertNotEquals;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import dev.grainwire.support.TestHost;
import java.util.ArrayList;
import java.util.List;
import java.util.UUID;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.TimeoutException;
import java.util.function.BooleanSupplier;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import org.junit.jupiter.api.AfterEach;
import org.junit.jupiter.api.Test;

/** The client as an app written in Java uses it, against the real server (tests/GrainWire.TestHost). */
class JavaClientTest {
    private static final TestHost HOST = TestHost.INSTANCE;

    /** The app's classes. */
    static final class Add {
        final int amount;

        Add(int amount) {
            this.amount = amount;
        }
    }

    static final class Counter {
        final int value;

        Counter(int value) {
            this.value = value;
        }
    }

    /** Stands in for the JSON library of an app. */
    static final class Converter implements JsonConverter {
        @Override
        public <T> T fromJson(String json, Class<T> type) {
            if (json.equals("null")) return null;
            if (type == Integer.class) return type.cast(Integer.valueOf(json));
            Matcher value = Pattern.compile("\"value\":(\\d+)").matcher(json);
            if (type != Counter.class || !value.find()) throw new IllegalArgumentException(type + " cannot be read from " + json);
            return type.cast(new Counter(Integer.parseInt(value.group(1))));
        }

        @Override
        public String toJson(Object value) {
            return "{\"amount\":" + ((Add) value).amount + "}";
        }
    }

    private final ExecutorService app = Executors.newSingleThreadExecutor();
    private final List<GrainWireAsyncClient> opened = new ArrayList<>();
    private final String id = UUID.randomUUID().toString();

    @AfterEach
    void close() {
        opened.forEach(GrainWireAsyncClient::close);
        app.shutdown();
    }

    private GrainWireAsyncClient.Builder builder(String player) {
        return GrainWireAsyncClient.builder(HOST.getUrl())
            .username(player)
            .handlerExecutor(app)
            .converter(new Converter())
            .reconnectDelayMillis(100);
    }

    private GrainWireAsyncClient open(String player) throws Exception {
        GrainWireAsyncClient client = get(builder(player).connect());
        opened.add(client);
        return client;
    }

    private static <T> T get(CompletableFuture<T> future) throws Exception {
        return future.get(15, TimeUnit.SECONDS);
    }

    private static <E extends Throwable> E failure(Class<E> type, CompletableFuture<?> future) {
        ExecutionException error = assertThrows(ExecutionException.class, () -> get(future));
        return assertInstanceOf(type, error.getCause());
    }

    private static void until(String what, BooleanSupplier condition) throws Exception {
        long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(10);
        while (!condition.getAsBoolean()) {
            if (System.nanoTime() > deadline) throw new TimeoutException("Timed out waiting for: " + what);
            Thread.sleep(20);
        }
    }

    @Test
    void joins_sends_commands_and_receives_events_with_the_apps_own_classes() throws Exception {
        GrainWireAsyncClient alice = open("alice");
        GrainWireAsyncClient bob = open("bob");
        assertEquals("alice", alice.getPlayerId());
        AsyncRoom aliceRoom = get(alice.join("counter", id, new JoinRequest().create(true).optionsJson("{\"start\":10}")));
        List<String> seen = new CopyOnWriteArrayList<>();
        JoinRequest listening = new JoinRequest()
            .dataJson("{\"role\":\"spectator\"}")
            .listeners(room -> {
                room.onSnapshot(Counter.class, (view, info) -> seen.add("S" + view.value + " " + info.getMembers().size()));
                room.on("changed", Counter.class, (data, meta) -> seen.add("E" + data.value + "#" + meta.getSeq()));
            });
        AsyncRoom bobRoom = get(bob.join("counter", id, listening));
        assertEquals("spectator", bobRoom.getYou().getRole());
        assertEquals(10, bobRoom.view(Counter.class).value);
        assertTrue(bobRoom.viewJson().contains("\"viewer\":\"bob\""), bobRoom.viewJson());

        assertEquals(15, get(aliceRoom.request("add", new Add(5), Integer.class)));
        assertNull(get(aliceRoom.request("add", new Add(1))));
        get(aliceRoom.send("add", new Add(1)));
        until("bob receives the events", () -> seen.size() == 4);
        assertEquals(List.of("S10 2", "E15#1", "E16#2", "E17#3"), seen);

        // The same room each time.
        assertEquals(bobRoom, get(bob.join("counter", id)));
        assertNotEquals(bobRoom, aliceRoom);
        get(bobRoom.leave());
        assertEquals(ClosedReason.LEFT, bobRoom.getClosedReason());
    }

    @Test
    void works_with_JSON_text_when_the_app_sets_no_converter() throws Exception {
        try (GrainWireAsyncClient client = get(GrainWireAsyncClient.connect(HOST.getUrl()))) {
            AsyncRoom room = get(client.join("counter", id, new JoinRequest().create(true)));
            List<String> seen = new CopyOnWriteArrayList<>();
            Registration listener = room.onJson("changed", (json, meta) -> seen.add(json));
            room.onAny((name, json, meta) -> seen.add(name + " " + json));
            assertEquals("3", get(room.requestJson("add", "{\"amount\":3}")));
            until("both listeners are called", () -> seen.size() == 2);
            assertEquals("changed " + seen.get(0), seen.get(1));
            listener.close();
            assertEquals("4", get(room.requestJson("add", "{\"amount\":1}", 5_000)));
            until("the other listener is called", () -> seen.size() == 3);

            failure(IllegalArgumentException.class, room.requestJson("add", "not JSON"));
            assertTrue(failure(IllegalStateException.class, room.request("add", new Add(1))).getMessage().contains("converter"));
            assertThrows(IllegalStateException.class, () -> room.on("changed", Counter.class, (data, meta) -> {}));
        }
    }

    @Test
    void a_command_whose_result_could_not_be_read_without_a_converter_is_not_sent() throws Exception {
        try (GrainWireAsyncClient client = get(GrainWireAsyncClient.connect(HOST.getUrl()))) {
            AsyncRoom room = get(client.join("counter", id, new JoinRequest().create(true)));
            for (CompletableFuture<?> adding : List.of(
                room.request("add", null, Integer.class),
                room.request("add", null, Integer.class, 5_000))) {
                assertTrue(failure(IllegalStateException.class, adding).getMessage().contains("converter"));
            }

            // Commands arrive in the order in which they are sent: the first event is that of this one.
            List<String> events = new CopyOnWriteArrayList<>();
            room.onAny((name, json, meta) -> events.add(name + "#" + meta.getSeq()));
            get(room.requestJson("add", "{\"amount\":3}"));
            until("the event", () -> !events.isEmpty());
            assertEquals(List.of("changed#1"), events);
        }
    }

    @Test
    void an_executor_that_runs_at_once_what_it_is_given_does_not_hold_up_the_client() throws Exception {
        CountDownLatch released = new CountDownLatch(1);
        CountDownLatch called = new CountDownLatch(1);
        try (GrainWireAsyncClient client = get(builder("alice").handlerExecutor(Runnable::run).connect())) {
            AsyncRoom room = get(client.join("counter", id, new JoinRequest().create(true)));
            room.onJson("changed", (json, meta) -> {
                called.countDown();
                await(released);
            });

            // A listener blocks, and the client goes on: replies arrive.
            assertEquals(1, get(room.request("add", new Add(1), Integer.class)));
            assertTrue(called.await(10, TimeUnit.SECONDS), "the listener is called");
            assertEquals(2, get(room.request("add", new Add(1), Integer.class)));

            // What an app hangs on a future blocks, and the client still goes on: the room follows its events.
            CompletableFuture<Void> hanging = room.request("add", new Add(1), Integer.class).thenAccept(value -> await(released));
            AsyncRoom same = get(open("alice").join("counter", id));
            assertEquals(4, get(same.request("add", new Add(1), Integer.class)));
            client.pause();
            until("the client is paused", () -> client.getState() == ClientState.PAUSED);
            assertFalse(hanging.isDone());
        } finally {
            released.countDown();
        }
    }

    private static void await(CountDownLatch latch) {
        try {
            assertTrue(latch.await(15, TimeUnit.SECONDS));
        } catch (InterruptedException error) {
            throw new AssertionError(error);
        }
    }

    @Test
    void futures_fail_with_the_clients_own_exceptions_and_the_client_goes_on() throws Exception {
        GrainWireAsyncClient client = open("alice");
        assertEquals("room-not-found", failure(RoomException.class, client.join("counter", id)).getCode());
        AsyncRoom room = get(client.join("counter", id, new JoinRequest().create(true)));
        assertEquals("nope", failure(RejectedException.class, room.request("add-then-reject", new Add(1))).getReason());
        assertEquals(1, get(room.request("add", new Add(1), Integer.class, 5_000)));

        assertEquals(0x85, failure(ConnectException.class, builder("x").clientId("short").connect()).getReasonCode());
        IllegalStateException signedOut = new IllegalStateException("signed out");
        CompletableFuture<GrainWireAsyncClient> refused = builder("x").token(() -> { throw signedOut; }).connect();
        assertEquals("signed out", failure(IllegalStateException.class, refused).getMessage());
    }

    @Test
    void listeners_and_futures_run_on_the_executor_the_app_chose() throws Exception {
        GrainWireAsyncClient client = open("alice");
        List<Thread> threads = new CopyOnWriteArrayList<>();
        client.join("counter", id, new JoinRequest().create(true))
            .thenCompose(room -> {
                threads.add(Thread.currentThread());
                room.onJson("changed", (json, meta) -> threads.add(Thread.currentThread()));
                return room.request("add", new Add(1), Integer.class);
            })
            .thenAccept(value -> threads.add(Thread.currentThread()));
        until("all three are called", () -> threads.size() == 3);
        Thread thread = CompletableFuture.supplyAsync(Thread::currentThread, app).get();
        assertEquals(List.of(thread, thread, thread), threads);
    }

    @Test
    void reads_history_and_notices_and_comes_back_after_a_pause() throws Exception {
        String player = "user-" + id;
        assertEquals("Kept", HOST.notify(player, "g1", true, 0));
        List<String> notices = new CopyOnWriteArrayList<>();
        List<ClientState> states = new CopyOnWriteArrayList<>();
        GrainWireAsyncClient client = get(builder(player)
            .onUserChannel(user -> user.onJson("invite", (json, meta) -> notices.add(json + meta.getReplayed())))
            .connect());
        opened.add(client);
        client.onStateChange(states::add);
        until("the kept notice", () -> notices.size() == 1);
        assertTrue(notices.get(0).contains("\"game\":\"g1\"") && notices.get(0).endsWith("true"), notices.get(0));
        assertTrue(get(client.getUser().history()).getEvents().isEmpty());

        AsyncRoom room = get(client.join("counter", id, new JoinRequest().create(true)));
        get(room.requestJson("say", "{\"text\":\"hello\"}"));
        HistoryPage page = get(room.history(10, 2L));
        assertEquals("said", page.getEvents().get(0).getName());
        assertTrue(page.getEvents().get(0).getData().toString().contains("\"text\":\"hello\""));
        assertFalse(page.getMore());

        client.pause();
        until("the client is paused", () -> client.getState() == ClientState.PAUSED);
        failure(NotConnectedException.class, room.request("add", new Add(1)));
        client.resume();
        until("the client is back", () -> client.getState() == ClientState.CONNECTED);
        assertEquals(1, get(room.request("add", new Add(1), Integer.class)));
        assertEquals(List.of(ClientState.PAUSED, ClientState.RECONNECTING, ClientState.CONNECTED), states);
    }
}
