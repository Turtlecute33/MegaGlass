// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.CompilerServices;
using MegaGlass.Engine;
using MegaGlass.Features.Session;
using Xunit;

namespace MegaGlass.Tests;

// The test data folder (MEGAGLASS_TEST_DATA) is set once for the assembly: TestData in LinkTests.cs.

/// A folder-link engine (no account) in a temporary folder. It needs MegaGlass.Native.dll.
file sealed class EngineFixture : IAsyncDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "megaglass-tests-" + Guid.NewGuid().ToString("N"));
    public MegaEngine Engine { get; }

    public EngineFixture()
    {
        Directory.CreateDirectory(Path.Combine(Root, "engine"));
        Engine = new MegaEngine(MegaEngine.EngineKind.FolderLink, Guid.NewGuid().ToString("N"), Path.Combine(Root, "engine"),
                                workerThreads: 1, thumbnailDirectory: Path.Combine(Root, "thumbnails"));
    }

    public async ValueTask DisposeAsync()
    {
        await Engine.Destroy();
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

file static class Wait
{
    /// True as soon as `condition` holds, false after 3 seconds.
    public static async Task<bool> Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(5);
        }
        return condition();
    }
}

public class CallbackGateTests
{
    private static RequestAwaiter Awaiter() => new([], null, null);

    [Fact]
    public async Task CompletionBeforeWaitingAndDuplicates()
    {
        var awaiter = Awaiter();
        awaiter.Finish(new RequestResult { Number = 7 });
        awaiter.Finish(new RequestResult { Number = 8 });
        awaiter.Fail(new MegaFailure(MegaError.Failed, "Late failure"));
        Assert.Equal(7, (await awaiter.Task).Number);
    }

    [Fact]
    public async Task CancellationBeforeWaiting()
    {
        var awaiter = Awaiter();
        awaiter.Fail(new OperationCanceledException());
        awaiter.Finish(new RequestResult { Number = 8 });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => awaiter.Task);
    }

    [Fact]
    public async Task LogoutDeadlineCancelsUnfinishedWork()
    {
        CancellationToken work = default;
        await Assert.ThrowsAsync<RequestTimeout>(() => RequestTimeout.Run(TimeSpan.FromMilliseconds(5), async token =>
        {
            work = token;
            await Task.Delay(TimeSpan.FromSeconds(60), token);
            return 0;
        }));
        Assert.True(work.IsCancellationRequested);
    }

    [Fact]
    public async Task DeadlinePreservesSuccessfulResult()
        => Assert.Equal(42, await RequestTimeout.Run(TimeSpan.FromSeconds(10), _ => Task.FromResult(42)));

    [Fact]
    public async Task DeadlinePreservesFailure()
    {
        var failure = await Assert.ThrowsAsync<MegaFailure>(() => RequestTimeout.Run<int>(TimeSpan.FromSeconds(10),
            _ => Task.FromException<int>(new MegaFailure(MegaError.Again, "Fixture busy"))));
        Assert.Equal(MegaError.Again, failure.Code);
    }

    [Fact]
    public async Task SimultaneousFinishAndCancel()
    {
        for (int round = 0; round < 100; round++)
        {
            var awaiter = Awaiter();
            using var start = new ManualResetEventSlim();
            var callers = Enumerable.Range(0, 20).Select(index => Task.Run(() =>
            {
                start.Wait();
                if (index % 2 == 0) awaiter.Fail(new OperationCanceledException());
                else awaiter.Finish(new RequestResult { Number = index });
            })).ToArray();
            start.Set();
            await Task.WhenAll(callers);
            try
            {
                long value = (await awaiter.Task).Number;
                Assert.True(value is > 0 and < 20 && value % 2 == 1);
            }
            catch (OperationCanceledException)
            {
                // The cancellation came first: also a single, final outcome.
            }
        }
    }
}

file sealed class MockAuthentication : ISessionAuthentication
{
    public string? Email { get; set; } = "tester@example.invalid";
    public int LoginCount, RestoreCount, LogoutCount, LocalLogoutCount;
    public MegaFailure? LoginFailure, RestoreFailure, FetchFailure, LogoutFailure;
    public TaskCompletionSource? LoginGate, FetchGate;
    public Action<long, long>? Progress;

    public Task Restore(string token)
    {
        Interlocked.Increment(ref RestoreCount);
        return RestoreFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    public async Task Login(string email, string password, string? code)
    {
        Interlocked.Increment(ref LoginCount);
        if (LoginGate is { } gate) await gate.Task;
        if (LoginFailure is { } failure) throw failure;
    }

    public async Task FetchNodes(Action<long, long> progress)
    {
        Progress = progress;
        progress(20, 100);
        if (FetchGate is { } gate) await gate.Task;
        if (FetchFailure is { } failure) throw failure;
    }

    public Task Logout()
    {
        Interlocked.Increment(ref LogoutCount);
        return LogoutFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    public Task LocalLogout()
    {
        Interlocked.Increment(ref LocalLogoutCount);
        return Task.CompletedTask;
    }

    public string? DumpSession() => "isolated-fixture-token";
}

file sealed class MemoryCredentials : ISessionCredentials
{
    public string? Token;
    public int Saves, Deletes;
    public Exception? Failure;

    public string? Read() => Token;

    public void Save(string token)
    {
        if (Failure is { } failure) throw failure;
        Saves++;
        Token = token;
    }

    public void Delete()
    {
        if (Failure is { } failure) throw failure;
        Deletes++;
        Token = null;
    }
}

/// The login lifecycle with fake authentication and credentials, on a real engine with no
/// account (the session resets its events and thumbnails).
[Trait("Category", "Engine")]
public class AuthenticationTests
{
    private const string TesterEmail = "tester@example.invalid";

    [Fact]
    public async Task LoginLogoutAndLateProgress()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication();
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
        for (int i = 0; i < 3; i++)
        {
            await session.SignIn(" " + TesterEmail + " ", "fixture", null);
            Assert.True(session.IsSignedIn);
            Assert.NotNull(credentials.Token);
            auth.Progress?.Invoke(99, 100);
            await Task.Yield();
            Assert.True(session.IsSignedIn); // A queued progress event cannot replace Ready.
            await session.SignOut();
            auth.Progress?.Invoke(100, 100);
            await Task.Yield();
            Assert.Equal(SessionPhase.SignedOut, session.Phase);
            Assert.Null(session.Email);
            Assert.Null(credentials.Token);
        }
        Assert.Equal(3, auth.LoginCount);
        Assert.Equal(3, auth.LogoutCount);
    }

    [Theory]
    [InlineData(MegaError.NoEnt)]
    [InlineData(MegaError.MfaRequired)]
    [InlineData(MegaError.Again)]
    public async Task RejectedLogin(int code)
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication { LoginFailure = new MegaFailure(code, "Fixture failure") };
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        var failure = await Assert.ThrowsAsync<MegaFailure>(() => session.SignIn(TesterEmail, "fixture", null));
        Assert.Equal(code == MegaError.MfaRequired, failure.NeedsTwoFactorCode);
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
        Assert.Equal(0, credentials.Saves);
    }

    [Theory]
    [InlineData(MegaError.Sid)]
    [InlineData(MegaError.NoEnt)]
    [InlineData(MegaError.Blocked)]
    [InlineData(MegaError.Again)]
    public async Task RestoreFailureKeepsOnlyARetryableSession(int code)
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication { RestoreFailure = new MegaFailure(code, "Fixture restore failure") };
        var credentials = new MemoryCredentials { Token = "fixture" };
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
        Assert.Equal(code == MegaError.Again, credentials.Token is not null);
        Assert.NotNull(session.StartupMessage);
    }

    [Fact]
    public async Task SuccessfulRestoreOnlyRunsOnce()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication();
        var credentials = new MemoryCredentials { Token = "fixture" };
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        await session.Start();
        Assert.True(session.IsSignedIn);
        Assert.Equal(1, auth.RestoreCount);
        await session.SignOut();
    }

    [Fact]
    public async Task DuplicateLoginIsRejected()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication { LoginGate = new TaskCompletionSource() };
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        var login = session.SignIn(TesterEmail, "fixture", null);
        Assert.True(await Wait.Until(() => auth.LoginCount == 1));
        await Assert.ThrowsAsync<MegaFailure>(() => session.SignIn(TesterEmail, "fixture", null));
        auth.LoginGate.SetResult();
        await login;
        Assert.Equal(1, auth.LoginCount);
        await session.SignOut();
    }

    /// The login screen goes away while the account loads; the login goes on and finishes.
    [Fact]
    public async Task AbandonedLoginStillFinishes()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication { LoginGate = new TaskCompletionSource() };
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        var login = session.SignIn(TesterEmail, "fixture", null);
        Assert.True(await Wait.Until(() => auth.LoginCount == 1));
        auth.LoginGate.SetResult();
        Assert.True(await Wait.Until(() => session.IsSignedIn));
        await login;
        Assert.Equal(1, credentials.Saves);
        await session.SignOut();
    }

    [Fact]
    public async Task FetchFailureResetsTheEngineForRetry()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication { FetchFailure = new MegaFailure(MegaError.Again, "Offline") };
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        await Assert.ThrowsAsync<MegaFailure>(() => session.SignIn(TesterEmail, "fixture", "123456"));
        Assert.Equal(1, auth.LocalLogoutCount);
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
        auth.FetchFailure = null;
        await session.SignIn(TesterEmail, "fixture", null);
        Assert.True(session.IsSignedIn);
        await session.SignOut();
    }

    [Fact]
    public async Task OfflineLogoutFallsBackLocally()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication { LogoutFailure = new MegaFailure(MegaError.Again, "Offline") };
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        await session.SignIn(TesterEmail, "fixture", null);
        await session.SignOut();
        Assert.Equal(1, auth.LocalLogoutCount);
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
        Assert.Null(credentials.Token);
    }

    /// Preview windows watch the generation to close when the account changes.
    [Fact]
    public async Task SessionGenerationNotifiesObservers()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication();
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        bool changed = false;
        session.PropertyChanged += (_, e) => changed |= e.PropertyName == nameof(Session.Generation);
        await session.SignIn(TesterEmail, "fixture", null);
        Assert.True(changed);
        await session.SignOut();
    }

    [Fact]
    public async Task InvalidSessionEventReturnsToLogin()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication();
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth);
        int ended = 0;
        session.OnSessionEnded = () => ended++;
        await session.Start();
        await session.SignIn(TesterEmail, "fixture", null);
        fixture.Engine.OnSessionExpired?.Invoke(null);
        Assert.True(await Wait.Until(() => session.Phase == SessionPhase.SignedOut));
        Assert.Null(credentials.Token);
        Assert.Equal("Your session has expired. Log in again.", session.StartupMessage);
        // The login screen with the reason opens, also with no window.
        Assert.Equal(1, ended);
        // MEGA already ended the session: the logout happens on this PC only.
        Assert.Equal(0, auth.LogoutCount);
        Assert.Equal(1, auth.LocalLogoutCount);
    }

    [Fact]
    public async Task BlockedAccountShowsTheReasonAndDeletesLocalCache()
    {
        await using var fixture = new EngineFixture();
        string cache = Path.Combine(fixture.Root, "account-cache");
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "statecache.db"), "fixture");
        var auth = new MockAuthentication();
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth, localCache: cache);
        await session.Start();
        await session.SignIn(TesterEmail, "fixture", null);
        fixture.Engine.OnSessionExpired?.Invoke("Fixture block reason");
        Assert.True(await Wait.Until(() => session.Phase == SessionPhase.SignedOut));
        Assert.Equal("Fixture block reason", session.StartupMessage);
        Assert.Null(credentials.Token);
        Assert.Empty(Directory.EnumerateFileSystemEntries(cache));
    }

    [Fact]
    public async Task FailedAccountLoadIsShownAndNotRemembered()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication { FetchFailure = new MegaFailure(MegaError.Again, "Fixture offline") };
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        await Assert.ThrowsAsync<MegaFailure>(() => session.SignIn(TesterEmail, "fixture", null));
        // The login screen that started the login is gone: the reason stays on the session.
        Assert.Equal("Fixture offline", session.StartupMessage);
        // A login that did not load the account does not restore at the next launch.
        Assert.Equal(0, credentials.Saves);
        Assert.Null(credentials.Token);
    }

    [Fact]
    public async Task CancelDuringRestoreKeepsSavedSession()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication { FetchGate = new TaskCompletionSource() };
        var credentials = new MemoryCredentials { Token = "fixture" };
        var session = new Session(fixture.Engine, credentials, auth);
        var start = session.Start();
        Assert.True(await Wait.Until(() => session.Phase == SessionPhase.LoadingAccount));
        await session.CancelLoading();
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
        Assert.True(auth.LocalLogoutCount >= 1);
        // The late answer of the stopped load changes nothing.
        auth.FetchGate.SetResult();
        await start;
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
        Assert.Equal("fixture", credentials.Token);
        Assert.Equal(0, credentials.Deletes);
        Assert.Null(session.StartupMessage);
    }

    [Fact]
    public async Task CancelDuringSignInAllowsNewLogin()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication { FetchGate = new TaskCompletionSource() };
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        var login = session.SignIn(TesterEmail, "fixture", null);
        Assert.True(await Wait.Until(() => session.Phase == SessionPhase.LoadingAccount));
        await session.CancelLoading();
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
        auth.FetchGate.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
        Assert.Equal(0, credentials.Saves);
        auth.FetchGate = null;
        await session.SignIn(TesterEmail, "fixture", null);
        Assert.True(session.IsSignedIn);
        Assert.Equal(1, credentials.Saves);
        await session.SignOut();
    }

    [Fact]
    public async Task CancelWhileLoginWaitsShowsNoError()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication { LoginGate = new TaskCompletionSource() };
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth);
        await session.Start();
        var login = session.SignIn(TesterEmail, "fixture", null);
        Assert.True(await Wait.Until(() => session.Phase == SessionPhase.SigningIn));
        await session.CancelLoading();
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
        Assert.True(auth.LocalLogoutCount >= 1);
        // The local logout ends the waiting login request with an error.
        auth.LoginFailure = new MegaFailure(MegaError.Again, "Stopped");
        auth.LoginGate.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
        Assert.Null(session.StartupMessage);
        Assert.Equal(0, credentials.Saves);
        auth.LoginGate = null;
        auth.LoginFailure = null;
        await session.SignIn(TesterEmail, "fixture", null);
        Assert.True(session.IsSignedIn);
        await session.SignOut();
    }

    [Fact]
    public async Task OfflineLogoutDeletesLocalCacheAndExplains()
    {
        await using var fixture = new EngineFixture();
        string cache = Path.Combine(fixture.Root, "account-cache");
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "statecache.db"), "fixture");
        var auth = new MockAuthentication { LogoutFailure = new MegaFailure(MegaError.Again, "Offline") };
        var credentials = new MemoryCredentials();
        var session = new Session(fixture.Engine, credentials, auth, localCache: cache);
        await session.Start();
        await session.SignIn(TesterEmail, "fixture", null);
        await session.SignOut();
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
        Assert.Empty(Directory.EnumerateFileSystemEntries(cache));
        Assert.Contains("server", session.StartupMessage);
    }

    [Fact]
    public async Task CredentialFailureIsReportedWithoutDiscardingLogin()
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication();
        var credentials = new MemoryCredentials { Failure = new MegaFailure(MegaError.Internal, "Fixture Credential Manager failure") };
        var session = new Session(fixture.Engine, credentials, auth);
        int reports = 0;
        session.OnError = _ => reports++;
        await session.Start();
        await session.SignIn(TesterEmail, "fixture", null);
        Assert.True(session.IsSignedIn);
        Assert.Equal(1, reports);
    }

    [Theory]
    [InlineData("tester", "fixture")]
    [InlineData("tester@example.invalid", "")]
    public async Task IncompleteCredentialsAreRejectedBeforeTheEngine(string email, string password)
    {
        await using var fixture = new EngineFixture();
        var auth = new MockAuthentication();
        var session = new Session(fixture.Engine, new MemoryCredentials(), auth);
        await session.Start();
        await Assert.ThrowsAsync<MegaFailure>(() => session.SignIn(email, password, null));
        Assert.Equal(0, auth.LoginCount);
        Assert.Equal(SessionPhase.SignedOut, session.Phase);
    }
}
