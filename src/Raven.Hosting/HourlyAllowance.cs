namespace Raven.Hosting;

public enum Allowed
{
    Yes,

    /// <summary>Over, and not said in the last hour: say that there are more</summary>
    SayMore,

    No,
}

/// <summary>Lets the first few in an hour through, so what anyone can cause does not flood the chat group</summary>
public sealed class HourlyAllowance(int most, TimeProvider time)
{
    private readonly Lock _lock = new();
    private readonly Queue<DateTimeOffset> _told = new();
    private DateTimeOffset? _saidMore;

    public Allowed Next()
    {
        lock (_lock)
        {
            var hourAgo = time.GetUtcNow() - TimeSpan.FromHours(1);
            while (_told.TryPeek(out var first) && first <= hourAgo)
            {
                _told.Dequeue();
            }
            if (_told.Count < most)
            {
                _told.Enqueue(time.GetUtcNow());
                return Allowed.Yes;
            }
            if (_saidMore > hourAgo)
            {
                return Allowed.No;
            }
            _saidMore = time.GetUtcNow();
            return Allowed.SayMore;
        }
    }
}
