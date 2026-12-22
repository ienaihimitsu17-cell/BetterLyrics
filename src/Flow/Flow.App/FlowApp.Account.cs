using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// YouTube Music sign-in inside Pear: state, the Flow-styled sign-in window (opened by the personal
// Pear around the real Google page), sign-out, and the screens that show it (first run, 설정 › 연결,
// 내 음악, the island when a sign-in runs out).
internal sealed partial class FlowApp
{
    PearAccount? _account;
    CancellationTokenSource? _accountCts;
    DateTime _accountChecked;
    bool _accountWaiting;
    int _loginRun;
    (string? Handle, string? Name)? _lastSignedIn; // survives Pear restarts, to tell whether the account changed

    public PearAccount? Account => _account;

    /// <summary>Pear connected: read the sign-in state, retrying while YouTube Music is still loading.</summary>
    void AccountPearReady()
    {
        if (_accountWaiting) return; // the sign-in loop is already asking
        _accountCts?.Cancel();
        var cts = _accountCts = new CancellationTokenSource();
        _ = WatchAccountAsync(cts.Token);
    }

    async Task WatchAccountAsync(CancellationToken ct)
    {
        try
        {
            // The page needs a few seconds after Pear starts; "unknown" (or no answer) means ask again soon.
            for (var i = 0; i < 20 && !ct.IsCancellationRequested; i++)
            {
                var account = await Pear.GetAccountAsync();
                if (ct.IsCancellationRequested || _quitting) return;
                if (account is { State: AccountState.Unsupported }) { SetAccount(account); return; } // an older Pear
                if (account is { State: not AccountState.Unknown }) { SetAccount(account); break; }
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            // Afterwards a light check every 10 minutes notices a sign-out or a switched account.
            while (!ct.IsCancellationRequested && !_quitting)
            {
                await Task.Delay(TimeSpan.FromMinutes(10), ct);
                if (await Pear.GetAccountAsync() is { State: AccountState.SignedIn or AccountState.SignedOut } account && !ct.IsCancellationRequested) SetAccount(account);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Write($"account: check failed: {ex.Message}"); }
    }

    /// <summary>Pear stopped: the last known account is no longer a fact. Screens show "checking" until it is back.</summary>
    void AccountPearGone()
    {
        _accountCts?.Cancel();
        if (_accountWaiting) { _loginRun++; _accountWaiting = false; }
        if (_account == null) { PushAccount(); return; }
        _account = null;
        PushAccount();
    }

    /// <summary>Ask now (a screen showing the account opened).</summary>
    async Task RefreshAccountAsync()
    {
        if (_accountWaiting || (DateTime.UtcNow - _accountChecked).TotalSeconds < 3) { PushAccount(); return; }
        _accountChecked = DateTime.UtcNow;
        var account = await Pear.GetAccountAsync();
        if (_quitting) return;
        if (account is { State: not AccountState.Unknown }) SetAccount(account);
        else PushAccount();
    }

    void SetAccount(PearAccount? account)
    {
        _accountChecked = DateTime.UtcNow;
        var before = _account;
        if (account == before) { PushAccount(); return; }
        _account = account;
        // Only the state goes to the log (logs may be shared); never the name or picture.
        if (account?.State != before?.State)
            Log.Write(account?.State switch
            {
                AccountState.SignedIn => "account: signed in",
                AccountState.SignedOut => "account: signed out",
                AccountState.Unsupported => "account: this Pear does not report sign-in",
                _ => "account: unknown",
            });
        // A sign-in that ran out (not one the user ended or changed here): say so once on the island.
        if (before?.State == AccountState.SignedIn && account?.State == AccountState.SignedOut && !_signingOut && !_accountWaiting
            && DateTime.UtcNow - _signedOutAt > TimeSpan.FromMinutes(1))
            FlashWhen(new { type = "flash", kind = "pear", state = "SignedOut", ms = 9000 }, () => !_quitting && _account?.State == AccountState.SignedOut);
        PushAccount();
        // Another account than the last one seen (also across a Pear restart): its lists and
        // recommendations belong to someone else now. Same account back after a restart: nothing to redo.
        if (account?.State == AccountState.SignedIn)
        {
            var identity = (account.Handle, account.Name);
            var switched = _lastSignedIn != null && _lastSignedIn != identity && (account.Handle != null || account.Name != null);
            if (account.Handle != null || account.Name != null) _lastSignedIn = identity;
            if (switched)
            {
                if (_panel is { Presented: true } panel) { RefreshPanel(panel); _ = SendLibraryAsync(panel); }
                if (_home is { Presented: true } home) _ = LoadFeedAsync(home);
            }
            else if (before?.State != AccountState.SignedIn && _panel is { Presented: true } panel) _ = SendLibraryAsync(panel);
        }
        else if (account?.State != before?.State && _panel is { Presented: true } panel) _ = SendLibraryAsync(panel);
    }

    object AccountJson() => new
    {
        type = "account",
        state = _account?.State switch
        {
            AccountState.SignedIn => "signed-in",
            AccountState.SignedOut => "signed-out",
            AccountState.Unsupported => "unsupported",
            _ => "unknown",
        },
        name = _account?.Name,
        handle = _account?.Handle,
        photo = _account?.Photo,
        waiting = _accountWaiting || _accountConnecting,
        connecting = _accountConnecting,
    };

    void PushAccount()
    {
        var json = AccountJson();
        foreach (var s in new WebSurface?[] { _firstRun, _settings, _panel })
            if (s is { Presented: true }) s.Post(json);
    }

    /// <summary>The sign-in is over (done, closed, cancelled or replaced by a sign-out): back to normal checks.</summary>
    void EndLogin()
    {
        _accountWaiting = false;
        PushAccount();
        if (!_quitting) AccountPearReady();
    }

    /// <summary>"Later": stop following the sign-in and close its window.</summary>
    void CancelLogin()
    {
        var opening = _loginOpening;
        if (!_accountWaiting && !opening) return;
        _loginRun++;
        _ = Pear.CloseLoginAsync();
        Log.Write("account: sign-in cancelled");
        if (_accountWaiting) EndLogin();
        else PushAccount();
    }

    bool _loginOpening;
    bool _accountConnecting; // sign-in asked for before Pear was connected: waiting for Pear first

    /// <summary>Opens the sign-in window and follows it until YouTube Music reports the account.</summary>
    async Task StartLoginAsync(bool chooseAccount)
    {
        var light = S.Appearance == Appearance.Light || (S.Appearance == Appearance.Auto && WindowsUsesLightApps());
        var before = _loginRun;
        bool? opened;
        _loginOpening = true;
        try
        {
            // Pear not connected yet (first start on a new PC takes a while): start it and wait, then go on.
            if (Pear.Connection.Current != PearState.Connected)
            {
                if (_accountConnecting) return; // already waiting
                _accountConnecting = true;
                PushAccount();
                Log.Write("account: sign-in waits for Pear to connect");
                if (!PearProcess.IsRunning()) EnsurePear();
                for (var i = 0; i < 180 && Pear.Connection.Current != PearState.Connected && _loginRun == before && !_quitting; i++)
                    await Task.Delay(500);
                _accountConnecting = false;
                if (_quitting) return;
                if (_loginRun != before) { PushAccount(); return; }
                if (Pear.Connection.Current != PearState.Connected)
                {
                    PushAccount();
                    Notify("음악 앱에 연결하지 못했어요. 연결 상태를 확인한 뒤 다시 눌러 주세요.");
                    return;
                }
                // Signed in already (e.g. in Pear's own window): nothing to open.
                if (await Pear.GetAccountAsync() is { State: AccountState.SignedIn } signedIn && !chooseAccount && _loginRun == before)
                {
                    SetAccount(signedIn);
                    OnSignedIn();
                    return;
                }
                PushAccount();
            }
            opened = await Pear.OpenLoginAsync(chooseAccount, light);
        }
        finally { _loginOpening = false; _accountConnecting = false; }
        if (_quitting) return;
        if (_loginRun != before)
        {
            // "Later" (or a sign-out) came while the window was opening: close it again.
            if (opened == true && !_accountWaiting) _ = Pear.CloseLoginAsync();
            return;
        }
        if (opened == false)
        {
            // An older Pear: its own window has the sign-in button.
            Log.Write("account: this Pear has no sign-in window, showing Pear");
            PearProcess.Show();
            return;
        }
        if (opened == null)
        {
            // Pear did not answer: say so, and leave any running sign-in as it is.
            Notify("음악 앱이 응답하지 않아요. 잠시 후 다시 눌러 주세요.");
            return;
        }
        var run = ++_loginRun; // a sign-in already being followed stops here; this one takes over
        Log.Write(chooseAccount ? "account: switching account" : "account: signing in");
        var startedAs = _account;
        _accountWaiting = true;
        _accountCts?.Cancel();
        PushAccount();
        try
        {
            var closedAt = DateTime.MaxValue;
            for (var i = 0; i < 600 && run == _loginRun && !_quitting; i++)
            {
                await Task.Delay(1500);
                if (run != _loginRun || _quitting) return;
                var account = await Pear.GetAccountAsync();
                if (run != _loginRun || _quitting) return;
                if (account?.State == AccountState.SignedIn && IsNewSignIn(account, startedAs, chooseAccount))
                {
                    _accountWaiting = false;
                    SetAccount(account);
                    OnSignedIn();
                    return;
                }
                if (closedAt == DateTime.MaxValue && await Pear.LoginWindowOpenAsync() == false) closedAt = DateTime.UtcNow;
                if (run != _loginRun || _quitting) return;
                // After the window closes, YouTube Music reloads: give it a moment before calling it cancelled.
                if (DateTime.UtcNow - closedAt > TimeSpan.FromSeconds(12))
                {
                    if (account is { State: AccountState.SignedIn or AccountState.SignedOut }) SetAccount(account);
                    Log.Write("account: sign-in window closed");
                    break;
                }
            }
        }
        finally
        {
            if (run == _loginRun) EndLogin();
        }
    }

    /// <summary>Signed in. When switching, only a different account counts, and only once its name is
    /// known (right after a reload the page may report signed-in before the account menu loads).</summary>
    static bool IsNewSignIn(PearAccount now, PearAccount? before, bool chooseAccount)
    {
        if (!chooseAccount || before?.State != AccountState.SignedIn) return true;
        if (now.Handle == null && now.Name == null) return false;
        if (before.Handle == null && before.Name == null) return false; // can't tell; the window closing ends it
        return now.Handle != before.Handle || now.Name != before.Name;
    }

    void OnSignedIn()
    {
        AccountPearReady();
        if (_firstRun is { Presented: true } first) _ = SendAccountShelfAsync(first);
        if (_panel is { Presented: true } panel) { RefreshPanel(panel); _ = SendLibraryAsync(panel); }
        if (_home is { Presented: true } home) _ = LoadFeedAsync(home); // recommendations for this account
    }

    /// <summary>First run, after signing in: a few of the user's own playlists, so the sign-in visibly worked.</summary>
    async Task SendAccountShelfAsync(WebSurface to)
    {
        try
        {
            var page = await Pear.BrowseAsync("FEmusic_liked_playlists");
            if (to.IsClosed || page == null) return;
            var items = page.Shelves.SelectMany(s => s.Items).Where(i => i.BrowseId != null).Take(3).Select(ItemJson).ToArray();
            to.Post(new { type = "accountShelf", items });
        }
        catch (Exception) { }
    }

    bool _signingOut;
    DateTime _signedOutAt; // a sign-out done here: the page may flip once more while reloading, not a "ran out"

    static bool WindowsUsesLightApps()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch (Exception) { return false; }
    }

    async Task SignOutAsync()
    {
        if (_signingOut) return;
        _signingOut = true;
        if (_accountWaiting) { _loginRun++; _accountWaiting = false; _ = Pear.CloseLoginAsync(); } // stop a sign-in being followed
        PushAccount();
        try
        {
            Log.Write("account: signing out");
            var ok = await Pear.LogoutAsync();
            if (_quitting) return;
            // Pear answers once the cookies are gone and reloads YouTube Music. Until the new page is up the
            // old one may still say "signed in", so wait for "signed out" (up to ~15 s).
            PearAccount? account = null;
            for (var i = 0; i < (ok ? 10 : 2); i++)
            {
                await Task.Delay(1500);
                if (_quitting) return;
                account = await Pear.GetAccountAsync();
                if (_quitting) return;
                if (account?.State == AccountState.SignedOut) break;
            }
            if (!ok && account?.State != AccountState.SignedOut)
            {
                Notify("로그아웃하지 못했어요. 음악 앱 연결을 확인해 주세요.");
                return;
            }
            SetAccount(account?.State == AccountState.SignedOut ? account : new PearAccount(AccountState.SignedOut, null, null, null));
        }
        finally
        {
            _signingOut = false;
            _signedOutAt = DateTime.UtcNow;
            if (!_quitting) EndLogin();
        }
    }
}
