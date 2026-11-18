// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using MegaGlass.Engine;
using MegaGlass.Features.Sync;
using Xunit;

namespace MegaGlass.Tests;

/// The folder rules and texts of syncs and backups (SyncRootTests of the macOS app, with the rules
/// of Windows).
public class SyncTests
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    // Not on disk: the check falls back to the plain path.
    private static string Base => Path.Combine(Home, "megaglass-sync-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void SystemAndHomeFoldersAreRefused()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string drive = Path.GetPathRoot(windows)!;
        string[] folders =
        [
            drive,
            Path.Combine(drive, "Users"),
            windows,
            Path.Combine(windows, "System32"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Vendor App"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Vendor App"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Vendor"),
            Path.Combine(drive, "$Recycle.Bin"),
            Path.Combine(drive, "System Volume Information"),
        ];
        foreach (string folder in folders) Assert.True(SyncCenter.RootProblem(folder, [], appFolders: []) is not null, folder);
        Assert.NotNull(SyncCenter.RootProblem(Home, [], appFolders: []));
        Assert.NotNull(SyncCenter.RootProblem(Path.Combine(Home, "AppData"), [], appFolders: []));
        Assert.NotNull(SyncCenter.RootProblem(Path.Combine(Home, "AppData", "Roaming", "Microsoft"), [], appFolders: []));
        // Letter case, a trailing separator and "..": the same folder.
        Assert.NotNull(SyncCenter.RootProblem(Home.ToUpperInvariant() + @"\APPDATA\", [], appFolders: []));
        Assert.NotNull(SyncCenter.RootProblem(Path.Combine(Home, "Documents", "..", "AppData"), [], appFolders: []));
        Assert.Null(SyncCenter.RootProblem(Path.Combine(Base, "Documents"), [], appFolders: []));
        Assert.NotNull(SyncCenter.RootProblem("Documents", [], appFolders: []));
    }

    [Fact]
    public void WholeDrivesAreRefused()
    {
        Assert.NotNull(SyncCenter.RootProblem(@"Q:\", [], appFolders: []));
        Assert.NotNull(SyncCenter.RootProblem(@"\\server\share", [], appFolders: []));
        Assert.Null(SyncCenter.RootProblem(@"Q:\Photos", [], appFolders: []));
        Assert.Null(SyncCenter.RootProblem(@"\\server\share\Photos", [], appFolders: []));
    }

    [Fact]
    public void CloudDriveFoldersCanBeSynced()
    {
        foreach (string folder in new[] { "OneDrive", @"OneDrive - Contoso\Work", "Dropbox", "iCloudDrive", @"Google Drive\Work" })
        {
            Assert.True(SyncCenter.RootProblem(Path.Combine(Home, folder), [], appFolders: []) is null, folder);
        }
        // Google Drive for desktop shows the cloud as its own drive.
        Assert.Null(SyncCenter.RootProblem(@"G:\My Drive", [], appFolders: []));
    }

    [Fact]
    public void LinkToAProtectedFolderIsRefused()
    {
        string root = Path.Combine(Path.GetTempPath(), "megaglass-link-" + Guid.NewGuid().ToString("N"));
        string target = Path.Combine(root, "protected");
        string link = Path.Combine(root, "link");
        string other = Path.Combine(root, "other");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(other);
        try
        {
            // A junction needs no administrator rights, unlike a symbolic link.
            using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                   { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true }))
            {
                mklink!.WaitForExit();
            }
            // A test that cannot make its junction must fail, not pass with no checks.
            Assert.True(Directory.Exists(link), "mklink /J did not make the junction.");
            // The temporary folder is in AppData: another home keeps that rule out of this test.
            string home = Path.Combine(root, "home");
            Assert.NotNull(SyncCenter.RootProblem(link, [], home: home, appFolders: [], systemFolders: [target]));
            Assert.Null(SyncCenter.RootProblem(other, [], home: home, appFolders: [], systemFolders: [target]));
            // The other sync's root, through the junction.
            Assert.NotNull(SyncCenter.RootProblem(Path.Combine(target, "Sub"), [link], home: home, appFolders: [], systemFolders: []));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            AppPaths.RemoveAll(root);
        }
    }

    [Fact]
    public void AppDataFoldersAreRefused()
    {
        string root = Base;
        string support = Path.Combine(root, "support");
        string[] apps = [support, Path.Combine(root, "caches")];
        Assert.NotNull(SyncCenter.RootProblem(support, [], appFolders: apps));
        Assert.NotNull(SyncCenter.RootProblem(Path.Combine(support, "engine"), [], appFolders: apps));
        Assert.NotNull(SyncCenter.RootProblem(root, [], appFolders: apps));
        Assert.Null(SyncCenter.RootProblem(Path.Combine(root, "support-old"), [], appFolders: apps));
        // The real app folders are refused too.
        Assert.NotNull(SyncCenter.RootProblem(AppPaths.Support, []));
    }

    [Fact]
    public void OverlappingSyncRootsAreRefused()
    {
        string root = Base;
        string work = Path.Combine(root, "Documents", "Work");
        string[] others = [work];
        Assert.NotNull(SyncCenter.RootProblem(work, others, appFolders: []));
        Assert.NotNull(SyncCenter.RootProblem(work.ToUpperInvariant(), others, appFolders: []));
        Assert.NotNull(SyncCenter.RootProblem(Path.Combine(work, "Sub"), others, appFolders: []));
        Assert.NotNull(SyncCenter.RootProblem(Path.Combine(root, "Documents"), others, appFolders: []));
        Assert.Null(SyncCenter.RootProblem(Path.Combine(root, "Documents", "Work 2"), others, appFolders: []));
    }

    [Fact]
    public void StallTextIsForPeople()
    {
        // FileIssue with FilesystemErrorListingFolder: a scan-blocked folder.
        Assert.Contains("Windows Security", SyncCenter.DescribeStall(1, [18]));
        // DeletedOrMovedByUser only tells what happened; WaitingForAnotherMoveToComplete is the cause.
        Assert.Equal("Waiting for another move to finish.", SyncCenter.DescribeStall(2, [14, 21]));
        Assert.Equal("Waiting for the folder scan to finish.", SyncCenter.DescribeStall(3, []));
        Assert.Equal("This item cannot be synced.", SyncCenter.DescribeStall(99, [99]));
        Assert.Contains("this PC", SyncCenter.DescribeStall(11, []));
        // A changed disk or root folder needs a new sync: Resume fails again.
        Assert.Contains("Remove this sync", SyncCenter.DescribeError(15, "Local filesystem mismatch"));
        Assert.Contains("Remove this sync", SyncCenter.DescribeError(44, "Mismatch on sync root FSID."));
        foreach (int code in new[] { 7, 40 })
        {
            string text = SyncCenter.DescribeError(code, "Local path not available");
            Assert.Contains("Connect its disk", text);
            Assert.Contains("moved or renamed", text);
            Assert.Contains("Controlled folder access", text);
        }
        Assert.Equal("Storage overquota", SyncCenter.DescribeError(9, "Storage overquota"));
    }

    [Fact]
    public void SyncStateIsDescribed()
    {
        var running = new SyncInfo(1, 2, "Work", @"C:\Work", "/Work", MegaEngine.SyncTypeTwoWay, MegaEngine.RunStateRunning, 0, "", 0);
        Assert.Equal("Starting", SyncCenter.Describe(running, null));
        Assert.Equal("Up to date", SyncCenter.Describe(running, new SyncStats(1, false, false, 3, 10, 0, 0)));
        Assert.Equal("Scanning", SyncCenter.Describe(running, new SyncStats(1, true, true, 3, 10, 0, 0)));
        Assert.Equal("Syncing · 2 up, 1 down", SyncCenter.Describe(running, new SyncStats(1, false, true, 3, 10, 2, 1)));
        Assert.Equal("Paused", SyncCenter.Describe(running with { RunState = MegaEngine.RunStateSuspended }, null));
        Assert.Equal("Storage overquota", SyncCenter.Describe(running with { Error = 9, ErrorDescription = "Storage overquota" }, null));
        Assert.Equal("1 file in 1 folder", SyncCenter.Counts(new SyncStats(1, false, false, 1, 1, 0, 0)));
        Assert.Equal("", SyncCenter.Counts(null));

        var entry = new SyncEntry(running with { Name = "" });
        Assert.Equal("Work", entry.Title);
        Assert.Equal("Two-way sync", entry.TypeText);
        Assert.True(entry.IsRunning);
        Assert.NotNull(SyncCenter.DescribeWarning(1));
        Assert.Null(SyncCenter.DescribeWarning(0));
    }
}
