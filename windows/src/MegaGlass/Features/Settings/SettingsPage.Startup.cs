// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.Win32;

namespace MegaGlass.Features.Settings;

/// "Start MegaGlass when I sign in": a value in the Run key of the user (no administrator
/// rights needed). Task Manager and Windows Settings (Apps > Startup) can turn it off: they mark
/// it in the StartupApproved key, and the value stays.
public sealed class StartupRegistration(string command, string runKey = StartupRegistration.RunKey,
                                        string approvedKey = StartupRegistration.ApprovedKey,
                                        string valueName = StartupRegistration.ValueName)
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    public const string ValueName = "MegaGlass";

    public enum State
    {
        Off,
        On,
        /// Turned off in Task Manager or in Windows Settings.
        TurnedOffInWindows,
        /// The value starts another program: an older place of this app (its folder moved) or
        /// another copy.
        OtherCommand,
    }

    /// The command that starts this copy in the notification area.
    public string Command { get; } = command;

    /// This copy of MegaGlass, started with no window; null when Windows does not say where it is.
    public static StartupRegistration? ForThisApp()
        => Environment.ProcessPath is { Length: > 0 } path ? new StartupRegistration($"\"{path}\" {App.BackgroundArgument}") : null;

    public State Read()
    {
        using var run = Registry.CurrentUser.OpenSubKey(runKey);
        if (run?.GetValue(valueName) is not string value) return State.Off;
        if (!string.Equals(value.Trim(), Command, StringComparison.OrdinalIgnoreCase)) return State.OtherCommand;
        using var approved = Registry.CurrentUser.OpenSubKey(approvedKey);
        // The first byte is odd (3, 7) when the start is turned off, even (2, 6) when it is on.
        if (approved?.GetValue(valueName) is byte[] { Length: > 0 } flags && (flags[0] & 1) != 0) return State.TurnedOffInWindows;
        return State.On;
    }

    public void Enable()
    {
        using (var run = Registry.CurrentUser.CreateSubKey(runKey, writable: true))
        {
            run.SetValue(valueName, Command, RegistryValueKind.String);
        }
        // A start that was turned off in Task Manager stays off until its mark goes.
        using var approved = Registry.CurrentUser.OpenSubKey(approvedKey, writable: true);
        approved?.DeleteValue(valueName, throwOnMissingValue: false);
    }

    public void Disable()
    {
        using (var run = Registry.CurrentUser.OpenSubKey(runKey, writable: true))
        {
            run?.DeleteValue(valueName, throwOnMissingValue: false);
        }
        using var approved = Registry.CurrentUser.OpenSubKey(approvedKey, writable: true);
        approved?.DeleteValue(valueName, throwOnMissingValue: false);
    }

    /// Keeps the setting in step with Windows, which wins. A start that the setting turned on
    /// and that now opens an older place of the app points to this copy again.
    public State Synchronize(AppSettings settings)
    {
        var state = Read();
        if (state == State.OtherCommand && settings.StartAtLogin)
        {
            Enable();
            state = Read();
        }
        bool on = state == State.On;
        if (settings.StartAtLogin != on) settings.StartAtLogin = on;
        return state;
    }
}
