package app.megaglass.android.core.mega

import app.megaglass.android.core.storage.SortOrder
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
}
