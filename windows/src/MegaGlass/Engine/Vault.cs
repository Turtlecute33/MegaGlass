// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MegaGlass.Engine;

public enum VaultState { Off, Locked, Unlocked }

public enum VaultError { WrongPassword, Locked, Damaged, WeakPassword, KeyDerivationFailed, AlreadyOn, NotOn, Busy }

/// Why the app lock refused an action.
public sealed class VaultException(VaultError kind) : Exception(Describe(kind))
{
    public VaultError Kind { get; } = kind;

    private static string Describe(VaultError kind) => kind switch
    {
        VaultError.WrongPassword => "The password is not correct.",
        VaultError.Locked => "MegaGlass is locked. Unlock it with your app password.",
        VaultError.Damaged => "The app lock is on, but its key file on this PC is missing, damaged or not readable. Quit MegaGlass and start it again. "
                              + "If this message stays, the data cannot be opened: use “Forgot the Password” to erase the local data of MegaGlass, "
                              + "then log in again. If you did not change these files, another person or app did.",
        VaultError.WeakPassword => $"Use a password of {Vault.MinimumPasswordLength} characters or more.",
        VaultError.KeyDerivationFailed => "There is not sufficient free memory to check the password. Close some apps and try again.",
        VaultError.AlreadyOn => "The app lock is on already.",
        VaultError.Busy => "Another change of the app lock runs. Wait until it ends, then try again.",
        _ => "The app lock is not on.",
    };
}

/// The cost of the password check (Argon2id). A larger cost makes each guess slower for an attacker.
public readonly record struct VaultCost(ulong Operations, ulong MemoryBytes)
{
    /// 256 MiB of memory and 4 passes for each guess.
    public static readonly VaultCost Standard = new(4, 256UL * 1024 * 1024);

    /// The header of a vault can be changed by an attacker: a cost outside these limits is refused.
    public bool IsInLimits => Operations >= 1 && Operations <= 64
                              && MemoryBytes >= 8UL * 1024 * 1024 && MemoryBytes <= 4096UL * 1024 * 1024;
}

/// Password to key: writes 32 bytes to `key`; false when it fails. The app uses Argon2id of the
/// native library; tests use a fast stand-in.
public delegate bool KeyDerivation(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, VaultCost cost, Span<byte> key);

/// A sign outside the app folder that the app lock is on (the app uses the Credential Manager).
/// A person who removes the files of the app lock cannot remove it with them: the app then stays
/// locked and tells you, and does not start with no lock. `Set` throws when the Credential Manager
/// refuses: a sign that stays without the key file locks the app as damaged.
public sealed record VaultMarker(Func<bool> IsSet, Action<bool> Set)
{
    public const string Service = "app.megaglass.lock";

    /// A test profile (MEGAGLASS_TEST_DATA) has its own item: the Credential Manager gives each
    /// profile its own names (CredentialStore), so the sign of the real profile does not lock a
    /// test profile, and a test profile does not remove it.
    public const string Account = "on";

    public static readonly VaultMarker CredentialManager = new(
        () =>
        {
            try { return CredentialStore.Load(Account, Service) is not null; }
            catch (CredentialStore.Failure) { return false; }
        },
        on =>
        {
            if (on) CredentialStore.Save("1", Account, Service);
            else CredentialStore.Delete(Account, Service);
        });
}

/// vault.json. The properties are in the order of their names: the file has sorted keys, as the
/// macOS app writes it.
internal sealed class VaultHeader
{
    public string? Kdf { get; set; }
    public ulong MemoryBytes { get; set; }
    public ulong Operations { get; set; }
    public byte[]? Salt { get; set; }
    public int Version { get; set; }
    public byte[]? WrappedKey { get; set; }

    [JsonIgnore]
    public VaultCost Cost => new(Operations, MemoryBytes);

    /// The parameters are part of the authentication: a changed header does not open.
    [JsonIgnore]
    public byte[] Authenticated
    {
        get
        {
            byte[] text = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
                                                               $"MegaGlass vault {Version} {Kdf} {Operations} {MemoryBytes} "));
            byte[] salt = Salt ?? Array.Empty<byte>();
            byte[] result = new byte[text.Length + salt.Length];
            text.CopyTo(result, 0);
            salt.CopyTo(result, text.Length);
            return result;
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(VaultHeader))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class VaultJson : JsonSerializerContext;

/// The app lock: one random master key, wrapped with a key from your password.
///
/// - Password to key: Argon2id, with a random salt.
/// - The master key is wrapped with AES-256-GCM. A wrong password fails the authentication tag.
/// - Each use has its own key from the master key (HKDF-SHA256): the databases, and one for each
///   sealed file name.
/// - The password and the keys are never written to disk. A change of password wraps the same
///   master key again, so the data stays as it is.
public sealed class Vault
{
    public const int MinimumPasswordLength = 8;
    private const string KdfName = "argon2id13";
    private const int AccessPlain = 0, AccessRefused = 1, AccessKeyed = 2;
    /// The size of sealed data is a multiple of this: it hides the exact size of the content.
    private const int Block = 1024;
    private const int NonceSize = 12, TagSize = 16, KeySize = 32;

    private static ReadOnlySpan<byte> Magic => "MGS1"u8;

    private static readonly Lazy<Vault> shared = new(() => new Vault(AppPaths.Support, controlsDatabases: true,
                                                                     marker: VaultMarker.CredentialManager));

    /// The vault of the app. It controls the key of the engine databases. (Tests keep
    /// AppPaths.Support in their own folder.)
    public static Vault Shared => shared.Value;

    private readonly string headerFile;
    private readonly VaultCost cost;
    private readonly bool controlsDatabases;
    private readonly KeyDerivation derive;
    private readonly VaultMarker? marker;
    private readonly Lock gate = new();
    /// Held for each change of state together with the database access that goes with it.
    private readonly Lock transition = new();
    private VaultHeader? header;
    /// The header file exists but cannot be used: the data stays locked.
    private bool isDamaged;
    /// Pinned, so the GC makes no copy of it; kept out of the page file (LockedMemory); set to
    /// zero when the vault locks.
    private byte[]? master;

    /// `controlsDatabases`: only the vault of the app sets the database access of the process.
    /// It does not set it here: the app sets it before its first engine (ApplyDatabaseAccess).
    public Vault(string directory, VaultCost? cost = null, bool controlsDatabases = false, KeyDerivation? derive = null,
                 VaultMarker? marker = null)
    {
        headerFile = Path.Combine(directory, "vault.json");
        this.cost = cost ?? VaultCost.Standard;
        this.controlsDatabases = controlsDatabases;
        this.derive = derive ?? new KeyDerivation(NativeArgon2id);
        this.marker = marker;
        if (!File.Exists(headerFile))
        {
            // The key file is gone, but the lock was on: somebody removed the file. The app must
            // not start with no lock, load the account again and write it in clear text.
            if (HasSealedFiles(directory) || marker?.IsSet() == true) isDamaged = true;
            return;
        }
        try
        {
            // The real file has a few hundred bytes. A file of any size in its place must not
            // be read into memory at each start.
            if (new FileInfo(headerFile).Length > MaximumHeaderSize)
            {
                isDamaged = true;
                return;
            }
            var read = JsonSerializer.Deserialize(File.ReadAllBytes(headerFile).AsSpan(), VaultJson.Default.VaultHeader);
            if (read is not null && IsValid(read)) header = read;
            else isDamaged = true;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            // A file that cannot be read must not put the data back to clear text.
            isDamaged = true;
        }
    }

    private static bool HasSealedFiles(string directory)
    {
        try { return Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.sealed").Any(); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public VaultState State
    {
        get
        {
            lock (gate)
            {
                if (master is not null) return VaultState.Unlocked;
                return header is not null || isDamaged ? VaultState.Locked : VaultState.Off;
            }
        }
    }

    // MARK: Password

    /// Turns the app lock on, and leaves it unlocked. Slow by design: not on the UI thread.
    public void Create(string password)
    {
        lock (transition)
        {
            if (State != VaultState.Off) throw new VaultException(VaultError.AlreadyOn);
            byte[] key = GC.AllocateArray<byte>(KeySize, pinned: true);
            RandomNumberGenerator.Fill(key);
            VaultHeader created;
            try
            {
                created = Wrap(key, password);
                Write(created);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(key);
                throw;
            }
            lock (gate)
            {
                header = created;
                Replace(key);
            }
            if (!ApplyAccess())
            {
                // The engines did not take the key: there is no app lock. Nothing is sealed yet.
                RemoveHeader();
                throw new VaultException(VaultError.KeyDerivationFailed);
            }
            SetMarker();
        }
    }

    /// Slow by design (Argon2id): not on the UI thread.
    public void Unlock(string password)
    {
        lock (transition)
        {
            byte[] key = Unwrap(password);
            lock (gate) Replace(key);
            // Unlocked only when the engines have the database key, too.
            if (!ApplyAccess())
            {
                lock (gate) Replace(null);
                ApplyAccess();
                throw new VaultException(VaultError.KeyDerivationFailed);
            }
            // Also for a lock that was turned on before the app had this sign.
            if (marker is not null && !marker.IsSet()) SetMarker();
        }
    }

    /// The sign is an extra check: when it cannot be set, the lock still works.
    private void SetMarker()
    {
        try { marker?.Set(true); }
        catch (Exception) { }
    }

    public void Verify(string password) => CryptographicOperations.ZeroMemory(Unwrap(password));

    /// Wraps the same master key with the new password: the data stays as it is. A person who
    /// has an old copy of the key file and the old password can still get the master key. To get
    /// a new master key, turn the app lock off and on.
    public void ChangePassword(string current, string next)
    {
        lock (transition)
        {
            byte[] key = Unwrap(current);
            try
            {
                var changed = Wrap(key, next);
                Write(changed);
                lock (gate) header = changed;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    /// Removes the key from memory. The engines cannot open a database after this.
    public void LockNow()
    {
        lock (transition)
        {
            lock (gate) Replace(null);
            ApplyAccess();
        }
    }

    /// Turns the app lock off. Sealed files cannot be opened after this: move their data first.
    public void TurnOff(string password)
    {
        Verify(password);
        Erase();
    }

    /// Removes the sign that the lock is on. Do it before the sealed files go: when the
    /// Credential Manager refuses, the lock must stay on with all its files.
    public void RemoveMarker()
    {
        lock (transition) marker?.Set(false);
    }

    /// Removes the vault without the password. All sealed data is lost. The sign goes first:
    /// when it cannot go, this throws, and the key file and the lock stay.
    public void Erase()
    {
        lock (transition)
        {
            marker?.Set(false);
            RemoveHeader();
        }
    }

    /// Call it under the transition lock.
    private void RemoveHeader()
    {
        try { File.Delete(headerFile); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        lock (gate)
        {
            header = null;
            isDamaged = false;
            Replace(null);
        }
        ApplyAccess();
    }

    // MARK: Sealed data

    /// Encrypts `data` for the place `name`. The result opens only with the same name.
    public byte[] Seal(ReadOnlySpan<byte> data, string name)
    {
        byte[] key = FileKey(name);
        // The length (4 bytes, little-endian), the data, and zeros up to a multiple of the block.
        byte[] padded = new byte[(data.Length + 4 + Block - 1) / Block * Block];
        try
        {
            BinaryPrimitives.WriteUInt32LittleEndian(padded, (uint)data.Length);
            data.CopyTo(padded.AsSpan(4));
            byte[] result = new byte[Magic.Length + NonceSize + padded.Length + TagSize];
            Magic.CopyTo(result);
            var nonce = result.AsSpan(Magic.Length, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, padded, result.AsSpan(Magic.Length + NonceSize, padded.Length),
                        result.AsSpan(result.Length - TagSize), AssociatedData(name));
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(padded);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public byte[] Open(ReadOnlySpan<byte> sealedData, string name)
    {
        byte[] key = FileKey(name);
        try
        {
            int length = sealedData.Length - Magic.Length - NonceSize - TagSize;
            if (length < 4 || !sealedData.StartsWith(Magic)) throw new VaultException(VaultError.Damaged);
            byte[] padded = new byte[length];
            try
            {
                using (var aes = new AesGcm(key, TagSize))
                {
                    aes.Decrypt(sealedData.Slice(Magic.Length, NonceSize), sealedData.Slice(Magic.Length + NonceSize, length),
                                sealedData[^TagSize..], padded, AssociatedData(name));
                }
                uint count = BinaryPrimitives.ReadUInt32LittleEndian(padded);
                if (count > (uint)(length - 4)) throw new VaultException(VaultError.Damaged);
                return padded.AsSpan(4, (int)count).ToArray();
            }
            catch (CryptographicException)
            {
                throw new VaultException(VaultError.Damaged);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(padded);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] AssociatedData(string name)
    {
        byte[] data = new byte[Magic.Length + Encoding.UTF8.GetByteCount(name)];
        Magic.CopyTo(data);
        Encoding.UTF8.GetBytes(name, data.AsSpan(Magic.Length));
        return data;
    }

    // MARK: Keys

    /// Under the lock: LockNow cannot set the master key to zero while a key comes from it.
    private byte[] FileKey(string name)
    {
        lock (gate)
        {
            if (master is null) throw new VaultException(VaultError.Locked);
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, master, KeySize, salt: null, info: Encoding.UTF8.GetBytes("MegaGlass file " + name));
        }
    }

    /// Tells the native library what applies to the engine databases: clear without the app lock,
    /// none while locked, the database key when unlocked. Before the first engine of the process
    /// (the native default refuses all databases), and after each change of the vault.
    public bool ApplyDatabaseAccess()
    {
        lock (transition) return ApplyAccess();
    }

    /// False when the native library did not take the key; it refuses all databases then.
    private bool ApplyAccess()
    {
        if (!controlsDatabases) return true;
        lock (gate)
        {
            if (master is null) return SetDatabaseAccess(header is not null || isDamaged ? AccessRefused : AccessPlain, null);
            byte[] key = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, KeySize, salt: null, info: "MegaGlass databases"u8.ToArray());
            try { return SetDatabaseAccess(AccessKeyed, key); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
    }

    private static unsafe bool SetDatabaseAccess(int access, byte[]? key)
    {
        fixed (byte* bytes = key)
        {
            return Native.mg_vault_set_database_access(access, bytes, key?.Length ?? 0) == 1;
        }
    }

    /// Argon2id v1.3 of libsodium (crypto_pwhash).
    internal static unsafe bool NativeArgon2id(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, VaultCost cost, Span<byte> key)
    {
        if (salt.Length != 16) return false;
        byte empty = 0;
        fixed (byte* output = key)
        fixed (byte* text = password)
        fixed (byte* bytes = salt)
        {
            // An empty password still needs a valid address.
            return Native.mg_vault_argon2id(output, key.Length, text == null ? &empty : text, password.Length, bytes,
                                            cost.Operations, cost.MemoryBytes) == 1;
        }
    }

    private const long MaximumHeaderSize = 64 * 1024;

    /// A wrapped key of another length is a damaged file, not a wrong password.
    private static bool IsValid(VaultHeader value)
        => value.Version == 1 && value.Kdf == KdfName && value.Salt is { Length: 16 }
           && value.WrappedKey is { Length: NonceSize + KeySize + TagSize } && value.Cost.IsInLimits;

    /// Sets the master key; the old one goes to zero. Call it under the lock.
    private void Replace(byte[]? key)
    {
        if (master is not null)
        {
            CryptographicOperations.ZeroMemory(master);
            LockedMemory.Release(master);
        }
        master = key;
        if (key is not null) LockedMemory.Keep(key);
    }

    private VaultHeader Wrap(byte[] key, string password)
    {
        if (new StringInfo(password).LengthInTextElements < MinimumPasswordLength) throw new VaultException(VaultError.WeakPassword);
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        var wrapped = new VaultHeader
        {
            Version = 1,
            Kdf = KdfName,
            Operations = cost.Operations,
            MemoryBytes = cost.MemoryBytes,
            Salt = salt,
        };
        byte[] kek = Derive(password, salt, cost);
        try
        {
            // nonce || ciphertext || tag, as the "combined" form of CryptoKit.
            byte[] box = new byte[NonceSize + key.Length + TagSize];
            RandomNumberGenerator.Fill(box.AsSpan(0, NonceSize));
            using var aes = new AesGcm(kek, TagSize);
            aes.Encrypt(box.AsSpan(0, NonceSize), key, box.AsSpan(NonceSize, key.Length), box.AsSpan(NonceSize + key.Length), wrapped.Authenticated);
            wrapped.WrappedKey = box;
            return wrapped;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    private byte[] Unwrap(string password)
    {
        VaultHeader? current;
        bool damaged;
        lock (gate)
        {
            current = header;
            damaged = isDamaged;
        }
        if (current is null) throw new VaultException(damaged ? VaultError.Damaged : VaultError.NotOn);
        byte[] box = current.WrappedKey!;
        if (box.Length < NonceSize + TagSize) throw new VaultException(VaultError.WrongPassword);
        byte[] kek = Derive(password, current.Salt!, current.Cost);
        byte[] key = GC.AllocateArray<byte>(box.Length - NonceSize - TagSize, pinned: true);
        try
        {
            using var aes = new AesGcm(kek, TagSize);
            aes.Decrypt(box.AsSpan(0, NonceSize), box.AsSpan(NonceSize, key.Length), box.AsSpan(NonceSize + key.Length), key, current.Authenticated);
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new VaultException(VaultError.WrongPassword);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
        if (key.Length != KeySize)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new VaultException(VaultError.Damaged);
        }
        return key;
    }

    /// The same text gives the same key with each keyboard and input method (Unicode NFC). The
    /// byte copy of the password is set to zero after use.
    private byte[] Derive(string password, byte[] salt, VaultCost parameters)
    {
        string normalized;
        try { normalized = password.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { normalized = password; }
        byte[] text = Encoding.UTF8.GetBytes(normalized);
        byte[] kek = GC.AllocateArray<byte>(KeySize, pinned: true);
        try
        {
            if (!derive(text, salt, parameters, kek))
            {
                CryptographicOperations.ZeroMemory(kek);
                throw new VaultException(VaultError.KeyDerivationFailed);
            }
            return kek;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(text);
        }
    }

    private void Write(VaultHeader value)
        => SealedFile.WritePrivate(headerFile, JsonSerializer.SerializeToUtf8Bytes(value, VaultJson.Default.VaultHeader));
}

/// Keeps the pages of a pinned array in physical memory: Windows does not write them to the page
/// file. (It does not keep them out of a hibernation file: the app locks before the PC sleeps.)
internal static unsafe partial class LockedMemory
{
    public static void Keep(byte[] pinned)
    {
        fixed (byte* bytes = pinned) VirtualLock(bytes, (nuint)pinned.Length);
    }

    public static void Release(byte[] pinned)
    {
        fixed (byte* bytes = pinned) VirtualUnlock(bytes, (nuint)pinned.Length);
    }

    [LibraryImport("kernel32.dll")]
    private static partial int VirtualLock(byte* address, nuint size);

    [LibraryImport("kernel32.dll")]
    private static partial int VirtualUnlock(byte* address, nuint size);
}

/// One small file of the app: in clear text without the app lock, sealed with it. With the app
/// lock on, a clear copy is never read and never written.
public sealed class SealedFile
{
    public SealedFile(string plain, string name, Vault? vault = null)
    {
        Plain = plain;
        Name = name;
        Vault = vault ?? Vault.Shared;
    }

    public string Plain { get; }
    public string Name { get; }
    public Vault Vault { get; }
    public string Sealed => Plain + ".sealed";

    /// Null when there is no file. Throws when the app is locked or the file was changed.
    public byte[]? Read()
    {
        switch (Vault.State)
        {
            case VaultState.Off:
                return File.Exists(Plain) ? File.ReadAllBytes(Plain) : null;
            case VaultState.Locked:
                throw new VaultException(VaultError.Locked);
            default:
                return File.Exists(Sealed) ? Vault.Open(File.ReadAllBytes(Sealed), Name) : null;
        }
    }

    public void Write(byte[] data)
    {
        switch (Vault.State)
        {
            case VaultState.Off:
                WritePrivate(Plain, data);
                AppPaths.RemoveAll(Sealed);
                break;
            case VaultState.Locked:
                throw new VaultException(VaultError.Locked);
            default:
                WritePrivate(Sealed, Vault.Seal(data, Name));
                AppPaths.RemoveAll(Plain);
                break;
        }
    }

    public void Remove()
    {
        AppPaths.RemoveAll(Plain);
        AppPaths.RemoveAll(Sealed);
    }

    /// Atomic (a new file takes the place of the old one) and out of the search index. The
    /// folder is in the local app data of this user.
    public static void WritePrivate(string path, byte[] data)
    {
        AppPaths.Ensure(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, data);
        File.SetAttributes(temporary, FileAttributes.NotContentIndexed);
        File.Move(temporary, path, overwrite: true);
    }
}

/// The session token and the API keys. Without the app lock they are in the Credential Manager.
/// With it, they are in one sealed file, and the Credential Manager has no copy. Locked, they
/// cannot be read or changed: there is never a fall back to the Credential Manager.
public sealed class Secrets
{
    private static readonly Lazy<Secrets> shared = new(() => new Secrets(Vault.Shared, AppPaths.Support));
    private static readonly Lock gate = new();

    public static Secrets Shared => shared.Value;

    public Secrets(Vault vault, string directory)
    {
        Vault = vault;
        Storage = new SealedFile(Path.Combine(directory, "secrets"), "secrets", vault);
    }

    public Vault Vault { get; }
    /// secrets.sealed: one sealed dictionary, by "service/account".
    public SealedFile Storage { get; }

    public string? Load(string account, string service)
    {
        switch (Vault.State)
        {
            case VaultState.Off:
                return CredentialStore.Load(account, service);
            case VaultState.Locked:
                throw new VaultException(VaultError.Locked);
            default:
                lock (gate) return SealedValues().GetValueOrDefault(service + "/" + account);
        }
    }

    public void Save(string value, string account, string service)
    {
        switch (Vault.State)
        {
            case VaultState.Off:
                CredentialStore.Save(value, account, service);
                break;
            case VaultState.Locked:
                throw new VaultException(VaultError.Locked);
            default:
                Update(values => values[service + "/" + account] = value);
                break;
        }
    }

    public void Delete(string account, string service)
    {
        switch (Vault.State)
        {
            case VaultState.Off:
                CredentialStore.Delete(account, service);
                break;
            case VaultState.Locked:
                throw new VaultException(VaultError.Locked);
            default:
                Update(values => values.Remove(service + "/" + account));
                break;
        }
    }

    /// All the sealed secrets, by "service/account". A changed file is an error, not an empty store.
    public Dictionary<string, string> SealedValues()
    {
        if (Storage.Read() is not { } data) return [];
        try
        {
            return JsonSerializer.Deserialize(data.AsSpan(), VaultJson.Default.DictionaryStringString)
                   ?? throw new VaultException(VaultError.Damaged);
        }
        catch (JsonException)
        {
            throw new VaultException(VaultError.Damaged);
        }
        finally
        {
            // The clear text of all the secrets: it does not wait in memory for the collector.
            CryptographicOperations.ZeroMemory(data);
        }
    }

    /// Takes clear copies that an interrupted change of the app lock left in the Credential
    /// Manager: a value that the sealed file does not have yet is added. Throws when the sealed
    /// file cannot be read or written; the caller removes the clear copies only after this.
    public void Adopt(IReadOnlyDictionary<string, string> leftovers)
    {
        if (leftovers.Count == 0) return;
        Update(values =>
        {
            foreach (var (name, value) in leftovers) values.TryAdd(name, value);
        });
    }

    /// A save must not replace a file that it cannot read: it reads first, and throws.
    public void Update(Action<Dictionary<string, string>> change)
    {
        lock (gate)
        {
            var values = SealedValues();
            change(values);
            byte[] clear = JsonSerializer.SerializeToUtf8Bytes(values, VaultJson.Default.DictionaryStringString);
            try { Storage.Write(clear); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
    }
}

/// Engine databases must agree with the app lock: encrypted with it, clear without it. A
/// database of the other kind cannot be used, and a clear one must not stay on disk. The engine
/// loads the data again from MEGA.
public static class DatabaseSweep
{
    private static ReadOnlySpan<byte> ClearHeader => "SQLite format 3\0"u8;

    /// True for a clear-text database, false for an encrypted one, null for one with no content.
    /// A new database can have all its content in the write-ahead log: its first page is there.
    private static bool? IsClear(string file)
    {
        try
        {
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                byte[] start = new byte[ClearHeader.Length];
                int read = stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
                if (read > 0) return start.AsSpan(0, read).SequenceEqual(ClearHeader);
            }
            string log = file + "-wal";
            if (!File.Exists(log)) return null;
            using var frames = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] content = new byte[(int)Math.Min(frames.Length, 16 * 1024 * 1024)];
            int length = frames.ReadAtLeast(content, content.Length, throwOnEndOfStream: false);
            return length == 0 ? null : content.AsSpan(0, length).IndexOf(ClearHeader) >= 0;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// Returns the number of databases removed.
    public static int Run(IEnumerable<string> folders, bool encrypted)
    {
        int removed = 0;
        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            List<string> files;
            try
            {
                files = [.. Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })];
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                string name = Path.GetFileName(file);
                // "metadata" is the index of the streaming cache of the engine.
                if (!name.EndsWith(".db", StringComparison.OrdinalIgnoreCase) && name != "metadata") continue;
                if (IsClear(file) is not { } clear || clear != encrypted) continue;
                foreach (var suffix in (string[])["", "-wal", "-shm", "-journal"]) AppPaths.RemoveAll(file + suffix);
                removed++;
            }
        }
        return removed;
    }
}
