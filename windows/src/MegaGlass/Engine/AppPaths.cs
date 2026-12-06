// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace MegaGlass.Engine;

public static class AppPaths
{
    /// Tests keep all engine data in their own folder (MEGAGLASS_TEST_DATA).
    private static readonly string? testRoot = Environment.GetEnvironmentVariable("MEGAGLASS_TEST_DATA");

    /// Local, not roaming: the engine data and the caches stay on this PC.
    public static readonly string Support = testRoot is { Length: > 0 } ? Path.Combine(testRoot, "support")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MegaGlass");

    /// A profile of its own (MEGAGLASS_TEST_DATA): it shares the Credential Manager with the real
    /// profile, so the items that belong to one profile get a name of their own.
    public static bool IsTestProfile => testRoot is { Length: > 0 };

    /// Empty for the app. A test profile has a name from its folder, for what all profiles of
    /// this user share: the items in the Credential Manager, and the one-copy-at-a-time rule.
    public static readonly string ProfileTag = testRoot is { Length: > 0 }
        ? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(Path.GetFullPath(Support).ToUpperInvariant())))[..16]
        : "";

    public static readonly string Caches = testRoot is { Length: > 0 } ? Path.Combine(testRoot, "caches")
        : Path.Combine(Support, "Cache");

    /// Engine state of the account (node cache, transfers, syncs).
    public static string AccountEngine => Ensure(Path.Combine(Support, "engine"));
    public static string LinkEngine(string id) => Ensure(Path.Combine(Caches, "links", id));
    public static string Thumbnails(string scope) => Ensure(Path.Combine(Caches, "thumbnails", scope));
    public static string Previews => Ensure(Path.Combine(Caches, "previews"));
    public static string WebViewData => Ensure(Path.Combine(Caches, "webview"));
    public static string SettingsFile => Path.Combine(Ensure(Support), "settings.json");

    /// Decrypted content lives in folders under the user's local app data, which only this
    /// user (and administrators) can read.
    public static string Ensure(string path)
    {
        try { Directory.CreateDirectory(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return path;
    }

    public static void RemoveAll(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// Empties a folder and keeps it (an engine still uses the folder).
    public static void RemoveContents(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(path)) RemoveAll(entry);
    }

    /// Removes the clear-text files that the engines and the web views keep for a short time: the
    /// files of open previews, the parts of media that the engines streamed, and the web view
    /// data. With the app lock on, they go at each start, lock and quit.
    public static void RemoveClearCaches()
    {
        RemoveAll(Path.Combine(Caches, "previews"));
        RemoveAll(Path.Combine(Support, "engine", "file-service"));
        RemoveAll(Path.Combine(Caches, "webview"));
        string links = Path.Combine(Caches, "links");
        try
        {
            if (!Directory.Exists(links)) return;
            foreach (var link in Directory.EnumerateDirectories(links).ToList()) RemoveAll(Path.Combine(link, "file-service"));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// Removes what tells about past runs: the log file of versions before 0.2.0, and the crash
    /// dumps and error reports that Windows Error Reporting kept of MegaGlass (a dump is a copy of
    /// the memory: the session, keys and file names). The app now runs with no crash dumps.
    public static void RemoveDiagnostics()
    {
        RemoveAll(Path.Combine(Support, "crash.log"));
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        try
        {
            string dumps = Path.Combine(local, "CrashDumps");
            if (Directory.Exists(dumps))
            {
                foreach (var dump in Directory.EnumerateFiles(dumps, "MegaGlass.exe.*.dmp").ToList()) RemoveAll(dump);
            }
            foreach (var folder in (string[])["ReportArchive", "ReportQueue", "Temp"])
            {
                string reports = Path.Combine(local, "Microsoft", "Windows", "WER", folder);
                if (!Directory.Exists(reports)) continue;
                foreach (var report in Directory.EnumerateDirectories(reports).ToList())
                {
                    if (Path.GetFileName(report).Contains("_MegaGlass.exe_", StringComparison.OrdinalIgnoreCase)) RemoveAll(report);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// With the app lock on: removes all the clear-text data of the app, also the data from
    /// before the lock was turned on (databases, thumbnails of all the caches, also of links
    /// that are not open). It needs no key: it runs when the app starts locked, too, so the
    /// clear text does not wait on disk for the next unlock.
    public static void RemoveClearData()
    {
        RemoveClearCaches();
        SweepThumbnails(sealedFiles: true);
        DatabaseSweep.Run([Path.Combine(Support, "engine"), Path.Combine(Caches, "links")], encrypted: true);
    }

    /// The thumbnail files must agree with the app lock: sealed with it, clear without it. A
    /// thumbnail store removes the other kind only for its own cache, when it starts; this
    /// covers all the caches. Returns the number of files removed.
    public static int SweepThumbnails(bool sealedFiles, string? root = null)
    {
        root ??= Path.Combine(Caches, "thumbnails");
        int removed = 0;
        try
        {
            if (!Directory.Exists(root)) return 0;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (var file in Directory.EnumerateFiles(root, "*", options).ToList())
            {
                // "generation" names the current cache folder; it has no content of yours.
                if (Path.GetFileName(file) == "generation") continue;
                bool isSealed = file.EndsWith(".sealed", StringComparison.OrdinalIgnoreCase);
                if (isSealed == sealedFiles) continue;
                RemoveAll(file);
                removed++;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return removed;
    }
}

/// Stores secrets (the session token, the Bypass API keys) in the Windows Credential Manager,
/// as generic credentials of this PC only: they do not roam with the profile. The password is
/// never stored.
public static partial class CredentialStore
{
    public const string SessionService = "app.megaglass.session";
    public const string BypassService = "app.megaglass.bypass";

    public sealed class Failure(int code) : Exception($"The Windows Credential Manager failed ({new Win32Exception(code).Message}).")
    {
        public int Code { get; } = code;
    }

    /// A test profile (MEGAGLASS_TEST_DATA) has its own items: the Credential Manager is shared
    /// with the real profile, and a test must not read, move or remove the saved login of the app.
    private static readonly string profile = AppPaths.ProfileTag.Length > 0 ? "@" + AppPaths.ProfileTag : "";

    private static string Target(string service, string account) => $"{service}/{account}{profile}";

    public static unsafe void Save(string value, string account, string service = SessionService)
    {
        byte[] blob = Encoding.UTF8.GetBytes(value);
        try
        {
            fixed (byte* data = blob)
            fixed (char* target = Target(service, account))
            fixed (char* user = account)
            {
                var credential = new Credential
                {
                    Type = 1, // CRED_TYPE_GENERIC
                    TargetName = target,
                    CredentialBlobSize = (uint)blob.Length,
                    CredentialBlob = data,
                    Persist = 2, // CRED_PERSIST_LOCAL_MACHINE: this PC only, never roams
                    UserName = user,
                };
                if (!CredWriteW(&credential, 0)) throw new Failure(Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            // Also after a failure.
            CryptographicZero(blob);
        }
    }

    public static unsafe string? Load(string account, string service = SessionService)
    {
        Credential* credential;
        if (!CredReadW(Target(service, account), 1, 0, &credential))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == 1168) return null; // ERROR_NOT_FOUND
            throw new Failure(error);
        }
        try
        {
            if (credential->CredentialBlob == null || credential->CredentialBlobSize == 0) return "";
            var blob = new Span<byte>(credential->CredentialBlob, (int)credential->CredentialBlobSize);
            string value = Encoding.UTF8.GetString(blob);
            // CredFree does not clear the copy that Windows made for this read.
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(blob);
            return value;
        }
        finally
        {
            CredFree(credential);
        }
    }

    public static void Delete(string account, string service = SessionService)
    {
        if (CredDeleteW(Target(service, account), 1, 0)) return;
        int error = Marshal.GetLastPInvokeError();
        if (error != 1168) throw new Failure(error);
    }

    private static void CryptographicZero(byte[] data) => System.Security.Cryptography.CryptographicOperations.ZeroMemory(data);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Credential
    {
        public uint Flags;
        public uint Type;
        public char* TargetName;
        public char* Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public byte* CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public char* TargetAlias;
        public char* UserName;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CredWriteW(Credential* credential, uint flags);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CredReadW(string target, uint type, uint flags, Credential** credential);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDeleteW(string target, uint type, uint flags);

    [LibraryImport("advapi32.dll")]
    private static unsafe partial void CredFree(void* buffer);
}
