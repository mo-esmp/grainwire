package dev.grainwire.internal

import java.security.SecureRandom

private const val MAX_NAME = 128
private val random = SecureRandom()

/**
 * Room types and ids, and the names of commands, follow the same rule as in the other clients; the server would refuse
 * anything else.
 */
internal fun requireName(value: String, name: String) {
    require(value.length in 1..MAX_NAME && value.all { it in 'A'..'Z' || it in 'a'..'z' || it in '0'..'9' || it in "_.~-" }) {
        "$name must be 1 to $MAX_NAME characters of A-Z, a-z, 0-9, '_', '.', '~' or '-', not '$value'"
    }
}

/** 32 random hexadecimal digits. */
internal fun newId(): String {
    val bytes = ByteArray(16).also(random::nextBytes)
    return buildString(32) {
        for (byte in bytes) {
            append(Character.forDigit(byte.toInt() shr 4 and 0xf, 16))
            append(Character.forDigit(byte.toInt() and 0xf, 16))
        }
    }
}
