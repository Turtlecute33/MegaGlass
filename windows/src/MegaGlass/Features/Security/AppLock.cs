// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using System.Diagnostics;
using MegaGlass.Engine;
using MegaGlass.Features.Settings;

namespace MegaGlass.Features.Security;

/// The password check of the locked app, with its delay after wrong passwords.
public sealed class AppLock(Vault vault, AppSettings settings)
{
    public Vault Vault { get; } = vault;
    /// A password check runs.
    public bool IsBusy { get; private set; }

    /// The time to wait before the next password check, from the wrong passwords so far. The
    /// count stays across starts. It slows a person at the keyboard; an attacker with a copy of
    /// the disk is slowed only by the cost of the password check itself.
    public static TimeSpan RetryDelay(int failures)
        => failures < 5 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(6, failures - 5)));

    public TimeSpan Delay => RetryDelay(settings.UnlockFailures);

    /// The password check is slow by design (Argon2id): it runs off the UI thread.
    public async Task Unlock(string password)
    {
        if (Vault.State != VaultState.Locked || IsBusy) return;
        IsBusy = true;
        try
        {
            var delay = Delay;
            if (delay > TimeSpan.Zero) await Task.Delay(delay);
            var target = Vault;
            try
            {
                await Task.Run(() => target.Unlock(password));
            }
            catch (VaultException error) when (error.Kind == VaultError.WrongPassword)
            {
                settings.UnlockFailures++;
                throw;
            }
            settings.UnlockFailures = 0;
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// Starts the app again before this process ends. This is how the app locks: when the process
/// ends, the keys, the file names and the images leave the memory, also those inside the engine.
public static class Relaunch
{
    /// The new copy waits for this one to quit, instead of giving its start to it (Program).
    public const string Argument = "--relaunch";

    /// True from the request until the process ends: the app quits with no question.
    public static bool IsRunning { get; private set; }

    public static void Start()
    {
        if (IsRunning) return;
        IsRunning = true;
        // If the new copy does not start, the app still quits: it is locked then, too.
        try
        {
            if (Environment.ProcessPath is { Length: > 0 } path) Process.Start(path, Argument)?.Dispose();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            CrashLog.Write("Relaunch", null, error);
        }
    }
}
