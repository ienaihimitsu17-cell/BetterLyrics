using System.Net;

namespace Flow.Services;

internal enum PearState
{
    Unknown, NotInstalled, Stopped, Starting, Checking, Authorizing, AccessDenied,
    ApiDisabled, Unresponsive, ApiError, Connected
}

// All notifications run on Flow's UI thread. Consumers replay Current on show.
// A successful authenticated response is stronger evidence than the config file.
internal sealed class PearConnection(Func<long>? clock = null,
    Func<(bool Running, bool Installed, bool? ApiEnabled)>? inspect = null)
{
    long Now => clock?.Invoke() ?? Environment.TickCount64;
    long _startingUntil;
    bool _noResponse;
    int _revision;
    public int Revision => _revision;
    public PearState Current { get; private set; }
    public event Action<PearState>? Changed;

    // The existing volume tick settles changes without a UI timer or a health poll.
    long _since;
    long? _first;
    public PearState Stable { get; private set; }
    public event Action<PearState>? Settled;
    public int? ResponseMs { get; private set; }
    public PearState LastIssue { get; private set; }
    public DateTime IssueAt { get; private set; }
    public int IssueSeconds => (int)Math.Max(0, ((_issueEnd ?? Now) - _issueStart) / 1000);
    long _issueStart;
    long? _issueEnd;

    void Set(PearState state)
    {
        if (Current == state) return;
        Current = state;
        _since = Now;
        _first ??= _since;
        if (state != PearState.Connected) ResponseMs = null;
        Changed?.Invoke(state);
    }

    public void RefreshProcess(bool launched = false)
    {
        ++_revision;
        _startingUntil = launched ? Now + 15000 : 0;
        _noResponse = false;
        Check();
    }

    static (bool Running, bool Installed, bool? ApiEnabled) Inspect()
    {
        var running = PearProcess.IsRunning();
        return (running, PearProcess.Installed, running ? PearPlugins.ApiEnabled() : null);
    }

    void Check()
    {
        var (running, installed, apiEnabled) = inspect?.Invoke() ?? Inspect();
        if (!running) Set(installed ? PearState.Stopped : PearState.NotInstalled);
        else if (apiEnabled == false) Set(PearState.ApiDisabled);
        else if (Now < _startingUntil) Set(PearState.Starting);
        else Set(_noResponse ? PearState.Unresponsive : PearState.Checking);
    }

    public void Authorizing() => Set(PearState.Authorizing);

    public void Response(HttpStatusCode status, bool healthCheck = false, int? ms = null)
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            ++_revision;
            Set(PearState.AccessDenied);
        }
        else if ((int)status is >= 200 and < 300)
        {
            ++_revision;
            _startingUntil = 0;
            if (ms != null) ResponseMs = ms;
            Set(PearState.Connected);
        }
        else if (healthCheck) Set(PearState.ApiError);
    }

    // An older request cannot turn a newer success into a failure. In particular
    // a single stalled search IPC doesn't establish that the local API is down.
    public void Failed(int revision)
    {
        if (revision != _revision) return;
        _noResponse = true;
        Check();
    }

    public void Tick()
    {
        if (Current == PearState.Starting && Now >= _startingUntil) Check();
        if (Stable == Current) return;
        var delay = Current is PearState.Starting or PearState.Checking or PearState.Authorizing ? 3000 : 750;
        if (Now - _since < delay || (Current != PearState.Connected && Now - _first < 3000)) return;
        Stable = Current;
        if (Stable == PearState.Connected)
        {
            if (LastIssue != PearState.Unknown) _issueEnd ??= _since;
        }
        else if (Stable != PearState.Checking)
        {
            LastIssue = Stable;
            IssueAt = DateTime.Now.AddMilliseconds(_since - Now);
            _issueStart = _since;
            _issueEnd = null;
        }
        Settled?.Invoke(Stable);
    }
}
