// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Features.Bypass;
using MegaGlass.Features.Links;
using MegaGlass.Features.Settings;

namespace MegaGlass.Model;

/// The actions of the app lock that move data between clear and sealed storage. Each one ends
/// with a new start of the app (App.Restart), which the caller asks for.
public sealed partial class AppModel
{
    private bool lockBusy;

    /// The Credential Manager items that the app lock moves to its sealed file.
    public static List<(string Service, string Account)> SecretItems()
    {
        var items = new List<(string Service, string Account)> { (CredentialStore.SessionService, "session") };
        items.AddRange(BypassProvider.All.Select(p => (Service: CredentialStore.BypassService, Account: p.Id)));
        return items;
    }

    /// Before the first engine of the process: it opens its databases as soon as it is made. The
    /// databases get their access (the native default refuses all), the clear files of the last
    /// run go, and a database of the other kind (clear with the app lock on, encrypted with it
    /// off) is removed: the engine loads the data again from MEGA.
    private static void PrepareEngineData(Vault vault)
    {
        if (!vault.ApplyDatabaseAccess()) CrashLog.Write("App lock", "The database access was not set.", null);
        bool on = vault.State == VaultState.Unlocked;
        if (on) AppPaths.RemoveClearCaches();
        DatabaseSweep.Run([Path.Combine(AppPaths.Support, "engine"), Path.Combine(AppPaths.Caches, "links")], encrypted: on);
    }

    /// Turns the app lock on and moves the saved data into it. The engine databases are clear
    /// text until the next start: it removes them, and the engine loads the account again into
    /// encrypted databases. Returns a warning when a Credential Manager item stays.
    public async Task<string?> TurnOnLock(string password)
    {
        var vault = Vault.Shared;
        if (vault.State != VaultState.Off || lockBusy) throw new VaultException(VaultError.AlreadyOn);
        lockBusy = true;
        try
        {
            // A Credential Manager that refuses a read stops the change before it starts.
            var secrets = new Dictionary<string, string>();
            foreach (var (service, account) in SecretItems())
            {
                if (CredentialStore.Load(account, service) is { } value) secrets[service + "/" + account] = value;
            }
            byte[]? links = LinkCenter.SavedFile.Read();
            await Task.Run(() => vault.Create(password));
            try
            {
                Secrets.Shared.Update(values =>
                {
                    values.Clear();
                    foreach (var pair in secrets) values[pair.Key] = pair.Value;
                });
                Settings.WriteSealed(AppSettings.SealedSettingsFile);
                // Last: this write removes the clear file.
                if (links is not null) LinkCenter.SavedFile.Write(links);
            }
            catch (Exception)
            {
                // No clear copy is removed yet: go back to no app lock.
                vault.Erase();
                Secrets.Shared.Storage.Remove();
                AppSettings.SealedSettingsFile.Remove();
                AppPaths.RemoveAll(LinkCenter.SavedFile.Sealed);
                throw;
            }
            // The sealed copies exist: remove the clear ones.
            Settings.UseSealed(AppSettings.SealedSettingsFile);
            AppPaths.RemoveAll(AppPaths.SettingsFile + ".bad");
            Exception? credentialError = null;
            foreach (var (service, account) in SecretItems())
            {
                try { CredentialStore.Delete(account, service); }
                catch (CredentialStore.Failure error) { credentialError = error; }
            }
            // The app lock is on, but a copy stays in the Credential Manager: say so before the restart.
            return credentialError is null ? null
                : "The app lock is on, but the Credential Manager still has a copy of the session token or of an API key. "
                  + $"In Credential Manager > Windows Credentials, remove the items that start with “{CredentialStore.SessionService}” "
                  + $"and “{CredentialStore.BypassService}”. {credentialError.Message}";
        }
        finally
        {
            lockBusy = false;
        }
    }

    /// Turns the app lock off: the saved data goes back to the Credential Manager and to clear
    /// files. The encrypted engine databases are removed at the next start.
    public async Task TurnOffLock(string password)
    {
        var vault = Vault.Shared;
        if (vault.State != VaultState.Unlocked || lockBusy) throw new VaultException(VaultError.Locked);
        lockBusy = true;
        try
        {
            await Task.Run(() => vault.Verify(password));
            var secrets = Secrets.Shared.SealedValues();
            byte[]? links = LinkCenter.SavedFile.Read();
            foreach (var (name, value) in secrets)
            {
                int slash = name.IndexOf('/');
                if (slash <= 0 || slash == name.Length - 1) continue;
                CredentialStore.Save(value, name[(slash + 1)..], name[..slash]);
            }
            Settings.UseClear();
            vault.Erase();
            if (links is not null)
            {
                try { LinkCenter.SavedFile.Write(links); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            Secrets.Shared.Storage.Remove();
            AppSettings.SealedSettingsFile.Remove();
        }
        finally
        {
            lockBusy = false;
        }
    }

    public async Task ChangeLockPassword(string current, string next)
    {
        if (lockBusy) return;
        lockBusy = true;
        try
        {
            var vault = Vault.Shared;
            await Task.Run(() => vault.ChangePassword(current, next));
        }
        finally
        {
            lockBusy = false;
        }
    }

    /// For a forgotten app password, before any model exists: removes the app lock and all the
    /// data of MegaGlass on this PC (the session, the keys, the settings, the caches). Your files
    /// in MEGA and the files that you downloaded stay.
    public static void EraseLocalData(AppSettings startSettings)
    {
        Vault.Shared.Erase();
        Secrets.Shared.Storage.Remove();
        AppSettings.SealedSettingsFile.Remove();
        LinkCenter.SavedFile.Remove();
        AppPaths.RemoveContents(AppPaths.AccountEngine);
        AppPaths.RemoveContents(AppPaths.Caches);
        foreach (var (service, account) in SecretItems())
        {
            try { CredentialStore.Delete(account, service); }
            catch (CredentialStore.Failure) { }
        }
        // settings.json has only the start fields; the count of wrong passwords goes too.
        startSettings.UnlockFailures = 0;
    }
}
