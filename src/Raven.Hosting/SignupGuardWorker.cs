using System.IO.Compression;
using Homebase.SignupGuard;
using Homebase.SignupGuard.Chat;

namespace Raven.Hosting;

/// <param name="Path">Where the downloaded network list is kept, so a restart need not fetch it again</param>
/// <param name="Url">Where it comes from; null to do without, which skips the network limit</param>
public record NetworkListOptions(string Path, Uri? Url)
{
    /// <summary>iptoasn.com's list, public domain (PDDL 1.0). No visitor's address is ever sent there.</summary>
    public const string DefaultUrl = "https://iptoasn.com/data/ip2asn-combined.tsv.gz";
}

/// <summary>
/// The sign-up guard's upkeep, at the start and every hour: deletes old sign-up records, and keeps the list of which
/// network an address is in, fetched again once a week. An old list is still used, with an alert. It also makes sure
/// alerts can still be posted to the chat group, says in time when that ends, and sends the reports.
/// </summary>
public class SignupGuardWorker(SignupGuardService guard, ChatAlerts chat, NetworkListOptions options, IHttpClientFactory httpClients,
    TimeProvider time, ILogger<SignupGuardWorker> logger) : BackgroundService
{
    public const string HttpClientName = "network-list";

    private static readonly TimeSpan Every = TimeSpan.FromHours(1);
    private static readonly TimeSpan FetchAfter = TimeSpan.FromDays(7);
    // Its source can go weeks without a new one, and few addresses change hands in that time
    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(90);
    private static readonly TimeSpan FetchPatience = TimeSpan.FromMinutes(10);

    // The whole internet is some 580,000 ranges; far fewer is not the whole list
    private const int FewestRanges = 100_000;

    private bool _loaded;
    private DateTimeOffset? _fetchedAt;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Reading the list takes a few seconds: not while the service is starting
        await Task.Yield();
        using var timer = new PeriodicTimer(Every, time);
        try
        {
            do
            {
                await TryAsync("delete old sign-up records", guard.DeleteOldAsync);
                await TryAsync("refresh the network list", () => RefreshNetworksAsync(stoppingToken));
                await TryAsync("check the chat alerts", () => CheckChatAsync(stoppingToken));
                await TryAsync("send the reports", ReportAsync);
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // Last, so the summary says how the rest went
    private async Task ReportAsync()
    {
        var problems = new List<string>();
        if (options.Url != null && (!_loaded || Age > StaleAfter))
        {
            problems.Add("network_list_stale");
        }
        if (await chat.StatusAsync() is { Enabled: true } status)
        {
            if (EndsSoon(status))
            {
                problems.Add(ChatAlerts.EndingEvent);
            }
            if ((status.LastError ?? status.CheckError) != null)
            {
                problems.Add("chat_failed");
            }
        }
        await guard.ReportAsync(problems);
    }

    private bool EndsSoon(ChatStatus status) =>
        DateTimeOffset.FromUnixTimeMilliseconds(status.EndsAt) - time.GetUtcNow() < ChatAlerts.EndingSoon;

    private async Task CheckChatAsync(CancellationToken stoppingToken)
    {
        await chat.CheckAsync(stoppingToken);
        if (await chat.StatusAsync() is { Enabled: true } status)
        {
            if (EndsSoon(status))
            {
                await guard.AlertAsync(ChatAlerts.EndingEvent, [("ends", Dates.Iso(status.EndsAt))], TimeSpan.FromDays(7));
            }
        }
    }

    private async Task RefreshNetworksAsync(CancellationToken stoppingToken)
    {
        if (options.Url == null)
        {
            return;
        }

        if (!_loaded && File.Exists(options.Path))
        {
            await TryAsync("read the saved network list", () =>
            {
                Use(options.Path);
                return Task.CompletedTask;
            });
        }
        if (!_loaded || (Age > FetchAfter && !(time.GetUtcNow() - _fetchedAt < FetchAfter)))
        {
            await TryAsync("fetch the network list", () => FetchAsync(stoppingToken));
        }
        if (!_loaded || Age > StaleAfter)
        {
            await guard.AlertAsync("network_list_stale", [], TimeSpan.FromDays(7));
        }
    }

    // Of the list, not of our copy: the file has the date its source gave it
    private TimeSpan Age => time.GetUtcNow() - File.GetLastWriteTimeUtc(options.Path);

    // Beside the one in use, which it replaces only once it has been read
    private async Task FetchAsync(CancellationToken stoppingToken)
    {
        var fetched = options.Path + ".new";
        // The client's own timeout ends with the headers: a body that stops coming would hold up all the upkeep
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        patience.CancelAfter(FetchPatience);
        try
        {
            File.SetLastWriteTimeUtc(fetched, (await DownloadAsync(fetched, patience.Token)).UtcDateTime);
        }
        catch (OperationCanceledException e) when (!stoppingToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The network list did not arrive within {FetchPatience}", e);
        }
        Use(fetched);
        File.Move(fetched, options.Path, overwrite: true);
        _fetchedAt = time.GetUtcNow();
    }

    // Returns when the list was made
    private async Task<DateTimeOffset> DownloadAsync(string path, CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        using var response = await client.GetAsync(options.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var to = File.Create(path);
        await response.Content.CopyToAsync(to, cancellationToken);
        return response.Content.Headers.LastModified ?? time.GetUtcNow();
    }

    private void Use(string path)
    {
        using var reader = new StreamReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress));
        var networks = NetworkList.Read(reader);
        if (networks.Count < FewestRanges)
        {
            throw new FormatException($"The network list has only {networks.Count} ranges");
        }
        guard.UseNetworks(networks);
        _loaded = true;
        logger.LogInformation("The sign-up guard's network list has {Count} ranges", networks.Count);
    }

    private async Task TryAsync(string what, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception e) when (e is not OperationCanceledException || e is TaskCanceledException { InnerException: TimeoutException })
        {
            logger.LogWarning(e, "Could not {What}; trying again in an hour", what);
        }
    }
}
