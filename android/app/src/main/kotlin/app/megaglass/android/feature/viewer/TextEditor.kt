package app.megaglass.android.feature.viewer

import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.consumeWindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.input.TextFieldLineLimits
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.LinearWavyProgressIndicator
import androidx.compose.material3.LoadingIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.platform.LocalResources
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.LifecycleStartEffect
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.storage.displayName
import app.megaglass.android.core.util.FileType
import app.megaglass.android.ui.components.BackButton
import app.megaglass.android.ui.components.ErrorState
import app.megaglass.android.ui.components.Ic
import app.megaglass.android.ui.components.IconAction
import app.megaglass.android.ui.components.NoLearning
import app.megaglass.android.ui.components.rememberDialogAllowed
import app.megaglass.android.ui.nav.LocalNavigator
import app.megaglass.android.ui.nav.TextEditor
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.withContext

/**
 * Start offsets of the lines of the read-only view, with the line breaks of [String.lines]. Very
 * long lines (minified code) split into parts of [max] characters: one Text with millions of
 * characters freezes the screen while it is measured. Offsets, not strings: a 5 MiB file of short
 * lines would make millions of objects and can use all the memory.
 */
internal fun displayLineStarts(text: String, max: Int = 4096): IntArray {
    require(max > 1)
    var starts = IntArray(256)
    var count = 0
    var lineStart = 0
    while (true) {
        var lineEnd = lineStart
        while (lineEnd < text.length && text[lineEnd] != '\n' && text[lineEnd] != '\r') lineEnd++
        var start = lineStart
        while (true) {
            if (count == starts.size) starts = starts.copyOf(count * 2)
            starts[count++] = start
            if (lineEnd - start <= max) break
            start = splitEnd(text, start, max)
        }
        if (lineEnd == text.length) break
        lineStart = lineEnd + if (text[lineEnd] == '\r' && lineEnd + 1 < text.length && text[lineEnd + 1] == '\n') 2 else 1
    }
    return starts.copyOf(count)
}

/** The part of the read-only view that starts at [start], one of [displayLineStarts]. */
internal fun displayLine(text: String, start: Int, max: Int = 4096): String {
    val limit = minOf(text.length, start + max + 1)
    var end = start
    while (end < limit && text[end] != '\n' && text[end] != '\r') end++
    return text.substring(start, if (end - start > max) splitEnd(text, start, max) else end)
}

/** All parts as text (for tests: the view keeps only the offsets). */
internal fun displayLines(text: String, max: Int = 4096): List<String> =
    displayLineStarts(text, max).map { displayLine(text, it, max) }

/** Keeps a surrogate pair together. */
private fun splitEnd(text: String, start: Int, max: Int): Int =
    if (Character.isHighSurrogate(text[start + max - 1])) start + max - 1 else start + max

/** The document stays while the editor is not on screen (another tab, Transfers). */
class TextEditorModel(val document: TextDocument) : ViewModel() {
    /** Set by Save in the leave dialog: this editor closes when the save succeeds. */
    var closeAfterSave = false

    init { document.editors++ }

    override fun onCleared() { document.editors-- }
}

@Composable
fun TextEditorScreen(route: TextEditor) {
    val resources = LocalResources.current
    val nav = LocalNavigator.current
    val m = viewModel { TextEditorModel(TextDocument.of(route)) }
    val doc = m.document
    var error by remember { mutableStateOf<String?>(null) }
    var progress by remember { mutableFloatStateOf(0f) }
    var attempt by remember { mutableIntStateOf(0) }
    var askDiscard by remember { mutableStateOf(false) }
    val transfers = MegaGlassApp.graph.transfers.state
    val uploadsPaused by remember { transfers.map { it.uploadsPaused }.distinctUntilChanged() }
        .collectAsStateWithLifecycle(false)

    LaunchedEffect(doc, attempt) {
        progress = 0f
        catching { doc.load { progress = it } }.onFailure { error = resources.userMessage(it) }
    }
    // Android can stop the app in the background, and a session that fails closes all editors, also hidden ones.
    LifecycleStartEffect(doc) { onStopOrDispose { doc.keepDraft() } }
    LaunchedEffect(doc.saving, doc.dirty) {
        if (doc.saving) return@LaunchedEffect
        val close = m.closeAfterSave && !doc.dirty
        m.closeAfterSave = false
        if (!doc.dirty) askDiscard = false
        if (close) nav.backFrom(route)
    }
    // A save makes a new node. When this screen starts again (a session that failed), it opens that one.
    LaunchedEffect(doc.handle) { if (doc.handle != route.handle) nav.replaceTop(route, route.copy(handle = doc.handle)) }

    BackHandler(enabled = doc.dirty) { askDiscard = true }

    Scaffold(
        topBar = {
            TopAppBar(
                title = {
                    Column {
                        Text(displayName(doc.title), maxLines = 1, overflow = TextOverflow.MiddleEllipsis)
                        if (doc.saved != null) Text(
                            stringResource(
                                when {
                                    doc.saving -> if (uploadsPaused) R.string.notif_paused else R.string.editor_saving
                                    doc.dirty -> R.string.editor_unsaved
                                    doc.canEdit -> R.string.editor_editable
                                    else -> R.string.editor_read_only
                                },
                            ),
                            style = MaterialTheme.typography.bodyMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                },
                navigationIcon = { BackButton { if (doc.dirty) askDiscard = true else nav.back() } },
                actions = {
                    if (doc.canEdit) IconAction(R.drawable.ic_save, stringResource(R.string.save), doc::save, enabled = doc.dirty && !doc.saving)
                },
            )
        },
    ) { padding ->
        Box(Modifier.fillMaxSize().padding(padding).consumeWindowInsets(padding).imePadding()) {
            val t = doc.saved
            val mono = FileType.of(doc.title) == FileType.CODE
            val style = MaterialTheme.typography.bodyMedium.copy(
                fontFamily = if (mono) FontFamily.Monospace else FontFamily.Default,
                color = MaterialTheme.colorScheme.onSurface,
            )
            when {
                error != null -> ErrorState(error!!, onRetry = {
                    error = null
                    attempt++
                })
                t == null -> Column(Modifier.align(Alignment.Center), horizontalAlignment = Alignment.CenterHorizontally) {
                    LoadingIndicator()
                    if (progress > 0f) LinearWavyProgressIndicator(progress = { progress }, modifier = Modifier.padding(top = 16.dp))
                }
                doc.canEdit -> NoLearning {
                    BasicTextField(
                        state = doc.editor,
                        // The save sends the text of this moment: later edits would be lost when the editor closes after it.
                        readOnly = doc.saving,
                        textStyle = style,
                        cursorBrush = SolidColor(MaterialTheme.colorScheme.primary),
                        lineLimits = TextFieldLineLimits.MultiLine(),
                        modifier = Modifier.fillMaxSize().padding(16.dp),
                    )
                }
                else -> {
                    val starts by produceState(IntArray(0), t) { value = withContext(Dispatchers.Default) { displayLineStarts(t) } }
                    SelectionContainer {
                        LazyColumn(Modifier.fillMaxSize(), contentPadding = PaddingValues(16.dp)) {
                            items(starts.size) { i -> Text(displayLine(t, starts[i]), style = style) }
                        }
                    }
                }
            }
        }
    }

    if (askDiscard && rememberDialogAllowed()) {
        // A save that runs already continues in the app scope after the editor closes.
        AlertDialog(
            onDismissRequest = { askDiscard = false },
            icon = { Ic(R.drawable.ic_edit) },
            title = { Text(stringResource(if (doc.saving) R.string.editor_saving else R.string.editor_discard_title)) },
            text = { Text(stringResource(if (doc.saving) R.string.editor_saving_leave_text else R.string.editor_discard_text)) },
            confirmButton = {
                // The editor closes only after the save succeeds; on an error it stays open with the edits.
                Button(onClick = {
                    askDiscard = false
                    doc.save()
                    m.closeAfterSave = doc.saving
                }) { Text(stringResource(if (doc.saving) R.string.editor_close_when_saved else R.string.save)) }
            },
            dismissButton = {
                TextButton(onClick = {
                    askDiscard = false
                    m.closeAfterSave = false
                    if (!doc.saving) doc.discard()
                    nav.back()
                }) { Text(stringResource(if (doc.saving) R.string.editor_leave else R.string.editor_discard)) }
            },
        )
    }
}
