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

    public Allowed Next() => Next(time.GetUtcNow());

    /// <param name="at">When it happened, which may be a while ago</param>
    public Allowed Next(DateTimeOffset at)
    {
        lock (_lock)
        {
            var hourBefore = at - TimeSpan.FromHours(1);
            while (_told.TryPeek(out var first) && first <= hourBefore)
            {
                _told.Dequeue();
            }
            if (_told.Count < most)
            {
                _told.Enqueue(at);
                return Allowed.Yes;
            }
            if (_saidMore > hourBefore)
            {
                return Allowed.No;
            }
            _saidMore = at;
            return Allowed.SayMore;
        }
    }
}
