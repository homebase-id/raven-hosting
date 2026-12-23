using System.Text.Json;
using Homebase.SignupGuard.Chat;
using Microsoft.AspNetCore.DataProtection;

namespace Raven.Hosting;

/// <summary>
/// The app this service signs in as to post the sign-up guard's alerts to a chat group. An app of its own and not Chat, so
/// the identity's owner sees what it is, allows it only this much, and can remove it alone.
/// </summary>
public static class ChatAlertsApp
{
    public const string Name = "Raven Alerts";
    public const string Path = $"{AdminPages.Root}/signup-guard/chat";

    // Identities know the app by these: never change them
    private static readonly Guid Id = Guid.Parse("0d7fa025-bf59-41c1-a27f-72e4e6b30f26");
    private const string Slug = "raven-alerts";

    // odin-core DrivePermission and PermissionKeys
    private const int ReadAndWrite = 1 | 2;
    private const int UseTransitWrite = 210;
    private const int SendPushNotifications = 405;

    public static YouAuthApp For(UpgradeOptions options) => new(Id, options.UrlOf($"{Path}/callback") ??
        throw new InvalidOperationException("The admin pages need RavenHosting:PublicDomain"), PermissionRequest(options));

    // Read, to see who is in the group; the drive is Chat's, and is there already
    private static string PermissionRequest(UpgradeOptions options) => JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["appId"] = Id.ToString(),
        ["n"] = Name,
        ["as"] = Slug,
        ["fn"] = options.DisplayName,
        ["p"] = $"{UseTransitWrite},{SendPushNotifications}",
        ["d"] = JsonSerializer.Serialize(new[]
        {
            new
            {
                a = ChatAlerts.DriveAlias,
                t = ChatAlerts.DriveType,
                n = "Chat Drive",
                d = "To post alerts to a chat group",
                ds = "chat",
                ts = "chat",
                p = ReadAndWrite,
            },
        }),
        ["return"] = "",
    });
}

/// <summary>Seals what the chat alerts are posted with, with this service's own keys</summary>
public sealed class ChatSecrets(IDataProtectionProvider dataProtection) : IChatSecrets
{
    public const string HttpClientName = "chat-alerts";

    private readonly IDataProtector _protector = dataProtection.CreateProtector("signup-guard-chat");

    public string Protect(string plain) => _protector.Protect(plain);

    public string Unprotect(string cipher) => _protector.Unprotect(cipher);
}
