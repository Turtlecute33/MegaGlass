package app.megaglass.android.core.mega

/**
 * [handles] without the items that have an ancestor in [handles]. A folder carries its content,
 * so an item inside a selected folder must not be copied, downloaded, deleted or restored a
 * second time. [parent] gives the parent handle, or null at the top.
 */
internal fun withoutNested(handles: List<Long>, parent: (Long) -> Long?): List<Long> {
    val selected = handles.toSet()
    return handles.filter { handle -> generateSequence(parent(handle), parent).none { it in selected } }
}

/**
 * The part of [handles] to restore first: an item whose old folder, or a parent of that folder, is
 * also in [handles] waits until the folder is back. [folder] gives the old folder of an item,
 * [parent] the parent handle, or null at the top.
 */
internal fun restoreFirst(handles: List<Long>, folder: (Long) -> Long?, parent: (Long) -> Long?): List<Long> {
    val selected = handles.toSet()
    val first = handles.filter { handle -> generateSequence(folder(handle), parent).none { it != handle && it in selected } }
    // Two items that wait for each other: restore them all, in the order of the selection.
    return first.ifEmpty { handles }
}
