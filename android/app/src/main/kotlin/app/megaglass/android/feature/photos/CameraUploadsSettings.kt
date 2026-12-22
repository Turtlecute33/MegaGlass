package app.megaglass.android.feature.photos

import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.ListItem
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalResources
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.toggleableState
import androidx.compose.ui.state.ToggleableState
import androidx.compose.ui.unit.dp
import androidx.core.net.toUri
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.camera.CameraUploads
import app.megaglass.android.core.camera.CuStatus
import app.megaglass.android.core.camera.CuWait
import app.megaglass.android.core.storage.AppSettings
import app.megaglass.android.core.util.Format
import app.megaglass.android.feature.drive.FolderPickerDialog
import app.megaglass.android.ui.components.BackButton
import app.megaglass.android.ui.components.Ic
import app.megaglass.android.ui.components.SectionHeader
import app.megaglass.android.ui.components.rememberDialogAllowed
import app.megaglass.android.ui.nav.LocalNavigator
import kotlinx.coroutines.launch

/** Why the screen asked for the media permission. */
private enum class Ask { ENABLE, VIDEOS, ACCESS }

@Composable
fun CameraUploadsSettingsScreen() {
    val graph = MegaGlassApp.graph
    val context = LocalContext.current
    val resources = LocalResources.current
    val nav = LocalNavigator.current
    val scope = rememberCoroutineScope()
    val settings by graph.settings.state.collectAsStateWithLifecycle()
    val status by CameraUploads.status.collectAsStateWithLifecycle()
    var askExisting by remember { mutableStateOf(false) }
    var asked by rememberSaveable { mutableStateOf<Ask?>(null) }
    var picking by remember { mutableStateOf(false) }
    var folderText by remember { mutableStateOf("") }
    var folderHandle by remember { mutableStateOf<Long?>(null) }
    var folderVersion by remember { mutableIntStateOf(0) }

    LaunchedEffect(folderVersion) {
        catching {
            val h = CameraUploads.currentFolder(graph.mega)
            folderText = if (h == null) resources.getString(R.string.cu_folder_default_hint, resources.getString(R.string.cu_default_folder))
            else graph.nodes.item(h)?.name.orEmpty()
            folderHandle = h
        }.onFailure { folderText = resources.userMessage(it) }
    }

    fun update(transform: (AppSettings) -> AppSettings) = graph.scope.launch { graph.settings.update(transform) }

    val permissions = rememberLauncherForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {
        val reason = asked
        asked = null
        CameraUploads.checkPermission()
        if (CameraUploads.hasPermission(context, settings.cuIncludeVideos || reason == Ask.VIDEOS)) {
            if (reason == Ask.ENABLE) askExisting = true
            if (reason == Ask.VIDEOS) update { it.copy(cuIncludeVideos = true) }
        } else {
            val partial = context.checkSelfPermission(Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED) == PackageManager.PERMISSION_GRANTED
            // After two denials Android shows no dialog any more: only its settings can give the access.
            graph.messenger.show(
                resources.getString(if (partial) R.string.cu_partial_access else R.string.cu_permission_denied),
                resources.getString(R.string.settings_title),
            ) {
                val details = Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, ("package:" + graph.context.packageName).toUri())
                graph.lock.startOutside { graph.context.startActivity(details.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) }
            }
        }
    }
    fun ask(reason: Ask, videos: Boolean = settings.cuIncludeVideos) {
        asked = reason
        permissions.launch(
            listOfNotNull(
                Manifest.permission.READ_MEDIA_IMAGES,
                Manifest.permission.READ_MEDIA_VIDEO.takeIf { videos },
                Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED,
            ).toTypedArray(),
        )
    }

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.cu_title)) },
                navigationIcon = { BackButton { nav.back() } },
            )
        },
    ) { padding ->
        Column(
            Modifier.fillMaxSize().padding(padding).verticalScroll(rememberScrollState()),
        ) {
            Card(
                modifier = Modifier.fillMaxWidth().padding(16.dp),
                colors = CardDefaults.cardColors(
                    containerColor = if (settings.cameraUploads) MaterialTheme.colorScheme.primaryContainer
                    else MaterialTheme.colorScheme.surfaceContainerHigh,
                ),
                shape = MaterialTheme.shapes.extraLarge,
            ) {
                Row(
                    Modifier.toggleable(settings.cameraUploads, role = Role.Switch) { on ->
                        when {
                            !on -> update { it.copy(cameraUploads = false) }
                            CameraUploads.hasPermission(context, settings.cuIncludeVideos) -> askExisting = true
                            else -> ask(Ask.ENABLE)
                        }
                    }.padding(20.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Ic(R.drawable.ic_photo_camera, null, Modifier.size(32.dp))
                    Spacer(Modifier.width(16.dp))
                    Column(Modifier.weight(1f)) {
                        Text(stringResource(R.string.cu_title), style = MaterialTheme.typography.titleLarge)
                        Text(statusText(status, settings.cameraUploads), style = MaterialTheme.typography.bodyMedium)
                    }
                    Switch(checked = settings.cameraUploads, onCheckedChange = null)
                }
            }
            if (settings.cameraUploads) {
                Row(Modifier.padding(horizontal = 16.dp)) {
                    if (status == CuStatus.NeedsPermission) FilledTonalButton(onClick = { ask(Ask.ACCESS) }) {
                        Ic(R.drawable.ic_photo_library, null, Modifier.size(18.dp))
                        Spacer(Modifier.width(8.dp))
                        Text(stringResource(R.string.cu_allow_access))
                    } else FilledTonalButton(
                        onClick = { CameraUploads.uploadNow(context, settings) },
                        enabled = status !is CuStatus.Uploading && status != CuStatus.Scanning,
                    ) {
                        Ic(R.drawable.ic_sync, null, Modifier.size(18.dp))
                        Spacer(Modifier.width(8.dp))
                        Text(stringResource(R.string.cu_upload_now))
                    }
                }
            }

            SectionHeader(stringResource(R.string.cu_section_what))
            SwitchRow(R.drawable.ic_videocam, stringResource(R.string.cu_videos), null, settings.cuIncludeVideos) { on ->
                if (on && settings.cameraUploads && !CameraUploads.hasPermission(context, true)) ask(Ask.VIDEOS, videos = true)
                else update { it.copy(cuIncludeVideos = on) }
            }
            SwitchRow(
                R.drawable.ic_badge,
                stringResource(R.string.cu_keep_names),
                stringResource(if (settings.cuKeepFileNames) R.string.cu_keep_names_on else R.string.cu_keep_names_off),
                settings.cuKeepFileNames,
            ) { on -> update { it.copy(cuKeepFileNames = on) } }

            SectionHeader(stringResource(R.string.cu_section_when))
            SwitchRow(R.drawable.ic_wifi, stringResource(R.string.cu_wifi_only), stringResource(R.string.cu_wifi_only_text), settings.cuWifiOnly) { on ->
                update { it.copy(cuWifiOnly = on) }
            }
            SwitchRow(R.drawable.ic_bolt, stringResource(R.string.cu_charging), null, settings.cuRequireCharging) { on ->
                update { it.copy(cuRequireCharging = on) }
            }

            SectionHeader(stringResource(R.string.cu_section_where))
            ListItem(
                onClick = { picking = true },
                leadingContent = { Ic(R.drawable.ic_folder) },
                supportingContent = { Text(folderText) },
                colors = ListItemDefaults.colors(containerColor = Color.Transparent),
            ) { Text(stringResource(R.string.cu_destination)) }
            ListItem(
                onClick = { askExisting = true },
                enabled = settings.cameraUploads,
                leadingContent = { Ic(R.drawable.ic_history) },
                supportingContent = {
                    Text(
                        if (settings.cuSince == 0L) stringResource(R.string.cu_existing_all)
                        else stringResource(R.string.cu_existing_since, Format.dateTime(settings.cuSince / 1000)),
                    )
                },
                colors = ListItemDefaults.colors(containerColor = Color.Transparent),
            ) { Text(stringResource(R.string.cu_existing_title)) }

            Text(
                stringResource(R.string.cu_footer),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(16.dp),
            )
            Spacer(Modifier.height(24.dp))
        }
    }

    if (askExisting) {
        ExistingMediaDialog(
            uploadAll = settings.cuSince == 0L,
            confirmLabel = stringResource(if (settings.cameraUploads) R.string.save else R.string.cu_turn_on),
            onConfirm = { all ->
                askExisting = false
                // The same choice again keeps its start date.
                if (!settings.cameraUploads || all != (settings.cuSince == 0L)) {
                    update { it.copy(cameraUploads = true, cuSince = if (all) 0 else System.currentTimeMillis()) }
                }
            },
            onDismiss = { askExisting = false },
        )
    }
    if (picking) {
        FolderPickerDialog(
            title = stringResource(R.string.cu_destination),
            confirmLabel = stringResource(R.string.cu_use_folder),
            start = folderHandle,
            onPick = { handle ->
                scope.launch {
                    catching { CameraUploads.setFolder(graph.mega, handle) }
                        .onFailure { graph.messenger.show(graph.context.resources.userMessage(it)) }
                    folderVersion++
                }
            },
            onDismiss = { picking = false },
        )
    }
}

@Composable
private fun statusText(status: CuStatus, enabled: Boolean): String = when {
    !enabled -> stringResource(R.string.cu_off)
    status == CuStatus.NeedsPermission -> stringResource(R.string.cu_needs_permission)
    status == CuStatus.Scanning -> stringResource(R.string.cu_scanning)
    status is CuStatus.Uploading -> stringResource(R.string.cu_progress, status.done, status.total)
    status is CuStatus.Failed -> status.message
    status is CuStatus.Idle -> idleText(status, cameraUploadsWait())
    else -> stringResource(R.string.cu_on)
}

/** The text of camera uploads while no run is active. [wait] is from [cameraUploadsWait]. */
@Composable
internal fun idleText(status: CuStatus.Idle, wait: CuWait?): String = when {
    wait != null -> stringResource(wait.text)
    status.pending -> stringResource(R.string.cu_pending)
    status.lastRun > 0 -> stringResource(R.string.cu_last_run, Format.date(status.lastRun / 1000))
    else -> stringResource(R.string.cu_on)
}

/** What camera uploads wait for now: the network, Wi-Fi or the charger. */
@Composable
internal fun cameraUploadsWait(): CuWait? {
    val context = LocalContext.current
    val settings by MegaGlassApp.graph.settings.state.collectAsStateWithLifecycle()
    val (first, changes) = remember(context, settings.cuWifiOnly, settings.cuRequireCharging) {
        CameraUploads.waitingFor(context, settings) to CameraUploads.waiting(context, settings)
    }
    return changes.collectAsStateWithLifecycle(first).value
}

@Composable
private fun SwitchRow(icon: Int, title: String, subtitle: String?, checked: Boolean, onChange: (Boolean) -> Unit) {
    ListItem(
        onClick = { onChange(!checked) },
        // The Switch only shows the state: the row is the switch for TalkBack.
        modifier = Modifier.semantics {
            role = Role.Switch
            toggleableState = ToggleableState(checked)
        },
        leadingContent = { Ic(icon) },
        trailingContent = { Switch(checked = checked, onCheckedChange = null) },
        supportingContent = subtitle?.let { { Text(it) } },
        colors = ListItemDefaults.colors(containerColor = Color.Transparent),
    ) { Text(title) }
}

@Composable
private fun ExistingMediaDialog(uploadAll: Boolean, confirmLabel: String, onConfirm: (Boolean) -> Unit, onDismiss: () -> Unit) {
    if (!rememberDialogAllowed()) return
    var all by remember { mutableStateOf(uploadAll) }
    AlertDialog(
        onDismissRequest = onDismiss,
        icon = { Ic(R.drawable.ic_photo_library) },
        title = { Text(stringResource(R.string.cu_existing_title)) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()).selectableGroup()) {
                listOf(true to R.string.cu_existing_all, false to R.string.cu_existing_new).forEach { (value, label) ->
                    Row(
                        Modifier.fillMaxWidth().selectable(selected = all == value, onClick = { all = value }, role = Role.RadioButton)
                            .padding(vertical = 8.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        RadioButton(selected = all == value, onClick = null)
                        Spacer(Modifier.width(12.dp))
                        Text(stringResource(label))
                    }
                }
            }
        },
        confirmButton = { Button(onClick = { onConfirm(all) }) { Text(confirmLabel) } },
        dismissButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.cancel)) } },
    )
}
