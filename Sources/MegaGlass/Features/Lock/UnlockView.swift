import SwiftUI

/// The first screen when the app lock is on. Nothing of the account loads before the
/// password is correct.
struct UnlockView: View {
    @Environment(AppShell.self) private var shell
    @State private var password = ""
    @State private var error: String?
    @State private var confirmErase = false
    @FocusState private var focused: Bool

    var body: some View {
        ZStack {
            BrandBackground()
            VStack(spacing: 22) {
                VStack(spacing: 8) {
                    Image(systemName: "lock.fill")
                        .font(.system(size: 42, weight: .semibold))
                        .foregroundStyle(.white)
                        .shadow(radius: 8)
                    Text("MegaGlass is locked")
                        .font(.title.weight(.bold))
                    Text("Enter your app password to open the data on this Mac.")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                        .multilineTextAlignment(.center)
                }

                SecureField("App password", text: $password)
                    .textContentType(.password)
                    .textFieldStyle(.roundedBorder)
                    .controlSize(.large)
                    .frame(width: 300)
                    .focused($focused)
                    .onSubmit(submit)
                    .disabled(shell.lock.isBusy)

                if let error {
                    Text(error)
                        .font(.callout)
                        .foregroundStyle(.red)
                        .multilineTextAlignment(.center)
                        .frame(width: 300)
                }

                VStack(spacing: 10) {
                    Button(action: submit) {
                        HStack {
                            if shell.lock.isBusy { ProgressView().controlSize(.small) }
                            Text("Unlock")
                        }
                        .frame(width: 270)
                    }
                    .buttonStyle(.glassProminent)
                    .controlSize(.large)
                    .keyboardShortcut(.defaultAction)
                    .disabled(shell.lock.isBusy || password.isEmpty)

                    Button("Forgot the Password…") { confirmErase = true }
                        .buttonStyle(.glass)
                        .disabled(shell.lock.isBusy)
                }
            }
            .padding(36)
            .glassPanel(cornerRadius: 32)
        }
        .onAppear { focused = true }
        #if MEGAGLASS_TESTS
        .task { await TestRun.driveUnlock(shell) }
        #endif
        .confirmationDialog("Erase the MegaGlass data on this Mac?", isPresented: $confirmErase) {
            Button("Erase and Start Again", role: .destructive) { shell.eraseLocalData() }
        } message: {
            Text("There is no way to get the app password back. This removes the app lock, the saved login, the settings, the API keys, the caches and the setup of your syncs and backups from this Mac. Your files in MEGA, and your downloaded and synced files, stay. Then you log in to MEGA again. The old session stays active on the MEGA server until it expires: close it in MEGA on the web (Settings > Security > Session history).")
        }
    }

    private func submit() {
        guard !password.isEmpty, !shell.lock.isBusy else { return }
        error = nil
        let entered = password
        password = ""
        Task {
            do {
                try await shell.unlock(password: entered)
            } catch VaultError.wrongPassword {
                let wait = shell.lock.retryDelay
                error = wait > .zero
                    ? "The password is not correct. The next check starts after \(wait.formatted(.units(allowed: [.seconds], width: .wide)))."
                    : "The password is not correct."
                focused = true
            } catch {
                self.error = error.localizedDescription
                focused = true
            }
            // VoiceOver reads the new message: the focus change alone does not.
            if let error { AccessibilityNotification.Announcement(error).post() }
        }
    }
}
