import SwiftUI

/// Settings > Security: the app lock.
struct LockSettings: View {
    @Environment(AppModel.self) private var app
    @State private var sheet: Sheet?

    private enum Sheet: String, Identifiable {
        case turnOn, change, turnOff
        var id: String { rawValue }
    }

    var body: some View {
        @Bindable var settings = app.settings
        Form {
            if app.lock.phase == .off {
                Section {
                    Text("The app lock encrypts what MegaGlass keeps on this Mac: the login session, the API keys, the settings, the list of open links, the file names in the engine databases and the thumbnails. Only your app password opens them. MegaGlass asks for it at each start. The limits are below.")
                    Text("There is no way to get a forgotten app password back. Without it, you erase the data of MegaGlass on this Mac and log in to MEGA again. Your files in MEGA stay.")
                        .foregroundStyle(.secondary)
                    Button("Turn On App Lock…") { sheet = .turnOn }
                }
            } else {
                Section {
                    LabeledContent("App lock", value: "On")
                    Toggle("Lock when the Mac sleeps or the screen locks", isOn: $settings.lockOnSleep)
                    Picker("Lock after no use of the Mac for", selection: $settings.autoLockMinutes) {
                        Text("Never").tag(0)
                        Text("5 minutes").tag(5)
                        Text("15 minutes").tag(15)
                        Text("1 hour").tag(60)
                    }
                    Text("To lock, MegaGlass starts again: the keys, the file names and the images leave the memory. Transfers and syncs stop while the app is locked, and continue after you unlock it.")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Section {
                    HStack {
                        Button("Lock Now") { app.lockNow() }
                        Button("Change Password…") { sheet = .change }
                        Spacer()
                        Button("Turn Off App Lock…") { sheet = .turnOff }
                    }
                }
            }
            Section {
                Text("The app lock does not cover the files that you download or sync: they are your files, in your folders. A file that you preview is in a private cache folder, in clear text, while its preview window is open. FileVault encrypts the full disk: keep it on, too.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .sheet(item: $sheet) { sheet in
            LockPasswordSheet(mode: sheet == .turnOn ? .turnOn : sheet == .change ? .change : .turnOff)
        }
    }
}

private struct LockPasswordSheet: View {
    enum Mode { case turnOn, change, turnOff }
    let mode: Mode

    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var current = ""
    @State private var new = ""
    @State private var again = ""
    @State private var error: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(title).font(.headline)
            Text(explanation)
                .font(.callout)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            if mode != .turnOn {
                SecureField("Current app password", text: $current)
                    .disabled(app.lock.isBusy)
            }
            if mode != .turnOff {
                SecureField("New app password", text: $new)
                    .textContentType(.newPassword)
                    .disabled(app.lock.isBusy)
                SecureField("New app password again", text: $again)
                    .textContentType(.newPassword)
                    .disabled(app.lock.isBusy)
                Text(hint)
                    .font(.caption)
                    .foregroundStyle(new.isEmpty || isValid ? Color.secondary : Color.red)
            }
            if let error {
                Text(error).font(.callout).foregroundStyle(.red)
            }
            HStack {
                if app.lock.isBusy { ProgressView().controlSize(.small) }
                Spacer()
                // The change goes on after a dismiss: the sheet stays until it ends.
                Button("Cancel", role: .cancel) { dismiss() }
                    .keyboardShortcut(.cancelAction)
                    .disabled(app.lock.isBusy)
                Button(action: submit) { Text(action) }
                    .buttonStyle(.glassProminent)
                    .keyboardShortcut(.defaultAction)
                    .disabled(!isValid || app.lock.isBusy)
            }
        }
        .textFieldStyle(.roundedBorder)
        .onSubmit(submit)
        .padding(22)
        .frame(width: 420)
        .interactiveDismissDisabled(app.lock.isBusy)
    }

    private var title: String {
        switch mode {
        case .turnOn: "Turn On App Lock"
        case .change: "Change the App Password"
        case .turnOff: "Turn Off App Lock"
        }
    }

    private var explanation: String {
        switch mode {
        case .turnOn: "Choose a password only for MegaGlass on this Mac. It is not your MEGA password, and it is never stored. MegaGlass then starts again and asks for it. The account loads again from MEGA one time, transfers in progress stop, and syncs check their folders again."
        case .change: "The data stays as it is; only the password that opens it changes. If another person knows the old password and can have an old copy of the files of MegaGlass, turn the app lock off and on: this makes new keys."
        case .turnOff: "The data of MegaGlass on this Mac goes back to clear text, and the session token goes back to the Keychain. MegaGlass then starts again. The account loads again from MEGA one time, transfers in progress stop, and syncs check their folders again."
        }
    }

    private var action: String {
        switch mode {
        case .turnOn: "Turn On and Restart"
        case .change: "Change Password"
        case .turnOff: "Turn Off and Restart"
        }
    }

    private var hint: String {
        if new.count < Vault.minimumPasswordLength {
            return "Use \(Vault.minimumPasswordLength) characters or more. A long phrase of some words is strong and easy to type."
        }
        return new == again ? "The passwords are the same." : "The two passwords are not the same."
    }

    private var isValid: Bool {
        switch mode {
        case .turnOn: new.count >= Vault.minimumPasswordLength && new == again
        case .change: !current.isEmpty && new.count >= Vault.minimumPasswordLength && new == again
        case .turnOff: !current.isEmpty
        }
    }

    private func submit() {
        guard isValid, !app.lock.isBusy else { return }
        error = nil
        Task {
            do {
                switch mode {
                case .turnOn: try await app.turnOnLock(password: new)
                case .change:
                    try await app.changeLockPassword(current: current, new: new)
                    app.notify("App password changed", symbol: "lock.rotation")
                    dismiss()
                case .turnOff: try await app.turnOffLock(password: current)
                }
            } catch {
                self.error = error.localizedDescription
                current = ""
            }
        }
    }
}
