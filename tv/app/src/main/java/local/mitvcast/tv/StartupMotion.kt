package local.mitvcast.tv

/** Absolute time keeps the completed M on the sound's downbeat, even if frames are dropped. */
internal object StartupMotion {
    const val HIT = 750L
    const val END = 2_200L

    fun ease(value: Float): Float {
        val f = value.coerceIn(0f, 1f)
        return f * f * (3f - 2f * f)
    }

    fun stroke(ms: Long) = (ms.toFloat() / HIT).coerceIn(0f, 1f)
    fun bloom(ms: Long) = ease((ms - HIT + 95) / 95f) * (1f - ease((ms - HIT) / 410f))
    fun exit(ms: Long) = ease((ms - 1_500) / 700f)
    fun scale(ms: Long) = .94f + .06f * ease(stroke(ms)) + .026f * bloom(ms) + .11f * exit(ms)
}
