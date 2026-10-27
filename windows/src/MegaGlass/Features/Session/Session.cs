// SPDX-License-Identifier: GPL-3.0-only
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Settings;

namespace MegaGlass.Features.Session;

public sealed record AccountSummary(string Plan, bool IsPaid, long StorageUsed, long StorageMax, long TransferUsed,
                                    long TransferMax, long CloudUsed, long RubbishUsed, long BackupsUsed, long IncomingUsed,
                                    long VersionsUsed, DateTimeOffset? Renews)
{
    public double StorageFraction => StorageMax > 0 ? Math.Min(1, (double)StorageUsed / StorageMax) : 0;
    public double TransferFraction => TransferMax > 0 ? Math.Min(1, (double)TransferUsed / TransferMax) : 0;

    public static string PlanName(int proLevel) => proLevel switch
    {
        0 => "Free",
        1 => "Pro I",
        2 => "Pro II",
        3 => "Pro III",
        4 => "Pro Lite",
        11 => "Starter",
        12 => "Basic",
        13 => "Essential",
        100 => "Business",
        101 => "Pro Flexi",
        _ => "MEGA",
    };
}

/// The authentication boundary is injectable so lifecycle races can be tested offline.
public interface ISessionAuthentication
{
    string? Email { get; }
    Task Restore(string token);
    Task Login(string email, string password, string? code);
    Task FetchNodes(Action<long, long> progress);
    Task Logout();
    Task LocalLogout();
    string? DumpSession();
}

internal sealed class SdkSessionAuthentication(MegaEngine engine) : ISessionAuthentication
{
    public string? Email => engine.MyEmailNow;
    public Task Restore(string token) => engine.FastLogin(token);
    public Task Login(string email, string password, string? code) => engine.Login(email, password, code);
    public Task FetchNodes(Action<long, long> progress) => engine.FetchNodes(progress);
    public Task Logout() => RequestTimeout.Run(TimeSpan.FromSeconds(10), _ => engine.Logout());
    public Task LocalLogout() => RequestTimeout.Run(TimeSpan.FromSeconds(10), _ => engine.LocalLogout());
    public string? DumpSession() => engine.DumpSessionNow();
}

public interface ISessionCredentials
{
    string? Read();
    void Save(string token);
    void Delete();
}

/// The session token in the Windows Credential Manager.
public sealed class CredentialSessionCredentials(AppSettings settings, Func<string?>? load = null,
                                                 Action<string>? save = null, Action? remove = null) : ISessionCredentials
{
    private readonly Func<string?> loadToken = load ?? (() => CredentialStore.Load("session"));
    private readonly Action<string> saveToken = save ?? (token => CredentialStore.Save(token, "session"));
    private readonly Action removeToken = remove ?? (() => CredentialStore.Delete("session"));

    public string? Read() => settings.SessionRestoreDisabled ? null : loadToken();

    public void Save(string token)
    {
        // If updating credentials is denied, an older account token must not be silently
        // restored on the next launch. Only successful persistence re-enables it.
        settings.SessionRestoreDisabled = true;
        saveToken(token);
        settings.SessionRestoreDisabled = false;
    }

    public void Delete()
    {
        // A denied delete must not turn a local logout into an auto-login on relaunch. This is
        // a nonsensitive flag; tokens stay only in the Credential Manager.
        settings.SessionRestoreDisabled = true;
        removeToken();
    }
}

public enum SessionPhase { Starting, SignedOut, SigningIn, LoadingAccount, Ready }

/// Login state of the account engine.
public sealed partial class Session : ObservableObject
{
    [ObservableProperty] public partial SessionPhase Phase { get; private set; } = SessionPhase.Starting;
    /// Progress of the account load, 0 to 1; null when not known.
    [ObservableProperty] public partial double? LoadProgress { get; private set; }
    /// Browse links and download without an account.
    [ObservableProperty] public partial bool IsGuest { get; set; }
    [ObservableProperty] public partial string? Email { get; private set; }
    [ObservableProperty] public partial string? DisplayName { get; private set; }
    [ObservableProperty] public partial AccountSummary? Account { get; private set; }
    [ObservableProperty] public partial bool? TwoFactorEnabled { get; private set; }
    [ObservableProperty] public partial string? StartupMessage { get; set; }
    [ObservableProperty] public partial bool IsSigningOut { get; private set; }
    [ObservableProperty] public partial Guid Generation { get; private set; } = Guid.NewGuid();

    private bool authenticating;
    private bool fetchingNodes;
    private readonly ISessionAuthentication authentication;
    private readonly ISessionCredentials credentials;
    /// The engine folder with the node cache; emptied at logout (null: tests keep it).
    private readonly string? localCache;
    private readonly bool mayDropSavedSession;

    public MegaEngine Engine { get; }
    public Action<Exception>? OnError { get; set; }
    public Action? OnSignedIn { get; set; }
    public Action? OnSignedOut { get; set; }
    /// A logout that removed the saved session (not a stopped load, which keeps it).
    public Action? OnLoggedOut { get; set; }
    /// MEGA ended the session: the login screen with the reason must show, also when the app
    /// runs with no window.
    public Action? OnSessionEnded { get; set; }

    public Session(MegaEngine engine, ISessionCredentials credentials, ISessionAuthentication? authentication = null,
                   string? localCache = null, bool mayDropSavedSession = true)
    {
        Engine = engine;
        this.authentication = authentication ?? new SdkSessionAuthentication(engine);
        this.credentials = credentials;
        this.localCache = localCache;
        // Tests never change the saved session.
        this.mayDropSavedSession = mayDropSavedSession;
        engine.OnSessionExpired = reason =>
        {
            if (IsSigningOut || authenticating || Phase is SessionPhase.SignedOut or SessionPhase.Starting) return;
            SignOutTransaction(reason ?? "Your session has expired. Log in again.").Forget();
        };
        engine.OnReloadNeeded = async () =>
        {
            if (!IsSignedIn || IsSigningOut || fetchingNodes) return;
            var generation = Generation;
            try { await FetchNodesAsync(); }
            catch (Exception error)
            {
                if (generation != Generation || IsSigningOut) return;
                Phase = SessionPhase.Ready;
                OnError?.Invoke(error);
            }
        };
    }

    public bool IsSignedIn => Phase == SessionPhase.Ready;

    partial void OnPhaseChanged(SessionPhase value) => OnPropertyChanged(nameof(IsSignedIn));

    /// Resumes the saved session. The local node cache makes this fast.
    public async Task Start()
    {
        if (Phase != SessionPhase.Starting || authenticating) return;
        authenticating = true;
        try
        {
            string? saved;
            try { saved = credentials.Read(); }
            catch (Exception error)
            {
                StartupMessage = error.Message;
                Phase = SessionPhase.SignedOut;
                return;
            }
            if (saved is null)
            {
                Phase = SessionPhase.SignedOut;
                return;
            }
            Phase = SessionPhase.LoadingAccount;
            LoadProgress = null;
            var generation = Generation;
            bool restored = false;
            try
            {
                await authentication.Restore(saved);
                restored = true;
                await FetchNodesAsync();
            }
            catch (Exception) when (generation != Generation)
            {
                // Stopped with Cancel: the saved session stays for the next launch.
                Phase = SessionPhase.SignedOut;
            }
            catch (MegaFailure failure)
            {
                if (restored) await TryLocalLogout();
                // Keep the session for network problems; drop it when the server rejects it.
                if (mayDropSavedSession && (failure.IsBadSession || failure.Code is MegaError.NoEnt or MegaError.Blocked))
                {
                    try { credentials.Delete(); } catch (Exception error) { OnError?.Invoke(error); }
                }
                StartupMessage = failure.Message;
                Phase = SessionPhase.SignedOut;
            }
            catch (Exception error)
            {
                if (restored) await TryLocalLogout();
                StartupMessage = error.Message;
                Phase = SessionPhase.SignedOut;
            }
        }
        finally
        {
            authenticating = false;
        }
    }

    /// Throws MegaFailure with NeedsTwoFactorCode when the account uses 2FA and no code was given.
    public async Task SignIn(string email, string password, string? code)
    {
        if (Phase != SessionPhase.SignedOut || authenticating || IsSigningOut)
            throw new MegaFailure(-1, "Another session operation is in progress.");
        email = email.Trim();
        if (!email.Contains('@') || password.Length == 0) throw new MegaFailure(-2, "Enter your email and password.");
        authenticating = true;
        Engine.ResetEvents();
        Generation = Guid.NewGuid();
        Phase = SessionPhase.SigningIn;
        var generation = Generation;
        bool loggedIn = false;
        try
        {
            await authentication.Login(email, password, code);
            loggedIn = true;
            await FetchNodesAsync();
        }
        catch (Exception error)
        {
            if (generation != Generation)
            {
                // Stopped with Cancel, which already logged out on this PC.
                Phase = SessionPhase.SignedOut;
                throw new OperationCanceledException();
            }
            if (loggedIn)
            {
                await TryLocalLogout();
                // The login screen that started this is gone while the account loads.
                StartupMessage = error.Message;
            }
            Phase = SessionPhase.SignedOut;
            throw;
        }
        finally
        {
            authenticating = false;
        }
        // Only a login that loaded the account is remembered for the next launch.
        if (authentication.DumpSession() is { } token)
        {
            // Failure to remember a session must be visible, but need not lose a login.
            try { credentials.Save(token); } catch (Exception error) { OnError?.Invoke(error); }
        }
    }

    public Task SignOut() => SignOutTransaction(null);

    /// `message`: MEGA already ended the session (the message says why), so the logout happens
    /// on this PC only.
    private async Task SignOutTransaction(string? message)
    {
        if (Phase is SessionPhase.SignedOut or SessionPhase.Starting || IsSigningOut || authenticating) return;
        IsSigningOut = true;
        Generation = Guid.NewGuid(); // Invalidate profile, quota and progress callbacks immediately.
        try
        {
            bool local = message is not null;
            if (!local)
            {
                try { await authentication.Logout(); } catch (Exception) { local = true; }
            }
            if (local)
            {
                // A local logout clears cached credentials even when the network is unavailable.
                try { await authentication.LocalLogout(); }
                catch (Exception error)
                {
                    OnError?.Invoke(error);
                    return;
                }
            }
            try { credentials.Delete(); } catch (Exception error) { OnError?.Invoke(error); }
            OnLoggedOut?.Invoke();
            if (local)
            {
                // The engine keeps its node cache after a local logout; remove it here.
                if (localCache is not null) await EngineQueue.Run(() => AppPaths.RemoveContents(localCache));
                StartupMessage = message ?? "MEGA could not be reached. You are logged out on this PC, but the session stays active on the server until it expires. To end it now, close it in MEGA on the web (Settings > Security > Session history).";
            }
            LeaveAccount();
            if (message is not null) OnSessionEnded?.Invoke();
        }
        finally
        {
            IsSigningOut = false;
        }
    }

    /// Stops a login or an account load that does not finish (for example with no network).
    /// The account logs out on this PC only: a saved session stays for the next launch.
    public async Task CancelLoading()
    {
        if (Phase != SessionPhase.LoadingAccount || IsSigningOut) return;
        IsSigningOut = true;
        Generation = Guid.NewGuid(); // The waiting login, restore or reload stops at its next check.
        try
        {
            try { await authentication.LocalLogout(); }
            catch (Exception error)
            {
                OnError?.Invoke(error);
                return;
            }
            StartupMessage = null;
            LeaveAccount();
        }
        finally
        {
            IsSigningOut = false;
        }
    }

    private async Task TryLocalLogout()
    {
        try { await authentication.LocalLogout(); } catch (Exception) { }
    }

    private void LeaveAccount()
    {
        Engine.ResetEvents();
        Engine.Thumbnails.Clear();
        Email = null;
        DisplayName = null;
        Account = null;
        TwoFactorEnabled = null;
        IsGuest = false;
        Phase = SessionPhase.SignedOut;
        OnSignedOut?.Invoke();
    }

    private async Task FetchNodesAsync()
    {
        if (IsSigningOut || Phase == SessionPhase.SignedOut) throw new OperationCanceledException();
        if (fetchingNodes) throw new MegaFailure(MegaError.Again, "The account is still loading. Try again in a moment.");
        fetchingNodes = true;
        try
        {
            var generation = Generation;
            Phase = SessionPhase.LoadingAccount;
            LoadProgress = null;
            await authentication.FetchNodes((done, total) =>
            {
                if (total <= 0) return;
                double fraction = Math.Clamp((double)done / total, 0, 1);
                MainThread.Post(() =>
                {
                    if (Generation == generation && fetchingNodes && !IsSigningOut) LoadProgress = fraction;
                });
            });
            if (generation != Generation || IsSigningOut) throw new OperationCanceledException();
            Email = await EngineQueue.Run(() => authentication.Email);
            IsGuest = false;
            Phase = SessionPhase.Ready;
            OnSignedIn?.Invoke();
            RefreshAccount().Forget();
            LoadProfile().Forget();
        }
        finally
        {
            fetchingNodes = false;
        }
    }

    public async Task RefreshAccount()
    {
        if (!IsSignedIn || IsSigningOut) return;
        var generation = Generation;
        RequestResult request;
        try { request = await Engine.AccountDetails(); } catch (Exception) { return; }
        if (request.Payload is not MgAccountDetails details) return;
        if (generation != Generation || !IsSignedIn || IsSigningOut) return;
        Account = new AccountSummary(
            AccountSummary.PlanName(details.ProLevel),
            details.ProLevel != 0,
            details.StorageUsed,
            details.StorageMax,
            details.TransferUsed,
            details.TransferMax,
            details.CloudUsed,
            details.RubbishUsed,
            details.BackupsUsed,
            Math.Max(0, details.StorageUsed - details.CloudUsed - details.RubbishUsed - details.BackupsUsed - details.VersionsUsed),
            details.VersionsUsed,
            details.ProExpiration > 0 ? DateTimeOffset.FromUnixTimeSeconds(details.ProExpiration).ToLocalTime() : null);
    }

    private async Task LoadProfile()
    {
        if (!IsSignedIn || IsSigningOut) return;
        var generation = Generation;
        string? first = null, last = null;
        try { first = (await Engine.UserAttribute(1)).Text; } catch (Exception) { }
        try { last = (await Engine.UserAttribute(2)).Text; } catch (Exception) { }
        string name = string.Join(" ", new[] { first, last }.Where(s => !string.IsNullOrEmpty(s)));
        if (generation != Generation || !IsSignedIn || IsSigningOut) return;
        DisplayName = name.Length == 0 ? null : name;
        await RefreshTwoFactor();
    }

    // MARK: Two-factor authentication

    public async Task RefreshTwoFactor()
    {
        if (Email is not { } email || !IsSignedIn || IsSigningOut) return;
        var generation = Generation;
        bool? enabled = null;
        try { enabled = (await Engine.MultiFactorCheck(email)).Flag; } catch (Exception) { }
        if (generation != Generation || !IsSignedIn || IsSigningOut) return;
        TwoFactorEnabled = enabled;
    }

    /// The shared secret for the authenticator app.
    public async Task<string> TwoFactorSecret() => (await Engine.MultiFactorGetCode()).Text ?? "";

    public async Task EnableTwoFactor(string code)
    {
        await Engine.MultiFactorEnable(code);
        await RefreshTwoFactor();
    }

    public async Task DisableTwoFactor(string code)
    {
        await Engine.MultiFactorDisable(code);
        await RefreshTwoFactor();
    }

    public async Task ChangePassword(string current, string next, string? code)
        => await Engine.ChangePassword(current, next, code);
}
