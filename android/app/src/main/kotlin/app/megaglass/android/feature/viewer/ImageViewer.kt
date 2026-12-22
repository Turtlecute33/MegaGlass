package app.megaglass.android.feature.viewer

import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage

import androidx.activity.compose.LocalActivity
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.Button
import androidx.compose.material3.CircularWavyProgressIndicator
import androidx.compose.material3.FilledTonalIconButton
import androidx.compose.material3.IconButtonDefaults
import androidx.compose.material3.LoadingIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalResources
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.onClick
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.media.NodeImage
import app.megaglass.android.core.mega.MegaException
import app.megaglass.android.core.storage.localFileName
import app.megaglass.android.core.transfers.Purpose
import app.megaglass.android.core.util.FileType
import app.megaglass.android.feature.drive.NodeActionsHost
import app.megaglass.android.feature.drive.NodeContext
import app.megaglass.android.feature.drive.rememberNodeActions
import app.megaglass.android.ui.components.EmptyState
import app.megaglass.android.ui.components.FileTypeIcon
import app.megaglass.android.ui.components.Ic
import app.megaglass.android.ui.components.IconAction
import app.megaglass.android.ui.components.rememberStorageAccess
import app.megaglass.android.ui.nav.ImageViewer
import app.megaglass.android.ui.nav.LocalNavigator
import app.megaglass.android.ui.nav.MediaSource
import app.megaglass.android.ui.nav.NodeInfo
import app.megaglass.android.ui.nav.VideoPlayer
import coil3.compose.AsyncImage
import coil3.request.ImageRequest
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.conflate
import kotlinx.coroutines.flow.debounce
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import me.saket.telephoto.zoomable.ZoomSpec
import me.saket.telephoto.zoomable.coil3.ZoomableAsyncImage
import me.saket.telephoto.zoomable.rememberZoomableImageState
import me.saket.telephoto.zoomable.rememberZoomableState
import nz.mega.sdk.MegaError
import nz.mega.sdk.MegaTransfer

/** Originals up to this size download when the user zooms in. Larger files keep the preview. */
private const val MAX_ORIGINAL = 40L * 1024 * 1024

/** The viewers in the composition: a new one starts before the old one has left. */
private var openViewers = 0

/** Hides the system bars while [hidden]; light icons on the dark viewer. The last viewer restores both on exit. */
@Composable
fun ImmersiveSystemBars(hidden: Boolean) {
    val activity = LocalActivity.current ?: return
    val view = LocalView.current
    val controller = remember(activity) { WindowCompat.getInsetsController(activity.window, view) }
    val lightTheme by rememberUpdatedState(MaterialTheme.colorScheme.surface.luminance() > 0.5f)
    DisposableEffect(controller) {
        openViewers++
        controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        onDispose {
            if (--openViewers == 0) {
                controller.show(WindowInsetsCompat.Type.systemBars())
                controller.isAppearanceLightStatusBars = lightTheme
                controller.isAppearanceLightNavigationBars = lightTheme
            }
        }
    }
    // The activity sets the icons of the theme again at each configuration change, for example a rotation.
    DisposableEffect(controller, LocalConfiguration.current) {
        controller.isAppearanceLightStatusBars = false
        controller.isAppearanceLightNavigationBars = false
        onDispose {}
    }
    DisposableEffect(hidden) {
        if (hidden) controller.hide(WindowInsetsCompat.Type.systemBars()) else controller.show(WindowInsetsCompat.Type.systemBars())
        onDispose {}
    }
}

/** Downloads a folder-link node with the account's transfer engine (it shows in Transfers). */
suspend fun downloadFolderLinkNode(handle: Long) = withContext(Dispatchers.IO) {
    val graph = MegaGlassApp.graph
    val node = graph.mega.folderApi.getNodeByHandle(handle) ?: throw MegaException(MegaError.API_ENOENT, "Item not found")
    val authorized = graph.mega.folderApi.authorizeNode(node) ?: node
    val dir = graph.files.downloadDir(graph.settings.current)
    graph.mega.api.startDownload(
        authorized, dir.absolutePath + java.io.File.separator, localFileName(node.name ?: "file"), Purpose.DOWNLOAD, false, null,
        MegaTransfer.COLLISION_CHECK_FINGERPRINT, MegaTransfer.COLLISION_RESOLUTION_NEW_WITH_N,
    )
    graph.transfers.onActive?.invoke()
}

@Composable
fun ImageViewerScreen(route: ImageViewer) {
    val nav = LocalNavigator.current
    var entries by remember { mutableStateOf<List<MediaEntry>?>(null) }
    var start by remember { mutableIntStateOf(0) }
    LaunchedEffect(route) {
        val types = setOf(FileType.IMAGE, FileType.VIDEO)
        val (list, index) = catching { loadEntries(route.source, route.handle, types) }.getOrDefault(emptyList<MediaEntry>() to 0)
        val alone = index < 0
        start = index.coerceAtLeast(0)
        entries = list
        // The menu can move, rename or hide the item: reload on node changes, so that the pager does not show it after that (UX-2).
        if (route.source is MediaSource.Local || route.source is MediaSource.FolderLink) return@LaunchedEffect
        MegaGlassApp.graph.nodes.changes
            .filter { c -> c.touches(route.handle) || entries.orEmpty().any { c.touches(it.handle) } }
            .debounce(300).conflate()
            .collect {
                // A failed reload keeps the current list; only an empty result closes the viewer.
                catching { loadEntries(route.source, route.handle, types, startAlone = alone) }.onSuccess { (l, _) ->
                    entries = l
                    if (l.isEmpty()) nav.backFrom(route)
                }
            }
    }
    var chrome by rememberSaveable { mutableStateOf(true) }
    ImmersiveSystemBars(hidden = !chrome)

    // The viewer is always dark, whatever the app theme.
    CompositionLocalProvider(androidx.compose.material3.LocalContentColor provides Color.White) {
        Box(Modifier.fillMaxSize().background(Color.Black)) {
            val list = entries
            when {
                list == null -> LoadingIndicator(Modifier.align(Alignment.Center).size(64.dp))
                list.isEmpty() -> EmptyState(R.drawable.ic_image, stringResource(R.string.viewer_not_found))
                else -> Pager(list, start, chrome, onToggleChrome = { chrome = !chrome }, onBack = { nav.back() })
            }
            if (list.isNullOrEmpty()) {
                Box(Modifier.windowInsetsPadding(barInsets()).padding(4.dp)) { IconAction(R.drawable.ic_arrow_back, stringResource(R.string.back), { nav.back() }) }
            }
        }
    }
}

/** In landscape, the navigation bar or the camera can be at the side. */
@Composable
private fun barInsets() = WindowInsets.safeDrawing.only(WindowInsetsSides.Top + WindowInsetsSides.Horizontal)

@Composable
private fun Pager(list: List<MediaEntry>, start: Int, chrome: Boolean, onToggleChrome: () -> Unit, onBack: () -> Unit) {
    val graph = MegaGlassApp.graph
    val nav = LocalNavigator.current
    val scope = rememberCoroutineScope()
    val storage = rememberStorageAccess()
    val pager = rememberPagerState(initialPage = start) { list.size }
    val actions = rememberNodeActions(NodeContext.CLOUD)
    val current = list.getOrNull(pager.currentPage)

    HorizontalPager(
        state = pager,
        key = { list[it].key },
        beyondViewportPageCount = 1,
        modifier = Modifier.fillMaxSize(),
    ) { page ->
        val entry = list[page]
        if (entry.isVideo) {
            VideoPage(entry, onTap = onToggleChrome) {
                if (entry.file != null) nav.navigate(VideoPlayer(-1, localPath = entry.file.absolutePath))
                else nav.navigate(VideoPlayer(entry.handle, folderLink = entry.folderLink))
            }
        } else {
            ImagePage(entry, current = pager.settledPage == page, onTap = onToggleChrome)
        }
    }

    AnimatedVisibility(chrome, enter = fadeIn(), exit = fadeOut()) {
        Box(Modifier.fillMaxSize()) {
            Row(
                Modifier.fillMaxWidth()
                    .background(TOP_SCRIM)
                    .windowInsetsPadding(barInsets())
                    .padding(horizontal = 4.dp, vertical = 4.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                IconAction(R.drawable.ic_arrow_back, stringResource(R.string.back), onBack)
                Column(Modifier.weight(1f).padding(horizontal = 4.dp)) {
                    Text(current?.name.orEmpty(), style = MaterialTheme.typography.titleMedium, maxLines = 1, overflow = TextOverflow.MiddleEllipsis)
                    if (list.size > 1) {
                        Text(
                            stringResource(R.string.viewer_position, pager.currentPage + 1, list.size),
                            style = MaterialTheme.typography.bodySmall,
                            color = Color.White.copy(alpha = 0.75f),
                        )
                    }
                }
                val entry = current
                when {
                    entry == null -> Unit
                    entry.file != null -> {
                        IconAction(R.drawable.ic_share, stringResource(R.string.action_send), { graph.opener.send(listOf(entry.file)) })
                        IconAction(R.drawable.ic_open_in_new, stringResource(R.string.action_open_with), { graph.opener.view(entry.file) })
                    }
                    entry.folderLink -> {
                        IconAction(R.drawable.ic_download, stringResource(R.string.action_download), {
                            storage.ensure {
                                scope.launch {
                                    catching { downloadFolderLinkNode(entry.handle) }
                                        .onSuccess { graph.messenger.show(graph.context.resources.getQuantityString(R.plurals.download_started, 1, 1)) }
                                        .onFailure { graph.messenger.show(graph.context.resources.userMessage(it)) }
                                }
                            }
                        })
                    }
                    entry.node != null -> {
                        IconAction(R.drawable.ic_info, stringResource(R.string.action_info), { nav.navigate(NodeInfo(entry.handle)) })
                        IconAction(R.drawable.ic_download, stringResource(R.string.action_download), { actions.download(listOf(entry.node)) })
                        IconAction(R.drawable.ic_more_vert, stringResource(R.string.more), { actions.openMenu(entry.node) })
                    }
                }
            }
        }
    }
    NodeActionsHost(actions)
}

/** A tap on the page shows or hides the controls. It has no semantics: TalkBack gets the same toggle as an action. */
private fun Modifier.toggleControls(name: String, label: String, onTap: () -> Unit) =
    pointerInput(Unit) { detectTapGestures { onTap() } }
        .semantics {
            contentDescription = name
            onClick(label) { onTap(); true }
        }

/** [current] is false for the pages next to the one on screen: they load only their preview. */
@Composable
private fun ImagePage(entry: MediaEntry, current: Boolean, onTap: () -> Unit) {
    val context = LocalContext.current
    val resources = LocalResources.current
    val toggleLabel = stringResource(R.string.viewer_toggle_controls)
    val zoom = rememberZoomableImageState(rememberZoomableState(zoomSpec = ZoomSpec(maxZoomFactor = 8f)))
    var attempt by remember(entry.key) { mutableIntStateOf(0) }
    var original by remember(entry.key) { mutableStateOf(entry.file) }
    var checked by remember(entry.key) { mutableStateOf(false) }
    // The check reads the disk: not on the main thread while the user swipes. An offline copy
    // comes first and does not download again (MEGAGLASS-UX-003).
    LaunchedEffect(entry.key) {
        if (original == null) withContext(Dispatchers.IO) { entry.offlineCopy() ?: PreviewCache.cached(entry) }?.let { original = it }
        checked = true
    }

    // True when the picture cannot load, or cannot be decoded.
    val broken = remember(entry.key, entry.hasPreview, entry.hasThumbnail, original, attempt) { mutableStateOf(false) }
    val model = remember(broken) {
        val file = original
        val thumbKey = if (entry.hasThumbnail) "node:${entry.handle}:false:${entry.folderLink}" else null
        val data: Any? = file ?: if (entry.hasPreview || entry.hasThumbnail) NodeImage(entry.handle, entry.hasPreview, entry.folderLink) else null
        data?.let {
            ImageRequest.Builder(context).data(it)
                .placeholderMemoryCacheKey(if (file != null && entry.hasPreview) "node:${entry.handle}:true:${entry.folderLink}" else thumbKey)
                .listener(onError = { _, _ -> broken.value = true })
                .build()
        }
    }
    val shown = zoom.isImageDisplayed || zoom.isPlaceholderDisplayed
    val failed = model == null || broken.value

    val zoomed by remember(zoom) { derivedStateOf { (zoom.zoomableState.zoomFraction ?: 0f) > 0.01f } }
    var error by remember(entry.key) { mutableStateOf<String?>(null) }
    // The original downloads when the preview is not enough: the user zooms in, or there is no
    // preview. Only after the check above, so that a local copy does not download.
    val needsOriginal = original == null && error == null && entry.size in 1..MAX_ORIGINAL && (zoomed || failed || !entry.hasPreview)
    val wantOriginal = needsOriginal && checked && current
    // Once started, the download continues when the user zooms out.
    var fetch by remember(entry.key) { mutableStateOf(false) }
    var progress by remember(entry.key) { mutableFloatStateOf(0f) }
    LaunchedEffect(wantOriginal) { if (wantOriginal) fetch = true }
    LaunchedEffect(fetch) {
        if (!fetch) return@LaunchedEffect
        progress = 0f
        catching { PreviewCache.fetch(entry.handle, entry.name, entry.size, entry.folderLink) { progress = it } }
            .onSuccess { original = it }
            .onFailure {
                val text = resources.userMessage(it)
                error = text
                // With a picture on screen there is no place for the error.
                if (zoom.isImageDisplayed || zoom.isPlaceholderDisplayed) MegaGlassApp.graph.messenger.show(text)
            }
        fetch = false
    }
    // The next zoom tries again.
    LaunchedEffect(zoomed) { if (!zoomed) error = null }

    val empty = failed && !shown
    Box(Modifier.fillMaxSize().then(if (empty) Modifier.toggleControls(entry.name, toggleLabel, onTap) else Modifier), contentAlignment = Alignment.Center) {
        if (!empty) {
            ZoomableAsyncImage(
                model = model,
                contentDescription = entry.name,
                state = zoom,
                modifier = Modifier.fillMaxSize().semantics { onClick(toggleLabel) { onTap(); true } },
                onClick = { onTap() },
            )
        }
        val loading = !shown && (!failed || needsOriginal || !checked)
        if (fetch || loading) {
            Surface(
                shape = CircleShape,
                color = Color.Black.copy(alpha = 0.5f),
                modifier = Modifier.align(if (shown) Alignment.BottomEnd else Alignment.Center).navigationBarsPadding().padding(16.dp),
            ) {
                if (fetch && progress > 0f) {
                    CircularWavyProgressIndicator(
                        progress = { progress }, modifier = Modifier.size(40.dp), color = Color.White, trackColor = Color.White.copy(alpha = 0.3f),
                    )
                } else LoadingIndicator(Modifier.size(40.dp), color = Color.White)
            }
        } else if (!shown) {
            Column(Modifier.padding(32.dp), horizontalAlignment = Alignment.CenterHorizontally) {
                FileTypeIcon(entry.type, size = 96.dp)
                Spacer(Modifier.height(16.dp))
                Text(
                    error ?: stringResource(R.string.viewer_no_preview),
                    modifier = Modifier.semantics { liveRegion = LiveRegionMode.Polite },
                    color = Color.White.copy(alpha = 0.8f),
                    textAlign = TextAlign.Center,
                )
                // A new try helps when a download failed, not when the app cannot decode the file.
                if (original == null && (error != null || broken.value)) {
                    Spacer(Modifier.height(16.dp))
                    Button(onClick = {
                        error = null
                        attempt++
                    }) { Text(stringResource(R.string.retry)) }
                }
            }
        }
    }
}

@Composable
private fun VideoPage(entry: MediaEntry, onTap: () -> Unit, onPlay: () -> Unit) {
    val context = LocalContext.current
    Box(Modifier.fillMaxSize().toggleControls(entry.name, stringResource(R.string.viewer_toggle_controls), onTap), contentAlignment = Alignment.Center) {
        // Below the picture: it shows when there is none, or when it cannot load.
        FileTypeIcon(FileType.VIDEO, size = 96.dp)
        if (entry.file == null && (entry.hasPreview || entry.hasThumbnail)) {
            AsyncImage(
                model = remember(entry.key, entry.hasPreview, entry.hasThumbnail) {
                    ImageRequest.Builder(context).data(NodeImage(entry.handle, entry.hasPreview, entry.folderLink))
                        .placeholderMemoryCacheKey(if (entry.hasThumbnail) "node:${entry.handle}:false:${entry.folderLink}" else null)
                        .build()
                },
                contentDescription = null,
                contentScale = ContentScale.Fit,
                modifier = Modifier.fillMaxSize(),
            )
        }
        FilledTonalIconButton(
            onClick = onPlay,
            modifier = Modifier.size(80.dp),
            colors = IconButtonDefaults.filledTonalIconButtonColors(containerColor = Color.Black.copy(alpha = 0.55f), contentColor = Color.White),
        ) {
            Ic(R.drawable.ic_play_arrow_fill, stringResource(R.string.viewer_play), Modifier.size(44.dp))
        }
    }
}
