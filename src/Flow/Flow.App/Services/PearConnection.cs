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

    void Set(PearState state)
    {
        if (Current == state) return;
        Current = state;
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

    public void Response(HttpStatusCode status, bool healthCheck = false)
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
    }
}
