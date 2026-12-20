using Flow.Services;

namespace Flow;

// YouTube Music sign-in inside Pear. Step 1 of the sign-in work: know the state reliably
// (the first-run step and the status chips use it next).
internal sealed partial class FlowApp
{
    PearAccount? _account;
    CancellationTokenSource? _accountCts;
    DateTime _accountChecked;

    /// <summary>Raised on the UI thread when the sign-in state or the account changes.</summary>
    public event Action<PearAccount?>? AccountChanged;

    public PearAccount? Account => _account;

    /// <summary>Pear connected: read the sign-in state, retrying while YouTube Music is still loading.</summary>
    void AccountPearReady()
    {
        _accountCts?.Cancel();
        var cts = _accountCts = new CancellationTokenSource();
        _ = WatchAccountAsync(cts.Token);
    }

    async Task WatchAccountAsync(CancellationToken ct)
    {
        try
        {
            // The page needs a few seconds after Pear starts; "unknown" means ask again soon.
            for (var i = 0; i < 20 && !ct.IsCancellationRequested; i++)
            {
                var account = await Pear.GetAccountAsync();
                if (ct.IsCancellationRequested || _quitting) return;
                if (account == null && i >= 2) { SetAccount(null); return; } // a Pear without the endpoint
                if (account is { State: not AccountState.Unknown }) { SetAccount(account); break; }
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            // Afterwards a light check every 10 minutes notices a sign-out or a switched account.
            while (!ct.IsCancellationRequested && !_quitting)
            {
                await Task.Delay(TimeSpan.FromMinutes(10), ct);
                if (await Pear.GetAccountAsync() is { State: not AccountState.Unknown } account && !ct.IsCancellationRequested) SetAccount(account);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Write($"account: check failed: {ex.Message}"); }
    }

    /// <summary>Ask now (after the user signs in or out, or opens the 연결 section).</summary>
    async Task RefreshAccountAsync()
    {
        if ((DateTime.UtcNow - _accountChecked).TotalSeconds < 2) return;
        if (await Pear.GetAccountAsync() is { } account && !_quitting) SetAccount(account);
    }

    void SetAccount(PearAccount? account)
    {
        _accountChecked = DateTime.UtcNow;
        if (account == _account) return;
        var before = _account?.State;
        _account = account;
        // Only the state goes to the log (logs may be shared); never the name or picture.
        if (account?.State != before)
            Log.Write(account == null ? "account: this Pear does not report sign-in" : $"account: {(account.State == AccountState.SignedIn ? "signed in" : "signed out")}");
        AccountChanged?.Invoke(account);
    }
}
