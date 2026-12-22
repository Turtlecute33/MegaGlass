package app.megaglass.android.ui.nav

import androidx.compose.runtime.Immutable
import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshots.SnapshotStateList
import androidx.compose.runtime.staticCompositionLocalOf
import app.megaglass.android.AppGraph
import app.megaglass.android.core.mega.NodeItem
import app.megaglass.android.core.util.FileType
import app.megaglass.android.core.util.isEditableText
import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage
import kotlinx.coroutines.launch
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.io.File
import java.util.UUID

/**
 * One back stack entry. The saved state of its screen is stored under [id], so an id is never used
 * again, also not in a later process.
 */
@Immutable
@Serializable
data class StackEntry(val tab: Tab, val route: Route, val id: String)

/** The open screens in the saved state: [entries] has the order of [AppNavigator.backStack]. */
@Serializable
data class SavedStacks(val startTab: Tab, val entries: List<StackEntry>) {
    companion object {
        /** Null when another version of the app wrote [text] and its routes changed. */
        fun parse(text: String): SavedStacks? = catching { Json.decodeFromString<SavedStacks>(text) }.getOrNull()
    }
}

/**
 * Back stacks, one per tab. NavDisplay gets all of them flattened, in the order the tabs were
 * last used, with the current tab last: so the entries (and their ViewModels) of other tabs stay
 * alive, and Back from the root of a tab returns to the previous tab. The app opens on
 * [startTab] (a setting); Back at its root closes the app.
 */
@Stable
class AppNavigator(
    val startTab: Tab,
    /**
     * Opens a cloud file that no viewer of the app shows, and [viewOther] a local file. They are
     * parameters, so that unit tests need no [AppGraph] (MEGAGLASS-UX-011).
     */
    private val openOther: (item: NodeItem) -> Unit,
    private val viewOther: (File) -> Unit,
    /** Set for the offline-only stack (MEGAGLASS-UX-002): Back at its root calls it. */
    private val onExit: (() -> Unit)? = null,
    /** The open screens of an earlier navigator, from [SavedStacks]. */
    saved: List<StackEntry> = emptyList(),
) {
    /** The app navigator: [AppGraph.opener] opens the files in other apps and shows its errors. */
    constructor(graph: AppGraph, startTab: Tab, onExit: (() -> Unit)? = null, saved: List<StackEntry> = emptyList()) : this(
        startTab,
        openOther = { item ->
            graph.scope.launch {
                catching { graph.opener.open(item.handle, item.name, item.size) }
                    .onFailure { graph.messenger.show(graph.context.resources.userMessage(it)) }
            }
        },
        viewOther = { graph.opener.view(it) },
        onExit = onExit,
        saved = saved,
    )

    /** No ready session: the stack starts at Offline and opens only local routes. */
    val offlineOnly: Boolean get() = onExit != null

    private val stacks = LinkedHashMap<Tab, SnapshotStateList<StackEntry>>()

    var currentTab by mutableStateOf(startTab)
        private set

    val backStack = mutableStateListOf<StackEntry>()

    val currentRoute: Route get() = backStack.lastOrNull()?.route ?: Home

    init {
        if (saved.isEmpty()) stacks[startTab] = mutableStateListOf(entry(startTab, if (offlineOnly) Offline else startTab.root))
        else {
            saved.forEach { stacks.getOrPut(it.tab) { mutableStateListOf() } += it }
            currentTab = saved.last().tab
        }
        rebuild()
    }

    private fun entry(tab: Tab, route: Route) = StackEntry(tab, route, UUID.randomUUID().toString())

    /**
     * The open screens as text, for [SavedStacks.parse]. A viewer does not come back, and neither do
     * the screens above it: it would start to play, or its file can be gone.
     */
    fun save(): String =
        Json.encodeToString(SavedStacks(startTab, stacks.values.flatMap { stack -> stack.takeWhile { !it.route.isViewer() } }))

    private fun rebuild() {
        val flat = stacks.values.flatten()
        backStack.clear()
        backStack.addAll(flat)
    }

    fun navigate(route: Route) {
        if (offlineOnly && !route.isLocal()) return
        val stack = stacks.getValue(currentTab)
        // The screen on top opens again in its own place, so that Back does not show it two times.
        if (stack.last().route == route) stack.removeAt(stack.lastIndex)
        stack.add(entry(currentTab, route))
        rebuild()
    }

    /** Replaces the top entry of the current tab. */
    fun replace(route: Route) {
        if (offlineOnly && !route.isLocal()) return
        val stack = stacks.getValue(currentTab)
        if (stack.size > 1) stack.removeAt(stack.lastIndex)
        stack.add(entry(currentTab, route))
        rebuild()
    }

    /**
     * Pops back to [route] if it is on the current tab's stack, otherwise opens it. [same] is a
     * second route of the same screen, for example the root of a section by its handle.
     */
    fun popToOrNavigate(route: Route, same: Route = route) {
        val index = stacks.getValue(currentTab).indexOfLast { it.route == route || it.route == same }
        if (index >= 0) popAbove(index) else navigate(route)
    }

    /**
     * Removes the entries above [index] on the current tab. A text editor above it stays and comes
     * to the front: only the user can discard its unsaved edits.
     */
    private fun popAbove(index: Int) {
        val stack = stacks.getValue(currentTab)
        val keep = maxOf(index, stack.indexOfLast { it.route is TextEditor })
        if (keep < stack.lastIndex) {
            stack.removeRange(keep + 1, stack.size)
            rebuild()
        }
    }

    /** Returns false when there is nothing to go back to (the app should close, or the offline-only stack). */
    fun back(): Boolean {
        val stack = stacks.getValue(currentTab)
        if (stack.size > 1) {
            stack.removeAt(stack.lastIndex)
            rebuild()
            return true
        }
        if (currentTab != startTab) {
            stacks.remove(currentTab)
            currentTab = stacks.keys.last()
            rebuild()
            return true
        }
        onExit?.invoke()
        return false
    }

    /** Back, only while [route] is on top: for a result that arrives after the user may have left the screen. */
    fun backFrom(route: Route) {
        if (currentRoute == route) back()
    }

    /** Gives the screen on top another route, only while [route] is on top. The screen keeps its id, and so its state. */
    fun replaceTop(route: Route, new: Route) {
        val stack = stacks.getValue(currentTab)
        if (stack.last().route != route) return
        stack[stack.lastIndex] = stack.last().copy(route = new)
        rebuild()
    }

    /** Selecting the current tab again goes back to its root. */
    fun switchTab(tab: Tab) {
        if (tab == currentTab) {
            popAbove(0)
            return
        }
        val stack = stacks.remove(tab) ?: mutableStateListOf(entry(tab, tab.root))
        stacks[tab] = stack
        currentTab = tab
        rebuild()
    }

    /** Opens a node: folders navigate, media and documents open in a viewer, other files in another app. */
    fun openNode(item: NodeItem, source: MediaSource, folderLink: Boolean = false) {
        when {
            item.isFolder -> navigate(Folder(item.handle))
            !opensInApp(item.type, item.size) -> openOther(item)
            item.type == FileType.IMAGE -> navigate(ImageViewer(item.handle, source))
            item.type == FileType.VIDEO -> navigate(VideoPlayer(item.handle, folderLink))
            item.type == FileType.AUDIO -> navigate(AudioPlayer(item.handle, source))
            item.type == FileType.PDF -> navigate(PdfViewer(item.handle, folderLink = folderLink))
            else -> navigate(TextEditor(item.handle, folderLink = folderLink))
        }
    }

    /** Opens a local file (offline or downloaded). */
    fun openLocal(file: File) {
        val type = FileType.of(file.name)
        when {
            !opensInApp(type, file.length()) -> viewOther(file)
            type == FileType.IMAGE -> navigate(ImageViewer(-1, MediaSource.Local(file.absolutePath)))
            type == FileType.VIDEO -> navigate(VideoPlayer(-1, localPath = file.absolutePath))
            type == FileType.AUDIO -> navigate(AudioPlayer(-1, MediaSource.Local(file.absolutePath), localPath = file.absolutePath))
            type == FileType.PDF -> navigate(PdfViewer(-1, localPath = file.absolutePath))
            else -> navigate(TextEditor(-1, localPath = file.absolutePath))
        }
    }

    companion object {
        const val TEXT_EDITOR_LIMIT = 5L * 1024 * 1024

        /** True when the app has a viewer for the file. [openNode] and [openLocal] give the other files to another app. */
        fun opensInApp(type: FileType, size: Long): Boolean = when (type) {
            FileType.IMAGE, FileType.VIDEO, FileType.AUDIO, FileType.PDF -> true
            else -> type.isEditableText() && size <= TEXT_EDITOR_LIMIT
        }
    }
}

/** Routes that show or play one file. */
private fun Route.isViewer() = this is FullScreen || this is AudioPlayer

/** Routes that need no session: the offline screens, the viewers of [AppNavigator.openLocal] and the audio that plays. */
private fun Route.isLocal() = when (this) {
    Offline, is OfflineFolder -> true
    is ImageViewer -> source is MediaSource.Local
    is VideoPlayer -> localPath != null
    is AudioPlayer -> localPath != null || this == AudioPlayer.PLAYING
    is PdfViewer -> localPath != null
    is TextEditor -> localPath != null
    else -> false
}

val LocalNavigator = staticCompositionLocalOf<AppNavigator> { error("No AppNavigator") }

/** True in the root screen of a tab: it has no Back arrow. The same route can also be open above another screen. */
val LocalTabRoot = staticCompositionLocalOf { false }
