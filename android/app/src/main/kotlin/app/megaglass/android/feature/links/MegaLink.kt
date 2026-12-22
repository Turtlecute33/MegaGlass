package app.megaglass.android.feature.links

/** A mega.nz link, split into what the SDK needs. */
sealed interface MegaLink {
    /** The link to give to the SDK (sub-paths removed for folders). */
    val url: String

    data class File(override val url: String) : MegaLink

    /** [subFolder] and [subFile] are Base64 node handles inside the folder, from /folder/… and /file/… suffixes. */
    data class Folder(override val url: String, val subFolder: String?, val subFile: String?) : MegaLink

    data class Album(override val url: String) : MegaLink

    /** Password protected (#P!); decrypt it first, then parse the result. */
    data class Protected(override val url: String) : MegaLink

    data class Invalid(override val url: String) : MegaLink
}

/** The hosts of the MEGA website. The link filter in the manifest has the same list. */
internal val MEGA_HOSTS = setOf("mega.nz", "mega.co.nz", "mega.io", "mega.app").flatMapTo(HashSet()) { listOf(it, "www.$it") }

/** True when the link has no decryption key. */
fun MegaLink.needsKey(): Boolean = when (this) {
    is MegaLink.File -> keyOf(url).isEmpty()
    is MegaLink.Folder -> keyOf(url).isEmpty()
    is MegaLink.Album -> keyOf(url).isEmpty()
    else -> false
}

/** The same link with [key] as its decryption key. */
fun MegaLink.withKey(key: String): MegaLink {
    val k = key.trim().removePrefix("#").removePrefix("!")
    return when (this) {
        is MegaLink.File -> MegaLink.File(replaceKey(url, k))
        is MegaLink.Folder -> copy(url = replaceKey(url, k))
        is MegaLink.Album -> MegaLink.Album(replaceKey(url, k))
        else -> this
    }
}

private fun fragment(url: String) = url.substringAfter('#', "")

private fun keyOf(url: String): String {
    val f = fragment(url)
    return when {
        f.startsWith("F!") || f.startsWith("!") -> f.removePrefix("F").removePrefix("!").split('!').getOrNull(1).orEmpty()
        else -> f.substringBefore('/')
    }
}

private fun replaceKey(url: String, key: String): String {
    val f = fragment(url)
    val base = url.substringBefore('#')
    return when {
        f.startsWith("F!") -> base + "#F!" + f.removePrefix("F!").substringBefore('!') + "!" + key
        f.startsWith("!") -> base + "#!" + f.removePrefix("!").substringBefore('!') + "!" + key
        else -> "$base#$key"
    }
}

/** A link and the sentence punctuation after it. '@' is in it, so that a link with a user name stays whole and is not valid. */
private val LINK = Regex("(?:https?|mega)://[A-Za-z0-9_\\-./:#!?=&%@]+", RegexOption.IGNORE_CASE)

/**
 * The first MEGA link in [text], for example a link shared from a browser or a chat. Brackets,
 * quotes and sentence punctuation around a link are not part of it: handles and keys are base64url.
 * Shared text is untrusted and is read on the main thread, so only its first [MAX_SHARED_TEXT]
 * characters are read. The word at the cut is not read: a cut key can look like a valid link.
 */
fun findMegaLink(text: String): String? =
    LINK.findAll(if (text.length > MAX_SHARED_TEXT) text.substring(0, MAX_SHARED_TEXT).trimEnd { !it.isWhitespace() } else text)
        .map { it.value.trimEnd('.', ':', '?', '!') }
        .firstOrNull { parseMegaLink(it) !is MegaLink.Invalid }

internal const val MAX_SHARED_TEXT = 16_384

/**
 * Parses https://mega.nz links (also the other [MEGA_HOSTS] and mega:// forms):
 * /file/h#k, #!h!k, /folder/h#k[/folder/s | /file/s], #F!h!k[!s], /collection/h#k, #P!….
 */
fun parseMegaLink(raw: String): MegaLink {
    var u = raw.trim()
    if (u.startsWith("mega://", ignoreCase = true)) u = "https://mega.nz/" + u.substring(7).removePrefix("/")
    val uri = try { java.net.URI(u) } catch (_: java.net.URISyntaxException) { return MegaLink.Invalid(u) }
    val scheme = uri.scheme?.lowercase()
    val standardPort = uri.port == -1 || scheme == "https" && uri.port == 443 || scheme == "http" && uri.port == 80
    if (scheme !in setOf("http", "https") || uri.host?.lowercase() !in MEGA_HOSTS || uri.rawUserInfo != null || !standardPort) {
        return MegaLink.Invalid(u)
    }
    val rawPath = uri.rawPath.orEmpty().ifEmpty { "/" }
    val legacy = rawPath == "/"
    val modern = Regex("^/(file|folder|collection)/[A-Za-z0-9_-]+$").matches(rawPath)
    if (!legacy && !modern) return MegaLink.Invalid(u)
    u = "https://mega.nz" + rawPath + (uri.rawFragment?.let { "#$it" } ?: "")
    val path = u.substringBefore('#')
    val frag = fragment(u)
    return when {
        legacy && frag.startsWith("P!") && frag.length > 2 -> MegaLink.Protected(u)
        legacy && frag.startsWith("F!") -> {
            val parts = frag.removePrefix("F!").split('!')
            val handle = parts.getOrNull(0).orEmpty()
            if (!handle.matches(Regex("[A-Za-z0-9_-]+"))) return MegaLink.Invalid(u)
            val key = parts.getOrNull(1).orEmpty()
            MegaLink.Folder("https://mega.nz/#F!$handle!$key", parts.getOrNull(2)?.substringBefore('?')?.takeIf { it.isNotEmpty() }, null)
        }
        legacy && frag.startsWith("!") && frag.removePrefix("!").substringBefore('!').matches(Regex("[A-Za-z0-9_-]+")) -> MegaLink.File(u)
        "/file/" in path -> MegaLink.File(u)
        "/folder/" in path -> {
            val key = frag.substringBefore('/')
            val rest = frag.substringAfter('/', "")
            val base = "$path#$key"
            when {
                rest.startsWith("folder/") -> MegaLink.Folder(base, rest.removePrefix("folder/").substringBefore('/'), null)
                rest.startsWith("file/") -> MegaLink.Folder(base, null, rest.removePrefix("file/").substringBefore('/'))
                else -> MegaLink.Folder(base, null, null)
            }
        }
        "/collection/" in path -> MegaLink.Album(u)
        else -> MegaLink.Invalid(u)
    }
}
