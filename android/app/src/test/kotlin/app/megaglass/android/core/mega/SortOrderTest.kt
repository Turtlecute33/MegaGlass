package app.megaglass.android.core.mega

import app.megaglass.android.core.storage.SortOrder
import app.megaglass.android.core.util.FileType
import nz.mega.sdk.MegaApiJava
import org.junit.Assert.*
import org.junit.Test

class SortOrderTest {
    @Test fun theSdkDoesNotSortWhatTheAppSortsAgain() {
        for (order in SortOrder.entries) {
            val expected = if (order.dateComparator() != null) MegaApiJava.ORDER_NONE else order.sdkOrder
            assertEquals(order.name, expected, order.listOrder)
        }
        assertEquals(MegaApiJava.ORDER_NONE, SortOrder.MODIFIED_DESC.listOrder)
        assertEquals(MegaApiJava.ORDER_NONE, SortOrder.MODIFIED_ASC.listOrder)
        assertEquals(MegaApiJava.ORDER_DEFAULT_ASC, SortOrder.NAME_ASC.listOrder)
    }

    @Test fun itemsWithTheSameTimeSortByName() {
        fun item(name: String, folder: Boolean) = NodeItem(
            handle = name.hashCode().toLong(), parentHandle = 1, name = name, isFolder = folder,
            type = FileType.of(name, folder), size = 0, modified = 100, created = 100, hasThumbnail = false,
            hasPreview = false, isFavourite = false, label = 0, isExported = false, isOutShare = false,
            isInShare = false, isTakenDown = false, isSensitive = false, duration = -1,
        )
        val items = listOf(item("c.txt", false), item("B.txt", false), item("z", true), item("a.txt", false), item("y", true))
        for (order in listOf(SortOrder.MODIFIED_DESC, SortOrder.MODIFIED_ASC)) {
            assertEquals(order.name, listOf("y", "z", "a.txt", "B.txt", "c.txt"), items.sortedFor(order).map { it.name })
        }
    }
}
