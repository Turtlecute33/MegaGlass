// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MegaGlass.Engine;
using MegaGlass.Features.Browser;
using MegaGlass.Features.Security;
using MegaGlass.Features.Settings;
using Xunit;

namespace MegaGlass.Tests;

/// Vaults for the tests, with a fast stand-in for Argon2id: the tests check the logic, not the
/// strength of the password check. The Argon2id of the native library has its own tests.
internal static class TestVaults
{
    public const string Password = "correct horse battery staple";
    public static readonly VaultCost Cost = new(1, 8UL * 1024 * 1024);

    public static bool FastDerive(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, VaultCost cost, Span<byte> key)
    {
        byte[] input = new byte[password.Length + 16];
        password.CopyTo(input);
        BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(password.Length), cost.Operations);
        BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(password.Length + 8), cost.MemoryBytes);
        return HMACSHA256.HashData(salt, input, key) == 32;
    }

    public static Vault New(string folder, bool controlsDatabases = false, VaultMarker? marker = null)
        => new(folder, Cost, controlsDatabases, FastDerive, marker);

    /// A sign of the lock in memory, in place of the Credential Manager.
    public static VaultMarker Marker(bool[] box) => new(() => box[0], on => box[0] = on);

    public static Vault Open(string folder)
    {
        var vault = New(folder);
        vault.Create(Password);
        return vault;
    }

    public static void Fails(VaultError kind, Action action) => Assert.Equal(kind, Assert.Throws<VaultException>(action).Kind);

    public static bool Has(byte[] data, byte[] part) => data.AsSpan().IndexOf((ReadOnlySpan<byte>)part) >= 0;

    public static bool Contains(string file, string text) => Has(File.ReadAllBytes(file), Encoding.UTF8.GetBytes(text));

    public static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(p => p)];
}

public sealed class VaultTests
{
    [Fact]
    public void ANewVaultIsOffAndTurnsOnUnlocked()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.New(folder.Path);
        Assert.Equal(VaultState.Off, vault.State);
        vault.Create(TestVaults.Password);
        Assert.Equal(VaultState.Unlocked, vault.State);
        TestVaults.Fails(VaultError.AlreadyOn, () => vault.Create(TestVaults.Password));
    }

    [Fact]
    public void TheNextStartIsLockedAndOnlyThePasswordOpensIt()
    {
        using var folder = new TempFolder();
        byte[] secret = Encoding.UTF8.GetBytes("the secret");
        byte[] sealedData = TestVaults.Open(folder.Path).Seal(secret, "note");

        var next = TestVaults.New(folder.Path);
        Assert.Equal(VaultState.Locked, next.State);
        TestVaults.Fails(VaultError.Locked, () => next.Open(sealedData, "note"));
        TestVaults.Fails(VaultError.Locked, () => next.Seal(Array.Empty<byte>(), "note"));
        TestVaults.Fails(VaultError.WrongPassword, () => next.Unlock(TestVaults.Password + " "));
        TestVaults.Fails(VaultError.WrongPassword, () => next.Unlock(""));
        Assert.Equal(VaultState.Locked, next.State);
        next.Unlock(TestVaults.Password);
        Assert.Equal(VaultState.Unlocked, next.State);
        Assert.Equal(secret, next.Open(sealedData, "note"));
        next.LockNow();
        Assert.Equal(VaultState.Locked, next.State);
        TestVaults.Fails(VaultError.Locked, () => next.Open(sealedData, "note"));
    }

    [Fact]
    public void TheSameTextInAnotherUnicodeFormOpensTheVault()
    {
        using var folder = new TempFolder();
        TestVaults.New(folder.Path).Create("caf\u00E9 in the morning");
        var next = TestVaults.New(folder.Path);
        next.Unlock("cafe\u0301 in the morning");
        Assert.Equal(VaultState.Unlocked, next.State);
    }

    [Fact]
    public void AShortPasswordIsRefused()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.New(folder.Path);
        TestVaults.Fails(VaultError.WeakPassword, () => vault.Create("1234567"));
        // Characters as people count them: a letter with an accent is one (8 code units, 7 characters).
        TestVaults.Fails(VaultError.WeakPassword, () => vault.Create("cafe\u0301abc"));
        Assert.Equal(VaultState.Off, vault.State);
        Assert.False(File.Exists(folder.File("vault.json")));
        vault.Create(TestVaults.Password);
        TestVaults.Fails(VaultError.WeakPassword, () => vault.ChangePassword(TestVaults.Password, "short"));
    }

    /// The format of the macOS app, checked with an implementation of its own: the header with
    /// sorted keys, the wrapped key (nonce, ciphertext, tag) with the parameters as associated
    /// data, and a sealed file ("MGS1", nonce, ciphertext of the padded data, tag) with its key
    /// from HKDF-SHA256.
    [Fact]
    public void TheVaultFileAndTheSealedDataHaveTheFormatOfTheMacApp()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        string text = File.ReadAllText(folder.File("vault.json"));
        Assert.DoesNotContain(TestVaults.Password, text);
        var header = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(["kdf", "memoryBytes", "operations", "salt", "version", "wrappedKey"], header.Select(p => p.Key).ToList());
        Assert.Equal("argon2id13", (string?)header["kdf"]);
        Assert.Equal(1, (int)header["version"]!);
        Assert.Equal(1UL, (ulong)header["operations"]!);
        Assert.Equal(8UL * 1024 * 1024, (ulong)header["memoryBytes"]!);
        byte[] salt = Convert.FromBase64String((string)header["salt"]!);
        byte[] wrapped = Convert.FromBase64String((string)header["wrappedKey"]!);
        Assert.Equal(16, salt.Length);
        Assert.Equal(12 + 32 + 16, wrapped.Length);

        byte[] kek = new byte[32];
        Assert.True(TestVaults.FastDerive(Encoding.UTF8.GetBytes(TestVaults.Password), salt, TestVaults.Cost, kek));
        byte[] master = new byte[32];
        using (var aes = new AesGcm(kek, 16))
        {
            byte[] associated = TestVaults.Join(Encoding.UTF8.GetBytes("MegaGlass vault 1 argon2id13 1 8388608 "), salt);
            aes.Decrypt(wrapped.AsSpan(0, 12), wrapped.AsSpan(12, 32), wrapped.AsSpan(44, 16), master, associated);
        }

        byte[] data = Encoding.UTF8.GetBytes("https://mega.nz/file/abc#the-key");
        byte[] sealedData = vault.Seal(data, "open-links");
        Assert.Equal(Encoding.ASCII.GetBytes("MGS1"), sealedData[..4]);
        Assert.Equal(4 + 12 + 1024 + 16, sealedData.Length);
        byte[] fileKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, info: Encoding.UTF8.GetBytes("MegaGlass file open-links"));
        byte[] padded = new byte[1024];
        using (var aes = new AesGcm(fileKey, 16))
        {
            aes.Decrypt(sealedData.AsSpan(4, 12), sealedData.AsSpan(16, 1024), sealedData.AsSpan(16 + 1024, 16), padded,
                        Encoding.UTF8.GetBytes("MGS1open-links"));
        }
        Assert.Equal((uint)data.Length, BinaryPrimitives.ReadUInt32LittleEndian(padded));
        Assert.Equal(data, padded[4..(4 + data.Length)]);
        Assert.True(padded[(4 + data.Length)..].All(b => b == 0));

        // Two vaults with the same password have other salts and other wrapped keys.
        using var other = new TempFolder();
        TestVaults.Open(other.Path);
        Assert.NotEqual(File.ReadAllBytes(folder.File("vault.json")), File.ReadAllBytes(other.File("vault.json")));
    }

    [Fact]
    public void AChangeOfPasswordKeepsTheDataAndEndsTheOldPassword()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        byte[] kept = Encoding.UTF8.GetBytes("kept");
        byte[] sealedData = vault.Seal(kept, "note");
        TestVaults.Fails(VaultError.WrongPassword, () => vault.ChangePassword("not the password", "a new long password"));
        vault.ChangePassword(TestVaults.Password, "a new long password");

        var next = TestVaults.New(folder.Path);
        TestVaults.Fails(VaultError.WrongPassword, () => next.Unlock(TestVaults.Password));
        next.Unlock("a new long password");
        Assert.Equal(kept, next.Open(sealedData, "note"));
    }

    [Theory]
    [InlineData("operations")]
    [InlineData("memoryBytes")]
    [InlineData("salt")]
    [InlineData("wrappedKey")]
    public void AChangedVaultFileDoesNotOpen(string field)
    {
        using var folder = new TempFolder();
        TestVaults.Open(folder.Path);
        string file = folder.File("vault.json");
        var header = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        switch (field)
        {
            case "operations":
                header[field] = 2;
                break;
            case "memoryBytes":
                header[field] = 16 * 1024 * 1024;
                break;
            default:
                byte[] bytes = Convert.FromBase64String((string)header[field]!);
                bytes[^1] ^= 1;
                header[field] = Convert.ToBase64String(bytes);
                break;
        }
        File.WriteAllText(file, header.ToJsonString());
        var next = TestVaults.New(folder.Path);
        Assert.Equal(VaultState.Locked, next.State);
        TestVaults.Fails(VaultError.WrongPassword, () => next.Unlock(TestVaults.Password));
    }

    [Fact]
    public void AVaultFileThatCannotBeUsedStaysLocked()
    {
        using var folder = new TempFolder();
        TestVaults.Open(folder.Path);
        string file = folder.File("vault.json");
        // A cost that would use all the memory, a file that is not a vault, and no JSON at all.
        var header = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        header["memoryBytes"] = 1L << 40;
        File.WriteAllText(file, header.ToJsonString());
        var costly = TestVaults.New(folder.Path);
        Assert.Equal(VaultState.Locked, costly.State);
        TestVaults.Fails(VaultError.Damaged, () => costly.Unlock(TestVaults.Password));
        File.WriteAllText(file, "not json");
        Assert.Equal(VaultState.Locked, TestVaults.New(folder.Path).State);
        File.WriteAllText(file, "{}");
        var empty = TestVaults.New(folder.Path);
        // Not "off": a damaged file must not put the data back to clear text.
        Assert.Equal(VaultState.Locked, empty.State);
        TestVaults.Fails(VaultError.AlreadyOn, () => empty.Create(TestVaults.Password));
        empty.Erase();
        Assert.Equal(VaultState.Off, empty.State);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void ARemovedVaultFileDoesNotTurnTheLockOffWhileSealedFilesStay()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        new SealedFile(folder.File("settings"), "settings", vault).Write([1, 2, 3]);
        File.Delete(folder.File("vault.json"));

        var next = TestVaults.New(folder.Path);
        // Not "off": the app would load the account again and write it in clear text.
        Assert.Equal(VaultState.Locked, next.State);
        TestVaults.Fails(VaultError.Damaged, () => next.Unlock(TestVaults.Password));
        TestVaults.Fails(VaultError.AlreadyOn, () => next.Create(TestVaults.Password));
        // "Forgot the Password" removes the sealed files, then the vault: the lock is off.
        File.Delete(folder.File("settings.sealed"));
        next.Erase();
        Assert.Equal(VaultState.Off, next.State);
        Assert.Equal(VaultState.Off, TestVaults.New(folder.Path).State);
    }

    [Fact]
    public void ARemovedVaultFolderDoesNotTurnTheLockOffWhileTheSignStays()
    {
        using var folder = new TempFolder();
        bool[] sign = [false];
        var marker = TestVaults.Marker(sign);
        var vault = TestVaults.New(folder.Path, marker: marker);
        Assert.Equal(VaultState.Off, vault.State);
        vault.Create(TestVaults.Password);
        Assert.True(sign[0]);
        // All the files of the app lock go, also the sealed ones.
        File.Delete(folder.File("vault.json"));

        var next = TestVaults.New(folder.Path, marker: marker);
        Assert.Equal(VaultState.Locked, next.State);
        TestVaults.Fails(VaultError.Damaged, () => next.Unlock(TestVaults.Password));
        next.Erase();
        Assert.False(sign[0]);
        Assert.Equal(VaultState.Off, TestVaults.New(folder.Path, marker: marker).State);
    }

    [Fact]
    public void AnUnlockSetsTheSignOfALockThatHadNone()
    {
        using var folder = new TempFolder();
        TestVaults.Open(folder.Path);
        bool[] sign = [false];
        var next = TestVaults.New(folder.Path, marker: TestVaults.Marker(sign));
        TestVaults.Fails(VaultError.WrongPassword, () => next.Unlock("not the password"));
        Assert.False(sign[0]);
        next.Unlock(TestVaults.Password);
        Assert.True(sign[0]);
        // A turn-off with the password removes it.
        next.TurnOff(TestVaults.Password);
        Assert.False(sign[0]);
    }

    [Fact]
    public void ASignThatCannotBeRemovedKeepsTheKeyFile()
    {
        using var folder = new TempFolder();
        bool[] sign = [false];
        var refusing = new VaultMarker(() => sign[0], on =>
        {
            if (!on) throw new InvalidOperationException("The Credential Manager refused.");
            sign[0] = true;
        });
        var vault = TestVaults.New(folder.Path, marker: refusing);
        vault.Create(TestVaults.Password);
        Assert.True(sign[0]);
        Assert.Throws<InvalidOperationException>(() => vault.Erase());
        Assert.Throws<InvalidOperationException>(() => vault.TurnOff(TestVaults.Password));
        Assert.Throws<InvalidOperationException>(() => vault.RemoveMarker());
        Assert.True(File.Exists(folder.File("vault.json")));
        // Not "damaged": the next start asks for the password, and the password opens it.
        var next = TestVaults.New(folder.Path, marker: refusing);
        Assert.Equal(VaultState.Locked, next.State);
        next.Unlock(TestVaults.Password);
        Assert.Equal(VaultState.Unlocked, next.State);
    }

    [Fact]
    public void ASignThatCannotBeSetDoesNotStopTheLock()
    {
        using var folder = new TempFolder();
        var refusing = new VaultMarker(() => false, _ => throw new InvalidOperationException("The Credential Manager refused."));
        var vault = TestVaults.New(folder.Path, marker: refusing);
        vault.Create(TestVaults.Password);
        Assert.Equal(VaultState.Unlocked, vault.State);
        var next = TestVaults.New(folder.Path, marker: refusing);
        next.Unlock(TestVaults.Password);
        Assert.Equal(VaultState.Unlocked, next.State);
    }

    [Fact]
    public void TheKeyLeavesTheVaultWhenItLocks()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        byte[] sealedData = vault.Seal([1, 2, 3], "name");
        vault.LockNow();
        Assert.Equal(VaultState.Locked, vault.State);
        TestVaults.Fails(VaultError.Locked, () => vault.Open(sealedData, "name"));
        TestVaults.Fails(VaultError.Locked, () => vault.Seal([1], "name"));
        vault.Unlock(TestVaults.Password);
        Assert.Equal([1, 2, 3], vault.Open(sealedData, "name"));
    }

    [Fact]
    public void SealedDataOpensOnlyUnchangedAndWithItsName()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        byte[] data = Encoding.UTF8.GetBytes("https://mega.nz/file/abc#the-key");
        byte[] sealedData = vault.Seal(data, "open-links");
        Assert.False(TestVaults.Has(sealedData, Encoding.UTF8.GetBytes("mega.nz")));
        Assert.Equal(data, vault.Open(sealedData, "open-links"));
        TestVaults.Fails(VaultError.Damaged, () => vault.Open(sealedData, "settings"));
        TestVaults.Fails(VaultError.Damaged, () => vault.Open(sealedData[..^1], "open-links"));
        TestVaults.Fails(VaultError.Damaged, () => vault.Open(Array.Empty<byte>(), "open-links"));
        foreach (int index in new[] { 0, 5, sealedData.Length / 2, sealedData.Length - 1 })
        {
            byte[] changed = (byte[])sealedData.Clone();
            changed[index] ^= 0x80;
            TestVaults.Fails(VaultError.Damaged, () => vault.Open(changed, "open-links"));
        }
        // The same data sealed again is other bytes, and another vault cannot open it.
        Assert.NotEqual(sealedData, vault.Seal(data, "open-links"));
        using var other = new TempFolder();
        var otherVault = TestVaults.Open(other.Path);
        TestVaults.Fails(VaultError.Damaged, () => otherVault.Open(sealedData, "open-links"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1019)]
    [InlineData(1020)]
    [InlineData(1021)]
    [InlineData(5000)]
    public void SealedDataHidesItsExactSize(int count)
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        byte[] data = [.. Enumerable.Range(0, count).Select(i => (byte)i)];
        byte[] sealedData = vault.Seal(data, "x");
        // The mark (4), the nonce (12) and the tag (16) around blocks of 1024 bytes.
        Assert.Equal((count + 4 + 1023) / 1024 * 1024, sealedData.Length - 32);
        Assert.Equal(data, vault.Open(sealedData, "x"));
    }

    [Fact]
    public void TurnOffNeedsThePasswordAndRemovesTheVaultFile()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        TestVaults.Fails(VaultError.WrongPassword, () => vault.TurnOff("not the password"));
        Assert.Equal(VaultState.Unlocked, vault.State);
        vault.TurnOff(TestVaults.Password);
        Assert.Equal(VaultState.Off, vault.State);
        Assert.False(File.Exists(folder.File("vault.json")));
        TestVaults.Fails(VaultError.NotOn, () => vault.Verify(TestVaults.Password));
    }
}

public sealed class SealedStorageTests
{
    [Fact]
    public void WithTheLockOnAClearFileIsNeverReadAndNeverWritten()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.New(folder.Path);
        var file = new SealedFile(folder.File("open-links.json"), "open-links", vault);
        // No app lock: a clear file.
        file.Write(Encoding.UTF8.GetBytes("clear links"));
        Assert.Equal(Encoding.UTF8.GetBytes("clear links"), file.Read());
        Assert.False(File.Exists(file.Sealed));

        vault.Create(TestVaults.Password);
        // The clear file of before is not used.
        Assert.Null(file.Read());
        file.Write(Encoding.UTF8.GetBytes("sealed links"));
        Assert.False(File.Exists(file.Plain));
        Assert.True(File.Exists(file.Sealed));
        Assert.False(TestVaults.Contains(file.Sealed, "sealed links"));
        Assert.Equal(Encoding.UTF8.GetBytes("sealed links"), file.Read());
        // A clear file that somebody puts there is not read.
        File.WriteAllText(file.Plain, "planted");
        Assert.Equal(Encoding.UTF8.GetBytes("sealed links"), file.Read());

        vault.LockNow();
        TestVaults.Fails(VaultError.Locked, () => file.Read());
        TestVaults.Fails(VaultError.Locked, () => file.Write(Encoding.UTF8.GetBytes("x")));
        Assert.Equal("planted", File.ReadAllText(file.Plain));
    }

    [Fact]
    public void SecretsAreSealedAndALockedVaultNeverFallsBackToTheCredentialManager()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        var secrets = new Secrets(vault, folder.Path);
        Assert.Null(secrets.Load("session", "app.megaglass.session"));
        secrets.Save("the-session-token", "session", "app.megaglass.session");
        secrets.Save("an-api-key", "provider", "app.megaglass.bypass");
        Assert.Equal("the-session-token", secrets.Load("session", "app.megaglass.session"));
        Assert.Equal("an-api-key", secrets.Load("provider", "app.megaglass.bypass"));
        Assert.True(File.Exists(secrets.Storage.Sealed));
        Assert.False(TestVaults.Contains(secrets.Storage.Sealed, "the-session-token"));
        Assert.False(TestVaults.Contains(secrets.Storage.Sealed, "app.megaglass"));
        secrets.Delete("provider", "app.megaglass.bypass");
        Assert.Null(secrets.Load("provider", "app.megaglass.bypass"));

        vault.LockNow();
        TestVaults.Fails(VaultError.Locked, () => secrets.Load("session", "app.megaglass.session"));
        TestVaults.Fails(VaultError.Locked, () => secrets.Save("x", "session", "app.megaglass.session"));
        TestVaults.Fails(VaultError.Locked, () => secrets.Delete("session", "app.megaglass.session"));

        var next = TestVaults.New(folder.Path);
        next.Unlock(TestVaults.Password);
        Assert.Equal("the-session-token", new Secrets(next, folder.Path).Load("session", "app.megaglass.session"));
    }

    [Fact]
    public void LeftoverSecretsAreAdoptedAndASealedValueStays()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        var secrets = new Secrets(vault, folder.Path);
        // A change of the lock that stopped in the middle left these in the Credential Manager.
        secrets.Adopt(new Dictionary<string, string>
        {
            ["app.megaglass.session/session"] = "left-token",
            ["app.megaglass.bypass/provider"] = "left-key",
        });
        Assert.Equal("left-token", secrets.Load("session", "app.megaglass.session"));
        Assert.Equal("left-key", secrets.Load("provider", "app.megaglass.bypass"));
        // The sealed file is the one that counts: an old clear copy does not replace its value.
        secrets.Save("new-token", "session", "app.megaglass.session");
        secrets.Adopt(new Dictionary<string, string> { ["app.megaglass.session/session"] = "left-token" });
        Assert.Equal("new-token", secrets.Load("session", "app.megaglass.session"));
        Assert.False(TestVaults.Contains(secrets.Storage.Sealed, "left-key"));

        // A file that cannot be read stops the adoption: the caller keeps the clear copies.
        byte[] bytes = File.ReadAllBytes(secrets.Storage.Sealed);
        bytes[^1] ^= 1;
        File.WriteAllBytes(secrets.Storage.Sealed, bytes);
        TestVaults.Fails(VaultError.Damaged, () => secrets.Adopt(new Dictionary<string, string> { ["a/b"] = "c" }));
        vault.LockNow();
        TestVaults.Fails(VaultError.Locked, () => secrets.Adopt(new Dictionary<string, string> { ["a/b"] = "c" }));
    }

    [Fact]
    public void AChangedSecretsFileIsAnErrorNotAnEmptyStore()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        var secrets = new Secrets(vault, folder.Path);
        secrets.Save("the-session-token", "session", "app.megaglass.session");
        byte[] bytes = File.ReadAllBytes(secrets.Storage.Sealed);
        bytes[^1] ^= 1;
        File.WriteAllBytes(secrets.Storage.Sealed, bytes);
        TestVaults.Fails(VaultError.Damaged, () => secrets.Load("session", "app.megaglass.session"));
        // A save must not replace a file that it cannot read.
        TestVaults.Fails(VaultError.Damaged, () => secrets.Save("x", "other", "app.megaglass.bypass"));
        Assert.Equal(bytes, File.ReadAllBytes(secrets.Storage.Sealed));
    }
}

public sealed class LockedSettingsTests
{
    [Fact]
    public void WithTheLockOnTheSettingsAreSealedAndOnlyStartFieldsStayInClearText()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        string clear = folder.File("settings.json");
        var sealedFile = new SealedFile(folder.File("settings"), "settings", vault);
        var view = new FolderView(BrowserViewMode.Grid, SortKey.Size, false);
        const string downloads = @"C:\Users\somebody\Private Downloads";

        var settings = new AppSettings(clear, sealedFile: sealedFile)
        {
            DownloadFolder = downloads,
            ClipboardWatch = true,
            WorkerThreads = 3,
            ShowTrayIcon = false,
        };
        settings.SetFolderView(view, new Location.Folder(77));
        Assert.Null(settings.SealedError);

        var start = JsonNode.Parse(File.ReadAllText(clear))!.AsObject();
        Assert.Null(start["DownloadFolder"]);
        Assert.Null(start["FolderViews"]);
        Assert.Null(start["ProtectorHosts"]);
        Assert.False((bool)start["ClipboardWatch"]!);
        Assert.Equal(3, (int)start["WorkerThreads"]!);
        Assert.False((bool)start["ShowTrayIcon"]!);
        Assert.True(File.Exists(sealedFile.Sealed));
        Assert.False(TestVaults.Contains(sealedFile.Sealed, "Private Downloads"));

        // The next start: locked first. The start fields show; the others have their defaults.
        vault.LockNow();
        var locked = new AppSettings(clear, sealedFile: sealedFile);
        Assert.Equal(3, locked.WorkerThreads);
        Assert.False(locked.ShowTrayIcon);
        Assert.False(locked.ClipboardWatch);
        Assert.NotEqual(downloads, locked.DownloadFolder);
        // A change while locked is not kept, and does not go to settings.json.
        byte[] before = File.ReadAllBytes(sealedFile.Sealed);
        locked.ClipboardWatch = true;
        locked.AskWhereToDownload = true;
        var afterChange = JsonNode.Parse(File.ReadAllText(clear))!.AsObject();
        Assert.False((bool)afterChange["ClipboardWatch"]!);
        Assert.False((bool)afterChange["AskWhereToDownload"]!);
        Assert.Equal(before, File.ReadAllBytes(sealedFile.Sealed));
        TestVaults.Fails(VaultError.Locked, () => sealedFile.Read());

        vault.Unlock(TestVaults.Password);
        var unlocked = new AppSettings(clear, sealedFile: sealedFile);
        Assert.Equal(downloads, unlocked.DownloadFolder);
        Assert.True(unlocked.ClipboardWatch);
        Assert.False(unlocked.AskWhereToDownload);
        Assert.Equal(3, unlocked.WorkerThreads);
        Assert.Equal(view, unlocked.GetFolderView(new Location.Folder(77)));
    }

    [Fact]
    public void AChangedSettingsFileIsAnErrorAndStaysAsItIs()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        string clear = folder.File("settings.json");
        var sealedFile = new SealedFile(folder.File("settings"), "settings", vault);
        new AppSettings(clear, sealedFile: sealedFile) { ViewMode = BrowserViewMode.Grid };
        Assert.Equal(BrowserViewMode.Grid, new AppSettings(clear, sealedFile: sealedFile).ViewMode);

        File.WriteAllText(sealedFile.Sealed, "not sealed");
        var damaged = new AppSettings(clear, sealedFile: sealedFile);
        Assert.Equal(VaultError.Damaged, Assert.IsType<VaultException>(damaged.SealedError).Kind);
        // No link goes to a third-party service, and the file is not replaced.
        Assert.False(damaged.BypassAutoOpen);
        damaged.ViewMode = BrowserViewMode.List;
        Assert.Equal("not sealed", File.ReadAllText(sealedFile.Sealed));
    }

    [Fact]
    public void AChangedSettingsFileIsRemovedAtTheUnlockAndTheSettingsSaveAgain()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.Open(folder.Path);
        string clear = folder.File("settings.json");
        var sealedFile = new SealedFile(folder.File("settings"), "settings", vault);
        new AppSettings(clear, sealedFile: sealedFile) { ViewMode = BrowserViewMode.Grid };
        // A file that opens stays.
        Assert.False(AppSettings.RemoveChangedSealedFile(sealedFile));
        Assert.True(File.Exists(sealedFile.Sealed));

        File.WriteAllText(sealedFile.Sealed, "not sealed");
        Assert.True(AppSettings.RemoveChangedSealedFile(sealedFile));
        Assert.False(File.Exists(sealedFile.Sealed));
        var fresh = new AppSettings(clear, sealedFile: sealedFile);
        Assert.Null(fresh.SealedError);
        Assert.Equal(BrowserViewMode.List, fresh.ViewMode);
        fresh.ViewMode = BrowserViewMode.Grid;
        Assert.Equal(BrowserViewMode.Grid, new AppSettings(clear, sealedFile: sealedFile).ViewMode);

        // While the app is locked there is no key: the file is not judged, and stays.
        File.WriteAllText(sealedFile.Sealed, "not sealed");
        vault.LockNow();
        Assert.False(AppSettings.RemoveChangedSealedFile(sealedFile));
        Assert.Equal("not sealed", File.ReadAllText(sealedFile.Sealed));
    }

    [Fact]
    public void TheSettingsMoveIntoTheLockAndBack()
    {
        using var folder = new TempFolder();
        var vault = TestVaults.New(folder.Path);
        string clear = folder.File("settings.json");
        var sealedFile = new SealedFile(folder.File("settings"), "settings", vault);
        var settings = new AppSettings(clear) { DownloadFolder = @"D:\Private", AutoLockMinutes = 15 };

        vault.Create(TestVaults.Password);
        settings.WriteSealed(sealedFile);
        // Until all the sealed copies exist, the clear file stays as it was.
        Assert.Contains("Private", File.ReadAllText(clear));
        settings.UseSealed(sealedFile);
        Assert.DoesNotContain("Private", File.ReadAllText(clear));
        var reopened = new AppSettings(clear, sealedFile: sealedFile);
        Assert.Equal(@"D:\Private", reopened.DownloadFolder);
        Assert.Equal(15, reopened.AutoLockMinutes);
        Assert.True(reopened.LockOnSleep);

        reopened.UseClear();
        vault.Erase();
        sealedFile.Remove();
        Assert.Equal(@"D:\Private", new AppSettings(clear).DownloadFolder);
        Assert.Equal(15, new AppSettings(clear).AutoLockMinutes);
    }
}

public sealed class AppLockTests
{
    [Fact]
    public async Task WrongPasswordsAreCountedAndSlowTheNextCheck()
    {
        using var folder = new TempFolder();
        TestVaults.Open(folder.Path);
        string clear = folder.File("settings.json");
        var appLock = new AppLock(TestVaults.New(folder.Path), new AppSettings(clear));
        Assert.Equal(VaultState.Locked, appLock.Vault.State);
        for (int i = 0; i < 4; i++)
        {
            var failure = await Assert.ThrowsAsync<VaultException>(() => appLock.Unlock("not the password"));
            Assert.Equal(VaultError.WrongPassword, failure.Kind);
        }
        Assert.Equal(VaultState.Locked, appLock.Vault.State);
        Assert.Equal(TimeSpan.Zero, appLock.Delay);
        await Assert.ThrowsAsync<VaultException>(() => appLock.Unlock("not the password"));
        Assert.Equal(TimeSpan.FromSeconds(1), appLock.Delay);

        // The count stays for the next start of the app.
        Assert.Equal(TimeSpan.FromSeconds(1), new AppLock(TestVaults.New(folder.Path), new AppSettings(clear)).Delay);
        Assert.Equal(TimeSpan.FromSeconds(2), AppLock.RetryDelay(6));
        Assert.Equal(TimeSpan.FromSeconds(60), AppLock.RetryDelay(40));
        var last = new AppLock(TestVaults.New(folder.Path), new AppSettings(clear) { UnlockFailures = 4 });
        await last.Unlock(TestVaults.Password);
        Assert.Equal(VaultState.Unlocked, last.Vault.State);
        Assert.Equal(TimeSpan.Zero, last.Delay);
        Assert.Equal(0, new AppSettings(clear).UnlockFailures);
    }
}

public sealed class DatabaseSweepTests
{
    private static readonly byte[] ClearStart = Encoding.ASCII.GetBytes("SQLite format 3\0");

    [Fact]
    public void TheSweepRemovesDatabasesOfTheOtherKind()
    {
        using var folder = new TempFolder();
        string nested = Directory.CreateDirectory(folder.File(Path.Combine("links", "one"))).FullName;
        string clear = folder.File("megaclient_statecache.db");
        string encrypted = Path.Combine(nested, "encrypted.db");
        string index = Path.Combine(nested, "metadata");
        string other = folder.File("megaclient_syncconfig_x.0");
        string emptyWithLog = folder.File("empty.db");
        string noContent = folder.File("new.db");

        void WriteClear(string file) => File.WriteAllBytes(file, TestVaults.Join(ClearStart, RandomNumberGenerator.GetBytes(100)));
        WriteClear(clear);
        File.WriteAllText(clear + "-wal", "x");
        File.WriteAllText(clear + "-shm", "x");
        File.WriteAllBytes(encrypted, RandomNumberGenerator.GetBytes(4096));
        File.WriteAllBytes(index, RandomNumberGenerator.GetBytes(4096));
        File.WriteAllText(other, "not a database");
        File.WriteAllBytes(noContent, Array.Empty<byte>());
        // A new clear database with all its content still in the write-ahead log.
        File.WriteAllBytes(emptyWithLog, Array.Empty<byte>());
        File.WriteAllBytes(emptyWithLog + "-wal", TestVaults.Join(new byte[56], ClearStart, new byte[100]));

        // With the app lock on: the clear databases go, with their other files.
        Assert.Equal(2, DatabaseSweep.Run([folder.Path], encrypted: true));
        Assert.False(File.Exists(clear));
        Assert.False(File.Exists(clear + "-wal"));
        Assert.False(File.Exists(clear + "-shm"));
        Assert.False(File.Exists(emptyWithLog));
        Assert.False(File.Exists(emptyWithLog + "-wal"));
        Assert.True(File.Exists(encrypted));
        Assert.True(File.Exists(index));
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(noContent));

        // With the app lock off: the encrypted databases go; a clear one stays.
        WriteClear(clear);
        Assert.Equal(2, DatabaseSweep.Run([folder.Path], encrypted: false));
        Assert.False(File.Exists(encrypted));
        Assert.False(File.Exists(index));
        Assert.True(File.Exists(clear));
        Assert.True(File.Exists(other));
        Assert.Equal(0, DatabaseSweep.Run([folder.Path], encrypted: false));
    }
}

public sealed class SealedThumbnailTests
{
    private static List<string> Files(string cache)
        => [.. Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != "generation")];

    [Fact]
    public async Task WithTheLockOnTheDiskCacheHasOnlySealedImages()
    {
        using var root = new TempFolder();
        var vault = TestVaults.Open(root.Path);
        byte[] image = await Images.Png();
        var writer = new AttributeWriter(image);
        string cache = root.File("cache");
        var store = new ThumbnailStore(null, cache, (_, _, path, cancel) => writer.Write(path, cancel), vault);
        string? file = await store.Thumbnail(42);
        Assert.NotNull(file);
        string only = Assert.Single(Files(cache));
        Assert.Equal(".sealed", Path.GetExtension(only));
        Assert.Equal(only, store.CachedThumbnail(42));
        // No image in clear text: not the PNG signature, not the PNG data.
        byte[] sealedData = File.ReadAllBytes(only);
        Assert.False(TestVaults.Has(sealedData, image[..8]));
        Assert.False(TestVaults.Has(sealedData, image[^12..]));
        // The views open it in memory.
        using (var stream = await store.OpenImage(file))
        {
            Assert.Equal((ulong)image.Length, stream.Size);
        }

        // A new store reads the sealed file, with no download.
        var restored = new ThumbnailStore(null, cache, (_, _, path, cancel) => writer.Write(path, cancel), vault);
        Assert.NotNull(await restored.Thumbnail(42));
        Assert.Equal(1, writer.Count);

        // A sealed image does not open as the image of another file.
        File.Copy(only, Path.Combine(Path.GetDirectoryName(only)!, "t2b.sealed"));
        Assert.NotNull(await restored.Thumbnail(0x2b));
        Assert.Equal(2, writer.Count);

        // Locked: nothing shows, and no file of the engine stays in clear text.
        vault.LockNow();
        Assert.Null(await restored.Thumbnail(99));
        Assert.All(Files(cache), f => Assert.Equal(".sealed", Path.GetExtension(f)));
    }

    [Fact]
    public async Task ImagesOfTheOtherKindAreRemovedWhenTheStoreStarts()
    {
        using var root = new TempFolder();
        var off = TestVaults.New(root.File("no-vault"));
        var writer = new AttributeWriter(await Images.Png());
        string cache = root.File("cache");
        var store = new ThumbnailStore(null, cache, (_, _, path, cancel) => writer.Write(path, cancel), off);
        Assert.NotNull(await store.Thumbnail(42));
        Assert.NotEmpty(Files(cache));
        Assert.All(Files(cache), f => Assert.Equal(".img", Path.GetExtension(f)));

        // The app lock is on at the next start, and still locked: the clear images go.
        var vault = TestVaults.Open(root.Path);
        vault.LockNow();
        _ = new ThumbnailStore(null, cache, (_, _, path, cancel) => writer.Write(path, cancel), vault);
        Assert.Empty(Files(cache));
    }
}

/// These tests set the database access of the process: they run alone, after the others.
[CollectionDefinition("Database access", DisableParallelization = true)]
public sealed class DatabaseAccessCollection;

[Collection("Database access")]
[Trait("Category", "Engine")]
public sealed class DatabaseAccessTests
{
    private static readonly byte[] ClearMark = Encoding.ASCII.GetBytes("SQLite format 3");

    [Fact]
    public void Argon2idGivesTheSameKeyAsOpenSSL()
    {
        // openssl kdf -keylen 32 -kdfopt pass:"correct horse battery staple"
        //   -kdfopt hexsalt:000102030405060708090a0b0c0d0e0f -kdfopt iter:2 -kdfopt memcost:8192
        //   -kdfopt lanes:1 ARGON2ID (OpenSSL 4.1.0)
        byte[] key = new byte[32];
        byte[] salt = [.. Enumerable.Range(0, 16).Select(i => (byte)i)];
        Assert.True(Vault.NativeArgon2id(Encoding.UTF8.GetBytes(TestVaults.Password), salt, new VaultCost(2, 8192 * 1024), key));
        Assert.Equal("a891dd91a3d123add6ea78ceedcc94a7f1dc1e4ca480e57e6f240a113662ea2f", Convert.ToHexString(key).ToLowerInvariant());
    }

    [Fact]
    public void Argon2idRefusesParametersOutOfRange()
    {
        byte[] key = new byte[32];
        byte[] text = Encoding.UTF8.GetBytes(TestVaults.Password);
        byte[] salt = new byte[16];
        Assert.False(Vault.NativeArgon2id(text, new byte[8], new VaultCost(2, 8192 * 1024), key));
        Assert.False(Vault.NativeArgon2id(text, salt, new VaultCost(0, 8192 * 1024), key));
        Assert.False(Vault.NativeArgon2id(text, salt, new VaultCost(2, 16), key));
    }

    [Fact]
    public void TheDatabaseAccessFollowsTheVault()
    {
        using var folder = new TempFolder();
        try
        {
            // 0 plain, 1 refused, 2 keyed.
            var vault = TestVaults.New(folder.Path, controlsDatabases: true);
            Assert.True(vault.ApplyDatabaseAccess());
            Assert.Equal(0, Native.mg_vault_database_access());
            vault.Create(TestVaults.Password);
            Assert.Equal(2, Native.mg_vault_database_access());
            vault.LockNow();
            Assert.Equal(1, Native.mg_vault_database_access());

            // The next start: refused until the password is correct.
            var next = TestVaults.New(folder.Path, controlsDatabases: true);
            Assert.True(next.ApplyDatabaseAccess());
            Assert.Equal(1, Native.mg_vault_database_access());
            TestVaults.Fails(VaultError.WrongPassword, () => next.Unlock("not the password"));
            Assert.Equal(1, Native.mg_vault_database_access());
            next.Unlock(TestVaults.Password);
            Assert.Equal(2, Native.mg_vault_database_access());
            next.Erase();
            Assert.Equal(0, Native.mg_vault_database_access());

            // Only the vault of the app sets the access.
            TestVaults.Open(folder.File("other"));
            Assert.Equal(0, Native.mg_vault_database_access());
        }
        finally
        {
            Vault.Shared.ApplyDatabaseAccess();
        }
    }

    /// The tests run in a profile of their own: they must never read or change the sign of the
    /// real profile in the Credential Manager.
    [Fact]
    public void ATestProfileHasItsOwnItemsInTheCredentialManager()
    {
        Assert.True(AppPaths.IsTestProfile);
        Assert.Equal(16, AppPaths.ProfileTag.Length);
        // The name that Windows shows has the profile in it: the app has "service/account" only.
        string service = "app.megaglass.test-" + Guid.NewGuid().ToString("N");
        CredentialStore.Save("value", "item", service);
        try
        {
            Assert.Equal("value", CredentialStore.Load("item", service));
            string list = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmdkey", "/list")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            })!.StandardOutput.ReadToEnd();
            Assert.Contains($"{service}/item@{AppPaths.ProfileTag}", list);
        }
        finally
        {
            CredentialStore.Delete("item", service);
        }
        Assert.Null(CredentialStore.Load("item", service));
    }

    /// The databases that the engine made ("*.db", and "metadata" of its streaming cache), each
    /// with its bytes on disk: the file and its write-ahead log.
    private static List<(string File, byte[] Bytes)> EngineDatabases(string folder)
        => [.. FilesBelow(folder)
            .Where(f => f.EndsWith(".db", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(f) == "metadata")
            .Select(f => (File: f, Bytes: TestVaults.Join(ReadShared(f), ReadShared(f + "-wal"))))
            .Where(d => d.Bytes.Length > 0)];

    /// The files below a folder. The running engine keeps some folders open with no sharing (the
    /// streaming cache): those are skipped, not an error.
    private static List<string> FilesBelow(string folder)
    {
        var files = new List<string>();
        var pending = new Stack<string>([folder]);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            try
            {
                files.AddRange(Directory.GetFiles(current));
                foreach (var child in Directory.GetDirectories(current)) pending.Push(child);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return files;
    }

    /// The engine keeps its databases open: read them as SQLite lets other readers do.
    private static byte[] ReadShared(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
        catch (IOException)
        {
            return Array.Empty<byte>();
        }
    }

    /// The engine opens databases as soon as it is made (its preferences, and the index of its
    /// streaming cache). So the app makes no engine before you unlock it, and this test checks the
    /// real engine, not only SQLite.
    [Fact]
    public async Task TheDatabasesThatARealEngineMakesAreEncryptedWithTheLockOn()
    {
        using var folder = new TempFolder();
        try
        {
            var vault = TestVaults.New(folder.File("vault"), controlsDatabases: true);
            vault.Create(TestVaults.Password);
            string keyed = AppPaths.Ensure(folder.File("keyed"));
            var engine = new MegaEngine(MegaEngine.EngineKind.Account, "test-" + Guid.NewGuid().ToString("N"), keyed, 1, folder.File("thumbnails-1"));
            try
            {
                Assert.True(await Eventually.True(() => EngineDatabases(keyed).Any(d => d.File.EndsWith(".db", StringComparison.OrdinalIgnoreCase)), 10_000));
                foreach (var (file, bytes) in EngineDatabases(keyed))
                {
                    Assert.False(TestVaults.Has(bytes, ClearMark), $"{Path.GetFileName(file)} is clear text");
                    Assert.False(TestVaults.Has(bytes, Encoding.ASCII.GetBytes("CREATE TABLE")), $"{Path.GetFileName(file)} is clear text");
                }
                // The sweep keeps them with the app lock on.
                Assert.Equal(0, DatabaseSweep.Run([keyed], encrypted: true));
            }
            finally
            {
                await engine.Destroy();
            }
            // Stopped, the engine releases all its folders: each database is checked, also the index
            // of the streaming cache.
            var stopped = EngineDatabases(keyed);
            Assert.Contains(stopped, d => Path.GetFileName(d.File) == "metadata");
            foreach (var (file, bytes) in stopped)
            {
                Assert.False(TestVaults.Has(bytes, ClearMark), $"{Path.GetFileName(file)} is clear text");
                Assert.False(TestVaults.Has(bytes, Encoding.ASCII.GetBytes("CREATE TABLE")), $"{Path.GetFileName(file)} is clear text");
            }

            // Without the app lock, the same engine makes clear databases: the check above is real.
            vault.Erase();
            string plain = AppPaths.Ensure(folder.File("plain"));
            var other = new MegaEngine(MegaEngine.EngineKind.Account, "test-" + Guid.NewGuid().ToString("N"), plain, 1, folder.File("thumbnails-2"));
            int count;
            try
            {
                Assert.True(await Eventually.True(() => EngineDatabases(plain).Any(d => d.File.EndsWith(".db", StringComparison.OrdinalIgnoreCase)), 10_000));
                var clear = EngineDatabases(plain);
                Assert.All(clear, d => Assert.True(TestVaults.Has(d.Bytes, ClearMark)));
                count = clear.Count;
            }
            finally
            {
                await other.Destroy();
            }
            // When the app lock comes on, the sweep removes each of them.
            Assert.Equal(count, DatabaseSweep.Run([plain], encrypted: true));
            Assert.Empty(EngineDatabases(plain));
        }
        finally
        {
            Vault.Shared.ApplyDatabaseAccess();
        }
    }
}
