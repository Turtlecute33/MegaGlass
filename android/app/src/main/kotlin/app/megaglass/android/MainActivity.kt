package app.megaglass.android

import android.content.Intent
import android.content.ComponentName
import android.content.ActivityNotFoundException
import android.net.Uri
import android.os.Bundle
import android.view.WindowManager
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.core.net.toUri
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import app.megaglass.android.core.util.catching
import app.megaglass.android.feature.links.MEGA_HOSTS
import app.megaglass.android.feature.links.MegaLink
import app.megaglass.android.feature.links.findMegaLink
import app.megaglass.android.feature.links.parseMegaLink
import app.megaglass.android.ui.AppRoot
import app.megaglass.android.ui.IncomingAction
import app.megaglass.android.ui.theme.edgeToEdge
import app.megaglass.android.ui.theme.isDark
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.distinctUntilChangedBy
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {

    private val incoming = MutableStateFlow<IncomingAction?>(null)

    override fun onCreate(savedInstanceState: Bundle?) {
        val settings = MegaGlassApp.graph.settings
        // The bar icons follow the app theme, also after a system dark-mode change (MEGAGLASS-UX-007).
        edgeToEdge { res -> settings.current.themeMode.isDark(res.configuration.isNightModeActive) }
        super.onCreate(savedInstanceState)
        // No overlay of another app can cover or capture taps on the lock pad and secret screens (SEC-DATA-1).
        window.setHideOverlayWindows(true)
        // The lock grace after a picker follows the pause and the resume of this activity (MEGAGLASS-UX-004).
        lifecycle.addObserver(MegaGlassApp.graph.lock.activityObserver)
        if (savedInstanceState == null) {
            // A new activity is not the return from a picker: that return always has a saved state.
            MegaGlassApp.graph.lock.cancelReturn()
            if (!handle(intent)) {
                finish()
                return
            }
        } else incoming.value = savedInstanceState.pendingAction()

        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.CREATED) {
                settings.state.distinctUntilChangedBy { it.secureScreen to (it.passcodeHash != null) }.collect { s ->
                    if (s.secureScreen) window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
                    else window.clearFlags(WindowManager.LayoutParams.FLAG_SECURE)
                    // With the passcode on, Recents shows no snapshot of the content.
                    setRecentsScreenshotEnabled(s.passcodeHash == null)
                }
            }
        }

        setContent { AppRoot(incoming) }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        // A launcher tap while a picker is open must not use the picker's return grace.
        MegaGlassApp.graph.lock.cancelReturn()
        handle(intent)
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        // A link or files that wait for the unlock, the login or a destination. Android keeps the
        // access to the files as long as it keeps this activity.
        when (val action = incoming.value) {
            is IncomingAction.OpenLink -> outState.putString(PENDING_LINK, action.url)
            is IncomingAction.Upload -> outState.putParcelableArrayList(PENDING_UPLOAD, ArrayList(action.uris))
            else -> {}
        }
    }

    private fun Bundle.pendingAction(): IncomingAction? =
        getString(PENDING_LINK)?.let(IncomingAction::OpenLink)
            ?: getParcelableArrayList(PENDING_UPLOAD, Uri::class.java)?.let(IncomingAction::Upload)

    /** False when this activity has nothing to show: the browser opens the page, or a share has no file and no link. */
    private fun handle(intent: Intent): Boolean {
        // Debug builds only: open one cloud folder by path, for tests that must not show other content.
        if (BuildConfig.DEBUG) {
            intent.getStringExtra(EXTRA_DEBUG_OPEN_PATH)?.let {
                incoming.value = IncomingAction.OpenPath(it)
                return true
            }
        }
        // Another app can put values of any type into the extras: they are like no extras.
        val action = catching { incomingAction(intent) }.getOrNull()
        // A launcher tap or a text without a link must not drop an action that waits for the unlock.
        if (action != null) {
            // Shared files that wait for a destination also stay when the user taps a notification of the app.
            val fromNotification = action == IncomingAction.ShowTransfers || action == IncomingAction.ShowPlayer
            if (!fromNotification || incoming.value !is IncomingAction.Upload) incoming.value = action
            return true
        }
        return when (intent.action) {
            Intent.ACTION_VIEW -> !openInBrowser(intent)
            Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE -> {
                Toast.makeText(this, R.string.share_nothing, Toast.LENGTH_LONG).show()
                false
            }
            else -> true
        }
    }

    private fun incomingAction(intent: Intent): IncomingAction? = when (intent.action) {
        Intent.ACTION_VIEW -> intent.dataString?.takeIf { parseMegaLink(it) !is MegaLink.Invalid }?.let(IncomingAction::OpenLink)
        Intent.ACTION_SEND -> intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
            ?.let { IncomingAction.Upload(listOf(it)) } ?: sharedLink(intent)
        Intent.ACTION_SEND_MULTIPLE -> intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java)
            ?.filterNotNull()?.takeIf { it.isNotEmpty() }?.let(IncomingAction::Upload) ?: sharedLink(intent)
        ACTION_TRANSFERS -> IncomingAction.ShowTransfers
        ACTION_PLAYER -> IncomingAction.ShowPlayer
        else -> null
    }

    /** A shared text, for example a link from a browser or a chat: opens the first MEGA link in it. */
    private fun sharedLink(intent: Intent): IncomingAction? =
        intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()?.let(::findMegaLink)?.let(IncomingAction::OpenLink)

    /**
     * Opens a page of the MEGA website that is not a share, for example account recovery. False for
     * all other addresses. The link filter also matches these pages, so the chooser leaves out this
     * activity to prevent a redirect loop.
     */
    private fun openInBrowser(intent: Intent): Boolean {
        val uri = parseMegaLink(intent.dataString.orEmpty()).url.toUri()
        if (uri.scheme?.lowercase() !in setOf("http", "https") || uri.host?.lowercase() !in MEGA_HOSTS) return false
        val browser = Intent.createChooser(Intent(Intent.ACTION_VIEW, uri), null)
            .putExtra(Intent.EXTRA_EXCLUDE_COMPONENTS, arrayOf(ComponentName(this, MainActivity::class.java)))
        try { startActivity(browser) } catch (_: ActivityNotFoundException) {
            Toast.makeText(this, R.string.no_app_to_open, Toast.LENGTH_LONG).show()
        }
        return true
    }

    companion object {
        const val ACTION_TRANSFERS = "app.megaglass.android.TRANSFERS"
        const val ACTION_PLAYER = "app.megaglass.android.PLAYER"
        private const val EXTRA_DEBUG_OPEN_PATH = "debug_open_path"
        private const val PENDING_LINK = "pending_link"
        private const val PENDING_UPLOAD = "pending_upload"
    }
}
