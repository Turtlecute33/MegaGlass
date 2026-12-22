package app.megaglass.android.core.security

import android.content.ActivityNotFoundException
import android.os.SystemClock
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyPermanentlyInvalidatedException
import android.security.keystore.KeyProperties
import android.util.Base64
import androidx.lifecycle.DefaultLifecycleObserver
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleObserver
import androidx.lifecycle.LifecycleOwner
import app.megaglass.android.core.storage.Settings
import app.megaglass.android.core.util.catching
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withContext
import java.security.KeyStore
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.UnrecoverableKeyException
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.PBEKeySpec

/**
 * The app passcode lock. The passcode is stored only as a salted PBKDF2-SHA256 hash.
 * The app locks when it returns from the background after the configured timeout.
 */
class AppLock(private val settings: Settings) : DefaultLifecycleObserver {

    private val _locked = MutableStateFlow(settings.current.passcodeHash != null)
    val locked: StateFlow<Boolean> = _locked.asStateFlow()

    private var backgroundSince = 0L

    private val grace = ReturnGrace(clock = SystemClock::elapsedRealtime)

    val isEnabled: Boolean get() = settings.current.passcodeHash != null

    /**
     * Call just before the app starts a picker, the camera, a share sheet or a settings page: the
     * return from it does not lock (MEGAGLASS-UX-004). A normal exit to Home or Recents still locks.
     */
    fun expectReturn() = grace.expect()

    /**
     * Starts a picker, the camera or a settings page with [expectReturn]. False when no app can
     * open it: then the grace does not start. Call it on the main thread.
     */
    fun startOutside(start: () -> Unit): Boolean = try {
        start()
        expectReturn()
        true
    } catch (_: ActivityNotFoundException) {
        false
    }

    /** Waits until the activity of [lifecycle] is in front and the app is not locked. */
    suspend fun awaitOpen(lifecycle: Lifecycle) {
        combine(lifecycle.currentStateFlow, locked) { state, locked -> state.isAtLeast(Lifecycle.State.RESUMED) && !locked }.first { it }
    }

    override fun onStop(owner: LifecycleOwner) {
        backgroundSince = SystemClock.elapsedRealtime()
    }

    override fun onStart(owner: LifecycleOwner) {
        // Each return ends the grace, also when the lock is off or already shows.
        if (!grace.consume()) lockIfDue()
    }

    /**
     * Call when the activity gets a new intent. A launcher tap, a link, a share or a notification
     * also removes a picker above the activity, but it is not the return from that picker: the
     * grace ends, and a return that the grace let through locks when the timeout is due.
     */
    fun cancelReturn() {
        if (grace.cancel()) lockIfDue()
    }

    private fun lockIfDue() {
        val s = settings.current
        if (s.passcodeHash == null || _locked.value || backgroundSince == 0L) return
        if (SystemClock.elapsedRealtime() - backgroundSince >= s.lockTimeout * 1000L) _locked.value = true
    }

    /**
     * Add to the lifecycle of the activity. The process gets no pause or resume for a picker that
     * closes within 700 ms, so the grace must follow the activity.
     */
    val activityObserver: LifecycleObserver = object : DefaultLifecycleObserver {
        override fun onPause(owner: LifecycleOwner) = grace.leave()

        override fun onResume(owner: LifecycleOwner) = grace.resume()
    }

    /** Wrong passcodes in a row, also across app restarts. */
    var failures: Int = settings.current.lockFailures
        private set

    /** Checks [passcode] on the lock screen and counts the wrong ones toward the wipe. */
    suspend fun verify(passcode: String): Boolean {
        val ok = matches(passcode)
        failures = settings.update { it.copy(lockFailures = if (ok) 0 else it.lockFailures + 1) }.lockFailures
        return ok
    }

    /** Wrong passcodes in Settings since the last unlock, in memory only. */
    private var settingsMisses = 0

    /**
     * Checks [passcode] in an unlocked app (Settings). A wrong entry does not move toward the
     * wipe, but after [SETTINGS_TRIES] wrong entries the app locks, and the lock screen counts.
     */
    suspend fun confirm(passcode: String): Boolean {
        val ok = matches(passcode)
        if (ok) settingsMisses = 0 else if (++settingsMisses >= SETTINGS_TRIES) lockNow()
        return ok
    }

    /** Locks at once, when a passcode is set. */
    fun lockNow() {
        if (isEnabled) _locked.value = true
    }

    private suspend fun matches(passcode: String): Boolean = withContext(Dispatchers.Default) {
        val stored = settings.current.passcodeHash ?: return@withContext true
        catching {
            val parts = stored.split(":")
            if (parts.size != 2) return@catching false
            val salt = Base64.decode(parts[0], Base64.NO_WRAP)
            val hash = Base64.decode(parts[1], Base64.NO_WRAP)
            salt.size == 16 && hash.size == 32 && MessageDigest.isEqual(hash, derive(passcode, salt))
        }.getOrDefault(false)
    }

    /** After an unlock that did not use the passcode (biometric). */
    suspend fun resetFailures() {
        failures = settings.update { it.copy(lockFailures = 0) }.lockFailures
    }

    fun unlock() {
        settingsMisses = 0
        _locked.value = false
    }

    /**
     * Turns biometric unlock on or off. On creates a Keystore key that only a strong biometric
     * can use; a fingerprint or face added later makes the key invalid.
     */
    suspend fun setBiometric(on: Boolean) {
        withContext(Dispatchers.IO) {
            if (on) createBiometricKey() else catching { keyStore().deleteEntry(BIOMETRIC_KEY) }
        }
        settings.update { it.copy(biometricUnlock = on) }
    }

    /**
     * The cipher for the biometric prompt, or null when the key is missing or invalid (the
     * biometrics of the device changed). Throws when the Keystore is not available.
     */
    fun biometricCipher(): Cipher? = try {
        val key = keyStore().getKey(BIOMETRIC_KEY, null) as? SecretKey
        key?.let { Cipher.getInstance(BIOMETRIC_TRANSFORMATION).apply { init(Cipher.ENCRYPT_MODE, it) } }
    } catch (_: KeyPermanentlyInvalidatedException) {
        null
    } catch (_: UnrecoverableKeyException) {
        null
    }

    /** Unlocks when the biometric prompt authorized [cipher] (from [biometricCipher]). */
    fun unlockWithBiometric(cipher: Cipher): Boolean {
        val ok = catching { cipher.doFinal(ByteArray(16)) }.isSuccess
        if (ok) unlock()
        return ok
    }

    private fun keyStore() = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }

    private fun createBiometricKey() {
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        generator.init(
            KeyGenParameterSpec.Builder(BIOMETRIC_KEY, KeyProperties.PURPOSE_ENCRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .setUserAuthenticationRequired(true)
                .setUserAuthenticationParameters(0, KeyProperties.AUTH_BIOMETRIC_STRONG)
                .setInvalidatedByBiometricEnrollment(true)
                .build(),
        )
        generator.generateKey()
    }

    /** Sets a new passcode, or turns the lock off with null. */
    suspend fun setPasscode(passcode: String?) {
        val value = passcode?.let {
            withContext(Dispatchers.Default) {
                val salt = ByteArray(16).also(SecureRandom()::nextBytes)
                Base64.encodeToString(salt, Base64.NO_WRAP) + ":" + Base64.encodeToString(derive(it, salt), Base64.NO_WRAP)
            }
        }
        failures = 0
        if (value == null) withContext(Dispatchers.IO) { catching { keyStore().deleteEntry(BIOMETRIC_KEY) } }
        settings.update {
            it.copy(
                passcodeHash = value,
                passcodeLength = passcode?.length ?: it.passcodeLength,
                biometricUnlock = if (value == null) false else it.biometricUnlock,
                lockFailures = 0,
            )
        }
        // Only turning the lock off unlocks: a lock that engaged during a change must stay.
        if (value == null) _locked.value = false
    }

    private fun derive(passcode: String, salt: ByteArray): ByteArray {
        val spec = PBEKeySpec(passcode.toCharArray(), salt, 120_000, 256)
        return try {
            SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(spec).encoded
        } finally {
            spec.clearPassword()
        }
    }

    private companion object {
        const val BIOMETRIC_KEY = "megaglass.lock.biometric"
        const val BIOMETRIC_TRANSFORMATION = "AES/GCM/NoPadding"
        const val SETTINGS_TRIES = 3
    }
}

/**
 * One return to the app without the lock, after the app started another activity on purpose
 * (MEGAGLASS-UX-004). It ends at the first return or after [limitMs], whichever comes first.
 * [leave] and [resume] follow the activity, [consume] follows the process.
 */
internal class ReturnGrace(
    private val limitMs: Long = 120_000,
    /** The activity pauses this soon after [expect] when the other activity starts. */
    private val startMs: Long = 5_000,
    private val clock: () -> Long,
) {
    @Volatile private var since = 0L
    @Volatile private var until = 0L
    @Volatile private var left = false
    @Volatile private var used = false

    fun expect() {
        left = false
        since = clock()
        until = since + limitMs
    }

    /**
     * ON_PAUSE of the activity. A first pause long after [expect] is not the start of the other
     * activity (for example, no app could open it), so the grace ends and the next return locks.
     */
    fun leave() {
        if (!left && clock() - since > startMs) until = 0L
        left = true
    }

    /**
     * ON_START of the process: true once, for a return inside the limit. Only after a [leave]:
     * without a pause, the other activity did not open (for example, the app was in the
     * background when it tried to start it).
     */
    fun consume(): Boolean {
        val end = until
        until = 0L
        used = end != 0L && left && clock() < end
        return used
    }

    /**
     * A new intent: ends the grace. True when [consume] let this return through and the activity
     * did not resume yet, so the lock must be checked now.
     */
    fun cancel(): Boolean {
        until = 0L
        return used.also { used = false }
    }

    /**
     * ON_RESUME of the activity. After a pause without a stop (a picker that does not cover the
     * app, or a picker that closes at once), the grace ends. A grace that starts at this resume
     * (a picker after a settings page) stays.
     */
    fun resume() {
        if (left) until = 0L
        used = false
    }
}
