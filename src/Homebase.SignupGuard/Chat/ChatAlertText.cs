namespace Homebase.SignupGuard.Chat;

/// <summary>An alert as a chat message, in markdown</summary>
internal static class ChatAlertText
{
    public const string Test = "**Test message**\nWhat you choose on the Chat alerts page will be posted here.";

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
            "mode_changed" => $"**Sign-up guard: refusing sign-ups is now {(Field("mode") == "on" ? "on" : "off")}**\n" +
                (Field("mode") == "on" ? "Anyone over a limit is turned away." : "Nobody is turned away; sign-ups are only counted.") +
                $"\nChanged by {Plain(Field("by"))}",
            "limit_changed" => $"**Sign-up guard: {Plain(GuardSettingNames.Name(Field("limit")))} changed**\n" +
                (fields.ContainsKey("added") || fields.ContainsKey("removed")
                    ? (Field("limit") == "code_optional_servers"
                        ? Listed("added", "Code now optional on") + Listed("removed", "Code required again on")
                        : Listed("added", "Added") + Listed("removed", "Taken off"))[1..]
                    : $"{Plain(GuardSettingNames.Value(Field("limit"), Field("old")))} → **{Plain(GuardSettingNames.Value(Field("limit"), Field("new")))}**") +
                About(Field("limit")) + $"\nChanged by {Plain(Field("by"))}",
            "limit_reset" => Field("limit") == "addresses"
                ? $"**Sign-up guard: addresses cleared**{About("addresses")}\nCleared by {Plain(Field("by"))}"
                : $"**Sign-up guard: {Plain(GuardSettingNames.Name(Field("limit")))} reset**\nIt counts from zero again." +
                  About(Field("limit")) + $"\nReset by {Plain(Field("by"))}",
            "abuse_report" => $"🚩 **New abuse report: #{Plain(Field("id"))}**\nRead it at {Field("read_at")}",
            "abuse_reports_many" => $"🚩 **More abuse reports are coming in**\nThey are not all posted here for now. Read them at {Field("read_at")}",
            GuardAlert.NewIdentity => Titled("🆕", "New identity", "identity") + Line("Plan", "plan") +
                Line("Invitation code", "code", fields.TryGetValue("uses_left", out var left) ? $" (uses left: {Plain(left)})" : "") +
                Line("Code from", "code_from") + Line("Server", "server", Field("test") == "yes" ? " (test server)" : "") + Link(),
            GuardAlert.NewIdentitiesMany => "🆕 **More new identities are coming in**\nThey are not all posted here for now.",
            GuardAlert.PurchasesMany => "💳 **More plans are being bought**\nThey are not all posted here for now.",
            GuardAlert.Purchase => Titled("💳", "Plan bought", "plan") + Line("By", "identity") + Line("Price", "price") +
                Line("Paid by", "paid_by") + Line("Plan before", "was") + Link(),
            GuardAlert.CardVerified => Titled("✅", "Card verified", "identity") +
                (Field("test") == "yes" ? "\nWith a test card" : "\nThey can now have a public page.") + Link(),
            GuardAlert.CardsVerifiedMany => "✅ **More identities are being verified by card**\nThey are not all posted here for now.",
            GuardAlert.PaymentStuck => Titled("⚠️", "A card payment got nowhere", "identity") + Line("For", "what") +
                "\nThey sent the card form, but Mollie made no payment. Nothing was charged." + Link(),
            GuardAlert.PaymentsStuckMany => "⚠️ **More card payments are getting nowhere**\nThey are not all posted here for now.",
            "network_list_stale" => "**The list of internet providers is missing or old**\nThe limit per provider may not work well until it is fetched again.",
            "not_configured" => "**The sign-up guard has limits that are not set**\nSet them on the Sign-up guard admin page.",
            "visitor_ip_private" => "**The sign-up guard sees private addresses instead of visitors' own**\nThe limits per address do not work until this is fixed.",
            ChatAlerts.EndingEvent => $"**These alerts stop on {Plain(Field("ends"))}**\nAn admin has to connect the identity again before then.",
            GuardAlert.DailySummary =>
                (Field("status") == "ok" ? "✅ **All is well**" : $"⚠️ **Needs a look:** {string.Join(", ", Field("problems").Split(',').Select(Problem))}") +
                $"\nYesterday: **{New()}**, the day before {Plain(Field("before"))}. {Servers()}{Over()}" +
                (Field("mode") == "on" ? "" : "\nRefusing sign-ups is off."),
            GuardAlert.WeeklySummary =>
                $"📊 **Last week: {New()}**\nThe week before: {Plain(Field("before"))}. {Servers()}{Over()}" +
                (Field("busiest_day") == "none" ? "" : $"\nBusiest day: {Plain(Field("busiest_day"))}, with {Plain(Field("busiest_day_new"))}."),
            GuardAlert.Milestone => $"🎉 **{Plain(Field("reached"))} new identities**\nCounted since the sign-up guard started: {Plain(Field("total"))}.",
            _ => Plain(alert.ToString()),
        };
        return text.Length <= MostCharacters ? text : text[..(MostCharacters - 1)] + "…";

        // Those an admin chose to leave out are not there
        string Titled(string icon, string title, string name) =>
            fields.TryGetValue(name, out var value) ? $"{icon} **{title}: {Plain(value)}**" : $"{icon} **{title}**";
        string Line(string label, string name, string after = "") =>
            fields.TryGetValue(name, out var value) ? $"\n{label}: {Plain(value)}{after}" : "";
        string Listed(string name, string label) =>
            fields.TryGetValue(name, out var list) ? $"\n{label}: **{Plain(list.Replace(",", ", "))}**" : "";
        static string About(string setting) =>
            GuardSettingNames.Description(setting) is { Length: > 0 } description ? $"\n{Plain(description)}" : "";
        string Link() => fields.TryGetValue("link", out var link) ? $"\n{link}" : "";

        string New() => Field("new") == "1" ? "1 new identity" : $"{Plain(Field("new"))} new identities";
        string Servers() => Field("region") == "none" ? "" : $"By server: {Plain(Field("region").Replace(",", ", ").Replace(":", " "))}. ";
        string Over() => $"Over a limit: {Plain(Field("over_limit"))}.";

        static string Problem(string name) => name switch
        {
            "limits_not_set" => "limits are not set",
            "daily_cap_full" => "the daily cap was full",
            "hourly_cap_full" => "the hourly cap was full",
            "visitor_ip_private" => "visitors' own addresses are not seen",
            "network_list_stale" => "the list of internet providers is missing or old",
            ChatAlerts.EndingEvent => "the chat connection ends soon",
            "chat_failed" => "some chat alerts are not getting through",
            _ => Plain(name),
        };

        string Cap(string title) =>
            $"**{title}**\n{Plain(Field("count"))} of {Plain(Field("cap"))}. " +
            $"By server: {Plain(Field("region").Replace(",", ", ").Replace(":", " "))}. " +
            (fields.TryGetValue("top_network_name", out var provider)
                ? $"Busiest provider: {Plain(provider)}, with {Plain(Field("top_network").Split(':').Last())}."
                : $"Busiest provider: {Plain(Field("top_network").Replace(":", " "))}.");
    }

    // A name with markdown in it (mode_changed) is shown as it is
    private static string Plain(string text) =>
        string.Concat(text.Select(c => c is '\\' or '*' or '_' or '`' or '[' or ']' or '~' or '#' or '<' ? $"\\{c}" : $"{c}"));
}
