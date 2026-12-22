package app.megaglass.android.feature.sync

import androidx.annotation.StringRes
import app.megaglass.android.R
import nz.mega.sdk.MegaEvent
import nz.mega.sdk.MegaSyncStall.SyncPathProblem
import nz.mega.sdk.MegaSyncStall.SyncStallReason

/** The message for a MegaEvent.EVENT_FATAL_ERROR with [reason]; null when it stopped no sync. */
@StringRes
internal fun syncsStoppedText(reason: Int): Int? = when (reason) {
    MegaEvent.REASON_ERROR_NO_JSCD, MegaEvent.REASON_ERROR_REGENERATE_JSCD -> null
    MegaEvent.REASON_ERROR_DB_FULL -> R.string.sync_stopped_full
    else -> R.string.sync_stopped_data
}

/**
 * The text for an item that a sync cannot solve alone. A problem of one of its paths tells the
 * cause better than the [reason].
 */
@StringRes
internal fun stallText(reason: SyncStallReason, problems: List<SyncPathProblem>): Int =
    problems.firstNotNullOfOrNull(::pathProblemText) ?: when (reason) {
        SyncStallReason.MoveOrRenameCannotOccur -> R.string.stall_move
        SyncStallReason.DeleteOrMoveWaitingOnScanning -> R.string.stall_scanning
        SyncStallReason.DeleteWaitingOnMoves -> R.string.stall_moves
        SyncStallReason.UploadIssue -> R.string.stall_upload
        SyncStallReason.DownloadIssue -> R.string.stall_download
        SyncStallReason.CannotCreateFolder -> R.string.stall_create_folder
        SyncStallReason.CannotPerformDeletion -> R.string.stall_delete
        SyncStallReason.SyncItemExceedsSupportedTreeDepth -> R.string.stall_too_deep
        SyncStallReason.FolderMatchedAgainstFile -> R.string.stall_file_and_folder
        SyncStallReason.LocalAndRemoteChangedSinceLastSyncedState_userMustChoose -> R.string.stall_both_changed
        SyncStallReason.LocalAndRemotePreviouslyUnsyncedDiffer_userMustChoose -> R.string.stall_different
        SyncStallReason.NamesWouldClashWhenSynced -> R.string.stall_name_clash
        else -> R.string.stall_other
    }

/** Null when [problem] names no cause: "deleted by the user" is only what the user did. */
@StringRes
private fun pathProblemText(problem: SyncPathProblem): Int? = when (problem) {
    SyncPathProblem.FileChangingFrequently -> R.string.stall_changes_often
    SyncPathProblem.IgnoreRulesUnknown -> R.string.stall_ignore_unreadable
    SyncPathProblem.IgnoreFileMalformed -> R.string.stall_ignore_error
    SyncPathProblem.DetectedHardLink -> R.string.stall_hard_link
    SyncPathProblem.DetectedSymlink -> R.string.stall_symlink
    SyncPathProblem.DetectedSpecialFile -> R.string.stall_special_file
    SyncPathProblem.DetectedNestedMount -> R.string.stall_nested_mount
    SyncPathProblem.DifferentFileOrFolderIsAlreadyPresent -> R.string.stall_name_taken
    SyncPathProblem.ParentFolderDoesNotExist -> R.string.stall_no_parent
    SyncPathProblem.FilesystemErrorDuringOperation -> R.string.stall_storage_error
    SyncPathProblem.NameTooLongForFilesystem -> R.string.stall_name_too_long
    SyncPathProblem.FilesystemCannotStoreThisName -> R.string.stall_name_not_allowed
    SyncPathProblem.CannotFingerprintFile -> R.string.stall_file_unreadable
    SyncPathProblem.FilesystemErrorListingFolder -> R.string.stall_folder_unreadable
    SyncPathProblem.DestinationPathInUnresolvedArea -> R.string.stall_waits_for_other
    SyncPathProblem.MACVerificationFailure -> R.string.stall_download_damaged
    SyncPathProblem.UnknownDownloadIssue -> R.string.stall_download
    SyncPathProblem.MoveToDebrisFolderFailed -> R.string.stall_debris
    SyncPathProblem.WaitingForScanningToComplete -> R.string.stall_scanning
    SyncPathProblem.WaitingForAnotherMoveToComplete, SyncPathProblem.SourceWasMovedElsewhere -> R.string.stall_moves
    SyncPathProblem.CloudNodeInvalidFingerprint -> R.string.stall_cloud_unverified
    SyncPathProblem.CloudNodeIsBlocked -> R.string.stall_cloud_blocked
    SyncPathProblem.PutnodeDeferredByController, SyncPathProblem.PutnodeCompletionDeferredByController,
    SyncPathProblem.PutnodeCompletionPending, SyncPathProblem.UploadDeferredByController -> R.string.stall_uploading
    else -> null
}
