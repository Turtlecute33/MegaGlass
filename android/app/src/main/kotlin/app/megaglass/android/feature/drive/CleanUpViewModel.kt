package app.megaglass.android.feature.drive

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.mega.CleanUpFile
import app.megaglass.android.core.mega.CleanUpFilter
import app.megaglass.android.core.mega.cleanUp
import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import java.util.Collections

data class CleanUpState(
    val folderName: String = "",
    /** Null while the scan runs. */
    val files: List<CleanUpFile>? = null,
    val scanned: Int = 0,
    val scanError: String? = null,
    val filter: CleanUpFilter = CleanUpFilter(),
    /** The files that match [filter], largest first. */
    val matches: List<CleanUpFile> = emptyList(),
    /** Copy handle to the file that stays, for the matches of the duplicates rule. */
    val originals: Map<Long, CleanUpFile> = emptyMap(),
    /** Matches that the user cleared. A filter change clears this set. */
    val unchecked: Set<Long> = emptySet(),
    /** Files moved so far and the total, while the move runs. */
    val moving: Pair<Int, Int>? = null,
    val moveError: String? = null,
    val finished: Boolean = false,
) {
    val checked: List<CleanUpFile> get() = matches.filter { it.handle !in unchecked }
    val checkedSize: Long get() = checked.sumOf { it.size }
}

/** Reads one folder tree once, then filters the files in memory. Nothing is deleted for good. */
class CleanUpViewModel(private val folder: Long) : ViewModel() {

    private val graph = MegaGlassApp.graph
    private val _state = MutableStateFlow(CleanUpState())
    val state: StateFlow<CleanUpState> = _state.asStateFlow()
    private var scanJob: Job? = null

    init {
        scan()
    }

    /** The job stops when the user leaves the screen, because it runs in the scope of this ViewModel. */
    fun scan() {
        scanJob?.cancel()
        _state.update { it.copy(files = null, scanned = 0, scanError = null, matches = emptyList(), originals = emptyMap(), unchecked = emptySet()) }
        scanJob = viewModelScope.launch {
            catching {
                val name = graph.nodes.item(folder)?.name.orEmpty()
                _state.update { it.copy(folderName = name) }
                graph.nodes.cleanUpScan(folder, graph.settings.current.showHidden) { n -> _state.update { it.copy(scanned = n) } }
            }.onSuccess { files ->
                _state.update { st ->
                    val r = files.cleanUp(st.filter, now())
                    st.copy(files = files, matches = r.matches, originals = r.originals)
                }
            }.onFailure { e ->
                _state.update { it.copy(scanError = graph.context.resources.userMessage(e)) }
            }
        }
    }

    fun setFilter(filter: CleanUpFilter) = _state.update { st ->
        val r = st.files.orEmpty().cleanUp(filter, now())
        st.copy(filter = filter, matches = r.matches, originals = r.originals, unchecked = emptySet())
    }

    fun toggle(file: CleanUpFile) = _state.update {
        it.copy(unchecked = if (file.handle in it.unchecked) it.unchecked - file.handle else it.unchecked + file.handle)
    }

    fun selectAll() = _state.update { it.copy(unchecked = emptySet()) }

    fun selectNone() = _state.update { st -> st.copy(unchecked = st.matches.mapTo(HashSet()) { it.handle }) }

    fun dismissMoveError() = _state.update { it.copy(moveError = null) }

    fun moveChecked() {
        val st = _state.value
        val todo = st.checked
        if (todo.isEmpty() || st.moving != null) return
        _state.update { it.copy(moving = 0 to todo.size, moveError = null) }
        val moved = Collections.synchronizedSet(HashSet<Long>())
        // App scope: the move must finish when the user leaves the screen, and its message must show.
        graph.scope.launch {
            catching {
                graph.nodes.cleanUpToRubbish(todo.map { it.handle }) { h ->
                    moved += h
                    _state.update { it.copy(moving = moved.size to todo.size) }
                }
            }.onSuccess { n ->
                graph.messenger.show(graph.context.resources.getQuantityString(R.plurals.clean_up_done, n, n))
                _state.update { it.copy(moving = null, finished = true) }
            }.onFailure { e ->
                val done = moved.toSet()
                val text = graph.context.resources.userMessage(e) + " " +
                    graph.context.resources.getQuantityString(R.plurals.clean_up_moved_before_error, done.size, done.size)
                _state.update { cur ->
                    val files = cur.files.orEmpty().filter { it.handle !in done }
                    val r = files.cleanUp(cur.filter, now())
                    cur.copy(files = files, matches = r.matches, originals = r.originals, moving = null, moveError = text)
                }
            }
        }
    }

    private fun now() = System.currentTimeMillis() / 1000
}
