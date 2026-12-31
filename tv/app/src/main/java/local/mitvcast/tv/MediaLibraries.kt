package local.mitvcast.tv

import android.content.Context
import android.graphics.Bitmap
import android.view.KeyEvent
import android.view.View
import android.widget.FrameLayout
import org.json.JSONObject

/** Each connected source owns its own breadcrumbs, page, focus, timeout and temporary file IDs. */
internal class MediaLibraries(
    context: Context,
    private val browse: (LibrarySource, String, Int) -> Unit,
    private val select: (LibrarySource, String, String?) -> Unit,
    private val openTorrent: (LibrarySource, String, String) -> Unit,
    requestImage: (LibrarySource, String, String) -> Unit
) : FrameLayout(context) {
    private val prefs = context.getSharedPreferences("libraries", Context.MODE_PRIVATE)
    private val devices = LibrarySwitcher(prefs.getString("preferred", null))
    private val pages = mutableMapOf<LibrarySource, LibraryView>()
    private val thumbnails = LibraryThumbnails(requestImage) { pages[it]?.invalidate() }
    private var grid = prefs.getBoolean("grid", true)
    private val picker = DevicePicker(context, devices) { pages[it]?.status.orEmpty() }
    private val current get() = pages[devices.active]
    val connected get() = devices.count > 0
    val opened get() = devices.opened

    init {
        addView(picker, LayoutParams(-1, -1))
    }

    private fun remove(source: LibrarySource) {
        val page = pages.remove(source) ?: return
        thumbnails.clear(source)
        page.dispose()
        removeView(page)
    }

    fun display(browsing: Boolean) {
        val next = if (browsing) View.VISIBLE else View.INVISIBLE
        if (visibility == next) return
        visibility = next
        refreshImages()
    }

    private fun refreshImages() {
        val active = devices.active.takeIf { visibility == View.VISIBLE }
        thumbnails.show(active, pages[active]?.imageIds().orEmpty())
    }

    private fun changeLayout() {
        grid = !grid
        prefs.edit().putBoolean("grid", grid).apply()
        for (page in pages.values) page.grid = grid
    }

    fun reset() {
        for (source in devices.sources) {
            remove(source)
            devices.disconnect(source)
        }
        render()
    }

    fun receive(source: LibrarySource, message: JSONObject) {
        when (message.getString("op")) {
            "library" -> {
                devices.connect(source)?.let(::remove)
                val page = LibraryView(context, source, grid, thumbnails, ::changeLayout,
                    { id, offset -> browse(source, id, offset) },
                    { id -> select(source, id, devices.newSelection(source)) },
                    { devices.cancelSelection(source) },
                    { id, name -> openTorrent(source, id, name) },
                    { devices.devices(); render() },
                    {
                        if (devices.active == null) picker.invalidate()
                        else if (devices.active === source) refreshImages()
                    })
                pages[source] = page
                addView(page, LayoutParams(-1, -1))
                render()
                // Fetch the root even for a background source. This acknowledges the
                // connection to older desktops and makes the first switch immediate.
                page.start()
            }
            "thumbnail" -> thumbnails.receive(source, message)
            "offline" -> {
                remove(source)
                devices.disconnect(source)
                render()
            }
            else -> pages[source]?.receive(message)
        }
    }

    private fun render() {
        for ((source, page) in pages) {
            page.multiple = devices.count > 1
            page.visibility = if (devices.active === source) View.VISIBLE else View.GONE
        }
        picker.visibility = if (devices.active == null && opened) View.VISIBLE else View.GONE
        picker.refresh()
        refreshImages()
    }

    fun acceptSelection(peer: String, requestId: String) = devices.acceptSelection(peer, requestId)

    fun needsFrame(key: ThumbnailQueue.Key) = pages.containsKey(key.source) &&
        thumbnails.image(key.source, key.id) == null

    fun rememberFrame(key: ThumbnailQueue.Key, frame: Bitmap) {
        if (needsFrame(key)) thumbnails.rememberFrame(key, frame)
    }

    fun cancelPlaybackRequest() = current?.cancelPlaybackRequest()

    fun back(): Boolean {
        if (!opened) return false
        devices.interact()
        if (current?.back() != true) {
            devices.back()
            render()
        }
        return true
    }

    fun keyDown(key: Int, first: Boolean): Boolean {
        if (!connected || key == KeyEvent.KEYCODE_BACK) return false
        val confirm = key == KeyEvent.KEYCODE_DPAD_CENTER || key == KeyEvent.KEYCODE_ENTER ||
            key == KeyEvent.KEYCODE_NUMPAD_ENTER || key == KeyEvent.KEYCODE_MEDIA_PLAY
        if (!opened) {
            if (!confirm) return false
            if (first) { devices.open(); render() }
            return true
        }
        current?.let {
            if (!it.keyDown(key, first)) return false
            devices.interact()
            return true
        }
        when {
            confirm -> if (first) {
                devices.choose()
                devices.active?.let { prefs.edit().putString("preferred", it.key).apply() }
            }
            key == KeyEvent.KEYCODE_DPAD_UP || key == KeyEvent.KEYCODE_DPAD_LEFT -> devices.move(-1)
            key == KeyEvent.KEYCODE_DPAD_DOWN || key == KeyEvent.KEYCODE_DPAD_RIGHT -> devices.move(1)
            key == KeyEvent.KEYCODE_PAGE_UP -> devices.move(-DevicePicker.PAGE)
            key == KeyEvent.KEYCODE_PAGE_DOWN -> devices.move(DevicePicker.PAGE)
            else -> return false
        }
        render()
        return true
    }
}
