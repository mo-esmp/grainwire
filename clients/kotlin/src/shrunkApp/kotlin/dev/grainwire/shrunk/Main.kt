package dev.grainwire.shrunk

import dev.grainwire.ClientState
import dev.grainwire.GrainWireClient
import dev.grainwire.RejectedException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.Serializable
import java.util.UUID
import kotlin.system.exitProcess
import kotlin.time.Duration.Companion.seconds

@Serializable
data class Add(val amount: Int)

@Serializable
data class Counter(val value: Int)

/**
 * An app that uses the client the way apps do. The build shrinks it with R8, and ShrunkAppTest runs what is left against the
 * real server: a part of a library that is found by its name at run time, and that the shrinker removed or renamed, fails
 * here.
 */
fun main(args: Array<String>) {
    runBlocking {
        withTimeout(30.seconds) {
            val moved = CompletableDeferred<Counter>()
            val back = CompletableDeferred<Unit>()
            val client = GrainWireClient.connect(args.single()) {
                username = "alice"
                token { "expires-in-ms:60000" }
            }
            val room = client.join("counter", UUID.randomUUID().toString(), create = true)
            room.on<Counter>("changed") { counter, _ -> moved.complete(counter) }
            check(room.request<Add, Int>("add", Add(2)) == 2)
            check(moved.await() == Counter(2))
            check(room.view<Counter>() == Counter(0))
            val refusal = runCatching { room.request<Add, Unit>("add-then-reject", Add(1)) }.exceptionOrNull()
            check(refusal is RejectedException && refusal.reason == "nope") { "$refusal" }

            client.onStateChange { if (it == ClientState.CONNECTED) back.complete(Unit) }
            client.pause()
            client.resume()
            back.await()
            check(room.request<Add, Int>("add", Add(1)) == 3)
            client.close()
        }
    }
    println("The shrunk app works.")
    exitProcess(0)
}
