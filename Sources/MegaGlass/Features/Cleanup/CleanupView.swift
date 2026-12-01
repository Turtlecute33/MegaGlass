import SwiftUI

/// Finds files below a folder with filters, and moves the checked ones to the Rubbish Bin.
struct CleanupSheet: View {
    @State private var model: CleanupModel
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @Environment(\.openWindow) private var openWindow
    @State private var selection: Set<UInt64> = []
    @State private var confirmMove = false
    @State private var failure: String?

    init(engine: MegaEngine, folder: UInt64, title: String) {
        _model = State(initialValue: CleanupModel(engine: engine, folder: folder, title: title))
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 0) {
                CleanupFilters(model: model)
                    .frame(width: 300)
                    .disabled(model.isMoving)
                Divider()
                results
            }
            Divider()
            footer
        }
        .frame(minWidth: 860, idealWidth: 940, minHeight: 560, idealHeight: 640)
        .task { model.read() }
        .onDisappear { model.stop() }
        .interactiveDismissDisabled(model.isMoving)
        .confirmationDialog(confirmTitle, isPresented: $confirmMove) {
            Button("Move to Rubbish Bin", role: .destructive) { move() }
        } message: {
            Text(confirmMessage)
        }
        .alert("The cleanup stopped", isPresented: Binding(get: { failure != nil }, set: { if !$0 { failure = nil } })) {
        } message: {
            Text(failure ?? "")
        }
    }

    // MARK: Results

    @ViewBuilder
    private var results: some View {
        VStack(spacing: 0) {
            resultsHeader
            Divider()
            switch model.phase {
            case let .reading(count):
                VStack(spacing: 10) {
                    ProgressView()
                    Text("Reading the folder… \(count.formatted()) files")
                        .monospacedDigit()
                        .foregroundStyle(.secondary)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            case let .failed(message):
                ContentUnavailableView {
                    Label("Could Not Read the Folder", systemImage: "exclamationmark.triangle")
                } description: {
                    Text(message)
                } actions: {
                    Button("Try Again") { model.read() }
                }
            case .ready, .moving:
                if !model.filter.hasRule {
                    ContentUnavailableView("Choose a filter to find files.", systemImage: "line.3.horizontal.decrease.circle")
                } else if model.matches.isEmpty {
                    ContentUnavailableView("No files match.", systemImage: "doc.questionmark")
                } else {
                    table
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private var resultsHeader: some View {
        HStack(spacing: 10) {
            VStack(alignment: .leading, spacing: 2) {
                Text("Clean Up “\(model.title)”").font(.headline).lineLimit(1)
                Text(summary)
                    .font(.callout)
                    .monospacedDigit()
                    .foregroundStyle(.secondary)
            }
            Spacer()
            Button("Select All") { model.checkAll() }
                .disabled(model.matches.isEmpty || model.isMoving)
            Button("Select None") { model.checkNone() }
                .disabled(model.checked.isEmpty || model.isMoving)
            Button { model.read() } label: { Label("Read Again", systemImage: "arrow.clockwise").labelStyle(.iconOnly) }
                .help("Read the folder again")
                .disabled(model.isMoving)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 12)
    }

    private var summary: String {
        guard model.phase == .ready || model.isMoving else { return " " }
        let count = model.checked.count
        let all = model.files.count
        return "\(count.formatted()) of \(all.formatted()) files · \(Format.bytes(model.checkedSize))"
    }

    private var table: some View {
        Table(model.matches, selection: $selection) {
            TableColumn("") { file in
                // The hidden label names the file for VoiceOver (the path: copies have the same name).
                Toggle(isOn: Binding(
                    get: { model.checked.contains(file.id) },
                    set: { if $0 { model.checked.insert(file.id) } else { model.checked.remove(file.id) } })) {
                    Text(verbatim: "Move \(file.relativePath) to the Rubbish Bin")
                }
                    .toggleStyle(.checkbox)
                    .labelsHidden()
            }
            .width(22)
            TableColumn("Name") { file in
                HStack(spacing: 8) {
                    NodeIcon(item: file.item, store: model.engine.thumbnails, size: 22, cornerRadius: 4)
                    VStack(alignment: .leading, spacing: 1) {
                        Text(file.item.name).lineLimit(1).truncationMode(.middle)
                        if let original = model.originals[file.id] {
                            Text("Copy of \(original.relativePath)")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                                .lineLimit(1)
                                .truncationMode(.head)
                        }
                    }
                }
            }
            .width(min: 180, ideal: 260)
            TableColumn("Folder") { file in
                Text(file.path.isEmpty ? "–" : file.path)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                    .truncationMode(.head)
            }
            .width(min: 80, ideal: 140)
            TableColumn("Size") { file in
                Text(Format.bytes(file.item.size)).monospacedDigit()
            }
            .width(min: 64, ideal: 76)
            TableColumn("Length") { file in
                Text(file.length.map { Format.playtime(Double($0)) } ?? "")
                    .monospacedDigit()
            }
            .width(min: 48, ideal: 56)
            TableColumn("Date Modified") { file in
                Text(Format.date(file.item.modified)).foregroundStyle(.secondary)
            }
            .width(min: 120, ideal: 150)
        }
        .contextMenu(forSelectionType: UInt64.self) { ids in
            if !ids.isEmpty {
                Button("Preview") { preview(ids) }
                Button(ids.isSubset(of: model.checked) ? "Uncheck" : "Check") { model.toggle(ids) }
            }
        } primaryAction: { ids in
            preview(ids)
        }
        .onKeyPress(.space) {
            guard !selection.isEmpty, !model.isMoving else { return .ignored }
            model.toggle(selection)
            return .handled
        }
        .disabled(model.isMoving)
    }

    // MARK: Footer

    private var footer: some View {
        HStack(spacing: 12) {
            if case let .moving(done, total) = model.phase {
                ProgressView(value: Double(done), total: Double(max(total, 1)))
                    .frame(width: 160)
                Text("Moving \(done.formatted()) of \(total.formatted())…")
                    .monospacedDigit()
                    .foregroundStyle(.secondary)
            } else {
                Label("Files go to the Rubbish Bin. You can restore them from there.", systemImage: "trash")
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }
            Spacer()
            if model.isMoving {
                // "Stop Now" does not wait for the requests already sent (a request with no answer).
                Button(model.isStopping ? "Stop Now" : "Stop") { model.stopMoving() }
                    .keyboardShortcut(.cancelAction)
            } else {
                Button("Cancel", role: .cancel) { dismiss() }
                    .keyboardShortcut(.cancelAction)
                Button("Move to Rubbish Bin", role: .destructive) { confirmMove = true }
                    .keyboardShortcut(.defaultAction)
                    .buttonStyle(.glassProminent)
                    .disabled(model.phase != .ready || model.isFiltering || model.checkedFiles.isEmpty)
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 12)
    }

    // MARK: Actions

    private var confirmTitle: String {
        let count = model.checkedFiles.count
        return count == 1 ? "Move 1 file to the Rubbish Bin?" : "Move \(count.formatted()) files to the Rubbish Bin?"
    }

    private var confirmMessage: String {
        let files = model.checkedFiles
        let uses = files.count == 1 ? "It uses" : "They use"
        return "\(uses) \(Format.bytes(model.checkedSize)). You can restore \(files.count == 1 ? "it" : "them") from the Rubbish Bin. To free the space, empty the Rubbish Bin."
    }

    private func move() {
        model.moveToRubbish(app: app) { moved, failure, stopped in
            if let failure {
                let before = moved == 1 ? "1 file was" : "\(moved.formatted()) files were"
                self.failure = moved > 0 ? "\(failure)\n\n\(before) moved to the Rubbish Bin before the error." : failure
                return
            }
            if moved > 0 {
                app.notify(moved == 1 ? "Moved 1 file to the Rubbish Bin" : "Moved \(moved.formatted()) files to the Rubbish Bin",
                           symbol: "trash")
            }
            // After Stop the sheet stays and shows the files that are left.
            if !stopped { dismiss() }
        }
    }

    private func preview(_ ids: Set<UInt64>) {
        guard let file = model.matches.first(where: { ids.contains($0.id) }) else { return }
        let media = model.matches.filter { $0.item.kind == .image || $0.item.kind.isStreamable }.map(\.id)
        openWindow(value: PreviewRequest(engineID: model.engine.id, handle: file.id,
                                         siblings: media.contains(file.id) ? media : []))
    }
}

/// The filter controls on the left of the Clean Up sheet.
private struct CleanupFilters: View {
    @Bindable var model: CleanupModel

    var body: some View {
        Form {
            Section("Quick Filters") {
                Grid(horizontalSpacing: 8, verticalSpacing: 8) {
                    GridRow { preset(.images); preset(.shortVideos) }
                    GridRow { preset(.largeFiles); preset(.oldFiles) }
                    GridRow { preset(.duplicates).gridCellColumns(2) }
                }
            }
            Section("File Types") {
                Grid(alignment: .leading, horizontalSpacing: 16, verticalSpacing: 6) {
                    GridRow { kind(.images); kind(.videos) }
                    GridRow { kind(.audio); kind(.documents) }
                    GridRow { kind(.archives); kind(.other) }
                }
                Toggle("Include subfolders", isOn: $model.filter.includeSubfolders)
            }
            Section {
                Toggle("Only duplicates", isOn: $model.filter.duplicatesOnly)
            } header: {
                Text("Duplicates")
            } footer: {
                Text("Files with the same content and date. The oldest copy of each file stays.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Section("Size") {
                RuleRow(title: "Larger than", unit: "MB", rule: $model.filter.largerThan)
                RuleRow(title: "Smaller than", unit: "MB", rule: $model.filter.smallerThan)
            }
            Section {
                RuleRow(title: "Shorter than", unit: "s", rule: $model.filter.shorterThan)
                RuleRow(title: "Longer than", unit: "s", rule: $model.filter.longerThan)
            } header: {
                Text("Length")
            } footer: {
                Text("Only videos and audio. A file with an unknown length does not match.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Section("Date") {
                RuleRow(title: "Not changed in", unit: "days", rule: $model.filter.unchangedFor)
            }
            Section("Name") {
                TextField("Name contains", text: $model.filter.nameContains, prompt: Text("Any name"))
            }
            Section {
                Button("Reset Filters") { model.filter = CleanupFilter() }
                    .disabled(model.filter == CleanupFilter())
            }
        }
        .formStyle(.grouped)
    }

    private func preset(_ preset: CleanupPreset) -> some View {
        Button { model.apply(preset) } label: {
            Label(preset.title, systemImage: preset.symbol)
                .frame(maxWidth: .infinity)
        }
        .buttonStyle(.glass)
        .help(preset.help)
    }

    private func kind(_ kind: CleanupKind) -> some View {
        Toggle(isOn: Binding(
            get: { model.filter.kinds.contains(kind) },
            set: { if $0 { model.filter.kinds.insert(kind) } else { model.filter.kinds.remove(kind) } })) {
            Label(kind.title, systemImage: kind.symbol)
        }
        .toggleStyle(.checkbox)
    }
}

/// "Larger than [100] MB": a checkbox turns the limit on.
private struct RuleRow: View {
    let title: String
    let unit: String
    @Binding var rule: CleanupRule

    var body: some View {
        HStack {
            Toggle(title, isOn: $rule.isOn).toggleStyle(.checkbox)
            Spacer()
            TextField(title, value: $rule.value, format: .number.precision(.fractionLength(0...1)))
                .labelsHidden()
                .multilineTextAlignment(.trailing)
                .monospacedDigit()
                .frame(width: 64)
                .disabled(!rule.isOn)
            Text(unit)
                .foregroundStyle(.secondary)
                .frame(width: 34, alignment: .leading)
        }
    }
}
