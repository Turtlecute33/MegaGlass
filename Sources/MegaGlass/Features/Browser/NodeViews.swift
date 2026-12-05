import AppKit
import SwiftUI

/// List view. SwiftUI's Table is backed by NSTableView, so it scrolls large folders smoothly.
struct NodeTable<Menu: View>: View {
    @Bindable var model: BrowserModel
    let menu: (Set<UInt64>) -> Menu
    let open: (Set<UInt64>) -> Void

    @State private var sortOrder: [KeyPathComparator<NodeItem>] = [KeyPathComparator(\NodeItem.name)]

    var body: some View {
        Table(model.items, selection: $model.selection, sortOrder: $sortOrder) {
            TableColumn("Name", value: \.name) { item in
                HStack(spacing: 8) {
                    NodeIcon(item: item, store: model.engine.thumbnails, size: 20, cornerRadius: 4)
                    Text(item.name)
                        .lineLimit(1)
                        .truncationMode(.middle)
                    NodeBadges(item: item)
                }
            }
            .width(min: 220, ideal: 420)

            TableColumn("Date Modified", value: \.modified) { item in
                Text(Format.date(item.modified))
                    .foregroundStyle(.secondary)
            }
            .width(min: 130, ideal: 170)

            TableColumn("Size", value: \.size) { item in
                Text(item.isFolder && item.size == 0 ? "--" : Format.bytes(item.size))
                    .monospacedDigit()
                    .foregroundStyle(.secondary)
            }
            .width(min: 70, ideal: 90)

            TableColumn("Length") { item in
                if item.duration > 0 {
                    Text(Format.playtime(Double(item.duration)))
                        .monospacedDigit()
                        .foregroundStyle(.secondary)
                }
            }
            .width(min: 56, ideal: 70)

            TableColumn("Kind", value: \.kindTitle) { item in
                Text(item.kindTitle)
                    .foregroundStyle(.secondary)
            }
            .width(min: 80, ideal: 110)
        }
        .contextMenu(forSelectionType: UInt64.self, menu: menu, primaryAction: open)
        .onChange(of: sortOrder) { _, order in
            guard let first = order.first else { return }
            let key: SortKey = switch first.keyPath {
            case \NodeItem.size: .size
            case \NodeItem.modified: .modified
            case \NodeItem.kindTitle: .kind
            default: .name
            }
            model.setSort(key, ascending: first.order == .forward)
        }
        .onAppear { syncSortOrder() }
        .onChange(of: model.sortKey) { syncSortOrder() }
        .onChange(of: model.ascending) { syncSortOrder() }
    }

    /// Shows the model's sort in the column headers when it changes from the toolbar.
    private func syncSortOrder() {
        let order: SortOrder = model.ascending ? .forward : .reverse
        let comparator: KeyPathComparator<NodeItem> = switch model.sortKey {
        case .name: KeyPathComparator(\NodeItem.name, order: order)
        case .size: KeyPathComparator(\NodeItem.size, order: order)
        case .modified: KeyPathComparator(\NodeItem.modified, order: order)
        case .kind: KeyPathComparator(\NodeItem.kindTitle, order: order)
        }
        if sortOrder.first != comparator { sortOrder = [comparator] }
    }
}

/// Grid view with thumbnails.
struct NodeGrid<Menu: View>: View {
    @Bindable var model: BrowserModel
    let size: CGFloat
    let menu: (Set<UInt64>) -> Menu
    let open: (Set<UInt64>) -> Void

    @State private var anchor: UInt64?
    /// The item that the arrow keys move from: with Shift, the end of the selection that moves.
    @State private var cursor: UInt64?
    @State private var width: CGFloat = 0
    @FocusState private var focused: Bool

    private let spacing: CGFloat = 12
    /// The same rule as the adaptive columns of the grid: as many as fit.
    private var columns: Int { max(1, Int((width + spacing) / (size + spacing))) }

    var body: some View {
        ScrollViewReader { scroll in
            ScrollView {
                LazyVGrid(columns: [GridItem(.adaptive(minimum: size, maximum: size + 40), spacing: spacing)], spacing: 14) {
                    ForEach(model.items) { item in
                        let selected = model.selection.contains(item.id)
                        GridCell(item: item, store: model.engine.thumbnails, size: size, selected: selected)
                            .onTapGesture { click(item) }
                            // VoiceOver: click() reads the current event, so these actions do not call it.
                            .accessibilityElement(children: .ignore)
                            .accessibilityLabel(item.name)
                            .accessibilityValue(NodeBadges.summary(item))
                            .accessibilityAddTraits(selected ? [.isButton, .isSelected] : .isButton)
                            .accessibilityAction { model.selection = [item.id]; anchor = item.id }
                            .accessibilityAction(named: "Open") { open([item.id]) }
                            .contextMenu {
                                menu(model.selection.contains(item.id) ? model.selection : [item.id])
                            }
                    }
                }
                .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { width = $0 }
                .padding(16)
            }
            .background {
                Color.clear
                    .contentShape(.rect)
                    .onTapGesture {
                        model.selection.removeAll()
                        focused = true
                    }
                    .contextMenu { menu([]) }
            }
            // The keys go to the grid after a click, as in the list. The selection shows where
            // the grid is: it needs no focus ring.
            .focusable(interactions: .edit)
            .focusEffectDisabled()
            .focused($focused)
            .onKeyPress(keys: [.leftArrow, .rightArrow, .upArrow, .downArrow]) { press in
                guard press.modifiers.isDisjoint(with: [.command, .option, .control]) else { return .ignored }
                move(press.key, extend: press.modifiers.contains(.shift), scroll: scroll)
                return .handled
            }
            .onKeyPress(.return) {
                guard !model.selection.isEmpty else { return .ignored }
                open(model.selection)
                return .handled
            }
            .onCommand(#selector(NSResponder.selectAll(_:))) {
                model.selection = Set(model.items.map(\.id))
            }
        }
    }

    private func move(_ key: KeyEquivalent, extend: Bool, scroll: ScrollViewProxy) {
        let items = model.items
        guard !items.isEmpty else { return }
        // The selection can change with no key: then start from its first item.
        let start = cursor.flatMap { model.selection.contains($0) ? $0 : nil }
            ?? items.first { model.selection.contains($0.id) }?.id
        let direction: GridKeys.Direction = switch key {
        case .leftArrow: .left
        case .rightArrow: .right
        case .upArrow: .up
        default: .down
        }
        guard let target = GridKeys.target(from: start.flatMap { id in items.firstIndex { $0.id == id } },
                                           direction, columns: columns, count: items.count) else { return }
        let id = items[target].id
        if extend, let anchor, let first = items.firstIndex(where: { $0.id == anchor }) {
            model.selection = Set(items[min(first, target)...max(first, target)].map(\.id))
        } else {
            model.selection = [id]
            anchor = id
        }
        cursor = id
        scroll.scrollTo(id)
    }

    private func click(_ item: NodeItem) {
        focused = true
        cursor = item.id
        let event = NSApp.currentEvent
        let flags = event?.modifierFlags ?? []
        if event?.clickCount == 2 {
            open([item.id])
            return
        }
        if flags.contains(.command) {
            if model.selection.contains(item.id) {
                model.selection.remove(item.id)
            } else {
                model.selection.insert(item.id)
            }
            anchor = item.id
        } else if flags.contains(.shift), let anchor,
                  let from = model.items.firstIndex(where: { $0.id == anchor }),
                  let to = model.items.firstIndex(where: { $0.id == item.id }) {
            let range = min(from, to)...max(from, to)
            model.selection = Set(model.items[range].map(\.id))
        } else {
            model.selection = [item.id]
            anchor = item.id
        }
    }
}

/// Where an arrow key goes in a grid of `count` items in rows of `columns`.
nonisolated enum GridKeys {
    enum Direction: Sendable { case left, right, up, down }

    /// The index after a move from `from` (nil: nothing is selected). Nil when no item is there.
    static func target(from: Int?, _ direction: Direction, columns: Int, count: Int) -> Int? {
        guard count > 0 else { return nil }
        let columns = max(1, columns)
        guard let from else { return direction == .left || direction == .up ? count - 1 : 0 }
        let target: Int
        switch direction {
        case .left: target = from - 1
        case .right: target = from + 1
        case .up: target = from - columns
        case .down:
            // From the row above a short last row, Down goes to the last item.
            let lastRow = (count - 1) / columns
            target = from + columns < count || from / columns == lastRow ? from + columns : count - 1
        }
        return (0..<count).contains(target) ? target : nil
    }
}

/// Length of a video on its thumbnail.
struct DurationBadge: View {
    let seconds: Int

    var body: some View {
        Text(Format.playtime(Double(seconds)))
            .font(.caption2.weight(.semibold).monospacedDigit())
            .padding(.horizontal, 6)
            .padding(.vertical, 2)
            .foregroundStyle(.white)
            // A plain fill, not glass: a grid has one badge for each video, and each glass
            // shape is a live blur that the system draws again while the grid scrolls.
            .background(.black.opacity(0.6), in: .capsule)
    }
}

private struct GridCell: View {
    let item: NodeItem
    let store: ThumbnailStore
    let size: CGFloat
    let selected: Bool

    var body: some View {
        VStack(spacing: 6) {
            NodeIcon(item: item, store: store, size: size - 28, cornerRadius: 12)
                .shadow(color: .black.opacity(item.hasThumbnail ? 0.18 : 0), radius: 4, y: 2)
                .overlay(alignment: .bottomTrailing) {
                    NodeBadges(item: item)
                        .padding(4)
                }
                .overlay(alignment: .bottomLeading) {
                    if item.duration > 0 {
                        DurationBadge(seconds: item.duration)
                            .padding(6)
                    }
                }
            Text(item.name)
                .font(.callout)
                .lineLimit(2)
                .truncationMode(.middle)
                .multilineTextAlignment(.center)
                .frame(maxWidth: .infinity)
                .padding(.horizontal, 4)
                .background(selected ? Color.accentColor.opacity(0.85) : .clear, in: .rect(cornerRadius: 5))
                .foregroundStyle(selected ? .white : .primary)
        }
        .padding(8)
        .frame(width: size)
        .background(selected ? Color.primary.opacity(0.08) : .clear, in: .rect(cornerRadius: 14, style: .continuous))
        .contentShape(.rect)
    }
}
