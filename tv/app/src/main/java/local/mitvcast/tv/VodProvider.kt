package local.mitvcast.tv

import okhttp3.HttpUrl

/** Alternative public catalogue hosts for existing subscriptions only.
 * The saved URL still identifies the source for bookmarks and playback history. */
internal enum class VodProvider(val label: String, private val legacy: String, private val primary: String) {
    LIANGZI("量子影视", "cj.lziapi.com", "lzzyapi.com"),
    BAOFENG("暴风影视", "app.bfzyapi.com", "apibfzy.com");

    companion object {
        fun forHost(host: String) = entries.firstOrNull { host == it.legacy || host == it.primary }

        // Only forward the public MacCMS operations emitted by the TV. A signed
        // URL, extra field or ambiguous parameter must stay on its original host.
        fun primaryFor(url: HttpUrl): HttpUrl? {
            val provider = forHost(url.host) ?: return null
            if (url.host != provider.legacy || !url.isHttps || url.port != 443 || url.fragment != null ||
                url.username.isNotEmpty() || url.password.isNotEmpty() ||
                url.encodedPath.removeSuffix("/") != "/api.php/provide/vod" ||
                url.querySize != url.queryParameterNames.size || url.encodedQuery?.contains(';') == true) return null
            if (url.queryParameter("ac") !in listOf("list", "detail")) return null
            for (key in url.queryParameterNames) {
                val value = url.queryParameter(key) ?: return null
                when (key) {
                    "ac" -> Unit
                    "pg", "t", "year" -> if (value.isEmpty() || !value.all { it in '0'..'9' }) return null
                    "ids" -> if (!vodID.matches(value)) return null
                    "area", "wd" -> if (value.isBlank() || value.any { it.isISOControl() }) return null
                    else -> return null
                }
            }
            return url.newBuilder().host(provider.primary).encodedPath("/api.php/provide/vod/").build()
        }
    }
}
