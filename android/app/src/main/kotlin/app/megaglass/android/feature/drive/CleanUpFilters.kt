package app.megaglass.android.feature.drive

import androidx.annotation.StringRes
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.AssistChip
import androidx.compose.material3.FilterChip
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import app.megaglass.android.R
import app.megaglass.android.core.mega.CleanUpFilter
import app.megaglass.android.core.mega.CleanUpGroup

@StringRes
private fun CleanUpGroup.label() = when (this) {
    CleanUpGroup.IMAGES -> R.string.clean_up_group_images
    CleanUpGroup.VIDEOS -> R.string.clean_up_group_videos
    CleanUpGroup.AUDIO -> R.string.clean_up_group_audio
    CleanUpGroup.DOCUMENTS -> R.string.clean_up_group_documents
    CleanUpGroup.ARCHIVES -> R.string.clean_up_group_archives
    CleanUpGroup.OTHER -> R.string.clean_up_group_other
}

/** The quick filters, the type chips and the rule fields of Clean Up. */
@Composable
fun CleanUpFilters(filter: CleanUpFilter, enabled: Boolean, onChange: (CleanUpFilter) -> Unit) {
    Column(Modifier.padding(horizontal = 16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Quick(R.string.clean_up_images, enabled) { onChange(CleanUpFilter.IMAGES) }
            Quick(R.string.clean_up_short_videos, enabled) { onChange(CleanUpFilter.SHORT_VIDEOS) }
            Quick(R.string.clean_up_large_files, enabled) { onChange(CleanUpFilter.LARGE_FILES) }
            Quick(R.string.clean_up_old_files, enabled) { onChange(CleanUpFilter.OLD_FILES) }
            Quick(R.string.clean_up_duplicates, enabled) { onChange(CleanUpFilter.DUPLICATES) }
        }
        Text(stringResource(R.string.clean_up_file_types), style = MaterialTheme.typography.labelLarge)
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            CleanUpGroup.entries.forEach { g ->
                FilterChip(
                    selected = g in filter.groups,
                    enabled = enabled,
                    onClick = { onChange(filter.copy(groups = if (g in filter.groups) filter.groups - g else filter.groups + g)) },
                    label = { Text(stringResource(g.label())) },
                )
            }
        }
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text(stringResource(R.string.clean_up_subfolders), Modifier.weight(1f), style = MaterialTheme.typography.bodyLarge)
            Switch(filter.includeSubfolders, { onChange(filter.copy(includeSubfolders = it)) }, enabled = enabled)
        }
        Row(verticalAlignment = Alignment.CenterVertically) {
            Column(Modifier.weight(1f)) {
                Text(stringResource(R.string.clean_up_only_duplicates), style = MaterialTheme.typography.bodyLarge)
                Text(
                    stringResource(R.string.clean_up_only_duplicates_hint),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
            Switch(filter.duplicatesOnly, { onChange(filter.copy(duplicatesOnly = it)) }, enabled = enabled)
        }
        NumberRow(R.string.clean_up_larger_than, filter.largerThanMb, R.string.clean_up_smaller_than, filter.smallerThanMb, enabled,
            { onChange(filter.copy(largerThanMb = it)) }, { onChange(filter.copy(smallerThanMb = it)) })
        NumberRow(R.string.clean_up_shorter_than, filter.shorterThanSeconds, R.string.clean_up_longer_than, filter.longerThanSeconds, enabled,
            { onChange(filter.copy(shorterThanSeconds = it)) }, { onChange(filter.copy(longerThanSeconds = it)) })
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            NumberField(R.string.clean_up_not_changed, filter.notChangedDays, enabled, Modifier.weight(1f)) { onChange(filter.copy(notChangedDays = it)) }
            OutlinedTextField(
                value = filter.nameContains,
                onValueChange = { onChange(filter.copy(nameContains = it)) },
                label = { Text(stringResource(R.string.clean_up_name_contains)) },
                singleLine = true,
                enabled = enabled,
                modifier = Modifier.weight(1f),
            )
        }
    }
}

@Composable
private fun Quick(@StringRes label: Int, enabled: Boolean, onClick: () -> Unit) =
    AssistChip(onClick = onClick, enabled = enabled, label = { Text(stringResource(label)) })

@Composable
private fun NumberRow(
    @StringRes firstLabel: Int, first: Long?, @StringRes secondLabel: Int, second: Long?, enabled: Boolean,
    onFirst: (Long?) -> Unit, onSecond: (Long?) -> Unit,
) {
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        NumberField(firstLabel, first, enabled, Modifier.weight(1f), onFirst)
        NumberField(secondLabel, second, enabled, Modifier.weight(1f), onSecond)
    }
}

/** A number field. An empty field means no rule. */
@Composable
private fun NumberField(@StringRes label: Int, value: Long?, enabled: Boolean, modifier: Modifier, onChange: (Long?) -> Unit) {
    OutlinedTextField(
        value = value?.toString().orEmpty(),
        onValueChange = { text -> onChange(text.filter(Char::isDigit).take(9).toLongOrNull()) },
        label = { Text(stringResource(label)) },
        singleLine = true,
        enabled = enabled,
        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
        modifier = modifier,
    )
}
