namespace Homebase.SignupGuard;

public enum GuardMode
{
    /// <summary>Records and alerts, and refuses nobody</summary>
    WatchOnly,

    /// <summary>Refuses sign-ups over a limit</summary>
    On,
}

public enum GuardAnswer
{
    Pass,

    /// <summary>The site, or this visitor's part of the internet, has had its share: "We're busy, try again later"</summary>
    Busy,

    /// <summary>This address has had its share: "Try again later"</summary>
    TryLater,
}

/// <summary>
/// The most identities that may be created. There are no defaults: null is not set, which only
/// <see cref="GuardMode.WatchOnly"/> allows.
/// </summary>
public sealed record GuardLimits(
    int? DailyCap = null,
    int? HourlyCap = null,
    int? IpPerDay = null,
    int? IpPer30Days = null,
    int? SubnetPerDay = null,
    int? NetworkPerDay = null)
{
    public bool AllSet => All.All(l => l.Value != null);

    /// <summary>The limits from their values by name, as <see cref="All"/> has them</summary>
    public static GuardLimits From(Func<string, int?> value) => new(value("daily_cap"), value("hourly_cap"),
        value("ip_per_day"), value("ip_per_30_days"), value("subnet_per_day"), value("network_per_day"));

    public IReadOnlyList<(string Name, int? Value)> All =>
    [
        ("daily_cap", DailyCap),
        ("hourly_cap", HourlyCap),
        ("ip_per_day", IpPerDay),
        ("ip_per_30_days", IpPer30Days),
        ("subnet_per_day", SubnetPerDay),
        ("network_per_day", NetworkPerDay),
    ];
}

/// <param name="TrustedIps">Addresses or ranges (203.0.113.0/24) that skip the address, subnet and network limits,
/// never the two caps</param>
/// <param name="UncountedServers">Identity hosts whose sign-ups are test ones: always let through, never counted</param>
/// <param name="CodeOptionalServers">Identity hosts where people can sign up without an invitation code</param>
public sealed record GuardSettings(
    GuardMode Mode,
    GuardLimits Limits,
    IReadOnlyList<string> TrustedIps,
    IReadOnlyList<string> UncountedServers,
    IReadOnlyList<string> CodeOptionalServers);

public sealed record SettingChange(long ChangedAt, string ChangedBy, string Setting, string OldValue, string NewValue);

/// <summary>One person claiming a name</summary>
/// <param name="Domain">The identity they want</param>
/// <param name="Ip">The visitor's address, as the identity host saw it</param>
/// <param name="Server">The identity host's provisioning domain</param>
/// <param name="OwnDomain">Their own domain, whose DNS can take days: the pass lasts longer</param>
/// <param name="PassId">The pass they already have, if any: it is given again rather than counted twice</param>
public sealed record SignupRequest(
    string Domain,
    string Ip,
    string Server,
    bool OwnDomain = false,
    string? PassId = null,
    string? CookieId = null,
    string? Email = null,
    string? InvitationCode = null);

/// <param name="PassId">A secret: whoever has it can use the pass. Null unless the answer is Pass</param>
public sealed record GuardResult(GuardAnswer Answer, string? PassId = null, long? ExpiresAt = null);

/// <param name="Name">As in <see cref="GuardLimits"/>, e.g. daily_cap</param>
/// <param name="Used">What counts against it now; for an address, subnet or network, the busiest one's</param>
/// <param name="Busiest">Which address, subnet or network that is; null for the caps, or when there is none</param>
/// <param name="OverInLastDay">How often it refused someone in the last day, or would have in Watch only</param>
public sealed record LimitUse(string Name, int Used, string? Busiest, int OverInLastDay);

/// <summary>A setting or request that cannot be, with a message for whoever sent it</summary>
public sealed class InvalidGuardInputException(string message) : Exception(message);
