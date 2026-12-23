namespace Homebase.SignupGuard.Chat;

/// <summary>An alert as a chat message, in markdown</summary>
internal static class ChatAlertText
{
    public const string Test = "**Test message**\nSign-up guard alerts will be posted here.";

    // Room for the message's JSON around it and its encryption, under the 7,000 bytes a message's header may hold; a
    // character can take six bytes there
    private const int MostCharacters = 800;

    public static string For(GuardAlert alert)
    {
        var fields = alert.Fields.ToDictionary(f => f.Name, f => f.Value);
        string Field(string name) => fields.GetValueOrDefault(name, "unknown");

        // An event with no words here, or one that lost a field, still says everything the log line does
        var text = alert.Event switch
        {
            "daily_cap_half" => Cap("Sign-ups in the last 24 hours reached half the daily cap"),
            "daily_cap_full" => Cap("The daily sign-up cap is full"),
            "hourly_cap_half" => Cap("Sign-ups in the last hour reached half the hourly cap"),
            "hourly_cap_full" => Cap("The hourly sign-up cap is full"),
            "mode_changed" => $"**The sign-up guard is now {(Field("mode") == "on" ? "on" : "in Watch only")}**\nChanged by {Plain(Field("by"))}.",
            "limit_changed" => $"**A sign-up limit changed**\n{Plain(Field("limit"))}: {Plain(Field("old"))} to {Plain(Field("new"))}, by {Plain(Field("by"))}.",
            "network_list_stale" => "**The list of internet providers is missing or old**\nThe limit per provider may not work well until it is fetched again.",
            "not_configured" => "**The sign-up guard has limits that are not set**\nSet them on the Sign-up guard admin page.",
            "visitor_ip_private" => "**The sign-up guard sees private addresses instead of visitors' own**\nThe limits per address do not work until this is fixed.",
            ChatAlerts.EndingEvent => $"**These alerts stop on {Plain(Field("ends"))}**\nAn admin has to connect the identity again before then.",
            _ => Plain(alert.ToString()),
        };
        return text.Length <= MostCharacters ? text : text[..(MostCharacters - 1)] + "…";

        string Cap(string title) =>
            $"**{title}**\n{Plain(Field("count"))} of {Plain(Field("cap"))}. " +
            $"By server: {Plain(Field("region").Replace(",", ", ").Replace(":", " "))}. " +
            $"Busiest network: {Plain(Field("top_network").Replace(":", " "))}.";
    }

    // A name with markdown in it (mode_changed) is shown as it is
    private static string Plain(string text) =>
        string.Concat(text.Select(c => c is '\\' or '*' or '_' or '`' or '[' or ']' or '~' or '#' or '<' ? $"\\{c}" : $"{c}"));
}
