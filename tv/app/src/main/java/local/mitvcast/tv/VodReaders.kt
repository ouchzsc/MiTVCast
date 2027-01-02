package local.mitvcast.tv

/** A 1.22 grant covers matching subscriptions until the viewer chooses a reader
 * for a particular subscription. An explicit empty override means TV direct. */
internal class VodReaders(
    private val preference: (String) -> String?,
    private val offers: (String) -> List<VodBridge.Offer>
) {
    data class Choice(val label: String, val offer: VodBridge.Offer?)

    fun preferred(key: String): String? =
        (preference(setting(key)) ?: preference(LEGACY))?.takeIf { it.isNotBlank() }

    fun trusted(key: String): VodBridge.Offer? {
        val id = preferred(key) ?: return null
        return offers(key).firstOrNull { it.deviceId.equals(id, ignoreCase = true) }
    }

    fun canSwitch(key: String) = preferred(key) != null || offers(key).isNotEmpty()

    /** Snapshot on the main thread. Workers may use only authorized, matching, capable computers. */
    fun cinema(keys: Collection<String>): Map<String, String> = keys.mapNotNull { key ->
        trusted(key)?.takeIf { it.cinema }?.let { key to it.deviceId }
    }.toMap()

    // Keep the choice tied to the actual announcement, never to a mutable list position.
    fun choices(key: String, fallback: String): List<Choice> {
        val online = offers(key).sortedWith(compareBy({ it.computer }, { it.peer }, { it.deviceId }))
        val computers = online.map { offer ->
            val label = label(offer, fallback)
            val duplicate = online.any { it !== offer && it.computer == offer.computer }
            Choice(if (duplicate) "$label · ${offer.peer}" else label, offer)
        }
        val site = online.firstOrNull { it.deviceId.equals(preferred(key), true) } ?: online.firstOrNull()
        val direct = when {
            site != null -> "${name(site, fallback)} · 电视直连"
            preferred(key) != null -> "$fallback · 电视直连"
            else -> fallback
        }
        return computers + Choice(direct, null)
    }

    companion object {
        const val LEGACY = "vodReader"
        fun setting(key: String) = "$LEGACY:$key"
        private val unsafe = Regex("""(?i)://|//|www\.|[?&][\w.-]+=""")
        private val controls = Regex("[\\p{Cc}\\p{Cf}]")
        private fun name(offer: VodBridge.Offer, fallback: String): String {
            val value = offer.name.replace(controls, " ").trim()
            if (value.isBlank() || unsafe.containsMatchIn(value)) return fallback
            return if (value.length <= 18) value else value.take(17) + "…"
        }

        fun label(offer: VodBridge.Offer, fallback: String) = "${name(offer, fallback)} · ${offer.computer}"
    }
}
