package app.megaglass.android.feature.links

import androidx.annotation.DrawableRes
import androidx.compose.runtime.Immutable
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.megaglass.android.AppGraph
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.mega.MegaException
import app.megaglass.android.core.mega.NodeItem
import app.megaglass.android.core.mega.await
import app.megaglass.android.core.mega.awaitResult
import app.megaglass.android.core.mega.keepAlive
import app.megaglass.android.core.mega.listOrder
import app.megaglass.android.core.mega.showsUploaderImage
import app.megaglass.android.core.mega.sortedFor
import app.megaglass.android.core.mega.toItem
import app.megaglass.android.core.storage.VerifiedFiles
import app.megaglass.android.core.storage.availableName
import app.megaglass.android.core.storage.displayName
import app.megaglass.android.core.storage.ensureDirectory
import app.megaglass.android.core.storage.localFileName
import app.megaglass.android.core.transfers.Purpose
import app.megaglass.android.core.util.FileType
import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage
import app.megaglass.android.feature.viewer.PlaybackQueue
import app.megaglass.android.feature.viewer.PlaybackService
import app.megaglass.android.feature.viewer.PreviewCache
import app.megaglass.android.ui.nav.AppNavigator
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.flow.updateAndGet
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import nz.mega.sdk.MegaApiJava
import nz.mega.sdk.MegaDownloadItemList
import nz.mega.sdk.MegaError
import nz.mega.sdk.MegaNode
import java.io.File
import java.io.IOException
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap

/** A file of a public link (a file link or an album element), as the UI shows it. */
@Immutable
data class PublicItem(
    val id: Long,
    val name: String,
    val size: Long,
    val type: FileType,
    /** Seconds since epoch. */
    val modified: Long,
    val hasImage: Boolean,
)

sealed interface LinkUi {
    data object Loading : LinkUi
    data class Fetching(val progress: Float?) : LinkUi
    data class NeedPassword(val wrong: Boolean) : LinkUi
    data class NeedKey(val wrong: Boolean) : LinkUi
    /** [retry]: the same link can open later, for example when the network is back. */
    data class Failed(val message: String, @DrawableRes val icon: Int, val retry: Boolean) : LinkUi
    data class FileLink(val item: PublicItem) : LinkUi
    data class FolderLink(val rootName: String) : LinkUi
    data class AlbumLink(val name: String, val items: List<PublicItem>) : LinkUi
}

/** Browsing position inside a folder link. */
data class FolderBrowse(
    /** Folders from the link root (excluded) to the current folder. */
    val stack: List<NodeItem> = emptyList(),
    val items: List<NodeItem>? = null,
    val selection: Set<Long> = emptySet(),
)

/**
 * One open link. The link stays open in the SDK, and its copies stay on the disk, until its screen
 * has closed and no download, import or track of the audio queue needs them (see [onCleared]). A
 * newer folder link or album takes the place of the older one at once: the SDK has one of each.
 */
class PublicLinkViewModel(rawUrl: String) : ViewModel() {

    private val graph = MegaGlassApp.graph
    private val api: MegaApiJava get() = graph.mega.api
    private val folderApi: MegaApiJava get() = graph.mega.folderApi
    private val res get() = graph.context.resources
    private val linksDir = File(graph.context.cacheDir, "links")
    /** The copies of this screen only: the same link can be open two times. */
    private val dir = File(linksDir, UUID.randomUUID().toString())

    private val _ui = MutableStateFlow<LinkUi>(LinkUi.Loading)
    val ui: StateFlow<LinkUi> = _ui.asStateFlow()

    private val _folder = MutableStateFlow(FolderBrowse())
    val folder: StateFlow<FolderBrowse> = _folder.asStateFlow()

    private val _busy = MutableStateFlow(false)
    /** A download starts, or an import runs. */
    val busy: StateFlow<Boolean> = _busy.asStateFlow()

    private val _preparing = MutableStateFlow<Map<Long, Float>>(emptyMap())
    /** Items that download into the cache before they open in a viewer, with their progress (0..1). */
    val preparing: StateFlow<Map<Long, Float>> = _preparing.asStateFlow()

    private val _ready = MutableStateFlow<File?>(null)
    /** The copy that a viewer can open now, until the screen calls [opened]. */
    val ready: StateFlow<File?> = _ready.asStateFlow()

    private var link: MegaLink = parseMegaLink(rawUrl)
    private var fileNode: MegaNode? = null
    private var album: AlbumSession? = null
    private var albumNodes: Map<Long, MegaNode> = emptyMap()
    /** The value of Mega.folderOwner while this link has the folder session. */
    private var folderOwner: Long? = null
    private var rootHandle = MegaApiJava.INVALID_HANDLE
    private var openJob: Job? = null
    private var childrenJob: Job? = null
    private val imageLocks = ConcurrentHashMap<String, Mutex>()
    private val viewJobs = HashMap<Long, Job>()
    /** The item of the last tap: of several downloads for a viewer, only this one opens. */
    private var wanted: Long? = null
    /** Destination and node of each copy of an import that failed in the middle. The next try skips them. */
    private val imported: MutableSet<Pair<Long, Long>> = ConcurrentHashMap.newKeySet()

    init {
        open()
        viewModelScope.launch {
            graph.mega.folderOwner.collect { owner ->
                // A link that waits for its key, or that failed, does not use the session.
                val usesFolder = when (_ui.value) {
                    LinkUi.Loading, is LinkUi.Fetching, is LinkUi.FolderLink -> folderOwner != null
                    else -> false
                }
                if (usesFolder && folderOwner != owner) {
                    openJob?.cancel()
                    childrenJob?.cancel()
                    _folder.value = FolderBrowse()
                    fail("Another folder link is open. Reopen this link to continue.", R.drawable.ic_link_off, retry = true)
                }
            }
        }
    }

    /** Opens the link, also again after an error. */
    fun open() {
        openJob?.cancel()
        openJob = viewModelScope.launch {
            _ui.value = LinkUi.Loading
            when (val l = link) {
                is MegaLink.Protected -> _ui.value = LinkUi.NeedPassword(wrong = false)
                is MegaLink.Invalid -> fail(res.getString(R.string.link_error_invalid), R.drawable.ic_link_off)
                else -> if (l.needsKey()) _ui.value = LinkUi.NeedKey(wrong = false) else load(l)
            }
        }
    }

    fun submitPassword(password: String) = viewModelScope.launch {
        _ui.value = LinkUi.Loading
        val (code, request) = catching { api.awaitResult { decryptPasswordProtectedLink(link.url, password, it) } }
            .getOrElse { handle(it); return@launch }
        when {
            code == MegaError.API_OK && !request.text.isNullOrBlank() -> {
                link = parseMegaLink(request.text)
                open()
            }
            code == MegaError.API_EKEY -> _ui.value = LinkUi.NeedPassword(wrong = true)
            // The link is cut or damaged: no password opens it.
            else -> fail(res.getString(R.string.link_error_invalid), R.drawable.ic_link_off)
        }
    }

    fun submitKey(key: String) {
        link = link.withKey(key)
        open()
    }

    private fun fail(message: String, @DrawableRes icon: Int, retry: Boolean = false) {
        _ui.value = LinkUi.Failed(message, icon, retry)
    }

    /** Maps link errors to text; wrong keys ask for the key again. */
    private fun handle(e: Throwable) {
        val code = (e as? MegaException)?.code
        when (code) {
            MegaError.API_EKEY, MegaError.API_EINCOMPLETE -> _ui.value = LinkUi.NeedKey(wrong = true)
            MegaError.API_ETOOMANY -> fail(res.getString(R.string.link_error_terminated), R.drawable.ic_block)
            MegaError.API_EBLOCKED -> fail(res.getString(R.string.link_error_taken_down), R.drawable.ic_block)
            MegaError.API_ENOENT, MegaError.API_EEXPIRED -> fail(res.getString(R.string.link_error_not_found), R.drawable.ic_link_off)
            MegaError.API_EARGS -> fail(res.getString(R.string.link_error_invalid), R.drawable.ic_link_off)
            else -> fail(res.userMessage(e), R.drawable.ic_cloud_off, retry = true)
        }
    }

    private suspend fun load(l: MegaLink) {
        catching {
            when (l) {
                is MegaLink.File -> loadFile(l)
                is MegaLink.Folder -> loadFolder(l)
                is MegaLink.Album -> loadAlbum(l)
                else -> Unit
            }
        }.onFailure(::handle)
    }

    private suspend fun loadFile(l: MegaLink.File) {
        val request = answered(ANSWER_MS) { api.await { getPublicNode(l.url, it) } }
        val node = request.publicMegaNode
        if (request.flag || node == null) {
            _ui.value = LinkUi.NeedKey(wrong = true)
            return
        }
        if (node.isTakenDown) {
            fail(res.getString(R.string.link_error_taken_down), R.drawable.ic_block)
            return
        }
        fileNode = node
        _ui.value = LinkUi.FileLink(node.toPublicItem(node.handle))
    }

    private suspend fun loadFolder(l: MegaLink.Folder) {
        // Before the lock: the link that has it sees the new owner and stops its load.
        val owner = graph.mega.folderOwner.updateAndGet { it + 1 }
        folderOwner = owner
        graph.mega.folderSessionLock.withLock {
            // Another link or a logout came while this one waited.
            if (graph.mega.folderOwner.value != owner) return
            // Music from the folder link that ends now.
            if (PlaybackQueue.any { it.folderLink }) PlaybackService.stop(graph.context)
            if (!graph.mega.endFolderSession()) throw IOException("Could not close the previous folder link")
            // The first use starts the SDK instance.
            withContext(Dispatchers.IO) { graph.mega.folderApi }
            _ui.value = LinkUi.Fetching(null)
            folderApi.await { loginToFolder(l.url, it) }
            answered(FETCH_STALL_MS) { progress ->
                folderApi.await(onUpdate = { r ->
                    progress()
                    if (r.totalBytes > 0) _ui.value = LinkUi.Fetching(r.transferredBytes.toFloat() / r.totalBytes)
                }) { fetchNodes(it) }
            }
            val root = withContext(Dispatchers.IO) { folderApi.rootNode }
            if (root == null || !root.isNodeKeyDecrypted) {
                _ui.value = LinkUi.NeedKey(wrong = true)
                return
            }
            // Start in the sub-folder of the link, or in the folder that holds the linked file.
            val start = withContext(Dispatchers.IO) {
                val sub = l.sub?.let { folderApi.getNodeByHandle(MegaApiJava.base64ToHandle(it)) }
                val target = when {
                    sub == null -> null
                    sub.isFolder -> sub
                    else -> folderApi.getParentNode(sub)
                }
                generateSequence(target) { folderApi.getParentNode(it) }
                    .takeWhile { it.handle != root.handle }
                    .map { it.toItem(folderApi, withCounts = false) }
                    .toList()
                    .reversed()
            }
            rootHandle = root.handle
            _folder.value = FolderBrowse(stack = start)
            _ui.value = LinkUi.FolderLink(displayName(root.name.orEmpty()))
            loadChildren()
        }
    }

    private suspend fun loadAlbum(l: MegaLink.Album) {
        val session = AlbumSession(graph.mega, l.url).also { album = it }
        val (name, nodes) = session.open { request ->
            withContext(Dispatchers.IO) {
                // The set and its elements belong to the request: read them before it can be collected.
                val (setName, ids) = request.keepAlive { r ->
                    val elements = r.megaSetElementList
                    r.megaSet?.name().orEmpty() to (0 until (elements?.size() ?: 0L)).map { elements!!.get(it).id() }
                }
                val gate = Semaphore(6)
                val found = coroutineScope {
                    ids.map { eid ->
                        async {
                            gate.withPermit {
                                catching { api.await { getPreviewElementNode(eid, it) }.publicMegaNode }.getOrNull()?.let { eid to it }
                            }
                        }
                    }.awaitAll().filterNotNull()
                }
                // A file that is in the album more than one time shows one time, as in an own album.
                setName to found.distinctBy { it.second.handle }
            }
        }
        val items = withContext(Dispatchers.IO) { nodes.map { (eid, node) -> node.toPublicItem(eid) } }
        albumNodes = nodes.toMap()
        _ui.value = LinkUi.AlbumLink(displayName(name), items)
    }

    /** A stranger chooses the name and the images of a link. */
    private fun MegaNode.toPublicItem(id: Long): PublicItem {
        val nodeName = displayName(name.orEmpty())
        val type = FileType.of(nodeName, isFolder)
        return PublicItem(
            id = id,
            name = nodeName,
            size = size,
            type = type,
            modified = modificationTime,
            hasImage = (hasThumbnail() || hasPreview()) && type.showsUploaderImage,
        )
    }

    /** The node of a file link or of an album element. */
    private fun publicNode(id: Long): MegaNode? = when (_ui.value) {
        is LinkUi.FileLink -> fileNode
        is LinkUi.AlbumLink -> albumNodes[id]
        else -> null
    }

    // Folder link browsing

    private fun currentParent(): Long = _folder.value.stack.lastOrNull()?.handle ?: rootHandle

    private fun loadChildren() {
        childrenJob?.cancel()
        childrenJob = viewModelScope.launch {
            val parentHandle = currentParent()
            val order = graph.settings.current.sortOrder
            val items = withContext(Dispatchers.IO) {
                folderApi.getNodeByHandle(parentHandle)?.let { parent ->
                    folderApi.getChildren(parent, order.listOrder).map { ensureActive(); it.toItem(folderApi) }.sortedFor(order)
                }
            }
            when {
                items != null -> _folder.update { it.copy(items = items, selection = emptySet()) }
                // The owner removed the open folder, or the whole folder of the link.
                _folder.value.stack.isEmpty() -> fail(res.getString(R.string.link_error_not_found), R.drawable.ic_link_off)
                else -> {
                    graph.messenger.show(res.getString(R.string.error_not_found))
                    up()
                }
            }
        }
    }

    fun enter(item: NodeItem) {
        _folder.update { it.copy(stack = it.stack + item, items = null, selection = emptySet()) }
        loadChildren()
    }

    /** Only below the root of the link. */
    fun up() = goTo(_folder.value.stack.size - 1)

    fun goTo(depth: Int) {
        _folder.update { it.copy(stack = it.stack.take(depth), items = null, selection = emptySet()) }
        loadChildren()
    }

    fun toggle(item: NodeItem) = _folder.update {
        it.copy(selection = if (item.handle in it.selection) it.selection - item.handle else it.selection + item.handle)
    }

    fun selectAll() = _folder.update { st -> st.copy(selection = st.items.orEmpty().map { it.handle }.toSet()) }

    fun clearSelection() = _folder.update { it.copy(selection = emptySet()) }

    /** The selected items, or the open folder when nothing is selected. */
    private fun folderTargets(): Set<Long> = _folder.value.selection.ifEmpty { setOf(currentParent()) }

    /** After an action on [targets]. A selection that the user made since then stays. */
    private fun deselect(targets: Set<Long>) = _folder.update { it.copy(selection = it.selection - targets) }

    /** Runs [block] with the nodes of [targets]. The folder link does not close before it ends. */
    private suspend fun withFolderNodes(targets: Set<Long>, block: (List<MegaNode>) -> Unit) = graph.mega.folderSessionLock.withLock {
        withContext(Dispatchers.IO) {
            checkFolder()
            block(targets.map { folderApi.getNodeByHandle(it) ?: throw MegaException(MegaError.API_ENOENT, "Item not found") })
        }
    }

    private fun checkFolder() =
        check(folderOwner == graph.mega.folderOwner.value) { "Reopen this folder link before continuing" }

    // Actions

    /**
     * Runs a download or an import in the app scope: it goes on, and its result shows, when the user
     * leaves the screen. One at a time: a second tap must not download or copy the same items again.
     */
    private fun act(block: suspend () -> Unit) {
        if (!_busy.compareAndSet(false, true)) return
        val release = album?.hold()
        graph.scope.launch(Dispatchers.Main) {
            try {
                catching { block() }.onFailure { graph.messenger.show(actionError(it)) }
            } finally {
                release?.invoke()
                _busy.value = false
            }
        }
    }

    private fun actionError(e: Throwable): String = when ((e as? MegaException)?.code) {
        MegaError.API_EOVERQUOTA -> res.getString(R.string.link_error_quota)
        else -> res.userMessage(e)
    }

    fun importTo(target: Long) {
        val ui = _ui.value
        val targets = folderTargets()
        act {
            val linked = ArrayList<MegaNode>()
            // First: authorized nodes stay valid when the folder link closes.
            if (ui is LinkUi.FolderLink) withFolderNodes(targets) { nodes ->
                nodes.mapTo(linked) {
                    folderApi.authorizeNode(it) ?: throw MegaException(MegaError.API_EACCESS, "Cannot import this linked item")
                }
            }
            val parent = withContext(Dispatchers.IO) { api.getNodeByHandle(target) }
                ?: throw MegaException(MegaError.API_ENOENT, "The destination folder is no longer available")
            when (ui) {
                is LinkUi.FileLink -> importFile(ui.item, parent)
                is LinkUi.FolderLink -> {
                    copy(linked, parent)
                    deselect(targets)
                }
                is LinkUi.AlbumLink -> {
                    album?.claim()
                    copy(ui.items.mapNotNull { albumNodes[it.id] }, parent)
                }
                else -> return@act
            }
            graph.messenger.show(res.getString(R.string.link_imported))
        }
    }

    private suspend fun importFile(item: PublicItem, parent: MegaNode) {
        // The import keeps the name of the node, not the name on screen.
        val name = fileNode?.name ?: item.name
        if (withContext(Dispatchers.IO) { api.getChildNode(parent, name) } != null) {
            throw MegaException(MegaError.API_EEXIST, "The destination already contains an item named ${item.name}")
        }
        api.await { importFileLink(link.url, parent, it) }
    }

    private suspend fun copy(nodes: List<MegaNode>, parent: MegaNode) {
        val left = nodes.filter { parent.handle to it.handle !in imported }
        graph.nodes.copyNodes(left, parent) { imported += parent.handle to it.handle }
        imported.clear()
    }

    /** Downloads into the download folder. The main SDK instance runs it, so it shows in Transfers. */
    fun download() {
        val ui = _ui.value
        val targets = folderTargets()
        act {
            val items = MegaDownloadItemList.createInstance()
            withContext(Dispatchers.IO) {
                val out = graph.files.downloadDir(graph.settings.current)
                when (ui) {
                    is LinkUi.FileLink -> fileNode?.let { items.addFile(it, out) }
                    is LinkUi.AlbumLink -> {
                        // A file with the album name gets a numbered folder; an existing album folder is used again.
                        val name = availableName(safeName(ui.name.ifBlank { "Album" }), folder = true) { File(out, it).isFile }
                        val albumDir = File(out, name).ensureDirectory()
                        ui.items.mapNotNull { albumNodes[it.id] }.forEach { items.addFile(it, albumDir) }
                    }
                    is LinkUi.FolderLink -> withFolderNodes(targets) { nodes -> nodes.forEach { items.addTree(it, out) } }
                    else -> Unit
                }
                if (items.size() > 0) start(items)
            }
            deselect(targets)
            val count = items.size()
            graph.messenger.show(
                if (count > 0) res.getQuantityString(R.plurals.download_started, count, count) else res.getString(R.string.empty_folder_title),
            )
        }
    }

    /** An album stays open until its last file has ended: the SDK asks for the address of a file only when its turn comes. */
    private suspend fun start(items: MegaDownloadItemList) {
        val release = album?.hold()
        try {
            album?.claim()
            graph.transfers.downloadPublic(items, release)
        } catch (e: Exception) {
            release?.invoke()
            throw e
        }
    }

    /** The file gets a safe name on disk: the person who shared it chose the name. */
    private fun MegaDownloadItemList.addFile(node: MegaNode, dir: File) =
        add(node, dir.absolutePath + File.separator, localFileName(node.name ?: "file"), Purpose.DOWNLOAD)

    /** Adds the files under [node] with their folder structure; each file is authorized for the main instance. */
    private fun MegaDownloadItemList.addTree(node: MegaNode, dir: File) {
        val queue = java.util.ArrayDeque<Pair<MegaNode, File>>()
        queue.add(node to dir)
        while (queue.isNotEmpty()) {
            // A new link or a logout waits for this walk.
            checkFolder()
            val (current, parent) = queue.removeFirst()
            if (current.isFile) {
                addFile(folderApi.authorizeNode(current) ?: throw IOException("Cannot access linked file"), parent)
                continue
            }
            val name = safeName(current.name.orEmpty().ifBlank { "Folder" })
            val sub = File(parent, availableName(name, folder = true) { File(parent, it).exists() })
            if (!sub.canonicalPath.startsWith(parent.canonicalPath + File.separator)) throw IOException("Invalid linked folder path")
            sub.ensureDirectory()
            folderApi.getChildren(current).forEach { queue.add(it to sub) }
        }
    }

    private fun safeName(name: String) = localFileName(name).replace(Regex("[:*?\"<>|]"), "_")

    /** Opens the file of a file link or an album element: in a viewer of the app, or in another app. */
    fun openItem(item: PublicItem) = if (AppNavigator.opensInApp(item.type, item.size)) view(item.id) else openOutside(item.id)

    /** Downloads the item into the cache and gives it to [ready]. */
    private fun view(id: Long) {
        wanted = id
        val node = publicNode(id) ?: return
        if (id in _preparing.value) return
        _preparing.update { it + (id to 0f) }
        viewJobs[id] = viewModelScope.launch {
            try {
                catching {
                    val target = File(File(dir, MegaApiJava.handleToBase64(node.handle)), localFileName(node.name.orEmpty()))
                    if (!withContext(Dispatchers.IO) { VerifiedFiles.contains(target, node.size) }) album?.claim()
                    val file = PreviewCache.fetchPublic(node, target, linksDir) { p ->
                        _preparing.update { if (id in it) it + (id to p) else it }
                    }
                    if (wanted == id) _ready.value = file
                }.onFailure { graph.messenger.show(res.userMessage(it)) }
            } finally {
                _preparing.update { it - id }
            }
        }
    }

    fun cancelView(id: Long) {
        viewJobs[id]?.cancel()
    }

    fun opened() {
        _ready.value = null
    }

    /**
     * Opens an item in another app. In the app scope: it also opens when the user left the link before
     * the download ended. [id] is the node handle (file and folder links) or the element id (albums).
     */
    fun openOutside(id: Long) {
        val inFolder = _ui.value is LinkUi.FolderLink
        graph.scope.launch(Dispatchers.Main) {
            catching {
                val node = if (inFolder) withContext(Dispatchers.IO) { folderApi.getNodeByHandle(id)?.let(folderApi::authorizeNode) } else publicNode(id)
                if (node == null) {
                    graph.messenger.show(res.getString(R.string.error_not_found))
                    if (inFolder) loadChildren()
                    return@launch
                }
                album?.claim()
                graph.opener.open(node.handle, node.name.orEmpty(), node.size, node)
            }.onFailure { graph.messenger.show(res.userMessage(it)) }
        }
    }

    /** Thumbnail (or preview when [large]) of a file or album element, cached on disk. */
    suspend fun image(id: Long, large: Boolean): File? = withContext(Dispatchers.IO) {
        val node = publicNode(id) ?: return@withContext null
        val usePreview = large && node.hasPreview() || !node.hasThumbnail()
        if (usePreview && !node.hasPreview()) return@withContext null
        val file = File(dir, MegaApiJava.handleToBase64(node.handle) + if (usePreview) ".p.jpg" else ".t.jpg")
        imageLocks.computeIfAbsent(file.name) { Mutex() }.withLock {
            if (file.length() > 0) return@withContext file
            val tmp = File(dir, file.name + ".part")
            val ok = catching {
                // Clear cache can have deleted the folder.
                dir.ensureDirectory()
                if (usePreview) api.await { getPreview(node, tmp.absolutePath, it) }
                else api.await { getThumbnail(node, tmp.absolutePath, it) }
            }.isSuccess
            if (ok && tmp.renameTo(file)) file else null.also { tmp.delete() }
        }
    }

    override fun onCleared() = close(graph, dir, folderOwner, album)

    private companion object {
        /** A large folder can load for minutes: only a load without progress for this time fails. */
        const val FETCH_STALL_MS = 180_000L

        /** Has only the values that it needs: it can wait for hours, and the nodes of the link must not stay in memory. */
        fun close(graph: AppGraph, dir: File, folderOwner: Long?, album: AlbumSession?) {
            // The decrypted copies must not stay after the link closes.
            graph.scope.launch(Dispatchers.IO) {
                PlaybackQueue.awaitGone { it.file?.startsWith(dir) == true }
                dir.deleteRecursively()
            }
            if (folderOwner != null) graph.scope.launch {
                PlaybackQueue.awaitGone { it.folderLink }
                graph.mega.closeFolder(folderOwner)
            }
            if (album != null) graph.scope.launch { album.close() }
        }
    }
}
