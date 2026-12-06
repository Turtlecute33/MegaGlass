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
    /** Size of a video in pixels; 0 or less means unknown. */
    val width: Int = 0,
    val height: Int = 0,
    /** The MEGA fingerprint (size, content CRCs and modified time). Equal fingerprints are the same file. */
    val fingerprint: String? = null,
    /** MEGA creation time in seconds since epoch; 0 means unknown. */
    val created: Long = 0,
) {
    /** The path from the chosen folder, with the name. */
    val fullPath: String get() = if (path.isEmpty()) name else "$path/$name"

    /** The length in seconds when it can be correct; null when it is not known. */
    val length: Int? get() = plausibleLength(this)

    companion object {
        /**
         * The app that uploads a file stores its length. Some uploaders read only the start of a
         * large video (MEGA reads 10 MB at most), so for some formats the stored length is the
         * length of that start: a 10-minute video can show 12 seconds. Such a length gives a bitrate
         * that no real file has. Then the length is not known: no length rule can select the file.
         */
        fun plausibleLength(file: CleanUpFile): Int? {
            if (file.kind != FileType.VIDEO && file.kind != FileType.AUDIO || file.duration <= 0) return null
            val bitrate = file.size.toDouble() * 8 / file.duration
            return if (bitrate <= maxBitrate(file)) file.duration else null
        }

        /**
         * Bits per second. Video: 60 bits for each pixel of a frame, each second (2 bits a pixel at
         * 30 frames a second), more than the H.264, HEVC, VP9 and AV1 video of cameras and phones.
         */
        fun maxBitrate(file: CleanUpFile): Double {
            if (file.kind == FileType.AUDIO) return 20_000_000.0
            val pixels = if (file.width > 0 && file.height > 0) file.width.toLong() * file.height else 3840L * 2160
            return maxOf(4_000_000.0, pixels * 60.0)
        }
    }
}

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
    /** Only the copies of files that have the same fingerprint; the oldest of each stays. */
    val duplicatesOnly: Boolean = false,
) {
    val hasRule: Boolean
        get() = groups.isNotEmpty() || largerThanMb != null || smallerThanMb != null ||
            shorterThanSeconds != null || longerThanSeconds != null || notChangedDays != null ||
            nameContains.isNotBlank() || duplicatesOnly

    private val hasLengthRule get() = shorterThanSeconds != null || longerThanSeconds != null

    /** The single-file rules. [duplicatesOnly] needs the other files: see [cleanUp]. [nowSeconds] is the current time in seconds since epoch. */
    fun matches(file: CleanUpFile, nowSeconds: Long): Boolean {
        if (!hasRule) return false
        if (!includeSubfolders && file.depth > 0) return false
        if (groups.isNotEmpty() && CleanUpGroup.of(file.kind) !in groups) return false
        if (largerThanMb != null && file.size <= largerThanMb * BYTES_PER_MB) return false
        if (smallerThanMb != null && file.size >= smallerThanMb * BYTES_PER_MB) return false
        if (hasLengthRule) {
            // An unknown length is not "short": the file stays.
            val length = file.length ?: return false
            if (shorterThanSeconds != null && length >= shorterThanSeconds) return false
            if (longerThanSeconds != null && length <= longerThanSeconds) return false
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
        val DUPLICATES = CleanUpFilter(duplicatesOnly = true)
    }
}

/** [matches] is largest first, then by name. [originals] maps the handle of each copy to the file that stays. */
data class CleanUpResult(val matches: List<CleanUpFile>, val originals: Map<Long, CleanUpFile>)

/**
 * The copy handle to the original, for each group of files with the same fingerprint. The original
 * is the oldest by creation time (an unknown time is last), then the shallowest, then by path and handle.
 */
fun List<CleanUpFile>.duplicateOriginals(includeSubfolders: Boolean): Map<Long, CleanUpFile> {
    val order = Comparator<CleanUpFile> { a, b ->
        val unknownA = a.created <= 0
        val unknownB = b.created <= 0
        when {
            unknownA != unknownB -> if (unknownA) 1 else -1
            !unknownA && a.created != b.created -> a.created.compareTo(b.created)
            else -> 0
        }
    }.thenBy { it.depth }.thenBy(String.CASE_INSENSITIVE_ORDER) { it.fullPath }.thenBy { it.handle }
    val out = HashMap<Long, CleanUpFile>()
    filter { includeSubfolders || it.depth == 0 }
        .filter { !it.fingerprint.isNullOrEmpty() }
        .groupBy { it.fingerprint }
        .values
        .filter { it.size > 1 }
        .forEach { group ->
            val original = group.minWith(order)
            for (file in group) if (file !== original) out[file.handle] = original
        }
    return out
}

/** The files that match [filter] and the originals of the matched copies. */
fun List<CleanUpFile>.cleanUp(filter: CleanUpFilter, nowSeconds: Long): CleanUpResult {
    val originals = if (filter.duplicatesOnly) duplicateOriginals(filter.includeSubfolders) else emptyMap()
    val matches = filter { (!filter.duplicatesOnly || it.handle in originals) && filter.matches(it, nowSeconds) }
        .sortedWith(compareByDescending<CleanUpFile> { it.size }.thenBy(String.CASE_INSENSITIVE_ORDER) { it.name }.thenBy { it.handle })
    return CleanUpResult(matches, originals)
}

fun List<CleanUpFile>.matching(filter: CleanUpFilter, nowSeconds: Long): List<CleanUpFile> =
    cleanUp(filter, nowSeconds).matches
