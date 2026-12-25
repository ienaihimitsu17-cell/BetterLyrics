namespace Flow.Surfaces;

/// <summary>Somewhere Flow's page messages go: a window's page, or the phones of 폰으로 조작.</summary>
internal interface IPageSink
{
    void Post(object message);
    bool IsShown { get; }
    bool IsClosed { get; }
}
