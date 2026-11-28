package app.megaglass.android.core.mega

import app.megaglass.android.core.util.FileType

/** One file that Clean Up found. [duration] is in seconds; 0 or less means unknown. */
data class CleanUpFile(
    val handle: Long,
    val name: String,
    val kind: FileType,
    val size: Long,
    /** Seconds since epoch; 0 means unknown. */
    val modified: Long,
    val duration: Int,
    /** The folder path from the chosen folder, for example "Photos/2023". Empty at the top. */
    val path: String,
    /** 0 is directly in the chosen folder. */
    val depth: Int,
    val hasThumbnail: Boolean = false,
)

/** The file type groups of the Clean Up filter. */
enum class CleanUpGroup {
    IMAGES, VIDEOS, AUDIO, DOCUMENTS, ARCHIVES, OTHER;

    companion object {
        fun of(kind: FileType): CleanUpGroup = when (kind) {
            FileType.IMAGE -> IMAGES
            FileType.VIDEO -> VIDEOS
            FileType.AUDIO -> AUDIO
            FileType.PDF, FileType.DOCUMENT, FileType.SPREADSHEET, FileType.PRESENTATION, FileType.TEXT -> DOCUMENTS
            FileType.ARCHIVE -> ARCHIVES
            else -> OTHER
        }
    }
}

/**
 * The rules of Clean Up. A file must match all the rules that are set. A filter with no rule
 * matches no file, so that one tap cannot select everything.
 */
data class CleanUpFilter(
    /** Empty means any type. */
    val groups: Set<CleanUpGroup> = emptySet(),
    /** Not a rule: off means only the files directly in the chosen folder. */
    val includeSubfolders: Boolean = true,
    val largerThanMb: Long? = null,
    val smallerThanMb: Long? = null,
    val shorterThanSeconds: Long? = null,
    val longerThanSeconds: Long? = null,
    val notChangedDays: Long? = null,
    val nameContains: String = "",
) {
    val hasRule: Boolean
        get() = groups.isNotEmpty() || largerThanMb != null || smallerThanMb != null ||
            shorterThanSeconds != null || longerThanSeconds != null || notChangedDays != null ||
            nameContains.isNotBlank()

    private val hasLengthRule get() = shorterThanSeconds != null || longerThanSeconds != null

    /** [nowSeconds] is the current time in seconds since epoch. */
    fun matches(file: CleanUpFile, nowSeconds: Long): Boolean {
        if (!hasRule) return false
        if (!includeSubfolders && file.depth > 0) return false
        if (groups.isNotEmpty() && CleanUpGroup.of(file.kind) !in groups) return false
        if (largerThanMb != null && file.size <= largerThanMb * BYTES_PER_MB) return false
        if (smallerThanMb != null && file.size >= smallerThanMb * BYTES_PER_MB) return false
        if (hasLengthRule) {
            if (file.kind != FileType.VIDEO && file.kind != FileType.AUDIO) return false
            if (file.duration <= 0) return false
            if (shorterThanSeconds != null && file.duration >= shorterThanSeconds) return false
            if (longerThanSeconds != null && file.duration <= longerThanSeconds) return false
        }
        if (notChangedDays != null) {
            if (file.modified <= 0) return false
            if (file.modified >= nowSeconds - notChangedDays * SECONDS_PER_DAY) return false
        }
        if (nameContains.isNotBlank() && !file.name.contains(nameContains.trim(), ignoreCase = true)) return false
        return true
    }

    companion object {
        /** The unit of Format.size (1024 steps), so that the rule and the shown sizes agree. */
        const val BYTES_PER_MB = 1024L * 1024L
        const val SECONDS_PER_DAY = 86_400L

        val IMAGES = CleanUpFilter(groups = setOf(CleanUpGroup.IMAGES))
        val SHORT_VIDEOS = CleanUpFilter(groups = setOf(CleanUpGroup.VIDEOS), shorterThanSeconds = 30)
        val LARGE_FILES = CleanUpFilter(largerThanMb = 100)
        val OLD_FILES = CleanUpFilter(notChangedDays = 365)
    }
}

/** The files that match [filter], largest first, then by name. */
fun List<CleanUpFile>.matching(filter: CleanUpFilter, nowSeconds: Long): List<CleanUpFile> =
    filter { filter.matches(it, nowSeconds) }
        .sortedWith(compareByDescending<CleanUpFile> { it.size }.thenBy(String.CASE_INSENSITIVE_ORDER) { it.name }.thenBy { it.handle })
