package app.megaglass.android.ui.components

import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.os.Handler
import android.os.Looper
import android.os.PersistableBundle
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputConnection
import androidx.annotation.DrawableRes
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LoadingIndicator
import androidx.compose.material3.MaterialShapes
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.toShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.compositionLocalOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.InterceptPlatformTextInput
import androidx.compose.ui.platform.PlatformTextInputInterceptor
import androidx.compose.ui.platform.PlatformTextInputMethodRequest
import androidx.compose.ui.platform.PlatformTextInputSession
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.error
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextRange
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.TextFieldValue
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.core.net.toUri
import androidx.work.ExistingWorkPolicy
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.Worker
import androidx.work.WorkerParameters
import androidx.work.workDataOf
import app.megaglass.android.R
import java.util.UUID
import java.util.concurrent.TimeUnit

/** A Material Symbols icon from res/drawable. */
@Composable
fun Ic(
    @DrawableRes id: Int,
    contentDescription: String? = null,
    modifier: Modifier = Modifier,
    tint: Color = androidx.compose.material3.LocalContentColor.current,
) = Icon(painterResource(id), contentDescription, modifier, tint)

@Composable
fun IconAction(@DrawableRes id: Int, label: String, onClick: () -> Unit, enabled: Boolean = true) {
    IconButton(onClick = onClick, enabled = enabled) { Ic(id, label) }
}

@Composable
fun BackButton(onClick: () -> Unit) = IconAction(R.drawable.ic_arrow_back, stringResource(R.string.back), onClick)

/** Centered expressive loading indicator. */
@Composable
fun LoadingBox(modifier: Modifier = Modifier, message: String? = null) {
    Column(
        modifier.fillMaxSize(),
        verticalArrangement = Arrangement.Center,
        horizontalAlignment = Alignment.CenterHorizontally,
    ) {
        LoadingIndicator(Modifier.size(64.dp))
        if (message != null) {
            Spacer(Modifier.height(16.dp))
            Text(message, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}

/**
 * Empty or error state: an icon in a Material shape, a title, a message, and an optional action.
 * It scrolls on a short screen, and so that a pull to refresh works. In a lazy list it needs a height.
 */
@Composable
fun EmptyState(
    @DrawableRes icon: Int,
    title: String,
    modifier: Modifier = Modifier,
    message: String? = null,
    actionLabel: String? = null,
    onAction: (() -> Unit)? = null,
) {
    Column(
        modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(32.dp),
        verticalArrangement = Arrangement.Center,
        horizontalAlignment = Alignment.CenterHorizontally,
    ) {
        Box(
            Modifier.size(112.dp).background(MaterialTheme.colorScheme.secondaryContainer, MaterialShapes.Cookie9Sided.toShape()),
            contentAlignment = Alignment.Center,
        ) {
            Ic(icon, null, Modifier.size(48.dp), tint = MaterialTheme.colorScheme.onSecondaryContainer)
        }
        Spacer(Modifier.height(24.dp))
        Text(title, style = MaterialTheme.typography.titleLarge, textAlign = TextAlign.Center)
        if (message != null) {
            Spacer(Modifier.height(8.dp))
            Text(
                message,
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                textAlign = TextAlign.Center,
            )
        }
        if (actionLabel != null && onAction != null) {
            Spacer(Modifier.height(24.dp))
            FilledTonalButton(onClick = onAction) { Text(actionLabel) }
        }
    }
}

/** An error in place of the content. TalkBack reads it when it appears. */
@Composable
fun ErrorState(message: String, onRetry: (() -> Unit)?, modifier: Modifier = Modifier) = EmptyState(
    icon = R.drawable.ic_cloud_off,
    title = stringResource(R.string.error_title),
    message = message,
    actionLabel = if (onRetry != null) stringResource(R.string.retry) else null,
    onAction = onRetry,
    modifier = modifier.semantics(mergeDescendants = true) { liveRegion = LiveRegionMode.Polite },
)

/** True while the app lock covers the app. */
val LocalAppLocked = compositionLocalOf { false }

private class Shown { var value = false }

/**
 * False for a dialog or sheet that first appears while the app is locked, until the unlock: its
 * window would be added above the lock window. One that was open before the lock stays.
 */
@Composable
fun rememberDialogAllowed(): Boolean {
    val locked = LocalAppLocked.current
    val shown = remember { Shown() }
    if (!locked) shown.value = true
    return shown.value
}

@Composable
fun ConfirmDialog(
    title: String,
    text: String?,
    confirmLabel: String,
    onConfirm: () -> Unit,
    onDismiss: () -> Unit,
    destructive: Boolean = false,
    @DrawableRes icon: Int? = null,
) {
    if (!rememberDialogAllowed()) return
    AlertDialog(
        onDismissRequest = onDismiss,
        icon = icon?.let { { Ic(it) } },
        title = { Text(title) },
        text = text?.let { { Text(it, Modifier.verticalScroll(rememberScrollState())) } },
        confirmButton = {
            Button(
                onClick = { onConfirm(); onDismiss() },
                colors = if (destructive) ButtonDefaults.buttonColors(
                    containerColor = MaterialTheme.colorScheme.error,
                    contentColor = MaterialTheme.colorScheme.onError,
                ) else ButtonDefaults.buttonColors(),
            ) { Text(confirmLabel) }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.cancel)) } },
    )
}

/**
 * One text field in a dialog (new folder, rename, password...).
 * [validate] returns an error message or null. With [selectBaseName] the file extension is not selected.
 */
@Composable
fun TextInputDialog(
    title: String,
    label: String,
    confirmLabel: String,
    onConfirm: (String) -> Unit,
    onDismiss: () -> Unit,
    initial: String = "",
    selectBaseName: Boolean = false,
    password: Boolean = false,
    keyboardType: KeyboardType = KeyboardType.Text,
    validate: (String) -> String? = { if (it.isBlank()) "" else null },
) {
    if (!rememberDialogAllowed()) return
    // A dot at the start is not an extension (".nomedia").
    val dot = initial.lastIndexOf('.')
    val end = if (selectBaseName && dot > 0) dot else initial.length
    var value by remember { mutableStateOf(TextFieldValue(initial, TextRange(0, end))) }
    val error = validate(value.text.trim())
    val focus = remember { FocusRequester() }
    LaunchedEffect(Unit) { focus.requestFocus() }
    val submit = {
        // Checks the text again: a keyboard can correct it and send Done before the next frame.
        val text = value.text.trim()
        if (validate(text) == null) { onConfirm(text); onDismiss() }
    }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(title) },
        text = {
            val field = @Composable {
                OutlinedTextField(
                    value = value,
                    onValueChange = { value = it },
                    label = { Text(label) },
                    singleLine = true,
                    isError = error != null && error.isNotEmpty(),
                    supportingText = if (!error.isNullOrEmpty()) { { Text(error) } } else null,
                    visualTransformation = if (password) PasswordVisualTransformation() else androidx.compose.ui.text.input.VisualTransformation.None,
                    keyboardOptions = KeyboardOptions(
                        keyboardType = if (password && keyboardType == KeyboardType.Text) KeyboardType.Password else keyboardType,
                        imeAction = ImeAction.Done,
                    ),
                    keyboardActions = KeyboardActions(onDone = { submit() }),
                    modifier = Modifier.fillMaxWidth().focusRequester(focus).semantics { if (!error.isNullOrEmpty()) error(error) },
                )
            }
            if (password) NoLearning(field) else field()
        },
        confirmButton = { Button(onClick = submit, enabled = error == null) { Text(confirmLabel) } },
        dismissButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.cancel)) } },
    )
}

/**
 * The keyboard must not learn the text of the fields in [content] (IME_FLAG_NO_PERSONALIZED_LEARNING):
 * for secrets such as a link key (MEGAGLASS-PRIV-003).
 */
@Composable
fun NoLearning(content: @Composable () -> Unit) = InterceptPlatformTextInput(NoLearningInput, content)

private object NoLearningInput : PlatformTextInputInterceptor {
    override suspend fun interceptStartInputMethod(
        request: PlatformTextInputMethodRequest,
        nextHandler: PlatformTextInputSession,
    ): Nothing = nextHandler.startInputMethod(object : PlatformTextInputMethodRequest {
        override fun createInputConnection(outAttributes: EditorInfo): InputConnection =
            request.createInputConnection(outAttributes).also {
                outAttributes.imeOptions = outAttributes.imeOptions or EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING
            }
    })
}

/** Characters that MEGA does not allow in names. */
fun invalidNameError(name: String, invalidMessage: String): String? = when {
    name.isBlank() -> ""
    name.any { it in "\\/:*?\"<>|" } -> invalidMessage
    name == "." || name == ".." -> invalidMessage
    else -> null
}

@Composable
fun SectionHeader(text: String, modifier: Modifier = Modifier) {
    Text(
        text,
        style = MaterialTheme.typography.labelLarge,
        color = MaterialTheme.colorScheme.primary,
        modifier = modifier.semantics { heading() }.padding(start = 16.dp, end = 16.dp, top = 24.dp, bottom = 8.dp),
    )
}

/** Thick rounded usage bar, for storage and transfer quota. */
@Composable
fun UsageBar(fraction: Float, modifier: Modifier = Modifier, height: Dp = 12.dp) {
    val color = when {
        fraction >= 0.95f -> MaterialTheme.colorScheme.error
        fraction >= 0.8f -> app.megaglass.android.ui.theme.AppTheme.extra.warning
        else -> MaterialTheme.colorScheme.primary
    }
    androidx.compose.material3.LinearProgressIndicator(
        progress = { fraction.coerceIn(0f, 1f) },
        modifier = modifier.fillMaxWidth().height(height),
        color = color,
        trackColor = MaterialTheme.colorScheme.surfaceContainerHighest,
        gapSize = 4.dp,
        drawStopIndicator = {},
    )
}

/**
 * Copies a secret (a link with its key, a recovery key); Android 13+ hides it in the clipboard preview.
 * With [expire] the clip is removed after [SECRET_CLIP_MS]. If the app is not in the foreground then,
 * the clipboard is cleared whatever it holds. A [ClearClipWorker] job also clears it when the process
 * stops before the delay ends (MEGAGLASS-SEC-005).
 */
fun copySensitive(context: Context, text: String, expire: Boolean = false) {
    val app = context.applicationContext
    val clipboard = app.getSystemService(ClipboardManager::class.java)
    val id = UUID.randomUUID().toString()
    val clip = ClipData.newPlainText("MEGA", text)
    clip.description.extras = PersistableBundle().apply {
        putBoolean(ClipDescription.EXTRA_IS_SENSITIVE, true)
        if (expire) putString(CLIP_ID, id)
    }
    clipboard.setPrimaryClip(clip)
    if (!expire) return
    // One name for each clip: the Handler of one clip must not cancel the job of a later clip.
    val work = "clear-clip-$id"
    WorkManager.getInstance(app).enqueueUniqueWork(
        work,
        ExistingWorkPolicy.REPLACE,
        OneTimeWorkRequestBuilder<ClearClipWorker>()
            .setInitialDelay(SECRET_CLIP_MS, TimeUnit.MILLISECONDS)
            .setInputData(workDataOf(CLIP_ID to id))
            .build(),
    )
    Handler(Looper.getMainLooper()).postDelayed({
        clearSecretClip(app, id)
        WorkManager.getInstance(app).cancelUniqueWork(work)
    }, SECRET_CLIP_MS)
}

/** Opens an https [url] in the browser. With no browser, nothing happens. */
fun openWebLink(context: Context, url: String) {
    val uri = url.toUri()
    if (uri.scheme != "https") return
    runCatching { context.startActivity(Intent(Intent.ACTION_VIEW, uri)) }
}

/** Clears clip [id]. In the background the clipboard cannot be read (null): clear it anyway, the secret must not stay. */
private fun clearSecretClip(context: Context, id: String) {
    val clipboard = context.getSystemService(ClipboardManager::class.java)
    val current = clipboard.primaryClipDescription
    if (current == null || current.extras?.getString(CLIP_ID) == id) clipboard.clearPrimaryClip()
}

/** Clears a secret clip of [copySensitive] after the delay, also after a process stop. */
class ClearClipWorker(context: Context, params: WorkerParameters) : Worker(context, params) {
    override fun doWork(): Result {
        inputData.getString(CLIP_ID)?.let { clearSecretClip(applicationContext, it) }
        return Result.success()
    }
}

private const val SECRET_CLIP_MS = 60_000L
private const val CLIP_ID = "app.megaglass.clip"
