package local.mitvcast.tv

import android.content.Context
import android.graphics.Color
import android.graphics.Typeface
import android.util.TypedValue
import android.view.Gravity
import android.widget.FrameLayout
import androidx.media3.common.C
import androidx.media3.common.MimeTypes
import androidx.media3.common.Player
import androidx.media3.common.TrackGroup
import androidx.media3.common.TrackSelectionOverride
import androidx.media3.common.Tracks
import androidx.media3.common.util.UnstableApi
import androidx.media3.ui.CaptionStyleCompat
import androidx.media3.ui.SubtitleView

/** Only the current player's supported in-band tracks participate in selection. */
@UnstableApi
internal class PlaybackSubtitles(context: Context) {
    val view = SubtitleView(context).apply {
        setStyle(CaptionStyleCompat(Color.WHITE, Color.TRANSPARENT, Color.TRANSPARENT,
            CaptionStyleCompat.EDGE_TYPE_OUTLINE, Color.BLACK, Typeface.DEFAULT_BOLD))
        setApplyEmbeddedFontSizes(false)
        setBottomPaddingFraction(0.065f)
    }
    val menu = SubtitleMenu(context)
    private data class Track(val group: TrackGroup, val index: Int) {
        val choice: SubtitleChoice
            get() {
                val format = group.getFormat(index)
                // Extractors that transcode to Media3 cues keep the original MIME in codecs.
                val mime = if (format.sampleMimeType == MimeTypes.APPLICATION_MEDIA3_CUES)
                    format.codecs else format.sampleMimeType
                return SubtitleChoice(format.language, format.label, mime,
                    format.selectionFlags and C.SELECTION_FLAG_DEFAULT != 0,
                    format.selectionFlags and C.SELECTION_FLAG_FORCED != 0)
            }
    }

    private var tracks: List<Track> = emptyList()
    private var selected: Track? = null
    private var off = false
    val available get() = tracks.isNotEmpty()
    private var screenHeight = 0
    private var videoHeight = 0
    private var controlsVisible = false

    fun setControlsVisible(visible: Boolean) {
        controlsVisible = visible
        inset()
    }

    fun resize(width: Int, height: Int, screen: Int) {
        if (width == view.layoutParams.width && height == videoHeight && screen == screenHeight) return
        screenHeight = screen
        videoHeight = height
        view.layoutParams = FrameLayout.LayoutParams(width, height, Gravity.CENTER)
        view.setFixedTextSize(TypedValue.COMPLEX_UNIT_PX, screen * 0.049f)
        inset()
    }

    private fun inset() {
        val bars = (screenHeight - videoHeight) / 2
        val bottom = if (controlsVisible) (screenHeight * 0.345f).toInt() - bars else 0
        // Keep cues clear of the right-side subtitle menu, independently of the timeline.
        val width = view.layoutParams.width
        val right = if (menu.opened && width > 0) (width * 0.42f).toInt() else 0
        view.setPadding(0, 0, right, bottom.coerceAtLeast(0))
    }

    fun update(player: Player, events: Player.Events) {
        if (events.contains(Player.EVENT_TRACKS_CHANGED)) setTracks(player, player.currentTracks)
        if (events.contains(Player.EVENT_CUES) || events.contains(Player.EVENT_TRACKS_CHANGED)) {
            val current = selected
            val active = current != null && player.currentTracks.groups.any {
                it.mediaTrackGroup == current.group && it.isTrackSelected(current.index)
            }
            view.setCues(if (active) player.currentCues.cues else emptyList())
        }
    }

    private fun setTracks(player: Player, current: Tracks) {
        val next = buildList {
            for (group in current.groups) {
                if (group.type != C.TRACK_TYPE_TEXT) continue
                for (i in 0 until group.length) {
                    if (group.isTrackSupported(i)) add(Track(group.mediaTrackGroup, i))
                }
            }
        }
        if (tracks == next) return // Applying a selection itself triggers a tracks event.
        tracks = next
        val choices = next.map { it.choice }
        val index = if (off) -1 else next.indexOf(selected).takeIf { it >= 0 } ?: SubtitleChoice.preferred(choices)
        val names = choices.map { it.displayName() }
        val counts = names.groupingBy { it }.eachCount()
        val seen = mutableMapOf<String, Int>()
        menu.reset(names.map { name ->
            val ordinal = (seen[name] ?: 0) + 1
            seen[name] = ordinal
            if (counts[name] == 1) name else "$name · $ordinal"
        })
        if (next.isEmpty()) {
            selected = null
            view.setCues(emptyList())
        } else choose(player, index)
    }

    fun open() = menu.open(tracks.indexOf(selected))

    fun choose(player: Player, index: Int) {
        val target = tracks.getOrNull(index)
        off = target == null
        if (selected != target) view.setCues(emptyList())
        selected = target
        player.trackSelectionParameters = player.trackSelectionParameters.buildUpon()
            .clearOverridesOfType(C.TRACK_TYPE_TEXT)
            .setTrackTypeDisabled(C.TRACK_TYPE_TEXT, off)
            .apply { target?.let { setOverrideForType(TrackSelectionOverride(it.group, it.index)) } }
            .build()
    }

    fun reset(keepOff: Boolean = false) {
        tracks = emptyList()
        selected = null
        if (!keepOff) off = false
        menu.reset(emptyList())
        view.setCues(emptyList())
    }
}
