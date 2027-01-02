package local.mitvcast.tv

import com.google.gson.JsonObject
import okhttp3.HttpUrl.Companion.toHttpUrl
import okio.ByteString.Companion.encodeUtf8

/** The reader selection belongs to this screen instance. The bridge verifies
 * that the chosen computer still offers the exact subscription before sending.
 * Never serialize the subscription URL, its credentials or a poster URL. */
internal class VodTransport(
    val http: OnlineHttp,
    private val bridge: VodBridge,
    private val reader: (String) -> String?
) {
    fun remote(source: String): Boolean = reader(source) != null

    fun fetch(source: String, address: String): String {
        val device = reader(source) ?: return http.fetchCatalog(address)
        val url = address.toHttpUrl()
        val query = JsonObject()
        for (field in fields) url.queryParameter(field)?.let { query.addProperty(field, it) }
        val body = bridge.cinema(source, device, query.toString())
        return body.decodeToString(throwOnInvalidSequence = true)
    }

    // Preserve the exact UTF-8 value the reader returned, even if HttpUrl
    // canonicalizes a port or escape. A remote key can never become a direct URL.
    fun posterKey(source: String, raw: String, validated: String): String? {
        if (!remote(source)) return validated
        if (!validated.startsWith("https://") || !raw.startsWith("https://", true)) return null
        return "cinema:$source:" + raw.encodeUtf8().sha256().hex()
    }

    fun poster(key: String): ByteArray {
        if (!key.startsWith("cinema:")) return http.poster(key)
        val source = key.substringAfter(':').substringBefore(':')
        val device = requireNotNull(reader(source))
        val query = JsonObject().apply { addProperty("poster", key.substringAfterLast(':')) }
        return bridge.cinema(source, device, query.toString())
    }

    companion object {
        private val fields = listOf("ac", "pg", "t", "year", "area", "wd", "ids")
    }
}
