package local.mitvcast.tv

internal enum class OnlineKind(val title: String, val subtitle: String, val hint: String) {
    LIVE("电视直播", "直播频道", "添加频道列表，直接在电视上看直播"),
    VOD("在线影视", "电影 · 剧集", "添加在线片单、点播接口或视频地址")
}

/** Extra tiles are peers of the physical devices, never fake LAN connections. */
internal class PickerFocus(private val devices: LibrarySwitcher) {
    var kind: OnlineKind? = null
        private set
    val size get() = devices.itemCount + OnlineKind.entries.size
    val index get() = kind?.let { devices.itemCount + it.ordinal } ?: devices.focusedIndex

    fun move(delta: Int) {
        val target = (index + delta).coerceIn(0, size - 1)
        devices.interact()
        kind = OnlineKind.entries.getOrNull(target - devices.itemCount)
        if (kind == null) devices.move(target - devices.focusedIndex)
    }
    fun reset() { kind = null }
}
