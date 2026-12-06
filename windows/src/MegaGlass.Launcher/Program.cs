// SPDX-License-Identifier: GPL-3.0-only
//
// The release exe of MegaGlass. A WinUI app is a folder (the Windows App SDK runtime, resources,
// the engine DLL), so the exe carries that folder, zipped, and unpacks it once for this user into
// %LOCALAPPDATA%\Programs\MegaGlass\app-<version>. Each start after that only starts the app,
// with the same command line (links). A newer exe unpacks its own version next to the old one
// and removes the old one when it is not in use.
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MegaGlass.Launcher;

internal static partial class Program
{
    private const string Title = "MegaGlass";
    private const string Marker = ".megaglass-payload";

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var assembly = typeof(Program).Assembly;
            string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";
            string payloadHash = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "PayloadSha256")?.Value ?? "";
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MegaGlass");
            string target = Path.Combine(root, "app-" + version);

            // Two starts at the same time (a double click, a link) unpack once.
            using (var gate = new Mutex(false, @"Local\app.megaglass.launcher"))
            {
                try { gate.WaitOne(); } catch (AbandonedMutexException) { }
                try
                {
                    if (!IsInstalled(target, payloadHash)) Install(assembly, root, target, payloadHash);
                }
                finally
                {
                    gate.ReleaseMutex();
                }
            }

            // The app comes to the front as if this exe had started it directly.
            AllowSetForegroundWindow(-1 /* ASFW_ANY */);
            var start = new ProcessStartInfo(Path.Combine(target, "MegaGlass.exe")) { UseShellExecute = false, WorkingDirectory = target };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using (Process.Start(start)) { }

            RemoveOtherVersions(root, target);
            return 0;
        }
        catch (Exception error)
        {
            MessageBoxW(0, $"MegaGlass could not start.\n\n{error.Message}", Title, 0x10 /* MB_ICONERROR */);
            return 1;
        }
    }

    private static bool IsInstalled(string target, string payloadHash)
    {
        string marker = Path.Combine(target, Marker);
        return File.Exists(Path.Combine(target, "MegaGlass.exe")) && File.Exists(marker)
            && File.ReadAllText(marker).Trim() == payloadHash;
    }

    private static void Install(Assembly assembly, string root, string target, string payloadHash)
    {
        using var payload = assembly.GetManifestResourceStream("payload.zip")
            ?? throw new InvalidOperationException("This MegaGlass exe has no app inside. Download it again.");
        // A damaged download must not become the installed app.
        if (payloadHash.Length > 0 && Convert.ToHexStringLower(SHA256.HashData(payload)) != payloadHash)
            throw new InvalidDataException("This MegaGlass exe is damaged. Download it again.");
        payload.Position = 0;

        Directory.CreateDirectory(root);
        // Unpacked next to the target and moved into place at the end: a crash or a full disk
        // leaves no half app behind.
        string staging = Path.Combine(root, ".unpack-" + Guid.NewGuid().ToString("N"));
        try
        {
            ZipFile.ExtractToDirectory(payload, staging);
            File.WriteAllText(Path.Combine(staging, Marker), payloadHash);
            // The same version, damaged or from another build.
            if (Directory.Exists(target) && !TryRemoveApp(root, target))
            {
                throw new IOException("MegaGlass is running. Quit it (right-click its icon in the notification area > Quit), then start it again.");
            }
            Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging)) TryDelete(staging);
        }
    }

    /// Older versions, and unpacking leftovers. A version that still runs stays until next time:
    /// a partial delete would remove files that it still loads. RunningFolders can miss a process
    /// (its path cannot always be read): TryRemoveApp checks again.
    private static void RemoveOtherVersions(string root, string target)
    {
        var running = RunningFolders();
        foreach (var folder in Directory.GetDirectories(root))
        {
            string name = Path.GetFileName(folder);
            if (string.Equals(folder, target, StringComparison.OrdinalIgnoreCase) || running.Contains(Path.GetFullPath(folder))) continue;
            if (name.StartsWith("app-", StringComparison.OrdinalIgnoreCase))
            {
                // Only a folder that is a copy of the app: one that this exe unpacked (its
                // marker) or that has the app in it. Another folder with such a name stays.
                if (File.Exists(Path.Combine(folder, Marker)) || File.Exists(Path.Combine(folder, "MegaGlass.exe"))) TryRemoveApp(root, folder);
            }
            else if (name.StartsWith(".unpack-", StringComparison.Ordinal)) TryDelete(folder);
        }
    }

    /// The folders of the MegaGlass processes of this user.
    private static HashSet<string> RunningFolders()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcessesByName("MegaGlass"))
        {
            try
            {
                if (process.MainModule?.FileName is { } path && Path.GetDirectoryName(path) is { } folder) folders.Add(Path.GetFullPath(folder));
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            finally
            {
                process.Dispose();
            }
        }
        return folders;
    }

    /// Removes an app folder when no MegaGlass runs from it. Windows does not delete a running exe,
    /// so the exe goes first: when that fails, nothing changes. Then the folder moves aside (as an
    /// unpacking leftover, which the next start removes) and is deleted: a file that stays does
    /// not block a new copy in its place.
    private static bool TryRemoveApp(string root, string folder)
    {
        try
        {
            string exe = Path.Combine(folder, "MegaGlass.exe");
            if (File.Exists(exe)) File.Delete(exe);
            string aside = Path.Combine(root, ".unpack-" + Guid.NewGuid().ToString("N"));
            Directory.Move(folder, aside);
            TryDelete(aside);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint owner, string text, string caption, uint type);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
