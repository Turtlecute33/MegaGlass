package app.megaglass.android.feature.photos

import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage

import androidx.compose.runtime.Immutable
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.util.whileObserved
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.conflate
import kotlinx.coroutines.flow.debounce
import kotlinx.coroutines.flow.distinctUntilChangedBy
import kotlinx.coroutines.flow.drop
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.time.LocalDate

@Immutable
data class DaySection(val day: LocalDate, val items: List<MediaItem>)

/**
 * Runs [reload] while changes arrive, also when they do not stop (a large upload): [settleMs] after
 * the first one, so that a batch gives one reload, and then with a pause of [pauseMs] after each run.
 */
internal suspend fun Flow<Unit>.collectPaced(settleMs: Long = 300, pauseMs: Long = 3_000, reload: suspend () -> Unit) =
    conflate().collect {
        delay(settleMs)
        reload()
        delay(pauseMs)
    }

data class PhotosState(
    /** Every photo and video, newest first; null while loading. */
    val all: List<MediaItem>? = null,
    val filter: MediaFilter = MediaFilter.ALL,
    val sections: List<DaySection> = emptyList(),
    val albums: List<AlbumInfo>? = null,
    val selection: Set<Long> = emptySet(),
    val error: String? = null,
) {
    val visible: List<MediaItem> get() = sections.flatMap { it.items }
}

/** Timeline and albums, kept in sync with node and album updates. */
class PhotosViewModel : ViewModel() {

    private val graph = MegaGlassApp.graph
    private val _state = MutableStateFlow(PhotosState())
    val state: StateFlow<PhotosState> = _state.asStateFlow()
    private var loadJob: Job? = null
    private var albumsJob: Job? = null
    private val grouping = Mutex()

    init {
        load()
        // Each upload changes the nodes: the full timeline loads again only while it shows.
        viewModelScope.launch { graph.nodes.changes.whileObserved(_state.subscriptionCount).collectPaced { load(); loadJob?.join() } }
        viewModelScope.launch { graph.mega.sets.whileObserved(_state.subscriptionCount).debounce(300).collect { loadAlbums() } }
        viewModelScope.launch {
            graph.settings.state.distinctUntilChangedBy { it.showHidden }.drop(1).collect { load() }
        }
    }

    fun load() {
        loadJob?.cancel()
        loadJob = viewModelScope.launch {
            catching { PhotosRepository.timeline(graph.settings.current.showHidden) }
                .onSuccess { all ->
                    regroup { it.copy(all = all, error = null) }
                    loadAlbums()
                }
                .onFailure { e -> _state.update { it.copy(all = it.all ?: emptyList(), error = graph.context.resources.userMessage(e)) } }
        }
    }

    /** The newest call wins: it reads the newest albums. */
    private fun loadAlbums() {
        val all = _state.value.all ?: return
        albumsJob?.cancel()
        albumsJob = viewModelScope.launch {
            val user = catching { PhotosRepository.userAlbums(graph.settings.current.showHidden) }.getOrDefault(emptyList())
            val system = withContext(Dispatchers.Default) { PhotosRepository.systemAlbums(all) }
            _state.update { it.copy(albums = system + user) }
        }
    }

    /**
     * Applies [change] (new photos or a new filter) with the sections for it. One run at a time, so
     * that the sections always match both. Items that no longer show leave the selection. The update
     * is also off the main thread: it compares the old and the new photos.
     */
    private suspend fun regroup(change: (PhotosState) -> PhotosState) = grouping.withLock {
        withContext(Dispatchers.Default) {
            val next = change(_state.value)
            val sections = group(next.all.orEmpty(), next.filter)
            val shown = HashSet<Long>()
            sections.forEach { section -> section.items.mapTo(shown) { it.handle } }
            _state.update { st -> change(st).copy(sections = sections, selection = st.selection.filterTo(HashSet()) { it in shown }) }
        }
    }

    fun setFilter(filter: MediaFilter) = viewModelScope.launch { regroup { it.copy(filter = filter) } }

    fun toggle(handle: Long) = _state.update {
        it.copy(selection = if (handle in it.selection) it.selection - handle else it.selection + handle)
    }

    /** Selects or clears a whole day. */
    fun toggleDay(section: DaySection) = _state.update { st ->
        val handles = section.items.map { it.handle }
        val all = handles.all { it in st.selection }
        st.copy(selection = if (all) st.selection - handles.toSet() else st.selection + handles)
    }

    fun selectAll() = _state.update { st -> st.copy(selection = st.visible.map { it.handle }.toSet()) }

    fun clearSelection() = _state.update { it.copy(selection = emptySet()) }

    fun createAlbum(name: String, withSelection: Boolean, onCreated: (Long) -> Unit) {
        withSelected { selected ->
            val id = PhotosRepository.createAlbum(name)
            if (withSelection) PhotosRepository.addToAlbum(id, selected)
            onCreated(id)
        }
    }

    /** [done] gets the number of added items: items that are in the album already do not count. */
    fun addSelectionTo(albumId: Long, done: (Int) -> Unit) {
        withSelected { done(PhotosRepository.addToAlbum(albumId, it)) }
    }

    /**
     * Runs [action] with the items that are selected now. The selection closes at once: what the
     * user selects during the request is not a part of it. After an error the items are selected again.
     */
    private fun withSelected(action: suspend (Set<Long>) -> Unit) = viewModelScope.launch {
        val selected = _state.value.selection
        clearSelection()
        catching { action(selected) }.onFailure { e ->
            _state.update { it.copy(selection = it.selection + selected) }
            graph.messenger.show(graph.context.resources.userMessage(e))
        }
    }

    companion object {
        /**
         * One section for each day, in the order of [all]. Items in the order of their time can come
         * back to a day: a clock that goes back at midnight repeats an hour of the day before.
         */
        fun group(all: List<MediaItem>, filter: MediaFilter = MediaFilter.ALL): List<DaySection> =
            all.filter(filter::matches).groupBy { it.day }.map { (day, items) -> DaySection(day, items) }
    }
}

data class AlbumState(
    val name: String = "",
    val isSystem: Boolean = false,
    val entries: List<AlbumEntry>? = null,
    val selection: Set<Long> = emptySet(),
    val isExported: Boolean = false,
    val deleted: Boolean = false,
    val error: String? = null,
) {
    val media get() = entries.orEmpty().map { it.media }
}

/** One album: a user album (MegaSet) or, when [isSystem], a system album computed from the timeline. */
class AlbumViewModel(private val id: Long, private val isSystem: Boolean, systemName: String) : ViewModel() {

    private val graph = MegaGlassApp.graph
    private val _state = MutableStateFlow(AlbumState(name = systemName, isSystem = isSystem))
    val state: StateFlow<AlbumState> = _state.asStateFlow()
    private var loadJob: Job? = null

    init {
        load()
        viewModelScope.launch { graph.mega.sets.whileObserved(_state.subscriptionCount).debounce(300).collect { load() } }
        viewModelScope.launch { graph.nodes.changes.whileObserved(_state.subscriptionCount).collectPaced { load(); loadJob?.join() } }
        // Hidden items must go when "Show hidden" is turned off, as in the timeline.
        viewModelScope.launch {
            graph.settings.state.distinctUntilChangedBy { it.showHidden }.drop(1).collect { load() }
        }
    }

    fun load() {
        loadJob?.cancel()
        loadJob = viewModelScope.launch { loadNow() }
    }

    private suspend fun loadNow() {
        val showHidden = graph.settings.current.showHidden
        if (isSystem) {
            catching { PhotosRepository.timeline(showHidden) }
                .onSuccess { all ->
                    show(withContext(Dispatchers.Default) { PhotosRepository.systemAlbum(id, all).map { AlbumEntry(it.handle, it) } })
                }
                .onFailure(::showError)
        } else {
            val name = withContext(Dispatchers.IO) { PhotosRepository.albumName(id) }
            if (name == null) {
                _state.update { it.copy(deleted = true, entries = emptyList()) }
                return
            }
            // The title does not wait for the items.
            _state.update { it.copy(name = name) }
            catching { PhotosRepository.albumEntries(id, showHidden) }
                .onSuccess { show(it, exported = withContext(Dispatchers.IO) { graph.mega.api.isExportedSet(id) }) }
                .onFailure(::showError)
        }
    }

    /** Items that are gone leave the selection. */
    private fun show(entries: List<AlbumEntry>, exported: Boolean = false) {
        val handles = entries.mapTo(HashSet()) { it.media.handle }
        _state.update { st ->
            st.copy(entries = entries, isExported = exported, selection = st.selection.filterTo(HashSet()) { it in handles }, error = null)
        }
    }

    private fun showError(e: Throwable) =
        _state.update { it.copy(entries = it.entries ?: emptyList(), error = graph.context.resources.userMessage(e)) }

    fun toggle(handle: Long) = _state.update {
        it.copy(selection = if (handle in it.selection) it.selection - handle else it.selection + handle)
    }

    fun selectAll() = _state.update { st -> st.copy(selection = st.media.map { it.handle }.toSet()) }

    fun clearSelection() = _state.update { it.copy(selection = emptySet()) }

    private fun run(block: suspend () -> Unit) = viewModelScope.launch {
        catching { block() }.onFailure { graph.messenger.show(graph.context.resources.userMessage(it)) }
    }

    fun rename(name: String) = run { PhotosRepository.renameAlbum(id, name) }

    fun delete() = run {
        PhotosRepository.deleteAlbum(id)
        _state.update { it.copy(deleted = true) }
    }

    fun add(handles: Collection<Long>) = run { PhotosRepository.addToAlbum(id, handles) }

    fun removeSelected() {
        val handles = _state.value.selection
        clearSelection()
        run { PhotosRepository.removeFromAlbum(id, handles) }
    }

    fun setCoverFromSelection() = run {
        val handle = _state.value.selection.singleOrNull() ?: return@run
        val element = _state.value.entries.orEmpty().firstOrNull { it.media.handle == handle } ?: return@run
        PhotosRepository.setCover(id, element.elementId)
        clearSelection()
    }

    /** Counts the items that a link to the album has, but the album page does not show. */
    fun countNotShown(onResult: (Int) -> Unit) = run {
        onResult(if (graph.settings.current.showHidden) 0 else PhotosRepository.hiddenInAlbum(id))
    }

    fun removeLink() = run {
        PhotosRepository.removeAlbumLink(id)
        graph.messenger.show(graph.context.getString(R.string.link_removed))
    }
}
