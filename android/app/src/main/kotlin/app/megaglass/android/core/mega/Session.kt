package app.megaglass.android.core.mega

import app.megaglass.android.core.util.catching

import android.content.res.Resources
import app.megaglass.android.R
import app.megaglass.android.core.util.userMessage
import app.megaglass.android.core.storage.AppSettings
import app.megaglass.android.core.storage.SessionStore
import app.megaglass.android.core.storage.Settings
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.async
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.distinctUntilChangedBy
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import nz.mega.sdk.MegaApiJava
import nz.mega.sdk.MegaError
import nz.mega.sdk.MegaEvent
import nz.mega.sdk.MegaTransfer
import java.util.concurrent.atomic.AtomicLong

sealed interface SessionState {
    /** Reading the saved session. */
    data object Starting : SessionState
    data object LoggedOut : SessionState
    /** Local data is being removed; account views and login must stay hidden. */
    data object Closing : SessionState
    /** Logging in or loading the file tree; [progress] is 0..1 or null when unknown. */
    data class Loading(val stage: Stage, val progress: Float?) : SessionState
    data object Ready : SessionState
    data class Blocked(val message: String) : SessionState
    /**
     * The saved session could not be resumed (for example no network); it is kept for a retry. With
     * [cleanup], a logout could not remove the local data, and a retry removes it.
     */
    data class Failed(val message: String, val cleanup: Boolean = false) : SessionState

    enum class Stage { LOGIN, FETCH_NODES }
}

/** Thrown by [Session.login] when the account has two-factor authentication. */
class TwoFactorRequired : Exception("Two-factor authentication code required")

/** Login, logout, and the saved session. */
class Session(
    private val mega: Mega,
    /** For the user text of the session states. */
    private val res: Resources,
    private val store: SessionStore,
    private val settings: Settings,
    private val scope: CoroutineScope,
    /** Deletes local data (caches, offline files) after a logout. */
    private val onLoggedOut: suspend () -> Unit,
    private val onReady: () -> Unit = {},
    /** The login works, but this device could not store it for the next start. */
    private val onSaveFailed: () -> Unit = {},
) {
    private val api get() = mega.api
    private val _state = MutableStateFlow<SessionState>(SessionState.Starting)
    val state: StateFlow<SessionState> = _state.asStateFlow()

    val isReady get() = _state.value == SessionState.Ready

    private val _notice = MutableStateFlow<String?>(null)
    /** Shown on the login screen: MEGA ended the session, or the last logout could not end it on the server. */
    val notice: StateFlow<String?> = _notice.asStateFlow()

    @Volatile private var startJob: Job? = null
    private val lifecycle = Mutex()
    @Volatile private var authJob: Job? = null
    @Volatile private var cleanupRequired = false

    init {
        scope.launch {
            mega.sessionEnded.collect {
                if (_state.value == SessionState.Ready || _state.value is SessionState.Blocked) {
                    _notice.value = res.getString(R.string.session_ended)
                    logout(localOnly = true)
                }
            }
        }
        scope.launch {
            // The saved session stays valid, so Retry logs in again.
            mega.sdkLoggedOut.collect { code ->
                _state.compareAndSet(SessionState.Ready, SessionState.Failed(res.getString(if (code == MegaError.API_ESSL) R.string.error_ssl else R.string.session_sdk_logged_out)))
            }
        }
        scope.launch {
            mega.events.collect { event ->
                if (event.type != MegaEvent.EVENT_ACCOUNT_BLOCKED) return@collect
                val text = event.text ?: res.getString(R.string.auth_blocked)
                // 500 and 700: the user unblocks the account on mega.nz and the SDK keeps the session, so Retry resumes it.
                val temporary = event.number == MegaApiJava.ACCOUNT_BLOCKED_VERIFICATION_EMAIL.toLong() ||
                    event.number == MegaApiJava.ACCOUNT_BLOCKED_VERIFICATION_SMS.toLong()
                // A blocked SDK can leave the resume without an answer. Retry must be able to start a new one.
                if (temporary) startJob?.cancel()
                _state.update {
                    if (it !is SessionState.Loading && it != SessionState.Ready) it
                    else if (temporary) SessionState.Failed(text) else SessionState.Blocked(text)
                }
            }
        }
        scope.launch {
            settings.state.distinctUntilChangedBy { it.fastTransfers }
                .collect { applyTransferSettings(it) }
        }
    }

    /** The next [start] logs out on this device instead of a resume (as after a failed cleanup). */
    fun discardSaved() {
        cleanupRequired = true
    }

    /** Resumes the saved session, if there is one. Safe to call more than once. */
    @Synchronized
    fun start() {
        if (startJob?.isActive == true) return
        if (_state.value is SessionState.Failed) _state.value = SessionState.Starting
        // A second fastLogin (for example from the camera upload worker) would abort the first one.
        if (_state.value != SessionState.Starting) return
        startJob = scope.launch(Dispatchers.IO, start = CoroutineStart.LAZY) {
            lifecycle.withLock {
                if (cleanupRequired) {
                    _state.value = SessionState.Closing
                    clearLocal()
                    return@launch
                }
                val saved = catching { withContext(Dispatchers.IO) { store.load() } }.getOrElse {
                    _state.value = SessionState.Failed(res.getString(R.string.session_read_failed))
                    return@launch
                }
                if (saved == null) {
                    clearLocal()
                    return@launch
                }
                catching {
                    _state.value = SessionState.Loading(SessionState.Stage.LOGIN, null)
                    try {
                        // After a temporary block the SDK is still logged in; a second fastLogin needs a clean client.
                        if (api.isLoggedIn != 0) abortLogin()
                        mega.useDeviceId()
                        val sent = withTimeoutOrNull(LOGIN_TIMEOUT_MS) { api.await { fastLogin(saved, it) } }
                        if (sent == null) throw MegaException(MegaError.API_EAGAIN, res.getString(R.string.auth_timed_out))
                        // After the login, which resets it, and before the SDK resumes the queue.
                        if (settings.current.transfersPaused) api.await { pauseTransfers(true, it) }
                        fetchNodes()
                    } catch (e: Exception) {
                        // A timed-out request continues in the SDK, and Retry would send a second
                        // login over it. A local logout stops it and keeps the saved session.
                        if (e !is CancellationException) {
                            awaitBlockReason(e)
                            abortLogin()
                        }
                        throw e
                    }
                }.onFailure { e ->
                    // Without a network the saved session stays: the SDK can still open the local cache.
                    if (e is MegaException && (e.code == MegaError.API_ESID || e.code == MegaError.API_ENOENT)) {
                        _notice.value = res.getString(R.string.session_ended)
                        clearLocal()
                    } else {
                        val text = if (e.isBlocked()) res.getString(R.string.auth_blocked) else res.userMessage(e)
                        _state.update { if (it is SessionState.Loading) SessionState.Failed(text) else it }
                    }
                }
            }
        }
        startJob!!.start()
    }

    /** Throws [TwoFactorRequired] when a code is needed; call again with [pin]. */
    suspend fun login(email: String, password: String, pin: String? = null) = scope.async(Dispatchers.IO, start = CoroutineStart.LAZY) {
        lifecycle.withLock {
            check(_state.value == SessionState.LoggedOut) { "Another session operation is in progress" }
            _state.value = SessionState.Loading(SessionState.Stage.LOGIN, null)
            try {
                mega.useDeviceId()
                val sent = withTimeoutOrNull(LOGIN_TIMEOUT_MS) {
                    if (pin == null) {
                        api.await { login(email.trim(), password, it) }
                    } else {
                        api.await { multiFactorAuthLogin(email.trim(), password, pin, it) }
                    }
                }
                if (sent == null) {
                    // The SDK request continues; without this a late success logs in behind the login screen.
                    abortLogin()
                    throw MegaException(MegaError.API_EAGAIN, res.getString(R.string.auth_timed_out))
                }
            } catch (e: Exception) {
                if (_state.value != SessionState.Closing) _state.value = SessionState.LoggedOut
                if (e is MegaException && e.code == MegaError.API_EMFAREQUIRED) throw TwoFactorRequired()
                throw e
            }
            try {
                fetchNodes()
                _notice.value = null
            } catch (e: Throwable) {
                // Only a logout cancels the login, and it also ends the new session on the server.
                if (e is CancellationException) throw e
                awaitBlockReason(e)
                val blocked = when (val s = _state.value) {
                    is SessionState.Blocked -> s.message
                    is SessionState.Failed -> s.message
                    else -> null
                }
                // Back to the login screen with the error, not a spinner without a way out.
                abortLogin()
                if (_state.value != SessionState.Closing) _state.value = SessionState.LoggedOut
                throw if (blocked == null) e else MegaException(MegaError.API_EBLOCKED, blocked)
            }
        }
    }.also { authJob = it; it.start() }.await()

    private suspend fun abortLogin() {
        withContext(NonCancellable) { withTimeoutOrNull(LOGOUT_TIMEOUT_MS) { catching { api.await { localLogout(it) } } } }
    }

    private fun Throwable.isBlocked() = this is MegaException && code == MegaError.API_EBLOCKED

    /**
     * After API_EBLOCKED the SDK asks the server for the reason, and EVENT_ACCOUNT_BLOCKED brings it
     * into [state]. A logout stops that question, so wait for the answer first.
     */
    private suspend fun awaitBlockReason(e: Throwable) {
        if (e.isBlocked()) withTimeoutOrNull(BLOCK_REASON_TIMEOUT_MS) { _state.first { it !is SessionState.Loading } }
    }

    /**
     * Large accounts can load for minutes, so only a load without progress for [FETCH_STALL_MS]
     * times out (for example no network and no local cache).
     */
    private suspend fun fetchNodes() {
        // A block or a logout can come before this.
        _state.update { if (it is SessionState.Loading) SessionState.Loading(SessionState.Stage.FETCH_NODES, null) else it }
        val progressAt = AtomicLong(System.nanoTime())
        var received = 0L
        coroutineScope {
            val watchdog = launch {
                while (System.nanoTime() - progressAt.get() < FETCH_STALL_MS * 1_000_000) delay(1_000)
                throw MegaException(MegaError.API_EAGAIN, res.getString(R.string.auth_timed_out))
            }
            try {
                api.await(onUpdate = { r ->
                    // The SDK also sends an update for each connection that fails.
                    if (r.transferredBytes > 0 && r.transferredBytes != received) {
                        received = r.transferredBytes
                        progressAt.set(System.nanoTime())
                    }
                    val total = r.totalBytes
                    if (total > 0) {
                        _state.update { if (it is SessionState.Loading) SessionState.Loading(SessionState.Stage.FETCH_NODES, r.transferredBytes.toFloat() / total) else it }
                    }
                }) { fetchNodes(it) }
            } finally {
                watchdog.cancel()
            }
        }
        api.dumpSession()?.let { token ->
            catching { withContext(Dispatchers.IO) { store.save(token) } }.onFailure { onSaveFailed() }
        }
        applyTransferSettings(settings.current)
        onReady()
        _state.update { if (it is SessionState.Loading) SessionState.Ready else it }
    }

    /**
     * Without a network the SDK repeats a request for ever. No local logout after the timeout:
     * [resendSignupLink] needs the session of the signup.
     */
    private suspend fun bounded(request: suspend () -> Unit) {
        withTimeoutOrNull(LOGIN_TIMEOUT_MS) { request() }
            ?: throw MegaException(MegaError.API_EAGAIN, res.getString(R.string.auth_timed_out))
    }

    suspend fun createAccount(email: String, password: String, firstName: String, lastName: String) = bounded {
        api.await { createAccount(email.trim(), password, firstName.trim(), lastName.trim(), it) }
    }

    suspend fun resendSignupLink(email: String, name: String) = bounded {
        api.await { resendSignupLink(email.trim(), name, it) }
    }

    /** Sends the password reset e-mail. The reset itself happens on mega.nz with the recovery key. */
    suspend fun sendPasswordReset(email: String) = bounded {
        api.await { resetPassword(email.trim(), true, it) }
    }

    /**
     * Logs out on the server, or only on this device when the server does not answer in time
     * (no network). Runs in the app scope, so that leaving the screen does not stop it halfway.
     */
    suspend fun logout(localOnly: Boolean = false) = scope.async(Dispatchers.IO) {
        cleanupRequired = true
        _state.value = SessionState.Closing
        startJob?.cancelAndJoin()
        authJob?.cancelAndJoin()
        lifecycle.withLock {
            // A second logout, or the passcode wipe on the login screen, has no session to end.
            val open = store.exists() || api.isLoggedIn != 0
            // Forget the saved session first: if the process dies during the server logout (up to
            // 15 s), the next start must not resume it. clearLocal tries again and shows a failure.
            catching { store.clear() }
            // Without a login in the SDK (for example after a failed resume) a logout cannot reach the server.
            val remote = if (localOnly || api.isLoggedIn == 0) null
            else withTimeoutOrNull(LOGOUT_TIMEOUT_MS) { catching { api.await { logout(it) } } }
            if (remote?.isSuccess != true) {
                withTimeoutOrNull(LOGOUT_TIMEOUT_MS) { catching { api.await { localLogout(it) } } }
                // ESID: the session ended on the server already (for example, from another device).
                val endedOnServer = (remote?.exceptionOrNull() as? MegaException)?.code == MegaError.API_ESID
                if (open && !localOnly && !endedOnServer) _notice.value = res.getString(R.string.session_server_active)
            }
            clearLocal()
        }
    }.await()

    private suspend fun clearLocal() {
        cleanupRequired = true
        try {
            withContext(Dispatchers.IO) { store.clear() }
            onLoggedOut()
            cleanupRequired = false
            _state.value = SessionState.LoggedOut
        } catch (e: Exception) {
            if (e is CancellationException) throw e
            _state.value = SessionState.Failed(res.getString(R.string.session_cleanup_failed), cleanup = true)
        }
    }

    private fun applyTransferSettings(s: AppSettings) {
        if (api.isLoggedIn == 0) return
        val down = if (s.fastTransfers) 8 else 4
        val up = if (s.fastTransfers) 8 else 3
        api.setMaxConnections(MegaTransfer.TYPE_DOWNLOAD, down)
        api.setMaxConnections(MegaTransfer.TYPE_UPLOAD, up)
    }

    private companion object {
        const val LOGOUT_TIMEOUT_MS = 15_000L
        const val LOGIN_TIMEOUT_MS = 90_000L
        const val FETCH_STALL_MS = 180_000L
        const val BLOCK_REASON_TIMEOUT_MS = 15_000L
    }
}
