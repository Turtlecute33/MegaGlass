package app.megaglass.android.feature.drive

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Checkbox
import androidx.compose.material3.ListItem
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.pluralStringResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import app.megaglass.android.R
import app.megaglass.android.core.mega.CleanUpFile
import app.megaglass.android.core.mega.NodeItem
import app.megaglass.android.core.util.Format
import app.megaglass.android.ui.components.BackButton
import app.megaglass.android.ui.components.ConfirmDialog
import app.megaglass.android.ui.components.EmptyState
import app.megaglass.android.ui.components.LoadingBox
import app.megaglass.android.ui.components.NodeThumbnail
import app.megaglass.android.ui.components.rememberDialogAllowed
import app.megaglass.android.ui.nav.CleanUp
import app.megaglass.android.ui.nav.LocalNavigator
import nz.mega.sdk.MegaShare

@Composable
fun CleanUpScreen(route: CleanUp) {
    val vm: CleanUpViewModel = viewModel(key = "cleanup:${route.handle}") { CleanUpViewModel(route.handle) }
    val state by vm.state.collectAsStateWithLifecycle()
    val nav = LocalNavigator.current
    var confirm by remember { mutableStateOf(false) }
    val moving = state.moving

    LaunchedEffect(state.finished) { if (state.finished) nav.backFrom(route) }

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.clean_up_title)) },
                navigationIcon = { BackButton { nav.back() } },
            )
        },
        bottomBar = {
            if (state.files != null) {
                Surface(color = MaterialTheme.colorScheme.surfaceContainer) {
                    Column(Modifier.fillMaxWidth().navigationBarsPadding().padding(16.dp)) {
                        if (moving != null) {
                            LinearProgressIndicator(progress = { moving.first / moving.second.toFloat() }, modifier = Modifier.fillMaxWidth())
                            Text(
                                stringResource(R.string.clean_up_moving, moving.first, moving.second),
                                style = MaterialTheme.typography.bodyMedium.copy(fontFeatureSettings = "tnum"),
                                modifier = Modifier.padding(top = 8.dp),
                            )
                        } else {
                            Button(onClick = { confirm = true }, enabled = state.checked.isNotEmpty(), modifier = Modifier.fillMaxWidth()) {
                                Text(stringResource(R.string.clean_up_move))
                            }
                        }
                    }
                }
            }
        },
    ) { padding ->
        val files = state.files
        when {
            state.scanError != null -> EmptyState(
                icon = R.drawable.ic_cloud_off,
                title = stringResource(R.string.error_title),
                message = state.scanError,
                actionLabel = stringResource(R.string.clean_up_try_again),
                onAction = vm::scan,
                modifier = Modifier.padding(padding),
            )
            files == null -> LoadingBox(
                Modifier.padding(padding),
                message = pluralStringResource(R.plurals.clean_up_reading, state.scanned, state.scanned),
            )
            else -> LazyColumn(Modifier.fillMaxSize().padding(padding), contentPadding = PaddingValues(bottom = 16.dp)) {
                item(key = "filters") { CleanUpFilters(state.filter, enabled = moving == null, onChange = vm::setFilter) }
                item(key = "summary") {
                    SummaryRow(state, enabled = moving == null, onAll = vm::selectAll, onNone = vm::selectNone)
                }
                if (state.matches.isEmpty()) {
                    item(key = "empty") {
                        Text(
                            stringResource(if (state.filter.hasRule) R.string.clean_up_no_match else R.string.clean_up_choose_filter),
                            style = MaterialTheme.typography.bodyLarge,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.fillMaxWidth().padding(32.dp),
                        )
                    }
                }
                items(state.matches, key = { it.handle }) { file ->
                    FileRow(file, original = state.originals[file.handle], checked = file.handle !in state.unchecked, enabled = moving == null, onToggle = { vm.toggle(file) })
                }
            }
        }
    }

    if (confirm) {
        val n = state.checked.size
        ConfirmDialog(
            title = pluralStringResource(R.plurals.clean_up_confirm_title, n, n),
            text = if (state.shared) stringResource(R.string.shared_rubbish_text)
            else pluralStringResource(R.plurals.clean_up_confirm_text, n, n, Format.size(state.checkedSize)),
            confirmLabel = stringResource(R.string.clean_up_move),
            destructive = true,
            icon = R.drawable.ic_delete,
            onConfirm = vm::moveChecked,
            onDismiss = { confirm = false },
        )
    }
    state.moveError?.let { text ->
        if (rememberDialogAllowed()) AlertDialog(
            onDismissRequest = vm::dismissMoveError,
            title = { Text(stringResource(R.string.error_title)) },
            text = { Text(text) },
            confirmButton = { TextButton(onClick = vm::dismissMoveError) { Text(stringResource(R.string.ok)) } },
        )
    }
}

@Composable
private fun SummaryRow(state: CleanUpState, enabled: Boolean, onAll: () -> Unit, onNone: () -> Unit) {
    val n = state.checked.size
    Row(Modifier.fillMaxWidth().padding(start = 16.dp, end = 8.dp), verticalAlignment = Alignment.CenterVertically) {
        Text(
            stringResource(R.string.clean_up_summary, pluralStringResource(R.plurals.clean_up_n_files, n, n), Format.size(state.checkedSize)),
            style = MaterialTheme.typography.titleMedium.copy(fontFeatureSettings = "tnum"),
            modifier = Modifier.weight(1f),
        )
        TextButton(onClick = onAll, enabled = enabled && state.matches.isNotEmpty()) { Text(stringResource(R.string.clean_up_select_all)) }
        TextButton(onClick = onNone, enabled = enabled && state.matches.isNotEmpty()) { Text(stringResource(R.string.clean_up_select_none)) }
    }
}

@Composable
private fun FileRow(file: CleanUpFile, original: CleanUpFile?, checked: Boolean, enabled: Boolean, onToggle: () -> Unit) {
    val item = remember(file) { file.asItem() }
    val details = buildString {
        if (file.path.isNotEmpty()) append(file.path).append(" · ")
        append(Format.size(file.size))
        file.length?.let { append(" · ").append(Format.duration(it.toLong())) }
        if (original != null) append("\n").append(stringResource(R.string.clean_up_copy_of, original.fullPath))
    }
    ListItem(
        onClick = onToggle,
        enabled = enabled,
        leadingContent = {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                Checkbox(checked = checked, onCheckedChange = { onToggle() }, enabled = enabled)
                NodeThumbnail(item, size = 44.dp)
            }
        },
        supportingContent = { Text(details, maxLines = if (original != null) 3 else 2, overflow = TextOverflow.Ellipsis) },
        colors = ListItemDefaults.colors(containerColor = Color.Transparent),
    ) {
        Text(file.name, maxLines = 1, overflow = TextOverflow.MiddleEllipsis)
    }
}

/** The fields that NodeThumbnail reads; the other fields have no use here. */
private fun CleanUpFile.asItem() = NodeItem(
    handle = handle, parentHandle = -1, name = name, isFolder = false, type = kind, size = size, modified = modified,
    created = modified, hasThumbnail = hasThumbnail, hasPreview = false, isFavourite = false, label = 0,
    isExported = false, isOutShare = false, isInShare = false, isTakenDown = false, isSensitive = false,
    duration = duration, access = MegaShare.ACCESS_OWNER,
)
