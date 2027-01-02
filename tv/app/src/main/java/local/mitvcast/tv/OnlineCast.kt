package local.mitvcast.tv

/** Main-thread owner of one TV playback request. No URL or title is retained or echoed. */
internal class OnlineCast<T : Any>(private val send: (T, Update) -> Unit) {
    data class Update(val id: String, val state: String, val elapsed: Int, val duration: Int, val error: String)

    private var id: String? = null
    private var owner: T? = null

    fun begin(socket: T, request: String) {
        end()
        owner = socket
        id = request
        publish("TRANSITIONING", 0, 0, "")
    }

    // Ignore late controls from a retired online session even after a local file starts.
    fun acceptsControls(socket: T, previouslyOnline: Boolean): Boolean =
        if (id != null) owner === socket else !previouslyOnline

    fun detach(socket: T? = null) {
        if (socket == null || owner === socket) owner = null
    }

    fun publish(state: String, elapsed: Int, duration: Int, error: String) {
        val request = id ?: return
        owner?.let { send(it, Update(request, state, elapsed, duration, error)) }
        if (state == "STOPPED" || state == "ERROR") {
            id = null
            owner = null
        }
    }

    fun end() = publish("STOPPED", 0, 0, "")
}
