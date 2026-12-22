package app.megaglass.android.core.camera

import android.content.SharedPreferences
import org.junit.Assert.assertEquals
import org.junit.Test

class CuPrefsTest {
    private val store = MemoryPreferences()
    private val prefs = CuPrefs(store)

    @Test fun aNewStartDateStartsTheScanAgain() {
        prefs.beginScan(since = 0, videos = true, now = 1_000)
        prefs.setMarker(video = false, 500)
        prefs.setMarker(video = true, 600)
        prefs.handled = setOf("500:1")
        prefs.beginScan(since = 0, videos = true, now = 1_000)
        assertEquals(listOf(500L, 600L), listOf(prefs.marker(false), prefs.marker(true)))
        prefs.beginScan(since = 7, videos = true, now = 1_000)
        assertEquals(listOf(0L, 0L), listOf(prefs.marker(false), prefs.marker(true)))
        assertEquals(emptySet<String>(), prefs.handled)
    }

    /** The state of a version with one marker for photos and videos. */
    private fun oldVersion() {
        store.edit().putLong("marker_since", 0).putLong("marker", 500).apply()
    }

    @Test fun theOldMarkerCountsForVideosWhenTheyWereIncluded() {
        oldVersion()
        prefs.beginScan(since = 0, videos = true, now = 1_000)
        assertEquals(500, prefs.marker(video = true))
    }

    @Test fun videosFromBeforeTheyWereIncludedAreScanned() {
        oldVersion()
        prefs.beginScan(since = 0, videos = false, now = 1_000)
        prefs.setMarker(video = false, 900)
        prefs.beginScan(since = 0, videos = true, now = 1_000)
        assertEquals(listOf(900L, 0L), listOf(prefs.marker(false), prefs.marker(true)))
    }

    @Test fun aMarkerInTheFutureGoesBackToNow() {
        prefs.beginScan(since = 0, videos = true, now = 9_000)
        prefs.setMarker(video = false, 9_000)
        prefs.beginScan(since = 0, videos = true, now = 1_000)
        assertEquals(1_000, prefs.marker(video = false))
    }
}

/** Keeps the values in memory: the Android class is not available in unit tests. */
private class MemoryPreferences : SharedPreferences, SharedPreferences.Editor {
    private val values = HashMap<String, Any?>()

    override fun getAll(): Map<String, *> = values
    override fun contains(key: String) = key in values
    override fun getString(key: String, default: String?) = values[key] as String? ?: default
    @Suppress("UNCHECKED_CAST")
    override fun getStringSet(key: String, default: Set<String>?) = values[key] as Set<String>? ?: default
    override fun getInt(key: String, default: Int) = values[key] as Int? ?: default
    override fun getLong(key: String, default: Long) = values[key] as Long? ?: default
    override fun getFloat(key: String, default: Float) = values[key] as Float? ?: default
    override fun getBoolean(key: String, default: Boolean) = values[key] as Boolean? ?: default
    override fun registerOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener) = Unit
    override fun unregisterOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener) = Unit

    override fun edit() = this
    private fun put(key: String, value: Any?) = apply { values[key] = value }
    override fun putString(key: String, value: String?) = put(key, value)
    override fun putStringSet(key: String, value: Set<String>?) = put(key, value)
    override fun putInt(key: String, value: Int) = put(key, value)
    override fun putLong(key: String, value: Long) = put(key, value)
    override fun putFloat(key: String, value: Float) = put(key, value)
    override fun putBoolean(key: String, value: Boolean) = put(key, value)
    override fun remove(key: String) = apply { values -= key }
    override fun clear() = apply { values.clear() }
    override fun commit() = true
    override fun apply() = Unit
}
