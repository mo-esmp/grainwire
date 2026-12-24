package dev.grainwire

/**
 * Converts between an app's classes and JSON for [GrainWireAsyncClient], with the library the app uses for that. With Gson:
 *
 * ```java
 * class GsonConverter implements JsonConverter {
 *     private final Gson gson = new Gson();
 *     public <T> T fromJson(String json, Class<T> type) { return gson.fromJson(json, type); }
 *     public String toJson(Object value) { return gson.toJson(value); }
 * }
 * ```
 *
 * It is called from more than one thread at a time.
 */
public interface JsonConverter {
    /** Reads a value of a class from JSON text. The text is `null` when there is no value. */
    public fun <T : Any> fromJson(json: String, type: Class<T>): T?

    /** Writes a value as JSON text. */
    public fun toJson(value: Any): String
}
