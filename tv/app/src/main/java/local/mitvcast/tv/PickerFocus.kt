package local.mitvcast.tv

internal enum class OnlineKind(val title: String, val subtitle: String, val hint: String) {
    LIVE("电视直播", "CCTV · NBA", "看央视直播、NBA 转播或自己的频道列表"),
    VOD("在线影视", "电影 · 剧集", "添加在线片单、点播接口或视频地址")
}

/** An implicit first tile yields to discovery. An explicit choice survives reconnects. */
internal class PickerFocus(private val devices: LibrarySwitcher) {
    private var selected: OnlineKind? = null
    val kind get() = selected ?: OnlineKind.LIVE.takeIf { devices.count == 0 }
    val size get() = devices.count + OnlineKind.entries.size
    val index get() = kind?.let { devices.count + it.ordinal } ?: devices.focusedIndex

    fun move(delta: Int) {
        val target = (index + delta).coerceIn(0, size - 1)
        devices.interact()
        selected = OnlineKind.entries.getOrNull(target - devices.count)
        if (selected == null) devices.move(target - devices.focusedIndex)
    }

    fun confirm(): OnlineKind? {
        devices.interact()
        selected = kind
        return selected
    }
}
