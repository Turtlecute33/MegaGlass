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

    /// A change of the password or of the lock runs: the app does not lock in the middle of it.
    public bool IsLockBusy => lockBusy;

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
        // Refused, not clear text, when the native library does not take the access.
        if (!vault.ApplyDatabaseAccess()) CrashLog.Write("App lock", "The database access was not set.", null);
        if (vault.State == VaultState.Unlocked)
        {
            AppPaths.RemoveClearData();
            return;
        }
        // The decrypted content of the last run (previews, streamed media, web view data) goes
        // without the app lock too.
        AppPaths.RemoveClearCaches();
        // Without the app lock, the encrypted databases and the sealed thumbnails of a lock that
        // was turned off cannot be used: they go.
        DatabaseSweep.Run([Path.Combine(AppPaths.Support, "engine"), Path.Combine(AppPaths.Caches, "links")], encrypted: false);
        // Off the UI thread: it reads the names of all the files of the thumbnail caches. With no
        // lock, no store reads or writes the sealed files that it removes.
        Task.Run(() => AppPaths.SweepThumbnails(sealedFiles: false)).Forget();
    }

    /// Turns the app lock on and moves the saved data into it. The engine databases are clear
    /// text until the next start: it removes them, and the engine loads the account again into
    /// encrypted databases. Returns a warning when a Credential Manager item stays.
    public async Task<string?> TurnOnLock(string password)
    {
        var vault = Vault.Shared;
        if (lockBusy) throw new VaultException(VaultError.Busy);
        if (vault.State != VaultState.Off) throw new VaultException(VaultError.AlreadyOn);
        lockBusy = true;
        try
        {
            string linksFile = LinkCenter.SavedFile.Plain;
            await Task.Run(() => vault.Create(password));
            try
            {
                // After the slow password step: a login or a link from that time is not lost. A
                // Credential Manager that refuses a read stops the change.
                var secrets = new Dictionary<string, string>();
                foreach (var (service, account) in SecretItems())
                {
                    if (CredentialStore.Load(account, service) is { } value) secrets[service + "/" + account] = value;
                }
                byte[]? links = File.Exists(linksFile) ? File.ReadAllBytes(linksFile) : null;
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
                // No clear copy is removed yet: go back to no app lock. The sealed files first: a
                // vault that is gone while they stay looks like a removed key file.
                Secrets.Shared.Storage.Remove();
                AppSettings.SealedSettingsFile.Remove();
                AppPaths.RemoveAll(LinkCenter.SavedFile.Sealed);
                // When the sign cannot go, the lock stays on: the password opens it, and the next
                // unlock takes the Credential Manager items back.
                try { vault.Erase(); }
                catch (CredentialStore.Failure) { }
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
            // The app lock is on, but a copy stays in the Credential Manager: say so before the
            // restart. Each later unlock tries again to remove it.
            return credentialError is null ? null
                : "The app lock is on, but the Credential Manager still has a copy of the session token or of an API key. "
                  + "MegaGlass tries again at each unlock. You can also remove the items yourself: in Credential Manager > "
                  + $"Windows Credentials, those that start with “{CredentialStore.SessionService}” and "
                  + $"“{CredentialStore.BypassService}”. {credentialError.Message}";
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
        if (lockBusy) throw new VaultException(VaultError.Busy);
        if (vault.State != VaultState.Unlocked) throw new VaultException(VaultError.Locked);
        lockBusy = true;
        try
        {
            await Task.Run(() => vault.Verify(password));
            var secrets = Secrets.Shared.SealedValues();
            byte[]? links = LinkCenter.SavedFile.Read();
            string clearLinks = LinkCenter.SavedFile.Plain;
            var saved = new List<(string Service, string Account)>();
            try
            {
                // The list of open links first: the sealed list is removed below, so a list
                // that cannot be written in clear form stops the change.
                if (links is not null) SealedFile.WritePrivate(clearLinks, links);
                foreach (var (name, value) in secrets)
                {
                    int slash = name.IndexOf('/');
                    if (slash <= 0 || slash == name.Length - 1) continue;
                    CredentialStore.Save(value, name[(slash + 1)..], name[..slash]);
                    saved.Add((name[..slash], name[(slash + 1)..]));
                }
                // Before the sealed files go: a sign that stays without them locks the app as damaged.
                vault.RemoveMarker();
            }
            catch (Exception error) when (error is CredentialStore.Failure or IOException or UnauthorizedAccessException)
            {
                // The lock stays on: no clear copy stays in the Credential Manager or on disk.
                foreach (var (service, account) in saved)
                {
                    try { CredentialStore.Delete(account, service); }
                    catch (CredentialStore.Failure) { }
                }
                AppPaths.RemoveAll(clearLinks);
                AppPaths.RemoveAll(clearLinks + ".tmp");
                if (error is CredentialStore.Failure) throw;
                throw new IOException("MegaGlass could not write the list of open links. The app lock stays on.", error);
            }
            Settings.UseClear();
            // The sealed files go before the vault: a vault that is gone while they stay looks
            // like a removed key file. (A turn-off that stops in the middle leaves the lock on:
            // the next unlock takes the Credential Manager items back into the sealed file.)
            Secrets.Shared.Storage.Remove();
            AppSettings.SealedSettingsFile.Remove();
            AppPaths.RemoveAll(LinkCenter.SavedFile.Sealed);
            vault.Erase();
        }
        finally
        {
            lockBusy = false;
        }
    }

    public async Task ChangeLockPassword(string current, string next)
    {
        if (lockBusy) throw new VaultException(VaultError.Busy);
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

    /// At each unlock, before the settings and the engine exist. A sealed file that was changed
    /// cannot be opened again: with it, no login could be saved and the app lock could not be
    /// turned off. It goes, and you get a message. Returns true when a file was removed.
    internal static bool RemoveChangedSealedData()
    {
        bool removed = AppSettings.RemoveChangedSealedFile(AppSettings.SealedSettingsFile);
        try
        {
            Secrets.Shared.SealedValues();
        }
        catch (VaultException error) when (error.Kind == VaultError.Damaged)
        {
            Secrets.Shared.Storage.Remove();
            removed = true;
        }
        catch (Exception error) when (error is VaultException or IOException or UnauthorizedAccessException)
        {
            // A file that cannot be read now stays.
        }
        return removed;
    }

    /// At each unlock: takes back what a change of the app lock that stopped in the middle left
    /// in clear text (the session token and the API keys in the Credential Manager, the list of
    /// open links), and removes the clear copies. In the usual case there is nothing to do.
    internal static void FinishLockMigration()
    {
        var leftovers = new Dictionary<string, string>();
        foreach (var (service, account) in SecretItems())
        {
            try
            {
                if (CredentialStore.Load(account, service) is { } value) leftovers[service + "/" + account] = value;
            }
            catch (CredentialStore.Failure) { }
        }
        if (leftovers.Count > 0)
        {
            try
            {
                Secrets.Shared.Adopt(leftovers);
                // The sealed file has them now. Only the items that were read: an item that the
                // Credential Manager did not give stays for the next unlock.
                foreach (var (service, account) in SecretItems())
                {
                    if (!leftovers.ContainsKey(service + "/" + account)) continue;
                    try { CredentialStore.Delete(account, service); }
                    catch (CredentialStore.Failure) { }
                }
            }
            catch (Exception error) when (error is VaultException or IOException or UnauthorizedAccessException)
            {
                // The clear copies stay until the sealed file takes them.
            }
        }
        FinishLinkMigration(LinkCenter.SavedFile);
    }

    /// The sealed list of open links is the one that counts. With no sealed list (the lock was
    /// turned on, and the app stopped before it sealed the list), the clear list is sealed. No
    /// clear copy stays, also not the temporary file of a write that did not end.
    internal static void FinishLinkMigration(SealedFile links)
    {
        AppPaths.RemoveAll(links.Plain + ".tmp");
        if (!File.Exists(links.Plain)) return;
        if (!File.Exists(links.Sealed))
        {
            try
            {
                // This write removes the clear file.
                links.Write(File.ReadAllBytes(links.Plain));
                return;
            }
            catch (Exception error) when (error is VaultException or IOException or UnauthorizedAccessException)
            {
                // It cannot be read: it cannot be kept.
            }
        }
        AppPaths.RemoveAll(links.Plain);
    }

    /// For a forgotten app password, before any model exists: removes the app lock and all the
    /// data of MegaGlass on this PC (the session, the keys, the settings, the caches). Your files
    /// in MEGA and the files that you downloaded stay. Throws CredentialStore.Failure when the
    /// sign of the lock cannot go: the data is gone, but the lock stays on.
    public static void EraseLocalData(AppSettings startSettings)
    {
        // The sealed files go before the vault (it also removes the sign in the Credential
        // Manager): an erase that stops in the middle leaves the app locked, and you can do it again.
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
        Vault.Shared.Erase();
    }
}
