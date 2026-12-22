package app.megaglass.android.feature.drive

import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage

import androidx.annotation.DrawableRes
import androidx.annotation.StringRes
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.ListItem
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.pluralStringResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import app.megaglass.android.AppGraph
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.mega.NodeItem
import app.megaglass.android.feature.shared.ShareFolderSheet
import app.megaglass.android.ui.components.ConfirmDialog
import app.megaglass.android.ui.components.Ic
import app.megaglass.android.ui.components.NodeThumbnail
import app.megaglass.android.ui.components.StorageAccess
import app.megaglass.android.ui.components.TextInputDialog
import app.megaglass.android.ui.components.copySensitive
import app.megaglass.android.ui.components.invalidNameError
import app.megaglass.android.ui.components.labelColor
import app.megaglass.android.ui.components.labelName
import app.megaglass.android.ui.components.rememberDialogAllowed
import app.megaglass.android.ui.components.rememberStorageAccess
import app.megaglass.android.ui.components.subtitle
import app.megaglass.android.ui.nav.AppNavigator
import app.megaglass.android.ui.nav.CleanUp
import app.megaglass.android.ui.nav.LocalNavigator
import app.megaglass.android.ui.nav.NodeInfo
import app.megaglass.android.ui.nav.Versions
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import nz.mega.sdk.MegaApiJava
import nz.mega.sdk.MegaNode
import nz.mega.sdk.MegaShare

/** Where the nodes are shown; decides which actions make sense. */
enum class NodeContext { CLOUD, INCOMING, OUTGOING, LINKS, RUBBISH, BACKUPS, SEARCH }

enum class NodeAction(@StringRes val label: Int, @DrawableRes val icon: Int, val destructive: Boolean = false) {
    INFO(R.string.action_info, R.drawable.ic_info),
    DOWNLOAD(R.string.action_download, R.drawable.ic_download),
    OFFLINE(R.string.action_offline, R.drawable.ic_offline_pin),
    REMOVE_OFFLINE(R.string.offline_remove, R.drawable.ic_offline_pin),
    GET_LINK(R.string.action_get_link, R.drawable.ic_link),
    REMOVE_LINK(R.string.action_remove_link, R.drawable.ic_link_off),
    SHARE_FOLDER(R.string.action_share_folder, R.drawable.ic_folder_shared),
    SEND(R.string.action_send, R.drawable.ic_share),
    OPEN_WITH(R.string.action_open_with, R.drawable.ic_open_in_new),
    RENAME(R.string.action_rename, R.drawable.ic_drive_file_rename_outline),
    MOVE(R.string.action_move, R.drawable.ic_drive_file_move),
    COPY(R.string.action_copy, R.drawable.ic_content_copy),
    VERSIONS(R.string.action_versions, R.drawable.ic_history),
    CLEAN_UP(R.string.action_clean_up, R.drawable.ic_cleaning_services),
    FAVOURITE(R.string.action_favourite, R.drawable.ic_star),
    UNFAVOURITE(R.string.action_unfavourite, R.drawable.ic_star_fill),
    HIDE(R.string.action_hide, R.drawable.ic_visibility_off),
    UNHIDE(R.string.action_unhide, R.drawable.ic_visibility),
    LEAVE_SHARE(R.string.action_leave_share, R.drawable.ic_logout, destructive = true),
    RUBBISH(R.string.action_rubbish, R.drawable.ic_delete, destructive = true),
    RESTORE(R.string.action_restore, R.drawable.ic_settings_backup_restore),
    DELETE(R.string.action_delete_forever, R.drawable.ic_delete_forever, destructive = true),
}

/** Actions for one item in the menu sheet, in display order. */
fun actionsFor(item: NodeItem, context: NodeContext, versions: Int): List<NodeAction> {
    val own = item.access >= MegaShare.ACCESS_OWNER
    val full = item.access >= MegaShare.ACCESS_FULL
    val list = mutableListOf(NodeAction.INFO)
    when (context) {
        NodeContext.RUBBISH -> return list + listOf(NodeAction.RESTORE, NodeAction.DELETE)
        NodeContext.BACKUPS -> return list + listOf(NodeAction.DOWNLOAD, NodeAction.OFFLINE, NodeAction.COPY) +
            if (item.isFolder) emptyList() else listOf(NodeAction.SEND, NodeAction.OPEN_WITH)
        else -> Unit
    }
    if (own) list += if (item.isFavourite) NodeAction.UNFAVOURITE else NodeAction.FAVOURITE
    list += NodeAction.DOWNLOAD
    list += NodeAction.OFFLINE
    if (own && !item.isTakenDown) {
        list += NodeAction.GET_LINK
        if (item.isExported) list += NodeAction.REMOVE_LINK
    }
    if (own && item.isFolder) list += NodeAction.SHARE_FOLDER
    if (!item.isFolder) {
        list += NodeAction.SEND
        list += NodeAction.OPEN_WITH
    }
    if (full) list += NodeAction.RENAME
    if (own) list += NodeAction.MOVE
    list += NodeAction.COPY
    if (!item.isFolder && versions > 1) list += NodeAction.VERSIONS
    if (item.isFolder && full && (context == NodeContext.CLOUD || context == NodeContext.INCOMING)) list += NodeAction.CLEAN_UP
    if (own) list += if (item.isSensitive) NodeAction.UNHIDE else NodeAction.HIDE
    if (item.isShareRoot) list += NodeAction.LEAVE_SHARE
    // The SDK cannot move the root of an incoming share; Leave share removes it.
    if (full && !item.isShareRoot) list += NodeAction.RUBBISH
    return list
}

/** The top folder of an incoming share. */
internal val NodeItem.isShareRoot get() = isInShare && parentHandle == MegaApiJava.INVALID_HANDLE

/**
 * Node actions with their dialogs, shared by every screen that lists cloud nodes.
 * Call [NodeActionsHost] once in the screen to render the sheet and the dialogs.
 */
@Stable
class NodeActionsState internal constructor(
    val context: NodeContext,
    private val graph: AppGraph,
    private val scope: CoroutineScope,
    private val navigator: AppNavigator,
    internal val storage: StorageAccess,
    private val onDone: () -> Unit,
) {
    internal var sheetItem by mutableStateOf<NodeItem?>(null)
    internal var sheetVersions by mutableStateOf(0)
    internal var renaming by mutableStateOf<NodeItem?>(null)
    internal var picking by mutableStateOf<Pair<NodeAction, List<NodeItem>>?>(null)
    internal var confirming by mutableStateOf<Pair<NodeAction, List<NodeItem>>?>(null)
    internal var linkFor by mutableStateOf<NodeItem?>(null)
    internal var shareFolder by mutableStateOf<NodeItem?>(null)

    private val nodes get() = graph.nodes
    private val messenger get() = graph.messenger
    private val res get() = graph.context.resources
    private fun str(id: Int) = res.getString(id)

    fun openMenu(item: NodeItem) {
        sheetItem = item
        sheetVersions = 0
        if (!item.isFolder) scope.launch {
            catching { nodes.versionCount(item.handle) }.onSuccess { versions ->
                if (sheetItem?.handle == item.handle) sheetVersions = versions
            }.onFailure { messenger.show(res.userMessage(it)) }
        }
    }

    /**
     * App scope: a batch must not stop after its first requests when the user leaves the screen,
     * and its result or error must still show.
     */
    private fun launch(block: suspend () -> Unit) = graph.scope.launch(Dispatchers.Main) {
        catching { block() }.onFailure { messenger.show(res.userMessage(it)) }
    }

    /**
     * [onDone] clears the selection. It comes before the requests, so that a second tap cannot repeat
     * the action and its end cannot clear a new selection. Move and copy call it at the end: after
     * a name conflict the user chooses another folder for the same items.
     */
    fun run(action: NodeAction, items: List<NodeItem>) {
        if (items.isEmpty()) return
        val handles = items.map { it.handle }
        when (action) {
            NodeAction.INFO -> NodeInfo(items.first().handle).let { if (navigator.currentRoute != it) navigator.navigate(it) }
            NodeAction.VERSIONS -> navigator.navigate(Versions(items.first().handle))
            NodeAction.CLEAN_UP -> navigator.navigate(CleanUp(items.first().handle))
            NodeAction.DOWNLOAD -> storage.ensure {
                launch {
                    val dir = withContext(Dispatchers.IO) { graph.files.downloadDir(graph.settings.current) }
                    graph.transfers.download(nodes.topLevel(handles), dir)
                    messenger.show(res.getQuantityString(R.plurals.download_started, items.size, items.size))
                }
                onDone()
            }
            NodeAction.OFFLINE -> {
                onDone()
                launch {
                    graph.offline.makeAvailable(handles)
                    messenger.show(str(R.string.offline_started))
                }
            }
            NodeAction.REMOVE_OFFLINE -> {
                onDone()
                launch {
                    graph.offline.remove(handles)
                    messenger.show(str(R.string.offline_removed))
                }
            }
            NodeAction.GET_LINK -> linkFor = items.first()
            NodeAction.SHARE_FOLDER -> shareFolder = items.first()
            NodeAction.SEND -> {
                onDone()
                launch { graph.opener.share(items.filter { !it.isFolder }.map { Triple(it.handle, it.name, it.size) }) }
            }
            NodeAction.OPEN_WITH -> launch { items.first().let { graph.opener.open(it.handle, it.name, it.size) } }
            NodeAction.RENAME -> renaming = items.first()
            NodeAction.MOVE, NodeAction.COPY -> picking = action to items
            NodeAction.FAVOURITE, NodeAction.UNFAVOURITE -> {
                onDone()
                launch { nodes.setFavourite(handles, action == NodeAction.FAVOURITE) }
            }
            NodeAction.HIDE, NodeAction.UNHIDE -> {
                onDone()
                launch {
                    nodes.setHidden(handles, action == NodeAction.HIDE)
                    if (action == NodeAction.HIDE) messenger.show(str(R.string.hidden_done))
                }
            }
            // Items of an incoming share go for all its members, with no undo (MEGAGLASS-UX-012). In the
            // Rubbish bin MEGA removes the links and shares of an item, and a restore does not bring them back.
            NodeAction.RUBBISH ->
                if (items.any { it.access < MegaShare.ACCESS_OWNER || it.isExported || it.isOutShare }) confirming = action to items
                else moveToRubbish(items)
            // A removed link stops working for everyone who has it.
            NodeAction.REMOVE_LINK -> confirming = action to items.filter { it.isExported && !it.isTakenDown }
            NodeAction.LEAVE_SHARE, NodeAction.DELETE -> confirming = action to items
            NodeAction.RESTORE -> {
                onDone()
                launch {
                    nodes.restore(handles)
                    messenger.show(res.getQuantityString(R.plurals.restored, items.size, items.size))
                }
            }
        }
    }

    private fun moveToRubbish(items: List<NodeItem>) {
        onDone()
        launch {
            // An item inside a moved folder goes with it, and comes back with it.
            val top = nodes.topLevel(items.map { it.handle })
            nodes.moveToRubbish(top)
            val text = res.getQuantityString(R.plurals.moved_to_rubbish, items.size, items.size)
            // From an incoming share the SDK copies the items to the Rubbish bin and deletes the
            // originals, so the handles change and an undo cannot find them.
            if (items.any { it.access < MegaShare.ACCESS_OWNER }) messenger.show(text)
            else messenger.show(text, str(R.string.undo)) { launch { nodes.restore(top) } }
        }
    }

    internal fun confirmed(action: NodeAction, items: List<NodeItem>) {
        if (action == NodeAction.RUBBISH) return moveToRubbish(items)
        val handles = items.map { it.handle }
        launch {
            when (action) {
                NodeAction.DELETE -> nodes.deleteFromRubbish(handles)
                // Removing the root of an incoming share leaves the share.
                NodeAction.LEAVE_SHARE -> nodes.deletePermanently(handles)
                NodeAction.REMOVE_LINK -> {
                    nodes.disableLink(handles)
                    messenger.show(str(R.string.link_removed))
                }
                else -> Unit
            }
            onDone()
        }
    }

    internal fun picked(action: NodeAction, items: List<NodeItem>, target: Long) = launch {
        val handles = items.map { it.handle }
        if (action == NodeAction.MOVE) nodes.move(handles, target) else nodes.copy(handles, target)
        messenger.show(
            res.getQuantityString(
                if (action == NodeAction.MOVE) R.plurals.moved else R.plurals.copied, items.size, items.size,
            ),
        )
        onDone()
    }

    internal fun rename(item: NodeItem, name: String) = launch { nodes.rename(item.handle, name) }

    internal fun setLabel(item: NodeItem, label: Int) = launch { nodes.setLabel(listOf(item.handle), label) }

    internal fun copyText(text: String) {
        copySensitive(graph.context, text, expire = true)
        messenger.show(str(R.string.security_copied_secret))
    }

    internal fun shareText(text: String) = graph.opener.shareText(text)

    /** Downloads into the default folder, for screens with their own download button. */
    fun download(items: List<NodeItem>) = run(NodeAction.DOWNLOAD, items)
}

@Composable
fun rememberNodeActions(context: NodeContext, onDone: () -> Unit = {}): NodeActionsState {
    val graph = MegaGlassApp.graph
    val scope = rememberCoroutineScope()
    val navigator = LocalNavigator.current
    val storage = rememberStorageAccess()
    return remember(context) { NodeActionsState(context, graph, scope, navigator, storage, onDone) }
}

@Composable
fun NodeActionsHost(state: NodeActionsState) {
    state.sheetItem?.let { item ->
        NodeSheet(item, state) { state.sheetItem = null }
    }
    state.renaming?.let { item ->
        val invalid = stringResource(R.string.invalid_name)
        TextInputDialog(
            title = stringResource(R.string.action_rename),
            label = stringResource(R.string.name),
            confirmLabel = stringResource(R.string.action_rename),
            initial = item.name,
            selectBaseName = !item.isFolder,
            onConfirm = { state.rename(item, it) },
            onDismiss = { state.renaming = null },
            validate = { invalidNameError(it, invalid) ?: if (it == item.name) "" else null },
        )
    }
    state.picking?.let { (action, items) ->
        FolderPickerDialog(
            title = pluralStringResource(if (action == NodeAction.MOVE) R.plurals.move_items else R.plurals.copy_items, items.size, items.size),
            confirmLabel = stringResource(if (action == NodeAction.MOVE) R.string.move_here else R.string.copy_here),
            exclude = items.filter { it.isFolder }.map { it.handle }.toSet(),
            // Moving into the folder the items are already in does nothing.
            disabled = if (action == NodeAction.MOVE) items.map { it.parentHandle }.distinct().singleOrNull() else null,
            start = items.first().parentHandle,
            onPick = { target -> state.picked(action, items, target) },
            onDismiss = { state.picking = null },
        )
    }
    state.confirming?.let { (action, items) ->
        val n = items.size
        val shared = items.any { it.access < MegaShare.ACCESS_OWNER }
        ConfirmDialog(
            title = when (action) {
                NodeAction.LEAVE_SHARE -> stringResource(R.string.leave_share_title)
                NodeAction.RUBBISH -> pluralStringResource(if (shared) R.plurals.shared_rubbish_title else R.plurals.linked_rubbish_title, n, n)
                NodeAction.REMOVE_LINK -> pluralStringResource(R.plurals.remove_link_title, n, n)
                else -> pluralStringResource(R.plurals.delete_forever_title, n, n)
            },
            text = when (action) {
                NodeAction.LEAVE_SHARE -> stringResource(R.string.leave_share_text)
                NodeAction.RUBBISH -> stringResource(if (shared) R.string.shared_rubbish_text else R.string.linked_rubbish_text)
                NodeAction.REMOVE_LINK -> pluralStringResource(R.plurals.remove_link_text, n)
                else -> stringResource(R.string.delete_forever_text)
            },
            confirmLabel = stringResource(action.label),
            destructive = true,
            icon = action.icon,
            onConfirm = { state.confirmed(action, items) },
            onDismiss = { state.confirming = null },
        )
    }
    state.linkFor?.let { item ->
        LinkDialog(item.name, state, { state.linkFor = null }) { MegaGlassApp.graph.nodes.exportLink(item.handle) }
    }
    state.shareFolder?.let { item -> ShareFolderSheet(item.handle) { state.shareFolder = null } }
}

@Composable
private fun NodeSheet(item: NodeItem, state: NodeActionsState, onDismiss: () -> Unit) {
    if (!rememberDialogAllowed()) return
    val sheet = rememberModalBottomSheetState(skipPartiallyExpanded = false)
    val actions = remember(item, state.sheetVersions) { actionsFor(item, state.context, state.sheetVersions) }
    ModalBottomSheet(onDismissRequest = onDismiss, sheetState = sheet) {
        Column(Modifier.verticalScroll(rememberScrollState()).navigationBarsPadding()) {
            Row(Modifier.padding(horizontal = 20.dp, vertical = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                NodeThumbnail(item, size = 52.dp)
                Spacer(Modifier.width(16.dp))
                Column(Modifier.weight(1f)) {
                    Text(item.name, style = MaterialTheme.typography.titleMedium, maxLines = 2, overflow = TextOverflow.MiddleEllipsis)
                    Text(item.subtitle(), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
            if (item.access >= MegaShare.ACCESS_OWNER && state.context != NodeContext.RUBBISH && state.context != NodeContext.BACKUPS) {
                LabelRow(item.label) { label ->
                    state.setLabel(item, label)
                    onDismiss()
                }
            }
            HorizontalDivider(Modifier.padding(vertical = 4.dp))
            actions.forEach { action ->
                if (action == NodeAction.OFFLINE) OfflineRow(item, state, onDismiss)
                else ListItem(
                    onClick = {
                        onDismiss()
                        state.run(action, listOf(item))
                    },
                    leadingContent = {
                        Ic(action.icon, null, tint = if (action.destructive) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant)
                    },
                    colors = ListItemDefaults.colors(containerColor = Color.Transparent),
                ) {
                    Text(
                        stringResource(action.label),
                        color = if (action.destructive) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurface,
                    )
                }
            }
            Spacer(Modifier.height(8.dp))
        }
    }
}

/** "Available offline" with its switch, which is also on while the item downloads. [onTap] runs before the action. */
@Composable
internal fun OfflineRow(item: NodeItem, state: NodeActionsState, onTap: () -> Unit = {}) {
    val offline by MegaGlassApp.graph.offline.handles.collectAsStateWithLifecycle()
    val pending by MegaGlassApp.graph.offline.pendingHandles.collectAsStateWithLifecycle()
    val on = item.handle in offline || item.handle in pending
    ListItem(
        checked = on,
        onCheckedChange = {
            onTap()
            state.run(if (it) NodeAction.OFFLINE else NodeAction.REMOVE_OFFLINE, listOf(item))
        },
        leadingContent = { Ic(R.drawable.ic_offline_pin) },
        trailingContent = { Switch(checked = on, onCheckedChange = null) },
        colors = ListItemDefaults.colors(containerColor = Color.Transparent),
    ) { Text(stringResource(R.string.action_offline)) }
}

@Composable
private fun LabelRow(current: Int, onPick: (Int) -> Unit) {
    val labels = listOf(
        MegaNode.NODE_LBL_RED, MegaNode.NODE_LBL_ORANGE, MegaNode.NODE_LBL_YELLOW, MegaNode.NODE_LBL_GREEN,
        MegaNode.NODE_LBL_BLUE, MegaNode.NODE_LBL_PURPLE, MegaNode.NODE_LBL_GREY,
    )
    Row(
        Modifier.fillMaxWidth().padding(horizontal = 20.dp, vertical = 8.dp).selectableGroup(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        labels.forEach { l ->
            val name = labelName(l)
            Box(
                Modifier.size(32.dp).clip(CircleShape).background(labelColor(l))
                    .selectable(selected = current == l, role = Role.RadioButton, onClick = { onPick(if (current == l) 0 else l) })
                    .semantics { contentDescription = name },
                contentAlignment = Alignment.Center,
            ) {
                // A white check is hard to see on the light colours.
                val check = if (l == MegaNode.NODE_LBL_YELLOW || l == MegaNode.NODE_LBL_ORANGE) Color.Black else Color.White
                if (current == l) Ic(R.drawable.ic_check, stringResource(R.string.remove_label), Modifier.size(18.dp), check)
            }
        }
    }
}

/** Gets a public link from [createLink] and shows it, with copy and share, and the key as a separate option. */
@Composable
internal fun LinkDialog(title: String, state: NodeActionsState, onDismiss: () -> Unit, createLink: suspend () -> String) {
    if (!rememberDialogAllowed()) return
    val graph = MegaGlassApp.graph
    var link by remember { mutableStateOf<String?>(null) }
    var error by remember { mutableStateOf<String?>(null) }
    var separateKey by remember { mutableStateOf(false) }
    LaunchedEffect(Unit) {
        catching { createLink() }
            .onSuccess { link = it }
            .onFailure { error = graph.context.resources.userMessage(it) }
    }
    val full = link
    val withoutKey = full?.substringBefore('#')
    val key = full?.substringAfter('#', "")
    AlertDialog(
        onDismissRequest = onDismiss,
        icon = { Ic(R.drawable.ic_link) },
        title = { Text(title, maxLines = 1, overflow = TextOverflow.MiddleEllipsis) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState())) {
                when {
                    // One text for both states, so that TalkBack reads the change.
                    full == null -> Text(
                        error ?: stringResource(R.string.creating_link),
                        Modifier.semantics { liveRegion = LiveRegionMode.Polite },
                        color = if (error != null) MaterialTheme.colorScheme.error else Color.Unspecified,
                    )
                    else -> {
                        Text(
                            if (separateKey) withoutKey!! else full,
                            style = MaterialTheme.typography.bodyMedium.copy(fontFamily = FontFamily.Monospace),
                            modifier = Modifier.clip(MaterialTheme.shapes.medium).background(MaterialTheme.colorScheme.surfaceContainerHighest).padding(12.dp),
                        )
                        if (separateKey) {
                            Spacer(Modifier.height(8.dp))
                            Text(stringResource(R.string.decryption_key), style = MaterialTheme.typography.labelLarge)
                            Text(
                                key!!,
                                style = MaterialTheme.typography.bodyMedium.copy(fontFamily = FontFamily.Monospace),
                                modifier = Modifier.clip(MaterialTheme.shapes.medium).background(MaterialTheme.colorScheme.surfaceContainerHighest).padding(12.dp),
                            )
                            TextButton(onClick = { state.copyText(key) }) { Text(stringResource(R.string.copy_key)) }
                        }
                        Row(
                            Modifier.fillMaxWidth().toggleable(separateKey, role = Role.Switch) { separateKey = it }.padding(vertical = 8.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Text(stringResource(R.string.separate_key), Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium)
                            Switch(separateKey, onCheckedChange = null)
                        }
                    }
                }
            }
        },
        confirmButton = {
            if (full != null) {
                OutlinedButton(onClick = { state.shareText(if (separateKey) withoutKey!! else full) }) { Text(stringResource(R.string.action_send)) }
                Button(onClick = { state.copyText(if (separateKey) withoutKey!! else full) }) { Text(stringResource(R.string.copy_link)) }
            } else {
                FilledTonalButton(onClick = onDismiss) { Text(stringResource(R.string.close)) }
            }
        },
        dismissButton = if (full != null) { { TextButton(onClick = onDismiss) { Text(stringResource(R.string.done)) } } } else null,
    )
}
