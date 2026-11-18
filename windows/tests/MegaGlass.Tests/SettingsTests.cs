// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Features.Session;
using MegaGlass.Features.Settings;
using Microsoft.Win32;
using Xunit;

namespace MegaGlass.Tests;

/// A credential store in memory that can refuse, as the Credential Manager can.
file sealed class CredentialBackend
{
    public string? Token;
    public Exception? Failure;

    public string? Read() => Token;

    public void Save(string token)
    {
        if (Failure is { } failure) throw failure;
        Token = token;
    }

    public void Delete()
    {
        if (Failure is { } failure) throw failure;
        Token = null;
    }
}

public sealed class SettingsTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "megaglass-settings-tests-" + Guid.NewGuid().ToString("N"));

    public SettingsTests() => Directory.CreateDirectory(folder);

    public void Dispose()
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string SettingsFile => Path.Combine(folder, "settings.json");

    [Fact]
    public void DeniedCredentialWritesCannotRestoreAnOldAccount()
    {
        var backend = new CredentialBackend { Token = "old-fixture" };
        // Each store reads the settings file again, as the next launch does.
        CredentialSessionCredentials MakeStore()
            => new(new AppSettings(SettingsFile), backend.Read, backend.Save, backend.Delete);
        var store = MakeStore();
        Assert.Equal("old-fixture", store.Read());
        backend.Failure = new MegaFailure(MegaError.Internal, "Fixture Credential Manager denied");
        Assert.Throws<MegaFailure>(() => store.Save("new-fixture"));
        Assert.Equal("old-fixture", backend.Token); // A failed replacement does not destroy it.
        Assert.Null(MakeStore().Read()); // But an old account cannot restore by itself.
        backend.Failure = null;
        store.Save("new-fixture");
        Assert.Equal("new-fixture", MakeStore().Read());
        backend.Failure = new MegaFailure(MegaError.Internal, "Fixture Credential Manager denied");
        Assert.Throws<MegaFailure>(() => store.Delete());
        Assert.Null(MakeStore().Read());
    }

    [Fact]
    public void CorruptPreferencesAreBounded()
    {
        File.WriteAllText(SettingsFile, """
            {
              "WorkerThreads": -100,
              "DownloadConnections": 2147483647,
              "UploadConnections": -1,
              "DownloadLimitKB": -5,
              "UploadLimitKB": -1,
              "GridSize": 1e308,
              "BypassKeepLargest": 99
            }
            """);
        var settings = new AppSettings(SettingsFile);
        Assert.Equal(1, settings.WorkerThreads);
        Assert.Equal(32, settings.DownloadConnections);
        Assert.Equal(1, settings.UploadConnections);
        Assert.Equal(0, settings.DownloadLimitKB);
        Assert.Equal(0, settings.UploadLimitKB);
        Assert.True(double.IsFinite(settings.GridSize));
        Assert.InRange(settings.BypassKeepLargest, 0, 5);
    }

    [Fact]
    public void UnreadablePreferencesStartFromTheDefaults()
    {
        File.WriteAllText(SettingsFile, "{ \"WorkerThreads\": ");
        var settings = new AppSettings(SettingsFile);
        Assert.Equal(8, settings.DownloadConnections);
        Assert.Equal(8, settings.UploadConnections);
        Assert.InRange(settings.WorkerThreads, 1, 8);
        Assert.True(settings.ShowTrayIcon);
        Assert.False(settings.StartAtLogin);
        Assert.False(string.IsNullOrEmpty(settings.DownloadFolder));
        // A saved session does not log in by itself, and the old file stays.
        Assert.True(settings.SessionRestoreDisabled);
        Assert.Equal("{ \"WorkerThreads\": ", File.ReadAllText(SettingsFile + ".bad"));
        Assert.True(new AppSettings(SettingsFile).SessionRestoreDisabled);
        // No link goes to a Bypass service until you turn it on again.
        Assert.False(settings.BypassAutoOpen);
        Assert.All(MegaGlass.Features.Bypass.BypassProvider.All, p => Assert.Contains(p.Id, settings.BypassDisabled));
    }

    [Fact]
    public void ReadablePreferencesKeepTheBypassChoices()
    {
        new AppSettings(SettingsFile) { BypassDisabled = ["izen-api"] };
        var again = new AppSettings(SettingsFile);
        Assert.True(again.BypassAutoOpen);
        Assert.Equal(["izen-api"], again.BypassDisabled);
    }

    [Fact]
    public void ReadablePreferencesKeepSessionRestore()
    {
        new AppSettings(SettingsFile).SessionRestoreDisabled = false;
        Assert.False(new AppSettings(SettingsFile).SessionRestoreDisabled);
        Assert.False(File.Exists(SettingsFile + ".bad"));
    }

    [Fact]
    public void SettingsSurviveARestart()
    {
        var settings = new AppSettings(SettingsFile)
        {
            DownloadConnections = 12,
            UploadLimitKB = 512,
            AskWhereToDownload = true,
            ShowTrayIcon = false,
        };
        var again = new AppSettings(SettingsFile);
        Assert.Equal(12, again.DownloadConnections);
        Assert.Equal(512, again.UploadLimitKB);
        Assert.True(again.AskWhereToDownload);
        Assert.False(again.ShowTrayIcon);
        Assert.Equal(settings.DownloadFolder, again.DownloadFolder);
    }

    [Fact]
    public void FatalEngineErrorsExplainTheRestart()
    {
        Assert.Contains("disk is full", MegaFailure.FatalErrorMessage(3));
        Assert.NotNull(MegaFailure.FatalErrorMessage(2));
        Assert.NotNull(MegaFailure.FatalErrorMessage(-1));
        // The syncs stay off after the restart.
        Assert.Contains("resume your syncs", MegaFailure.FatalErrorMessage(2));
        Assert.Contains("resume your syncs", MegaFailure.FatalErrorMessage(3));
        // Sync settings problems stop no sync.
        Assert.Null(MegaFailure.FatalErrorMessage(5));
        Assert.Null(MegaFailure.FatalErrorMessage(6));
    }

    /// "Start MegaGlass when I sign in", in a test key of the user's registry (removed after).
    [Fact]
    public void StartupFollowsWindows()
    {
        string root = @"Software\MegaGlass.Tests\" + Guid.NewGuid().ToString("N");
        string run = root + @"\Run", approved = root + @"\StartupApproved";
        const string here = "\"C:\\Apps\\MegaGlass\\MegaGlass.exe\" --background";
        const string moved = "\"D:\\Tools\\MegaGlass\\MegaGlass.exe\" --background";
        try
        {
            var registration = new StartupRegistration(here, run, approved);
            var settings = new AppSettings(persist: false);
            Assert.Equal(StartupRegistration.State.Off, registration.Read());

            registration.Enable();
            Assert.Equal(StartupRegistration.State.On, registration.Read());
            using (var key = Registry.CurrentUser.OpenSubKey(run))
            {
                Assert.Equal(here, key?.GetValue(StartupRegistration.ValueName));
            }
            Assert.Equal(StartupRegistration.State.On, registration.Synchronize(settings));
            Assert.True(settings.StartAtLogin);

            // Task Manager turns the start off: the value stays, with a mark.
            using (var key = Registry.CurrentUser.CreateSubKey(approved))
            {
                key.SetValue(StartupRegistration.ValueName, new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
            }
            Assert.Equal(StartupRegistration.State.TurnedOffInWindows, registration.Synchronize(settings));
            Assert.False(settings.StartAtLogin);
            registration.Enable(); // Turning it on here removes the mark.
            Assert.Equal(StartupRegistration.State.On, registration.Read());

            // The app folder moved: a start that the setting turned on follows the app.
            var elsewhere = new StartupRegistration(moved, run, approved);
            Assert.Equal(StartupRegistration.State.OtherCommand, elsewhere.Read());
            settings.StartAtLogin = false;
            Assert.Equal(StartupRegistration.State.OtherCommand, elsewhere.Synchronize(settings)); // Another copy's start stays.
            settings.StartAtLogin = true;
            Assert.Equal(StartupRegistration.State.On, elsewhere.Synchronize(settings));
            Assert.Equal(StartupRegistration.State.OtherCommand, registration.Read());

            elsewhere.Disable();
            Assert.Equal(StartupRegistration.State.Off, elsewhere.Read());
            Assert.Equal(StartupRegistration.State.Off, elsewhere.Synchronize(settings));
            Assert.False(settings.StartAtLogin);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
            using var parent = Registry.CurrentUser.OpenSubKey(@"Software\MegaGlass.Tests");
            if (parent is { SubKeyCount: 0, ValueCount: 0 }) Registry.CurrentUser.DeleteSubKey(@"Software\MegaGlass.Tests", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void StartupCommandStartsThisCopyWithNoWindow()
    {
        var registration = StartupRegistration.ForThisApp();
        Assert.NotNull(registration);
        Assert.StartsWith("\"" + Environment.ProcessPath + "\"", registration.Command);
        Assert.EndsWith(" " + App.BackgroundArgument, registration.Command);
    }
}
