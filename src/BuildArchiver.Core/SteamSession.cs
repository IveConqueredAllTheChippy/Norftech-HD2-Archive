// SPDX-License-Identifier: GPL-3.0-or-later
using SteamKit2;
using SteamKit2.Authentication;

namespace BuildArchiver.Core;

/// <summary>
/// One signed-in Steam connection with the user's own account, kept for a whole run.
/// Signs in with a remembered token when there is one, else with password and Steam Guard.
/// </summary>
public sealed class SteamSession : IAsyncDisposable
{
    // Lets this session coexist with a running Steam client on the same account.
    const uint LoginId = 0x42415243; // "BARC"

    readonly SteamClient client;
    readonly CallbackManager manager;
    readonly SteamUser user;
    readonly CredentialStore credentials;
    readonly CancellationTokenSource pumpCts = new();
    readonly Task pump;
    readonly Action<string> log;

    TaskCompletionSource<bool>? connected;
    TaskCompletionSource<SteamUser.LoggedOnCallback>? loggedOn;
    string? username;
    string? sessionToken; // for reconnects, also where it cannot be remembered on disk

    public SteamApps Apps { get; }
    public SteamContent Content { get; }
    public SteamClient Client => client;
    public uint CellId { get; private set; }
    public bool IsLoggedOn { get; private set; }

    public SteamSession(CredentialStore credentials, Action<string> log)
    {
        this.credentials = credentials;
        this.log = log;
        client = new SteamClient(SteamConfiguration.Create(b => b.WithConnectionTimeout(TimeSpan.FromSeconds(30))));
        manager = new CallbackManager(client);
        user = client.GetHandler<SteamUser>()!;
        Apps = client.GetHandler<SteamApps>()!;
        Content = client.GetHandler<SteamContent>()!;
        manager.Subscribe<SteamClient.ConnectedCallback>(_ => connected?.TrySetResult(true));
        manager.Subscribe<SteamClient.DisconnectedCallback>(cb =>
        {
            IsLoggedOn = false;
            connected?.TrySetResult(false);
            loggedOn?.TrySetException(new SteamException("Steam closed the connection."));
            if (!cb.UserInitiated)
                log("Steam connection lost.");
        });
        manager.Subscribe<SteamUser.LoggedOnCallback>(cb => loggedOn?.TrySetResult(cb));
        manager.Subscribe<SteamUser.LoggedOffCallback>(cb =>
        {
            IsLoggedOn = false;
            log($"Signed out by Steam: {cb.Result}.");
        });
        pump = Task.Run(() =>
        {
            while (!pumpCts.IsCancellationRequested)
                manager.RunWaitCallbacks(TimeSpan.FromMilliseconds(500));
        });
    }

    async Task ConnectAsync(CancellationToken ct)
    {
        connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connect();
        if (!await connected.Task.WaitAsync(TimeSpan.FromSeconds(60), ct))
            throw new SteamException("Could not connect to Steam.");
    }

    async Task<EResult> LogOnWithTokenAsync(string account, string token, CancellationToken ct)
    {
        loggedOn = new TaskCompletionSource<SteamUser.LoggedOnCallback>(TaskCreationOptions.RunContinuationsAsynchronously);
        user.LogOn(new SteamUser.LogOnDetails
        {
            Username = account,
            AccessToken = token,
            ShouldRememberPassword = true,
            LoginID = LoginId,
        });
        var cb = await loggedOn.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
        if (cb.Result == EResult.OK)
        {
            CellId = cb.CellID;
            IsLoggedOn = true;
        }
        return cb.Result;
    }

    /// <summary>
    /// Signs in. <paramref name="getPassword"/> is only called when no remembered token works;
    /// <paramref name="authenticator"/> answers Steam Guard.
    /// </summary>
    public async Task LogOnAsync(string account, Func<string> getPassword, IAuthenticator authenticator, CancellationToken ct)
    {
        username = account;
        await ConnectAsync(ct);
        var token = credentials.Get(account, "token");
        if (token != null)
        {
            var r = await LogOnWithTokenAsync(account, token, ct);
            if (r == EResult.OK)
            {
                sessionToken = token;
                log($"Signed in to Steam as {account} (remembered sign-in).");
                return;
            }
            log($"The remembered sign-in did not work ({r}); asking for the password.");
            credentials.Set(account, "token", null);
            if (!client.IsConnected)
                await ConnectAsync(ct);
        }

        var session = await client.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
        {
            Username = account,
            Password = getPassword(),
            IsPersistentSession = true,
            GuardData = credentials.Get(account, "guard"),
            Authenticator = authenticator,
        });
        var poll = await session.PollingWaitForResultAsync(ct);
        if (poll.NewGuardData != null)
            credentials.Set(account, "guard", poll.NewGuardData);
        credentials.Set(account, "token", poll.RefreshToken);
        sessionToken = poll.RefreshToken;
        username = poll.AccountName;
        var result = await LogOnWithTokenAsync(poll.AccountName, poll.RefreshToken, ct);
        if (result != EResult.OK)
            throw new SteamException($"Steam refused the sign-in: {result}.");
        log($"Signed in to Steam as {poll.AccountName}." + (CredentialStore.CanRemember ? " The sign-in is remembered for next time." : ""));
    }

    /// <summary>Reconnects and signs in again with the remembered token after a lost connection.</summary>
    public async Task EnsureLoggedOnAsync(CancellationToken ct)
    {
        if (IsLoggedOn && client.IsConnected)
            return;
        if (username == null)
            throw new InvalidOperationException("not signed in");
        var token = sessionToken ?? throw new InvalidOperationException("not signed in");
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (!client.IsConnected)
                    await ConnectAsync(ct);
                var r = await LogOnWithTokenAsync(username, token, ct);
                if (r == EResult.OK)
                {
                    log("Signed in to Steam again.");
                    return;
                }
                throw new SteamException($"Steam refused the sign-in: {r}.");
            }
            catch (Exception e) when (e is not OperationCanceledException && attempt < 5)
            {
                log($"Reconnecting failed ({e.Message}); trying again in {attempt} min.");
                await Task.Delay(TimeSpan.FromMinutes(attempt), ct);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (IsLoggedOn)
                user.LogOff();
            client.Disconnect();
        }
        catch
        {
            // closing anyway
        }
        pumpCts.Cancel();
        await pump;
    }
}

public sealed class SteamException(string message) : Exception(message);
