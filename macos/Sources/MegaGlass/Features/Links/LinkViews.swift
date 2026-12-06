import SwiftUI
@preconcurrency import MEGASdk

/// Paste one or many links; each one opens in its own session.
struct OpenLinksSheet: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var text = ""

    private var found: Int {
        let sorted = LinkSorter.sort(text, protectorHosts: Set(app.settings.protectorHosts))
        return sorted.mega.count + sorted.protected.count
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Open MEGA Links").font(.headline)
            Text("Paste file or folder links. Each link opens on its own, and many can be open at the same time. Link-protector links go to Bypass.")
                .font(.callout)
                .foregroundStyle(.secondary)
            TextEditor(text: $text)
                .font(.callout.monospaced())
                .scrollContentBackground(.hidden)
                .padding(8)
                .frame(width: 520, height: 160)
                .background(.background.secondary, in: .rect(cornerRadius: 10))
            HStack {
                PasteLinesButton(text: $text)
                Text(found == 1 ? "1 link" : "\(found) links")
                    .foregroundStyle(.secondary)
                    .font(.callout)
                Spacer()
                Button("Cancel", role: .cancel) {
                    if app.links.sessions.isEmpty, !app.session.isSignedIn { app.session.isGuest = false }
                    dismiss()
                }
                .keyboardShortcut(.cancelAction)
                Button("Open") {
                    app.handleIncoming(text, source: .paste)
                    dismiss()
                }
                .buttonStyle(.glassProminent)
                .keyboardShortcut(.defaultAction)
                .disabled(found == 0)
            }
        }
        .padding(22)
    }
}

struct LinkDetailView: View {
    let session: LinkSession
    @Environment(AppModel.self) private var app

    var body: some View {
        content
            // Each link has its own view state: no preview or typed password of another link stays.
            .id(session.id)
            // The engines of the links selected least recently stop first.
            .task(id: session.id) { app.links.select(session) }
    }

    @ViewBuilder
    private var content: some View {
        switch session.state {
        case .idle, .opening:
            VStack(spacing: 12) {
                ProgressView()
                Text("Decrypting link…").foregroundStyle(.secondary)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .task(id: session.id) {
                // A folder link starts its engine only when you select it.
                if session.state == .idle { session.beginOpen(using: app.engine, workerThreads: app.settings.workerThreads) }
            }
        case .needsPassword:
            LinkPasswordView(session: session)
        case let .failed(message):
            ContentUnavailableView {
                Label("The Link Did Not Open", systemImage: "exclamationmark.triangle")
            } description: {
                Text(message)
            } actions: {
                Button("Try Again") {
                    // In the task that Close Link cancels; a second click does nothing.
                    session.beginOpen(using: app.engine, workerThreads: app.settings.workerThreads)
                }
                Button("Close Link") { app.links.close(session) }
            }
        case .ready:
            if let browser = session.browser {
                BrowserView(model: browser)
                    .id(session.id)
            } else if let node = session.fileNode, let item = session.fileItem, let store = session.fileThumbnails {
                FileLinkView(session: session, node: node, item: item, store: store)
            }
        }
    }
}

private struct LinkPasswordView: View {
    let session: LinkSession
    @Environment(AppModel.self) private var app
    @State private var password = ""
    @FocusState private var focused: Bool

    var body: some View {
        VStack(spacing: 16) {
            Image(systemName: "lock.fill").font(.system(size: 40)).foregroundStyle(.secondary)
            Text("This link is protected with a password.").font(.headline)
            SecureField("Password", text: $password)
                .textFieldStyle(.roundedBorder)
                .frame(width: 260)
                .focused($focused)
                .onSubmit(unlock)
            if session.passwordFailures > 0 {
                Text("The password is not correct. Try again.")
                    .font(.callout)
                    .foregroundStyle(.red)
            }
            Button("Decrypt", action: unlock)
                .buttonStyle(.glassProminent)
                .disabled(password.isEmpty)
        }
        .padding(32)
        .glassPanel(cornerRadius: 24)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .onAppear { focused = true }
        .onChange(of: session.passwordFailures) {
            focused = true
            AccessibilityNotification.Announcement("The password is not correct.").post()
        }
    }

    private func unlock() {
        Task { await session.unlock(password: password, using: app.engine, workerThreads: app.settings.workerThreads) }
    }
}

private struct FileLinkView: View {
    let session: LinkSession
    let node: MEGANode
    let item: NodeItem
    let store: ThumbnailStore
    @Environment(AppModel.self) private var app
    @State private var preview: CGImage?
    @State private var importing = false

    var body: some View {
        VStack(spacing: 20) {
            Group {
                if let preview {
                    Image(decorative: preview, scale: 1)
                        .resizable()
                        .aspectRatio(contentMode: .fit)
                        .clipShape(.rect(cornerRadius: 16))
                        .frame(maxWidth: 420, maxHeight: 300)
                } else {
                    NodeIcon(item: item, store: store, node: node, size: 128)
                }
            }
            VStack(spacing: 4) {
                Text(item.name)
                    .font(.title2.weight(.semibold))
                    .multilineTextAlignment(.center)
                    .textSelection(.enabled)
                Text([item.kindTitle, item.duration > 0 ? Format.playtime(Double(item.duration)) : nil,
                      Format.bytes(item.size)].compactMap { $0 }.joined(separator: " · "))
                    .monospacedDigit()
                    .foregroundStyle(.secondary)
            }
            GlassEffectContainer(spacing: 12) {
                HStack(spacing: 12) {
                    Button {
                        app.download(publicNode: node)
                    } label: {
                        Label("Download", systemImage: "arrow.down.circle.fill")
                    }
                    .buttonStyle(.glassProminent)
                    if app.session.isSignedIn {
                        Button {
                            importing = true
                        } label: {
                            Label("Import to Cloud Drive", systemImage: "square.and.arrow.down")
                        }
                        .buttonStyle(.glass)
                    }
                }
                .controlSize(.large)
            }
        }
        .padding(36)
        .glassPanel(cornerRadius: 28)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .navigationTitle(item.name)
        .task {
            if item.hasPreview {
                preview = await store.preview(item.id, node: node)
            }
        }
        .sheet(isPresented: $importing) {
            FolderPicker(title: "Import to Cloud Drive", action: "Import", exclude: []) { folder in
                Task { await app.importPublicNode(node, to: folder) }
            }
        }
    }
}

/// The system Paste button: macOS lets it read the clipboard with no alert, also when
/// MegaGlass may not paste from other apps.
struct PasteLinesButton: View {
    @Binding var text: String

    var body: some View {
        PasteButton(payloadType: String.self) { @Sendable [text = $text] values in
            // The text can arrive off the main thread.
            Task { @MainActor in
                text.wrappedValue += (text.wrappedValue.isEmpty ? "" : "\n") + values.joined(separator: "\n")
            }
        }
    }
}
