package local.mitvcast.tv

import com.google.gson.Gson
import okio.ByteString.Companion.encodeUtf8

/** A rotating media URL must neither break resume nor appear in the saved collection. */
internal data class VodPlaying(val item: VodTitle, val variant: VodVariant, val episode: String) {
    val key get() = "vod:" + (variant.sourceID + "\n" + variant.detailID + "\n" + episode)
        .encodeUtf8().sha256().hex()
}

internal data class VodProgress(val playing: VodPlaying, val elapsed: Long, val duration: Long)

/** Local to this television. Store just the labels and catalogue IDs. Re-read posters and links on demand. */
internal class VodCollection(
    private val history: PlaybackHistory,
    snapshot: String?,
    private val persist: (String) -> Unit
) {
    private data class Saved(
        val id: String, val title: String, val year: Int?, val section: VodSection,
        val variants: List<VodVariant>, val played: VodVariant?, val episode: String, val duration: Long,
        val language: String?, val doubanID: Long?
    ) {
        fun title() = VodTitle(id, title, year, section, variants = variants,
            language = language.orEmpty(), doubanID = doubanID)
    }
    private data class Records(val items: List<Saved>, val disabled: Set<String>)
    private val gson = Gson()
    private val stars = mutableListOf<VodTitle>()
    private val recent = mutableListOf<VodProgress>()
    private val disabled = mutableSetOf<String>()

    init {
        if (snapshot != null) runCatching {
            val records = gson.fromJson(snapshot, Records::class.java)
            disabled.addAll(records.disabled)
            for (row in records.items) {
                val item = row.title()
                if (row.played == null) stars += item else {
                    val playing = VodPlaying(item, row.played, row.episode)
                    val ms = history.position(playing.key)
                    if (ms > 0) recent += VodProgress(playing, ms, row.duration)
                }
            }
        }.onFailure { stars.clear(); recent.clear(); disabled.clear() }
    }

    private fun save() {
        fun saved(item: VodTitle, progress: VodProgress? = null) =
            Saved(item.id, item.title, item.year, item.section, item.variants, progress?.playing?.variant,
                progress?.playing?.episode.orEmpty(), progress?.duration ?: 0, item.language, item.doubanID)
        persist(gson.toJson(Records(stars.map { saved(it) } + recent.map { saved(it.playing.item, it) }, disabled)))
    }

    fun enabled(id: String) = id !in disabled
    fun toggleSource(id: String) {
        if (!disabled.add(id)) disabled.remove(id)
        save()
    }

    /** A removed/replaced subscription must not keep a title alive or supply a playback variant. */
    fun reconcile(ids: Set<String>) {
        val removed = disabled.retainAll(ids)
        fun retained(item: VodTitle): VodTitle? {
            val variants = item.variants.filter { it.sourceID in ids }
            return if (variants.isEmpty()) null else item.copy(variants = variants)
        }
        val valid = stars.mapNotNull(::retained)
        val viewed = recent.mapNotNull { progress ->
            val old = progress.playing
            val item = retained(old.item)
            if (item == null || old.variant !in item.variants) {
                history.forget(old.key)
                null
            } else progress.copy(playing = old.copy(item = item))
        }
        if (removed || valid != stars || viewed != recent) {
            stars.clear()
            stars.addAll(valid)
            recent.clear()
            recent.addAll(viewed)
            save()
        }
    }

    fun favorites() = stars.mapNotNull { item ->
        item.variants.filter { enabled(it.sourceID) }.takeIf { it.isNotEmpty() }?.let { item.copy(variants = it) }
    }

    fun watching() = recent.mapNotNull { progress ->
        val playing = progress.playing
        if (!enabled(playing.variant.sourceID)) null else
            playing.item.copy(variants = playing.item.variants.filter { enabled(it.sourceID) })
    }

    fun favorite(item: VodTitle) = stars.any { it.matches(item) }
    fun toggle(item: VodTitle) {
        if (!stars.removeAll { it.matches(item) }) {
            stars.add(0, item)
            if (stars.size > 256) stars.removeAt(stars.lastIndex)
        }
        save()
    }

    fun progress(item: VodTitle) = recent.firstOrNull {
        it.playing.item.matches(item) && enabled(it.playing.variant.sourceID)
    }

    fun forget(item: VodTitle) {
        val old = progress(item) ?: return
        history.forget(old.playing.key)
        recent.remove(old)
        save()
    }

    /** Called after the player has committed its final checkpoint, including a normal completion. */
    fun finish(playing: VodPlaying, durationMs: Long, completed: Boolean) {
        val position = history.position(playing.key)
        if (position == 0L && !completed) return
        if (position > 0L) {
            recent.removeAll { it.playing.item.matches(playing.item) }
            recent.add(0, VodProgress(playing, position, durationMs))
            if (recent.size > 100) recent.removeAt(recent.lastIndex)
        } else if (!recent.removeAll { it.playing.key == playing.key }) return
        save()
    }
}
