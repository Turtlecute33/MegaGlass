package app.megaglass.android.core.mega

import androidx.compose.runtime.Immutable
import app.megaglass.android.core.storage.SortOrder
import app.megaglass.android.core.storage.availableName
import app.megaglass.android.core.storage.displayName
import app.megaglass.android.core.storage.isOutdatedCopy
import app.megaglass.android.core.util.FileType
import app.megaglass.android.core.util.catching
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import nz.mega.sdk.MegaApiJava
import nz.mega.sdk.MegaCancelToken
import nz.mega.sdk.MegaError
import nz.mega.sdk.MegaNode
import nz.mega.sdk.MegaSearchFilter
import nz.mega.sdk.MegaShare

@Immutable
data class Crumb(val handle: Long, val name: String)

@Immutable
data class FolderInfo(val files: Int, val folders: Int, val size: Long, val versions: Int, val versionsSize: Long)

@Immutable
data class RecentBucket(
    val id: String,
    val timestamp: Long,
    /** Null when the actions are the user's own. */
    val userEmail: String?,
    val parentHandle: Long,
    val parentName: String,
    val isUpdate: Boolean,
    val isMedia: Boolean,
    val nodes: List<NodeItem>,
)

/** Where a search looks. */
enum class SearchScope(val sdkLocation: Int) {
    CLOUD(MegaApiJava.SEARCH_TARGET_ROOTNODE),
    INCOMING(MegaApiJava.SEARCH_TARGET_INSHARE),
    OUTGOING(MegaApiJava.SEARCH_TARGET_OUTSHARE),
    LINKS(MegaApiJava.SEARCH_TARGET_PUBLICLINK),
    ALL(MegaApiJava.SEARCH_TARGET_ALL),
}

/**
 * For the modification orders the SDK sorts folders by name, because folders have no
 * modification time. The app shows the creation date of a folder, so here folders sort by that
 * date. Folders stay before files, and items with the same time sort by name. Null for the
 * other orders, which need no change.
 */
fun SortOrder.dateComparator(): Comparator<NodeItem>? = when (this) {
    SortOrder.MODIFIED_DESC -> compareBy<NodeItem> { !it.isFolder }.thenByDescending { it.modified }
    SortOrder.MODIFIED_ASC -> compareBy<NodeItem> { !it.isFolder }.thenBy { it.modified }
    else -> null
}?.thenBy(String.CASE_INSENSITIVE_ORDER) { it.name }

/** The items in [order], with folders by date for the modification orders (see dateComparator). */
fun List<NodeItem>.sortedFor(order: SortOrder): List<NodeItem> = order.dateComparator()?.let(::sortedWith) ?: this

/**
 * The SDK order for a full list that goes through [sortedFor]: none for the modification orders,
 * because the app sorts these lists itself. A list in pages needs [SortOrder.sdkOrder].
 */
val SortOrder.listOrder: Int get() = if (dateComparator() != null) MegaApiJava.ORDER_NONE else sdkOrder

/** [SortOrder.sdkOrder] for a list of folders only: by creation date for the modification orders (see [dateComparator]). */
private val SortOrder.folderOrder: Int get() = when (this) {
    SortOrder.MODIFIED_DESC -> MegaApiJava.ORDER_CREATION_DESC
    SortOrder.MODIFIED_ASC -> MegaApiJava.ORDER_CREATION_ASC
    else -> sdkOrder
}

/** The upper time limit of a search that has only a lower one, in seconds since epoch. */
private const val MAX_TIME = Long.MAX_VALUE / 1000

/**
 * The SDK queries of a search: true for the folders, false for the files, null for both in one
 * query. The date of a folder is its creation date, and one SDK query cannot use that date for
 * folders and the modification date for files. So a search [byDate] reads the folders first and
 * then the files. A [filesOnly] type filter finds no folders.
 */
internal fun searchParts(foldersOnly: Boolean, filesOnly: Boolean, byDate: Boolean): List<Boolean?> = when {
    foldersOnly -> listOf(true)
    byDate && !filesOnly -> listOf(true, false)
    else -> listOf(null)
}

/**
 * Reads [page] (offset to items) page by page and keeps the items that pass [keep], until
 * [limit] items are kept or a page has fewer than [limit] items (the last page). The items
 * stay in the page order (MEGAGLASS-UX-009).
 */
internal inline fun <T> keptPages(limit: Long, page: (offset: Long) -> List<T>, keep: (T) -> Boolean): List<T> {
    val out = ArrayList<T>()
    var offset = 0L
    while (out.size < limit) {
        val items = page(offset)
        items.filterTo(out, keep)
        if (items.size < limit) break
        offset += limit
    }
    return out.take(limit.toInt())
}

/**
 * Runs a blocking SDK query that takes a cancel token. The SDK holds its lock for the whole
 * query, so a query that nobody waits for any more (a cancelled coroutine) must stop.
 */
suspend fun <T> cancellable(query: (MegaCancelToken) -> T): T = coroutineScope {
    val token = MegaCancelToken.createInstance()
    val watcher = launch(start = CoroutineStart.UNDISPATCHED) {
        try { awaitCancellation() } finally { token.cancel() }
    }
    try { query(token) } finally { watcher.cancel() }
}

/** File and folder operations. Every call runs on Dispatchers.IO. */
class NodeRepository(private val mega: Mega) {

    private val api: MegaApiJava get() = mega.api

    val changes: Flow<NodeChange> get() = mega.nodes

    // The top folders stay the same in a session. The screens read them on the main thread, where
    // an SDK read could wait for a search or another long query.
    @Volatile var rootHandle: Long = Mega.INVALID_HANDLE
        private set
    @Volatile var rubbishHandle: Long = Mega.INVALID_HANDLE
        private set
    @Volatile var vaultHandle: Long = Mega.INVALID_HANDLE
        private set

    /** Reads the top folders after the node tree loaded, before a screen shows. Call off the main thread. */
    fun loadRoots() {
        rootHandle = api.rootNode?.handle ?: Mega.INVALID_HANDLE
        rubbishHandle = api.rubbishNode?.handle ?: Mega.INVALID_HANDLE
        vaultHandle = api.vaultNode?.handle ?: Mega.INVALID_HANDLE
    }

    private suspend fun <T> io(block: suspend () -> T): T = withContext(Dispatchers.IO) { block() }

    private fun require(handle: Long): MegaNode =
        api.getNodeByHandle(handle) ?: throw MegaException(MegaError.API_ENOENT, "Item not found")

    suspend fun node(handle: Long): MegaNode? = io { api.getNodeByHandle(handle) }

    suspend fun item(handle: Long): NodeItem? = io { api.getNodeByHandle(handle)?.toItem(api, withCounts = false) }

    suspend fun children(parent: Long, order: SortOrder, showHidden: Boolean): List<NodeItem> = io {
        val node = require(parent)
        val inherited = parent != rootHandle && api.isSensitiveInherited(node)
        // A child has the access of its parent, except a nested incoming share: one SDK call
        // for the folder, not one for each child (MEGAGLASS-PERF-007).
        val access = api.getAccess(node)
        api.getChildren(node, order.listOrder)
            .asSequence()
            .filter { showHidden || inherited || !it.isMarkedSensitive }
            .map { it.toItem(api, access = if (it.isInShare) null else access) }
            .toList()
            .sortedFor(order)
    }

    /** Folder chain from the top (Cloud drive, Rubbish bin, or an incoming share) to [handle]. */
    suspend fun path(handle: Long): List<Crumb> = io {
        val out = ArrayList<Crumb>()
        var n: MegaNode? = api.getNodeByHandle(handle)
        while (n != null) {
            out += Crumb(n.handle, displayName(n.name ?: ""))
            if (n.isInShare) break
            n = api.getParentNode(n)
        }
        out.reverse()
        out
    }

    suspend fun createFolder(parent: Long, name: String): Long = io {
        api.await { createFolder(name, require(parent), it) }.nodeHandle
    }

    suspend fun rename(handle: Long, name: String) = io {
        val node = require(handle)
        val other = api.getParentNode(node)?.let { api.getChildNode(it, name) }
        if (other != null && other.handle != handle) {
            throw MegaException(MegaError.API_EEXIST, "The folder already contains an item named ${displayName(name)}")
        }
        api.await { renameNode(node, name, it) }
    }

    suspend fun move(handles: Collection<Long>, target: Long) = io {
        val dest = require(target)
        val used = HashSet<String>()
        val planned = handles.distinct().map(::require).map { node ->
            val name = node.name ?: throw MegaException(MegaError.API_EARGS, "Item has no name")
            val existing = api.getChildNode(dest, name)
            if (existing != null && existing.handle != node.handle) {
                throw MegaException(MegaError.API_EEXIST, "The destination already contains an item named ${displayName(name)}")
            }
            // Of two selected items with the same name, the second one gets a free name, as in a copy.
            val free = availableName(name, node.isFolder) { it in used || it != name && api.getChildNode(dest, it) != null }.also { used += it }
            node to free.takeIf { it != name }
        }
        batched(planned) { (node, name) -> moveTo(node, dest, name) }
    }

    /** Moves [node] into [dest], with a new name when [name] is not null. */
    private suspend fun moveTo(node: MegaNode, dest: MegaNode, name: String?) {
        if (name != null) api.await { moveNode(node, dest, name, it) } else api.await { moveNode(node, dest, it) }
    }

    suspend fun copy(handles: Collection<Long>, target: Long) = io {
        copyNodes(topLevel(handles).map(::require), require(target))
    }

    /** [handles] without the items inside a folder that is also in [handles] (see [withoutNested]). */
    suspend fun topLevel(handles: Collection<Long>): List<Long> = io {
        withoutNested(handles.distinct()) { api.getNodeByHandle(it)?.parentHandle }
    }

    /**
     * Copies [nodes] into [dest] without replacing an item there. Also public (link) nodes.
     * [onCopied] gets each node after its copy is done, on several threads.
     */
    suspend fun copyNodes(nodes: List<MegaNode>, dest: MegaNode, onCopied: (MegaNode) -> Unit = {}) = io {
        val used = HashSet<String>()
        // Every name is chosen before the first request: a copy in flight is not a child yet.
        val planned = nodes.map { node ->
            node to availableName(node.name.orEmpty(), node.isFolder) { it in used || api.getChildNode(dest, it) != null }.also { used += it }
        }
        batched(planned) { (node, name) ->
            api.await { copyNode(node, dest, name, it) }
            onCopied(node)
        }
    }

    suspend fun moveToRubbish(handles: Collection<Long>) = io {
        moveNodesToRubbish(topLevel(handles).map(::require))
    }

    /** Moves [nodes] to the Rubbish bin. [onMoved] gets the handle of each node after it moved. */
    private suspend fun moveNodesToRubbish(nodes: List<MegaNode>, onMoved: (Long) -> Unit = {}) {
        val dest = require(rubbishHandle)
        // The user's own nodes keep their names, so a copy from a share must not use one of them.
        val used = nodes.filter { api.getAccess(it) >= MegaShare.ACCESS_OWNER }.mapTo(HashSet()) { it.name.orEmpty() }
        val planned = nodes.map { node ->
            // Across share boundaries the SDK uses copy-delete, which can overwrite a file in the
            // target. Preserve existing trash entries with a distinct target name. An ordinary
            // same-account move (null) retains the node and permits duplicate names.
            val name = if (api.getAccess(node) < MegaShare.ACCESS_OWNER) {
                availableName(node.name.orEmpty(), node.isFolder) { it in used || api.getChildNode(dest, it) != null }.also { used += it }
            } else null
            node to name
        }
        batched(planned) { (node, name) ->
            moveTo(node, dest, name)
            onMoved(node.handle)
        }
    }

    /**
     * Clean Up: moves the files in [handles] to the Rubbish bin. A file that is gone or already in
     * the Rubbish bin is skipped. [onMoved] gets the handle of each file after it moved. Returns
     * the number of files that moved.
     */
    suspend fun cleanUpToRubbish(handles: Collection<Long>, onMoved: (Long) -> Unit): Int = io {
        val live = handles.distinct().mapNotNull { api.getNodeByHandle(it) }
            .filter { it.isFile && !api.isInRubbish(it) }
        moveNodesToRubbish(live, onMoved)
        live.size
    }

    /**
     * Clean Up: every file in the tree of [folder], with the same hidden filter as [children].
     * [onProgress] gets the number of files found so far. Stops when the coroutine is cancelled.
     */
    suspend fun cleanUpScan(folder: Long, showHidden: Boolean, onProgress: (Int) -> Unit): List<CleanUpFile> = io {
        val start = require(folder)
        val startInherited = folder != rootHandle && api.isSensitiveInherited(start)
        val out = ArrayList<CleanUpFile>()
        // Folder, its path from the start folder, and whether it is hidden by a parent.
        val pending = ArrayDeque<Triple<MegaNode, List<String>, Boolean>>()
        pending.add(Triple(start, emptyList(), startInherited))
        while (pending.isNotEmpty()) {
            currentCoroutineContext().ensureActive()
            val (dir, names, inherited) = pending.removeLast()
            val path = names.joinToString("/")
            for (child in api.getChildren(dir, MegaApiJava.ORDER_NONE)) {
                if (!showHidden && !inherited && child.isMarkedSensitive) continue
                if (child.isFolder) {
                    pending.add(Triple(child, names + displayName(child.name ?: ""), inherited))
                } else if (child.isFile) {
                    val name = displayName(child.name ?: "")
                    out += CleanUpFile(
                        handle = child.handle,
                        name = name,
                        kind = FileType.of(name),
                        size = child.size,
                        modified = child.modificationTime,
                        duration = child.duration,
                        path = path,
                        depth = names.size,
                        hasThumbnail = child.hasThumbnail(),
                        width = child.width,
                        height = child.height,
                        fingerprint = child.fingerprint,
                        created = child.creationTime,
                    )
                }
            }
            onProgress(out.size)
        }
        // A file that moved to another folder during the scan is there twice.
        out.distinctBy { it.handle }
    }

    suspend fun deletePermanently(handles: Collection<Long>) = forEach(handles) { node ->
        api.await { remove(node, it) }
    }

    /** A restored item, also from another device, must not be deleted or moved with the rest of a selection. */
    private fun checkInRubbish(node: MegaNode) {
        if (!api.isInRubbish(node)) throw MegaException(MegaError.API_EARGS, "An item is no longer in the rubbish bin")
    }

    /** Deletes items in the Rubbish bin; nothing when one of them is no longer there at the start. */
    suspend fun deleteFromRubbish(handles: Collection<Long>) = io {
        val selected = topLevel(handles).map(::require)
        selected.forEach(::checkInRubbish)
        batched(selected) { node ->
            checkInRubbish(node)
            api.await { remove(node, it) }
        }
    }

    /** Moves items out of the Rubbish bin to where they were, or to Cloud drive; nothing when one of them is no longer there at the start. */
    suspend fun restore(handles: Collection<Long>) = io {
        var left = topLevel(handles)
        left.map(::require).forEach(::checkInRubbish)
        val used = HashMap<Long, MutableSet<String>>()
        while (left.isNotEmpty()) {
            val first = restoreFirst(left, { api.getNodeByHandle(it)?.restoreHandle }, { api.getNodeByHandle(it)?.parentHandle })
            val planned = first.map(::require).map { node ->
                val original = api.getNodeByHandle(node.restoreHandle)
                val dest = original?.takeIf { !api.isInRubbish(it) && api.getAccess(it) >= MegaShare.ACCESS_READWRITE } ?: require(rootHandle)
                // Into an incoming share the SDK uses copy-delete, which replaces a file of the same
                // name there. Restore under a distinct name, as moveToRubbish does.
                val name = if (api.getAccess(dest) < MegaShare.ACCESS_OWNER) {
                    val taken = used.getOrPut(dest.handle) { HashSet() }
                    availableName(node.name.orEmpty(), node.isFolder) { it in taken || api.getChildNode(dest, it) != null }.also { taken += it }
                } else null
                Triple(node, dest, name)
            }
            batched(planned) { (node, dest, name) ->
                checkInRubbish(node)
                moveTo(node, dest, name)
            }
            left = left - first.toSet()
        }
    }

    suspend fun emptyRubbish() {
        io { api.await { cleanRubbishBin(it) } }
    }

    suspend fun setFavourite(handles: Collection<Long>, favourite: Boolean) = forEach(handles) { node ->
        api.await { setNodeFavourite(node, favourite, it) }
    }

    /** [label] is MegaNode.NODE_LBL_*; 0 removes the label. */
    suspend fun setLabel(handles: Collection<Long>, label: Int) = forEach(handles) { node ->
        if (label == 0) api.await { resetNodeLabel(node, it) } else api.await { setNodeLabel(node, label, it) }
    }

    suspend fun setHidden(handles: Collection<Long>, hidden: Boolean) = forEach(handles) { node ->
        api.await { setNodeSensitive(node, hidden, it) }
    }

    suspend fun setDescription(handle: Long, description: String) {
        io { api.await { setNodeDescription(require(handle), description.ifBlank { null }, it) } }
    }

    /** The public link of the node; creates it when there is none. */
    suspend fun exportLink(handle: Long): String = io {
        val node = require(handle)
        if (node.isExpired) throw MegaException(MegaError.API_EEXPIRED, "The link expired. Remove the link, then share it again.")
        // Keep the expiry date of an existing link: an export without a date makes the link permanent.
        val expires = node.expirationTime
        val request = if (expires > 0) api.await { exportNode(node, expires.toInt(), it) } else api.await { exportNode(node, it) }
        request.link
    }

    suspend fun disableLink(handles: Collection<Long>) = forEach(handles) { node ->
        api.await { disableExport(node, it) }
    }

    /** All versions of a file, newest first. [handle] can be any version (a restore makes a new current one). */
    suspend fun versions(handle: Long): List<NodeItem> = io {
        var node = require(handle)
        // A previous version is a child of the version after it.
        while (true) node = api.getParentNode(node)?.takeIf { it.isFile } ?: break
        api.getVersions(node).map { it.toItem(api, withCounts = false) }
    }

    /** The [handles] of offline copies that are outdated (see isOutdatedCopy). None while the node tree is not loaded. */
    suspend fun outdated(handles: Collection<Long>): Set<Long> = io {
        if (api.rootNode == null) return@io emptySet()
        handles.filterTo(HashSet()) { h -> isOutdatedCopy(api.getNodeByHandle(h)?.let { api.getParentNode(it)?.isFile == true }) }
    }

    suspend fun versionCount(handle: Long): Int = io {
        api.getNodeByHandle(handle)?.let { api.getNumVersions(it) } ?: 0
    }

    suspend fun restoreVersion(handle: Long) {
        io { api.await { restoreVersion(require(handle), it) } }
    }

    suspend fun removeVersion(handle: Long) {
        io { api.await { removeVersion(require(handle), it) } }
    }

    suspend fun removeAllVersions() {
        io { api.await { removeVersions(it) } }
    }

    suspend fun folderInfo(handle: Long): FolderInfo = io {
        api.await { getFolderInfo(require(handle), it) }.keepAlive { r ->
            val info = r.megaFolderInfo
            FolderInfo(info.numFiles, info.numFolders, info.currentSize, info.numVersions, info.versionsSize)
        }
    }

    /**
     * Searches by name. [category] is MegaApiJava.FILE_TYPE_* (or FILE_TYPE_DEFAULT for all).
     * [parent] limits the search to one folder tree.
     */
    suspend fun search(
        query: String,
        scope: SearchScope = SearchScope.CLOUD,
        category: Int = MegaApiJava.FILE_TYPE_DEFAULT,
        parent: Long? = null,
        modifiedAfter: Long = 0,
        foldersOnly: Boolean = false,
        favouritesOnly: Boolean = false,
        order: SortOrder = SortOrder.NAME_ASC,
        showHidden: Boolean = false,
        limit: Long = 0,
    ): List<NodeItem> = io {
        // SEARCH_TARGET_ALL also covers the Rubbish bin; deleted items do not belong in the results.
        val keep = { n: MegaNode -> parent != null || scope != SearchScope.ALL || !api.isInRubbish(n) }
        val byDate = modifiedAfter > 0 || limit > 0 && order.dateComparator() != null
        val nodes = searchParts(foldersOnly, category != MegaApiJava.FILE_TYPE_DEFAULT, byDate).flatMap { folders ->
            val filter = MegaSearchFilter.createInstance()
            if (query.isNotBlank()) filter.byName(query.trim())
            if (parent != null) filter.byLocationHandle(parent) else filter.byLocation(scope.sdkLocation)
            if (category != MegaApiJava.FILE_TYPE_DEFAULT) filter.byCategory(category)
            if (folders != null) filter.byNodeType(if (folders) MegaNode.TYPE_FOLDER else MegaNode.TYPE_FILE)
            if (favouritesOnly) filter.byFavourite(MegaSearchFilter.BOOL_FILTER_ONLY_TRUE)
            // ONLY_TRUE excludes sensitive nodes and nodes in sensitive folders (ONLY_FALSE returns only sensitive ones).
            if (!showHidden) filter.bySensitivity(MegaSearchFilter.BOOL_FILTER_ONLY_TRUE)
            if (modifiedAfter > 0) {
                if (folders == true) filter.byCreationTime(modifiedAfter, MAX_TIME) else filter.byModificationTime(modifiedAfter, MAX_TIME)
            }
            if (limit > 0) {
                // The next pages take the place of the removed Rubbish bin matches (MEGAGLASS-UX-009).
                val sdkOrder = if (folders == true) order.folderOrder else order.sdkOrder
                keptPages(limit, { offset ->
                    cancellable { token -> api.search(filter, sdkOrder, token, nz.mega.sdk.MegaSearchPage.createInstance(offset, limit)) }
                }, keep)
            } else {
                cancellable { token -> api.search(filter, order.listOrder, token, null) }.filter(keep)
            }
        }.distinctBy { it.handle } // A new node between two pages moves the offset: an item can come twice.
        val shown = if (limit > 0) nodes.take(limit.toInt()) else nodes
        shown.map { it.toItem(api) }.sortedFor(order)
    }

    suspend fun favourites(order: SortOrder, showHidden: Boolean): List<NodeItem> =
        search("", scope = SearchScope.CLOUD, favouritesOnly = true, showHidden = showHidden, order = order)

    suspend fun recents(days: Long = 30, maxNodes: Long = 500, showHidden: Boolean): List<RecentBucket> = io {
        val request = api.await { getRecentActionsAsync(days, maxNodes, !showHidden, it) }
        request.keepAlive { r -> r.recentActions?.let { toBuckets(it) } } ?: emptyList()
    }

    private fun toBuckets(list: nz.mega.sdk.MegaRecentActionBucketList): List<RecentBucket> {
        val me = api.myEmail
        return (0 until list.size()).map { i ->
            val b = list.get(i)
            val nodes = b.nodes
            val items = (0 until nodes.size()).map { nodes.get(it).toItem(api, withCounts = false) }
            val parent = api.getNodeByHandle(b.parentHandle)
            RecentBucket(
                id = b.id ?: "$i",
                timestamp = b.timestamp,
                userEmail = b.userEmail?.takeIf { it != me },
                parentHandle = b.parentHandle,
                parentName = displayName(parent?.name ?: ""),
                isUpdate = b.isUpdate,
                isMedia = b.isMedia,
                nodes = items,
            )
        }
    }

    suspend fun publicLinks(order: SortOrder, showHidden: Boolean): List<NodeItem> = io {
        api.getPublicLinks(order.listOrder)
            .filter { showHidden || !it.isMarkedSensitive && !api.isSensitiveInherited(it) }
            .map { it.toItem(api) }
            .sortedFor(order)
    }

    /** Runs [action] for every node concurrently; the SDK pipelines the requests. */
    private suspend fun forEach(handles: Collection<Long>, action: suspend (MegaNode) -> Unit) = io {
        // Validate the entire selection before any mutation; vanished nodes must not count as success.
        batched(handles.distinct().map(::require), action)
    }

    /**
     * Bounded concurrency: a large selection must not start thousands of requests at once. After an
     * error the requests of the same batch still finish: the SDK cannot take them back, so their
     * results count.
     */
    suspend fun <T> batched(items: List<T>, action: suspend (T) -> Unit) = coroutineScope {
        for (batch in items.chunked(8)) batch.map { item -> async { catching { action(item) } } }.awaitAll().forEach { it.getOrThrow() }
    }
}
