package app.megaglass.android.feature.drive

import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage

import androidx.activity.compose.BackHandler
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.FloatingActionButtonMenu
import androidx.compose.material3.FloatingActionButtonMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.MediumFlexibleTopAppBar
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.ToggleFloatingActionButton
import androidx.compose.material3.ToggleFloatingActionButtonDefaults.animateIcon
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.material3.pulltorefresh.PullToRefreshDefaults
import androidx.compose.material3.pulltorefresh.rememberPullToRefreshState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.pluralStringResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.ui.components.BackButton
import app.megaglass.android.ui.components.ConfirmDialog
import app.megaglass.android.ui.components.EmptyState
import app.megaglass.android.ui.components.ErrorState
import app.megaglass.android.ui.components.IconAction
import app.megaglass.android.ui.components.LoadingBox
import app.megaglass.android.ui.components.NodeCollection
import app.megaglass.android.ui.nav.Backups
import app.megaglass.android.ui.nav.CleanUp
import app.megaglass.android.ui.nav.Folder
import app.megaglass.android.ui.nav.LocalNavigator
import app.megaglass.android.ui.nav.LocalTabRoot
import app.megaglass.android.ui.nav.MediaSource
import app.megaglass.android.ui.nav.ROOT
import app.megaglass.android.ui.nav.Rubbish
import app.megaglass.android.ui.nav.Search
import kotlinx.coroutines.launch

@Composable
fun FolderScreen(route: Folder) = DriveFolder(DriveMode.CLOUD, route.handle)

@Composable
fun RubbishScreen(route: Rubbish) = DriveFolder(DriveMode.RUBBISH, route.handle)

@Composable
fun BackupsScreen(route: Backups) = DriveFolder(DriveMode.BACKUPS, route.handle)

@Composable
private fun DriveFolder(mode: DriveMode, handle: Long) {
    val vm: FolderViewModel = viewModel(key = "$mode:$handle") { FolderViewModel(mode, handle) }
    val state by vm.state.collectAsStateWithLifecycle()
    val graph = MegaGlassApp.graph
    val settings by graph.settings.state.collectAsStateWithLifecycle()
    val offline by graph.offline.handles.collectAsStateWithLifecycle()
    val nav = LocalNavigator.current
    // Where the folder is now. It can differ from the screen: a folder that moved to the Rubbish bin, or
    // one that was restored. An incoming share has no section.
    val section = state.top ?: mode
    val context = when (section) {
        DriveMode.RUBBISH -> NodeContext.RUBBISH
        DriveMode.BACKUPS -> NodeContext.BACKUPS
        DriveMode.CLOUD -> if (state.access < nz.mega.sdk.MegaShare.ACCESS_OWNER) NodeContext.INCOMING else NodeContext.CLOUD
    }
    val actions = rememberNodeActions(context, onDone = vm::clearSelection)
    val uploader = rememberUploader(vm.rootHandle)
    val selecting = state.selection.isNotEmpty()
    var fabOpen by remember { mutableStateOf(false) }
    var newFolder by remember { mutableStateOf(false) }
    var confirmEmpty by remember { mutableStateOf(false) }
    var overflow by remember { mutableStateOf(false) }

    // The selection hides the menu: it must not take Back, or come back open.
    LaunchedEffect(selecting) { if (selecting) fabOpen = false }
    BackHandler(enabled = selecting || fabOpen) {
        if (fabOpen) fabOpen = false else vm.clearSelection()
    }

    val title = when {
        selecting -> pluralStringResource(R.plurals.n_selected, state.selection.size, state.selection.size)
        state.isRoot -> stringResource(section.title)
        else -> state.title
    }
    val scroll = TopAppBarDefaults.exitUntilCollapsedScrollBehavior()
    val cloudRoot = section == DriveMode.CLOUD && state.isRoot
    val canCleanUp = section == DriveMode.CLOUD && state.access >= nz.mega.sdk.MegaShare.ACCESS_FULL && state.items != null
    val canEmpty = section == DriveMode.RUBBISH && state.isRoot && !state.items.isNullOrEmpty() && !state.emptying

    Scaffold(
        modifier = Modifier.nestedScroll(scroll.nestedScrollConnection),
        topBar = {
            Column {
                // The selection uses the same bar, so that the list does not move under the finger.
                MediumFlexibleTopAppBar(
                    title = { Text(title, maxLines = 1, overflow = TextOverflow.Ellipsis) },
                    subtitle = state.items?.let { items ->
                        { Text(pluralStringResource(R.plurals.n_items, items.size, items.size), maxLines = 1, overflow = TextOverflow.Ellipsis) }
                    },
                    navigationIcon = {
                        if (selecting) IconAction(R.drawable.ic_close, stringResource(R.string.close), vm::clearSelection)
                        else if (!LocalTabRoot.current) BackButton { nav.back() }
                    },
                    actions = {
                        if (selecting) {
                            IconAction(R.drawable.ic_select_all, stringResource(R.string.select_all), vm::selectAll)
                            return@MediumFlexibleTopAppBar
                        }
                        if (section != DriveMode.RUBBISH) {
                            IconAction(R.drawable.ic_search, stringResource(R.string.search), { nav.navigate(Search(vm.rootHandle)) })
                        }
                        ViewOptionsActions(folderSort = state.sortOrder, onFolderSort = vm::sort, folderGrid = state.grid, onFolderGrid = vm::setGrid)
                        if (canEmpty) IconAction(R.drawable.ic_delete_forever, stringResource(R.string.empty_rubbish), { confirmEmpty = true })
                        if (cloudRoot || canCleanUp) {
                            Box {
                                IconAction(R.drawable.ic_more_vert, stringResource(R.string.more), { overflow = true })
                                DropdownMenu(expanded = overflow, onDismissRequest = { overflow = false }) {
                                    if (canCleanUp) DropdownMenuItem(
                                        text = { Text(stringResource(R.string.clean_up_this_folder)) },
                                        leadingIcon = { Icon(painterResource(R.drawable.ic_cleaning_services), null) },
                                        onClick = { overflow = false; nav.navigate(CleanUp(vm.rootHandle)) },
                                    )
                                    if (cloudRoot) DropdownMenuItem(
                                        text = { Text(stringResource(R.string.rubbish_bin)) },
                                        leadingIcon = { Icon(painterResource(R.drawable.ic_delete), null) },
                                        onClick = { overflow = false; nav.navigate(Rubbish()) },
                                    )
                                    if (cloudRoot) DropdownMenuItem(
                                        text = { Text(stringResource(R.string.backups)) },
                                        leadingIcon = { Icon(painterResource(R.drawable.ic_backup), null) },
                                        onClick = { overflow = false; nav.navigate(Backups()) },
                                    )
                                }
                            }
                        }
                    },
                    colors = if (selecting) TopAppBarDefaults.topAppBarColors(
                        containerColor = MaterialTheme.colorScheme.surfaceContainer,
                        scrolledContainerColor = MaterialTheme.colorScheme.surfaceContainer,
                    ) else TopAppBarDefaults.topAppBarColors(),
                    scrollBehavior = scroll,
                )
                // The first folder is the top of a section, or the folder of an incoming share.
                Breadcrumbs(state.path, state.top?.let { stringResource(it.title) }, onClick = { crumb ->
                    val route = section.route(crumb.handle)
                    // The top of a section can be open by its own route or by its handle.
                    if (crumb == state.path.first() && state.top != null) nav.popToOrNavigate(section.route(ROOT), route)
                    else nav.popToOrNavigate(route)
                })
            }
        },
        floatingActionButton = {
            AnimatedVisibility(
                visible = section == DriveMode.CLOUD && state.canWrite && !selecting && state.items != null,
                enter = scaleIn() + fadeIn(),
                exit = scaleOut() + fadeOut(),
            ) {
                FloatingActionButtonMenu(
                    expanded = fabOpen,
                    button = {
                        ToggleFloatingActionButton(checked = fabOpen, onCheckedChange = { fabOpen = it }) {
                            Icon(
                                painterResource(if (fabOpen) R.drawable.ic_close else R.drawable.ic_add),
                                contentDescription = stringResource(if (fabOpen) R.string.close else R.string.add),
                                modifier = Modifier.animateIcon({ checkedProgress }),
                            )
                        }
                    },
                ) {
                    FabItem(R.drawable.ic_upload_file, R.string.upload_files) { fabOpen = false; uploader.files() }
                    FabItem(R.drawable.ic_drive_folder_upload, R.string.upload_folder) { fabOpen = false; uploader.folder() }
                    FabItem(R.drawable.ic_photo_camera, R.string.take_photo) { fabOpen = false; uploader.takePhoto() }
                    FabItem(R.drawable.ic_text_snippet, R.string.new_text_file) { fabOpen = false; uploader.newTextFile() }
                    FabItem(R.drawable.ic_create_new_folder, R.string.new_folder) { fabOpen = false; newFolder = true }
                }
            }
        },
    ) { padding ->
        val items = state.items
        val refresh = rememberPullToRefreshState()
        PullToRefreshBox(
            isRefreshing = state.refreshing || state.emptying,
            onRefresh = { vm.load(refresh = true) },
            state = refresh,
            modifier = Modifier.fillMaxSize().padding(top = padding.calculateTopPadding()),
            indicator = {
                PullToRefreshDefaults.LoadingIndicator(
                    state = refresh,
                    isRefreshing = state.refreshing || state.emptying,
                    modifier = Modifier.align(Alignment.TopCenter),
                )
            },
        ) {
            when {
                items == null -> LoadingBox()
                state.error != null && items.isEmpty() -> ErrorState(state.error!!, onRetry = { vm.load() })
                items.isEmpty() -> EmptyState(
                    icon = when {
                        !state.isRoot -> R.drawable.ic_folder_open
                        section == DriveMode.RUBBISH -> R.drawable.ic_delete
                        section == DriveMode.BACKUPS -> R.drawable.ic_backup
                        else -> R.drawable.ic_cloud_upload
                    },
                    title = stringResource(
                        when {
                            !state.isRoot -> R.string.empty_folder_title
                            section == DriveMode.RUBBISH -> R.string.empty_rubbish_title
                            section == DriveMode.BACKUPS -> R.string.empty_backups_title
                            else -> R.string.empty_cloud_title
                        },
                    ),
                    message = if (section == DriveMode.CLOUD && state.canWrite) stringResource(R.string.empty_folder_hint) else null,
                    actionLabel = if (section == DriveMode.CLOUD && state.canWrite) stringResource(R.string.upload_files) else null,
                    onAction = uploader::files,
                )
                // A new order starts at the top of the list (see NodeCollection).
                else -> key(state.sortOrder) {
                    NodeCollection(
                        items = items,
                        grid = state.grid ?: settings.gridView,
                        selection = state.selection,
                        offline = offline,
                        onClick = { item ->
                            when {
                                selecting -> vm.toggle(item)
                                item.isFolder && section != DriveMode.CLOUD -> nav.navigate(section.route(item.handle))
                                section == DriveMode.RUBBISH -> actions.openMenu(item)
                                else -> nav.openNode(item, MediaSource.Folder(vm.rootHandle))
                            }
                        },
                        onLongClick = vm::toggle,
                        onMore = actions::openMenu,
                        contentPadding = PaddingValues(bottom = 120.dp + padding.calculateBottomPadding()),
                        modifier = Modifier.fillMaxSize(),
                    )
                }
            }
            AnimatedVisibility(
                visible = selecting,
                modifier = Modifier.align(Alignment.BottomCenter),
                enter = slideInVertically { it } + fadeIn(),
                exit = slideOutVertically { it } + fadeOut(),
            ) {
                SelectionToolbar(state.selectedItems, context, actions)
            }
        }
    }

    NodeActionsHost(actions)

    if (newFolder) {
        NewFolderDialog(
            siblings = state.items.orEmpty(),
            onCreate = { name ->
                // App scope: the dialog closes at once, which would cancel a scope of its own.
                graph.scope.launch {
                    catching { graph.nodes.createFolder(vm.rootHandle, name) }
                        .onFailure { graph.messenger.show(graph.context.resources.userMessage(it)) }
                }
            },
            onDismiss = { newFolder = false },
        )
    }
    if (confirmEmpty) {
        ConfirmDialog(
            title = stringResource(R.string.empty_rubbish),
            text = stringResource(R.string.empty_rubbish_text),
            confirmLabel = stringResource(R.string.empty_rubbish_confirm),
            destructive = true,
            icon = R.drawable.ic_delete_forever,
            onConfirm = vm::emptyRubbish,
            onDismiss = { confirmEmpty = false },
        )
    }
}

private fun DriveMode.route(handle: Long) = when (this) {
    DriveMode.CLOUD -> Folder(handle)
    DriveMode.RUBBISH -> Rubbish(handle)
    DriveMode.BACKUPS -> Backups(handle)
}

@Composable
private fun androidx.compose.material3.FloatingActionButtonMenuScope.FabItem(icon: Int, label: Int, onClick: () -> Unit) {
    FloatingActionButtonMenuItem(
        onClick = onClick,
        icon = { Icon(painterResource(icon), null) },
        text = { Text(stringResource(label)) },
    )
}
