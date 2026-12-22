package app.megaglass.android.ui

import android.Manifest
import android.content.pm.PackageManager
import android.net.Uri
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.annotation.DrawableRes
import androidx.annotation.StringRes
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.LinearWavyProgressIndicator
import androidx.compose.material3.LoadingIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.SnackbarDuration
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.SnackbarResult
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.Saver
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.compose.ui.window.DialogWindowProvider
import androidx.compose.ui.window.SecureFlagPolicy
import androidx.core.view.WindowCompat
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.navigation3.rememberViewModelStoreNavEntryDecorator
import androidx.navigation3.runtime.NavEntry
import androidx.navigation3.runtime.rememberSaveableStateHolderNavEntryDecorator
import androidx.navigation3.ui.NavDisplay
import app.megaglass.android.AppGraph
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.mega.SessionState
import app.megaglass.android.core.storage.StartPage
import app.megaglass.android.feature.auth.AuthScreen
import app.megaglass.android.feature.drive.UploadDestinationDialog
import app.megaglass.android.feature.lock.LockScreen
import app.megaglass.android.feature.viewer.PlaybackQueue
import app.megaglass.android.ui.components.ConfirmDialog
import app.megaglass.android.ui.components.Ic
import app.megaglass.android.ui.components.LocalAppLocked
import app.megaglass.android.ui.nav.AppNavigator
import app.megaglass.android.ui.nav.AudioPlayer
import app.megaglass.android.ui.nav.EntryContent
import app.megaglass.android.ui.nav.LocalNavigator
import app.megaglass.android.ui.nav.MainScaffold
import app.megaglass.android.ui.nav.NavigationViewModels
import app.megaglass.android.ui.nav.Folder
import app.megaglass.android.ui.nav.PublicLink
import app.megaglass.android.ui.nav.SavedStacks
import app.megaglass.android.ui.nav.SettingsAbout
import app.megaglass.android.ui.nav.Tab
import app.megaglass.android.ui.nav.Transfers
import app.megaglass.android.ui.theme.MegaGlassTheme
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.merge
import kotlinx.coroutines.withContext
import kotlinx.coroutines.launch

/** Something another app or a notification asked for: open a MEGA link, upload shared files, show the transfers or the player. */
sealed interface IncomingAction {
    data class OpenLink(val url: String) : IncomingAction
    data class Upload(val uris: List<Uri>) : IncomingAction
    data object ShowTransfers : IncomingAction
    data object ShowPlayer : IncomingAction
    /** Debug builds only: a cloud path such as "/Tests". */
    data class OpenPath(val path: String) : IncomingAction
}

@Composable
fun AppRoot(incoming: MutableStateFlow<IncomingAction?>) {
    val graph = MegaGlassApp.graph
    val settings by graph.settings.state.collectAsStateWithLifecycle()
    val session by graph.session.state.collectAsStateWithLifecycle()
    val locked by graph.lock.locked.collectAsStateWithLifecycle()
    val action by incoming.collectAsStateWithLifecycle()
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    val screen = session.screenKey()
    val ready = screen == "ready"
    val ended = screen == "closing" || screen == "out"

    // The open screens belong to one login: a logout ends them. They stay after a failed connection,
    // and come back when the system stopped the app in the background.
    // The start page applies when the app opens (or after a login), not when the setting changes.
    val navigator = rememberSaveable(ended, saver = remember { navigatorSaver(graph) }) {
        AppNavigator(
            graph,
            when (graph.settings.current.startPage) {
                StartPage.HOME -> Tab.HOME
                StartPage.DRIVE -> Tab.DRIVE
                StartPage.ME -> Tab.MENU
            },
        )
    }

    // Offline files, also without a ready session (MEGAGLASS-UX-002). Back at the root or a logout closes them.
    var offline by remember { mutableStateOf<AppNavigator?>(null) }
    fun openOffline() = AppNavigator(graph, Tab.HOME, onExit = { offline = null }).also { offline = it }
    val snackbar = remember { SnackbarHostState() }
    LaunchedEffect(ended) {
        if (!ended) return@LaunchedEffect
        offline = null
        // It can show the name of a file.
        snackbar.currentSnackbarData?.dismiss()
    }
    // A normal start is shorter than this delay, so the button does not show for a moment then.
    var offerOffline by remember { mutableStateOf(false) }
    LaunchedEffect(Unit) {
        delay(5_000)
        offerOffline = true
    }

    // An incoming action waits for a ready session and for the unlock. The session screen shows
    // meanwhile. The player does not wait for a session, because offline files play without one.
    LaunchedEffect(action, ready, ended) {
        val a = action ?: return@LaunchedEffect
        if (a != IncomingAction.ShowPlayer) {
            offline = null
            if (!ready) return@LaunchedEffect
        }
        graph.lock.awaitOpen(lifecycle)
        when (a) {
            is IncomingAction.OpenLink -> navigator.navigate(PublicLink(a.url))
            // Ends with the destination dialog in ReadyContent.
            is IncomingAction.Upload -> return@LaunchedEffect
            IncomingAction.ShowTransfers -> navigator.navigate(Transfers)
            // After a process stop or a logout nothing plays, and the app only opens.
            IncomingAction.ShowPlayer -> if (!ended && !PlaybackQueue.isEmpty) {
                val nav = offline ?: if (ready) navigator else openOffline()
                if (nav.currentRoute !is AudioPlayer) nav.navigate(AudioPlayer.PLAYING)
            }
            is IncomingAction.OpenPath -> {
                val api = graph.mega.api
                val node = withContext(Dispatchers.IO) { api.getNodeByPath(a.path, api.rootNode) }
                val found = node != null && node.isFolder
                // A neutral screen when the folder is missing, so that no account content shows.
                navigator.navigate(if (found) Folder(node.handle) else SettingsAbout)
                android.util.Log.i("MegaGlassDebug", "open path: found=$found")
            }
        }
        incoming.compareAndSet(a, null)
    }

    // The one collector of the messages. The lock would cover a snackbar for all of its time.
    LaunchedEffect(Unit) {
        graph.messenger.messages.collect { m ->
            graph.lock.awaitOpen(lifecycle)
            if (graph.messenger.isCleared(m)) return@collect
            // With an action the default duration is Indefinite, which would hold back all later messages.
            val result = snackbar.showSnackbar(m.text, m.actionLabel, withDismissAction = m.actionLabel == null, duration = SnackbarDuration.Long)
            if (result == SnackbarResult.ActionPerformed) m.onAction?.invoke()
        }
    }

    MegaGlassTheme(settings) {
        Surface(color = MaterialTheme.colorScheme.surface) {
            Box(Modifier.fillMaxSize()) {
                CompositionLocalProvider(LocalAppLocked provides (locked && graph.lock.isEnabled)) {
                    val offlineNav = offline
                    if (offlineNav != null && !ended) {
                        OfflineOnlyHost(offlineNav, snackbar)
                    } else AnimatedContent(
                        targetState = screen,
                        transitionSpec = { fadeIn() togetherWith fadeOut() },
                        label = "session",
                    ) { key ->
                        when (key) {
                            "starting" -> Box(Modifier.fillMaxSize())
                            "closing" -> ClosingSession()
                            "out" -> AuthScreen()
                            "loading" -> LoadingSession(session as? SessionState.Loading, offerOffline, onOffline = { openOffline() })
                            "blocked" -> SessionProblem(
                                icon = R.drawable.ic_block,
                                title = R.string.account_blocked,
                                message = (session as? SessionState.Blocked)?.message.orEmpty(),
                                container = MaterialTheme.colorScheme.errorContainer,
                                content = MaterialTheme.colorScheme.onErrorContainer,
                                onRetry = null,
                                onOffline = { openOffline() },
                            )
                            "failed" -> {
                                val failed = session as? SessionState.Failed
                                SessionProblem(
                                    icon = R.drawable.ic_cloud_off,
                                    title = R.string.resume_failed,
                                    message = failed?.message.orEmpty(),
                                    container = MaterialTheme.colorScheme.secondaryContainer,
                                    content = MaterialTheme.colorScheme.onSecondaryContainer,
                                    onRetry = { graph.session.start() },
                                    // After a logout that could not remove the files, they must not open again.
                                    onOffline = if (failed?.cleanup == true) null else { { openOffline() } },
                                )
                            }
                            else -> {
                                // While it fades out after a logout, it keeps its own navigator.
                                val nav = remember { navigator }
                                val upload = (action as? IncomingAction.Upload)?.takeIf { ready }
                                ReadyContent(nav, snackbar, upload, onUploadDone = { incoming.compareAndSet(upload, null) })
                            }
                        }
                    }
                    if (!ready && offlineNav == null) SnackbarHost(snackbar, Modifier.align(Alignment.BottomCenter).navigationBarsPadding())
                }
                if (locked && graph.lock.isEnabled) {
                    // Covers the app at once (no fade), so that its content does not show for a frame.
                    Box(Modifier.fillMaxSize().background(MaterialTheme.colorScheme.surface))
                    // The lock is a window of its own, above the dialogs and sheets that are open.
                    Dialog(
                        onDismissRequest = {},
                        properties = DialogProperties(
                            dismissOnBackPress = false,
                            dismissOnClickOutside = false,
                            // A screen recording must not show which digits light up.
                            securePolicy = SecureFlagPolicy.SecureOn,
                            usePlatformDefaultWidth = false,
                            decorFitsSystemWindows = false,
                        ),
                    ) {
                        // The dialog window has system bars of its own: keep their icons readable.
                        val view = LocalView.current
                        val light = MaterialTheme.colorScheme.surface.luminance() > 0.5f
                        SideEffect {
                            (view.parent as? DialogWindowProvider)?.window?.let { w ->
                                WindowCompat.getInsetsController(w, view).apply {
                                    isAppearanceLightStatusBars = light
                                    isAppearanceLightNavigationBars = light
                                }
                            }
                        }
                        LockScreen()
                    }
                }
            }
        }
    }
}

private fun navigatorSaver(graph: AppGraph) = Saver<AppNavigator, String>(
    save = { it.save() },
    restore = { text -> SavedStacks.parse(text)?.let { AppNavigator(graph, it.startTab, saved = it.entries) } },
)

private fun SessionState.screenKey() = when (this) {
    SessionState.Starting -> "starting"
    SessionState.Closing -> "closing"
    SessionState.LoggedOut -> "out"
    is SessionState.Loading -> "loading"
    is SessionState.Blocked -> "blocked"
    is SessionState.Failed -> "failed"
    SessionState.Ready -> "ready"
}

@Composable
private fun ReadyContent(navigator: AppNavigator, snackbar: SnackbarHostState, upload: IncomingAction.Upload?, onUploadDone: () -> Unit) {
    val graph = MegaGlassApp.graph

    // Transfers and camera uploads show their progress in a notification: ask when the first one
    // starts, not at login. Not above the lock, and only while the app shows (MEGAGLASS-UX-015).
    val notificationPermission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {}
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    LaunchedEffect(Unit) {
        if (graph.context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) return@LaunchedEffect
        val cameraUploadsWereOn = graph.settings.current.cameraUploads
        merge(
            graph.transfers.state.filter { it.active.isNotEmpty() },
            graph.settings.state.filter { it.cameraUploads && !cameraUploadsWereOn },
        ).first()
        graph.lock.awaitOpen(lifecycle)
        notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS)
    }

    CompositionLocalProvider(LocalNavigator provides navigator) {
        MainScaffold(navigator, snackbar)
        upload?.let { UploadDestinationDialog(uris = it.uris, onDismiss = onUploadDone) }
    }
}

/**
 * Offline files, also without a ready session (MEGAGLASS-UX-002). A stack and ViewModels of its own,
 * which open only local routes. AppRoot keeps it below the lock.
 */
@Composable
private fun OfflineOnlyHost(nav: AppNavigator, snackbar: SnackbarHostState) {
    val viewModels = remember { NavigationViewModels() }
    DisposableEffect(viewModels) { onDispose { viewModels.close() } }
    // Back at the root returns to the session screen; NavDisplay takes Back when it has more entries.
    BackHandler { nav.back() }
    CompositionLocalProvider(LocalNavigator provides nav) {
        Box(Modifier.fillMaxSize()) {
            NavDisplay(
                backStack = nav.backStack,
                onBack = { nav.back() },
                entryDecorators = listOf(
                    rememberSaveableStateHolderNavEntryDecorator(),
                    rememberViewModelStoreNavEntryDecorator(viewModelStoreOwner = viewModels),
                ),
                entryProvider = { e -> NavEntry(e, contentKey = e.id) { EntryContent(nav, it) } },
            )
            SnackbarHost(snackbar, Modifier.align(Alignment.BottomCenter).navigationBarsPadding())
        }
    }
}

/** Shows the offline files button: the resume can wait up to 90 s without a network (MEGAGLASS-UX-002). */
@Composable
private fun OfflineButton(onClick: () -> Unit) {
    val offline by MegaGlassApp.graph.offline.handles.collectAsStateWithLifecycle()
    if (offline.isNotEmpty()) TextButton(onClick = onClick) { Text(stringResource(R.string.offline_open)) }
}

/** The layout of the session screens. It scrolls in a short window (landscape, large text), so that all the actions stay reachable. */
@Composable
private fun SessionColumn(content: @Composable ColumnScope.() -> Unit) = Column(
    Modifier.fillMaxSize().safeDrawingPadding().verticalScroll(rememberScrollState()).padding(32.dp),
    verticalArrangement = Arrangement.Center,
    horizontalAlignment = Alignment.CenterHorizontally,
    content = content,
)

/** What the session does now; TalkBack reads each change. */
@Composable
private fun SessionProgress(@StringRes text: Int) {
    LoadingIndicator(Modifier.size(96.dp))
    Spacer(Modifier.height(24.dp))
    Text(
        stringResource(text),
        style = MaterialTheme.typography.titleMedium,
        modifier = Modifier.semantics { liveRegion = LiveRegionMode.Polite },
    )
}

/** The server logout and the local cleanup can take some seconds (up to 15 s offline). */
@Composable
private fun ClosingSession() = SessionColumn { SessionProgress(R.string.logging_out) }

@Composable
private fun LoadingSession(state: SessionState.Loading?, offerOffline: Boolean, onOffline: () -> Unit) = SessionColumn {
    SessionProgress(if (state?.stage == SessionState.Stage.FETCH_NODES) R.string.loading_files else R.string.logging_in)
    val progress = state?.progress
    if (progress != null) {
        Spacer(Modifier.height(16.dp))
        LinearWavyProgressIndicator(progress = { progress }, modifier = Modifier.width(200.dp))
    }
    if (offerOffline) {
        Spacer(Modifier.height(24.dp))
        OfflineButton(onOffline)
    }
}

/** The session cannot start, or the account is blocked (no [onRetry]). Without [onOffline] the offline files stay closed. */
@Composable
private fun SessionProblem(
    @DrawableRes icon: Int,
    @StringRes title: Int,
    message: String,
    container: Color,
    content: Color,
    onRetry: (() -> Unit)?,
    onOffline: (() -> Unit)?,
) {
    val scope = rememberCoroutineScope()
    var confirmLogout by remember { mutableStateOf(false) }
    SessionColumn {
        Box(Modifier.size(96.dp).background(container, MaterialTheme.shapes.extraLarge), contentAlignment = Alignment.Center) {
            Ic(icon, null, Modifier.size(48.dp), content)
        }
        Spacer(Modifier.height(24.dp))
        Text(stringResource(title), style = MaterialTheme.typography.headlineSmall, textAlign = TextAlign.Center)
        Spacer(Modifier.height(8.dp))
        Text(message, textAlign = TextAlign.Center, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Spacer(Modifier.height(24.dp))
        if (onRetry != null) Button(onClick = onRetry) { Text(stringResource(R.string.retry)) }
        if (onOffline != null) OfflineButton(onOffline)
        TextButton(onClick = { confirmLogout = true }) { Text(stringResource(R.string.logout)) }
    }
    if (confirmLogout) {
        ConfirmDialog(
            title = stringResource(R.string.logout_title),
            text = stringResource(R.string.logout_text),
            confirmLabel = stringResource(R.string.logout),
            destructive = true,
            icon = R.drawable.ic_logout,
            onConfirm = { scope.launch { MegaGlassApp.graph.session.logout() } },
            onDismiss = { confirmLogout = false },
        )
    }
}
