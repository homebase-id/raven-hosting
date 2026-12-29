namespace Homebase.SignupGuard;

/// <summary>
/// What people read for each setting, by the name it is stored and logged by: on the admin page and in chat alerts
/// </summary>
public static class GuardSettingNames
{
    private static readonly Dictionary<string, (string Name, string Description)> Known = new()
    {
        ["daily_cap"] = ("Daily cap", "Most new identities in any 24 hours, from everyone together"),
        ["hourly_cap"] = ("Hourly cap", "Most new identities in any hour, from everyone together"),
        ["ip_per_day"] = ("Per IP address, daily", "Most from one visitor's IP address in any 24 hours (for IPv6, its /64)"),
        ["ip_per_30_days"] = ("Per IP address, monthly", "Most from one visitor's IP address in any 30 days (for IPv6, its /64)"),
        ["subnet_per_day"] = ("Per subnet, daily", "Most from one block of 256 addresses, a.b.c.*, in any 24 hours (for IPv6, its /48)"),
        ["network_per_day"] = ("Per provider, daily", "Most from one internet or hosting provider in any 24 hours"),
        ["trusted_ips"] = ("Trusted IP addresses", "Skip the per-address, subnet and provider limits, never the two caps"),
        ["uncounted_servers"] = ("Test servers", "Their sign-ups are never refused or counted"),
        ["code_optional_servers"] = ("Servers with codes optional", "People can sign up there without an invitation code"),
        ["addresses"] = ("Cleared addresses", "Their sign-ups so far stop counting towards the per-address, subnet and provider limits"),
        ["mode"] = ("Refusing sign-ups", "On turns away anyone over a limit; off only counts them"),
    };

    /// <summary>The guard's mode as people read it, everywhere it is shown: "Refusing sign-ups is on: …"</summary>
    public static string Refusing(bool on) => on
        ? "Refusing sign-ups is on: anyone over a limit is turned away."
        : "Refusing sign-ups is off: nobody is turned away, sign-ups are only counted.";

    /// <summary>e.g. "Hourly cap" for hourly_cap; the stored name itself for one not known here</summary>
    public static string Name(string setting) =>
        Known.TryGetValue(Stored(setting), out var known) ? known.Name : setting;

    /// <summary>What it does, in a sentence without a full stop; empty for one not known here</summary>
    public static string Description(string setting) =>
        Known.TryGetValue(Stored(setting), out var known) ? known.Description : "";

    /// <summary>A line of the change history: "Hourly cap", "Hourly cap reset", "Cleared addresses"</summary>
    public static string Change(string setting) =>
        setting == "reset addresses" ? Name("addresses")
        : setting.StartsWith("reset ", StringComparison.Ordinal) ? $"{Name(setting)} reset"
        : Name(setting);

    /// <summary>A setting's value as an alert has it: "none" for not set, "3_listed" for a list of three</summary>
    public static string Value(string setting, string value) =>
        value == "none" ? "not set"
        : value.EndsWith("_listed", StringComparison.Ordinal) && int.TryParse(value[..^"_listed".Length], out var count)
            ? Stored(setting) switch
            {
                "uncounted_servers" or "code_optional_servers" => count == 1 ? "1 server" : $"{count} servers",
                _ => count == 1 ? "1 address" : $"{count} addresses",
            }
            : value;

    // The change history keeps a reset as "reset hourly_cap"
    private static string Stored(string setting) =>
        setting.StartsWith("reset ", StringComparison.Ordinal) ? setting["reset ".Length..] : setting;
}
