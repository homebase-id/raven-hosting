namespace Raven.Hosting;

public enum Allowed
{
    Yes,

    /// <summary>The first one over: say once that there are more</summary>
    SayMore,

    No,
}

/// <summary>Lets the first few in an hour through, so what anyone can cause does not flood the chat group</summary>
public sealed class HourlyAllowance(int most, TimeProvider time)
{
    private readonly Lock _lock = new();
    private readonly Queue<DateTimeOffset> _told = new();

    public Allowed Next()
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            while (_told.TryPeek(out var first) && now - first >= TimeSpan.FromHours(1))
            {
                _told.Dequeue();
            }
            if (_told.Count > most)
            {
                return Allowed.No;
            }
            _told.Enqueue(now);
            return _told.Count > most ? Allowed.SayMore : Allowed.Yes;
        }
    }
}
