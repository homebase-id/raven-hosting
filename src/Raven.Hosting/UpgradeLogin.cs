using Homebase.SignupGuard;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Data.Sqlite;

namespace Raven.Hosting;

/// <summary>
/// The upgrade page's settings. Off (its routes answer 404) while <c>RavenHosting:PublicDomain</c> is empty. The plans
/// it sells are the plans marked for sale (<see cref="PlanStore"/>).
/// </summary>
public class UpgradeOptions
{
    public const string CallbackPath = "/upgrade/youauth-callback";

    public UpgradeOptions(string? publicDomain, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(publicDomain))
        {
            PublicDomain = "";
        }
        else
        {
            PublicDomain = DomainNames.Normalize(publicDomain) ??
                           throw new InvalidOperationException($"RavenHosting:PublicDomain: '{publicDomain}' is not a domain name");
        }

        DisplayName = string.IsNullOrWhiteSpace(displayName) ? PublicDomain : displayName.Trim();
    }

    /// <summary>The service's own domain, e.g. ravenhosting.cloud: the YouAuth client id; empty when off</summary>
    public string PublicDomain { get; }

    /// <summary>What the service calls itself on the identity's consent screen (.well-known/youauth-client.json)</summary>
    public string DisplayName { get; }

    public bool Enabled => PublicDomain != "";

    public string CallbackUrl => $"https://{PublicDomain}{CallbackPath}";

    /// <summary>The public address of a path here; null when off, as in development, where nobody outside can reach it</summary>
    public string? UrlOf(string path) => Enabled ? $"https://{PublicDomain}{path}" : null;

    public static UpgradeOptions FromConfiguration(IConfiguration configuration) =>
        new(configuration["RavenHosting:PublicDomain"], configuration["RavenHosting:DisplayName"]);
}

/// <summary>
/// The outcome of a YouAuth login: the identity whose owner signed in, or why nobody did
/// </summary>
/// <param name="BegunAt">When they set off to their identity, in unix ms; null when nobody signed in</param>
public record UpgradeLoginResult(string? Identity, string? HostHint, string? Error, long? BegunAt = null)
{
    public static UpgradeLoginResult Failed(string error) => new(null, null, error);
}

/// <summary>An app this service signs in to an identity as, to act there: what the owner is shown and asked to allow</summary>
/// <param name="PermissionRequest">odin-core <c>YouAuthAppParameters</c>, as JSON</param>
public record YouAuthApp(Guid Id, string CallbackUrl, string PermissionRequest);

/// <summary>What an app calls the identity with after signing in, or why it did not</summary>
/// <param name="Token">The client access token, as it is sent: base64</param>
public record YouAuthAppResult(string? Identity, string? HostHint, string? Token, byte[]? SharedSecret, string? Error, long? BegunAt = null)
{
    public static YouAuthAppResult Failed(string error) => new(null, null, null, null, error);
}

/// <summary>
/// Signs an identity's owner in with YouAuth, as a domain client, entirely on the server
/// (odin-core docs/youauth-unified-authorization.md): <see cref="BeginAsync"/> is steps [010] and [030],
/// <see cref="CompleteAsync"/> steps [090] to [150]. The identity is the one this service stored with the state
/// when it began, never what the callback says: a completed token exchange with that identity is the proof its
/// owner is here. <see cref="BeginAppAsync"/> and <see cref="CompleteAppAsync"/> are the same as an app client, and keep
/// the token.
/// </summary>
public class YouAuthLogin(
    YouAuthLoginStore store,
    IDataProtectionProvider dataProtection,
    IHttpClientFactory httpClientFactory,
    UpgradeOptions options,
    TimeProvider time,
    ILogger<YouAuthLogin> logger)
{
    public const string HttpClientName = "youauth-identities";

    // Long enough to sign in and consent at the identity, short enough that a stale link is useless
    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);

    private readonly IDataProtector _keyProtector = dataProtection.CreateProtector("youauth-login-private-key");

    // Starts an app's states, so neither kind of login can be finished as the other: a domain's state, which anyone can
    // get, must not connect their identity as an app. A state is base64url, which has no dot.
    private const string AppStatePrefix = "app.";

    /// <summary>
    /// Makes a key pair and a single-use state for <paramref name="identity"/>, and returns the identity's authorize
    /// URL to send the browser to, and the state: only the browser it was begun in may finish it, which the caller sees to
    /// </summary>
    public Task<(string Url, string State)> BeginAsync(string identity, string? hostHint) =>
        BeginAsync(identity, hostHint, "", "/api/owner/v1/youauth/authorize", new Dictionary<string, string>
        {
            ["client_id"] = options.PublicDomain,
            ["client_type"] = "domain",
            ["client_info"] = "",
            ["redirect_uri"] = options.CallbackUrl,
            ["permission_request"] = "",
        });

    /// <summary>As <see cref="BeginAsync(string, string?)"/>, for an app: the owner is asked to install it the first time</summary>
    public async Task<string> BeginAppAsync(string identity, YouAuthApp app) =>
        (await BeginAsync(identity, null, AppStatePrefix, "/api/v2/youauth/authorize", new Dictionary<string, string>
        {
            ["client_id"] = app.Id.ToString(),
            ["client_type"] = "app",
            ["client_info"] = "",
            ["redirect_uri"] = app.CallbackUrl,
            ["permission_request"] = app.PermissionRequest,
        })).Url;

    private async Task<(string Url, string State)> BeginAsync(string identity, string? hostHint, string statePrefix,
        string authorizePath, Dictionary<string, string> query)
    {
        using var key = YouAuthCrypto.NewKey();
        var state = statePrefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var protectedKey = Convert.ToBase64String(_keyProtector.Protect(key.ExportECPrivateKey()));
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        await store.SaveAsync(state, identity, hostHint, protectedKey, now + (long)StateLifetime.TotalMilliseconds, now);

        query["public_key"] = YouAuthCrypto.PublicKeyJwkBase64Url(key);
        query["state"] = state;
        query["cipher"] = YouAuthCrypto.CipherAesGcm;
        return ($"https://{identity}{authorizePath}?" +
                string.Join("&", query.Select(q => $"{q.Key}={Uri.EscapeDataString(q.Value)}")), state);
    }

    /// <summary>
    /// Finishes the login the identity's callback reports: takes the state (once, if it has not expired), derives
    /// the exchange secret, trades its digest for the token and opens it.
    /// </summary>
    public async Task<UpgradeLoginResult> CompleteAsync(string? state, string? publicKey, string? salt, string? error,
        string? errorDescription)
    {
        var done = await CompleteAsync(false, state, publicKey, salt, error, errorDescription);
        return new UpgradeLoginResult(done.Identity, done.HostHint, done.Error, done.BegunAt);
    }

    /// <summary>As <see cref="CompleteAsync(string?, string?, string?, string?, string?)"/>, for a login begun as an app</summary>
    public Task<YouAuthAppResult> CompleteAppAsync(string? state, string? publicKey, string? salt, string? error,
        string? errorDescription) => CompleteAsync(true, state, publicKey, salt, error, errorDescription);

    private async Task<YouAuthAppResult> CompleteAsync(bool app, string? state, string? publicKey, string? salt, string? error,
        string? errorDescription)
    {
        var login = string.IsNullOrEmpty(state) || state.StartsWith(AppStatePrefix, StringComparison.Ordinal) != app
            ? null
            : await store.TakeAsync(state, time.GetUtcNow().ToUnixTimeMilliseconds());

        if (!string.IsNullOrEmpty(error))
        {
            logger.LogInformation("YouAuth for {identity} came back with {error}: {description}",
                login?.Identity ?? "(unknown)", ForLog(error), ForLog(errorDescription));
            return YouAuthAppResult.Failed(error == "cancelled-by-user"
                ? "You cancelled signing in."
                // Without a sign-in of ours, anyone can have written the link: its text is not shown as ours
                : login == null ? Expired
                : "Your identity did not let you sign in" + (string.IsNullOrWhiteSpace(errorDescription) ? "." : $": {errorDescription}"));
        }

        if (login == null)
        {
            return YouAuthAppResult.Failed(Expired);
        }

        if (string.IsNullOrEmpty(publicKey) || string.IsNullOrEmpty(salt))
        {
            return YouAuthAppResult.Failed("Your identity's answer was incomplete. Please start again.");
        }

        try
        {
            using var key = YouAuthCrypto.NewKey();
            key.ImportECPrivateKey(_keyProtector.Unprotect(Convert.FromBase64String(login.ProtectedPrivateKey)), out _);
            var exchangeSecret = YouAuthCrypto.ExchangeSecret(key, publicKey, Convert.FromBase64String(salt));

            using var response = await httpClientFactory.CreateClient(HttpClientName).PostAsJsonAsync(
                $"https://{login.Identity}/api/{(app ? "v2" : "owner/v1")}/youauth/token",
                new Dictionary<string, string> { ["secret_digest"] = YouAuthCrypto.SecretDigest(exchangeSecret) });
            if (response.StatusCode != HttpStatusCode.OK)
            {
                logger.LogWarning("YouAuth token exchange with {identity} answered {status}", login.Identity, (int)response.StatusCode);
                return YouAuthAppResult.Failed("Your identity did not confirm the sign-in. Please start again.");
            }

            var token = await response.Content.ReadFromJsonAsync<TokenResponse>(JsonSerializerOptions.Web)
                        ?? throw new CryptographicException("No token");

            // Opening both fields authenticates them: GCM fails on a wrong key or any changed byte
            var sharedSecret = YouAuthCrypto.OpenGcm(token.Cipher, exchangeSecret,
                Convert.FromBase64String(token.Base64SharedSecretIv ?? ""),
                Convert.FromBase64String(token.Base64SharedSecretCipher ?? ""));
            var clientAuthToken = YouAuthCrypto.OpenGcm(token.Cipher, exchangeSecret,
                Convert.FromBase64String(token.Base64ClientAuthTokenIv ?? ""),
                Convert.FromBase64String(token.Base64ClientAuthTokenCipher ?? ""));

            logger.LogInformation("{identity} signed in{as}", login.Identity, app ? " for the chat alerts" : " to the upgrade page");
            return new YouAuthAppResult(login.Identity, login.HostHint, Convert.ToBase64String(clientAuthToken), sharedSecret, null,
                login.ExpiresAt - (long)StateLifetime.TotalMilliseconds);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or JsonException or HttpRequestException
                                      or TaskCanceledException or KeyNotFoundException or InvalidOperationException)
        {
            // Not the exception itself: its message can have text from the identity's server in it, which can be anyone's
            logger.LogWarning("YouAuth sign-in for {identity} failed: {exception} {message}", login.Identity,
                e.GetType().Name, ForLog(e.Message));
            return YouAuthAppResult.Failed("We could not confirm the sign-in with your identity. Please start again.");
        }
    }

    private const string Expired = "This sign-in link has expired or was already used. Please start again.";

    // Anyone can send this text: it must not look like a line of its own, or like an alert of the sign-up guard
    private static string? ForLog(string? text)
    {
        var line = string.Concat((text ?? "").Take(200).Select(c => char.IsControl(c) ? ' ' : c));
        return line.Replace(SignupGuardService.AlertMarker, "(marker)", StringComparison.OrdinalIgnoreCase)
            .Replace(SignupGuardService.ReportMarker, "(marker)", StringComparison.OrdinalIgnoreCase);
    }

    private record TokenResponse(
        string? Base64SharedSecretCipher,
        string? Base64SharedSecretIv,
        string? Base64ClientAuthTokenCipher,
        string? Base64ClientAuthTokenIv,
        string? Cipher);
}

/// <summary>A YouAuth login in progress, under its state</summary>
public record YouAuthLoginState(string Identity, string? HostHint, string ProtectedPrivateKey, long ExpiresAt);

/// <summary>
/// YouAuth logins in progress, and the data-protection keys that seal them and the upgrade page's session cookie,
/// in the same SQLite file as the codes, so both survive a restart; and when each identity last signed out
/// </summary>
public class YouAuthLoginStore : IXmlRepository
{
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly Lock _initializeLock = new();
    private bool _initialized;

    public YouAuthLoginStore(string databasePath)
    {
        _databasePath = databasePath;
        _connectionString = Sqlite.ConnectionString(databasePath);
    }

    public async Task SaveAsync(string state, string identity, string? hostHint, string protectedPrivateKey,
        long expiresAt, long now)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM youauth_logins WHERE expires_at <= @now;
            INSERT INTO youauth_logins (state, identity, host_hint, private_key, expires_at)
            VALUES (@state, @identity, @hostHint, @privateKey, @expiresAt);
            """;
        command.Parameters.AddWithValue("@now", now);
        command.Parameters.AddWithValue("@state", state);
        command.Parameters.AddWithValue("@identity", identity);
        command.Parameters.AddWithValue("@hostHint", (object?)hostHint ?? DBNull.Value);
        command.Parameters.AddWithValue("@privateKey", protectedPrivateKey);
        command.Parameters.AddWithValue("@expiresAt", expiresAt);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// The login under this state, removed so it cannot be used again; null when there is none or it expired
    /// </summary>
    public async Task<YouAuthLoginState?> TakeAsync(string state, long now)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM youauth_logins WHERE state = @state
            RETURNING identity, host_hint, private_key, expires_at;
            """;
        command.Parameters.AddWithValue("@state", state);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync() || reader.GetInt64(3) <= now)
        {
            return null;
        }
        return new YouAuthLoginState(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2),
            reader.GetInt64(3));
    }

    //
    // Signing out
    //

    /// <summary>Ends every sign-in the identity has made until now, in every browser</summary>
    public async Task SignOutAsync(string identity, long now)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO sign_outs (identity, signed_out_at) VALUES (@identity, @now)
            ON CONFLICT (identity) DO UPDATE SET signed_out_at = MAX(signed_out_at, excluded.signed_out_at);
            """;
        command.Parameters.AddWithValue("@identity", identity);
        command.Parameters.AddWithValue("@now", now);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>When the identity last signed out, in unix ms; null when it never has</summary>
    public long? SignedOutAt(string identity)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT signed_out_at FROM sign_outs WHERE identity = @identity;";
        command.Parameters.AddWithValue("@identity", identity);
        return command.ExecuteScalar() as long?;
    }

    //
    // IXmlRepository: data-protection keys
    //

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT xml FROM data_protection_keys;";
        using var reader = command.ExecuteReader();
        var elements = new List<XElement>();
        while (reader.Read())
        {
            elements.Add(XElement.Parse(reader.GetString(0)));
        }
        return elements;
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO data_protection_keys (name, xml) VALUES (@name, @xml);";
        command.Parameters.AddWithValue("@name", friendlyName);
        command.Parameters.AddWithValue("@xml", element.ToString(SaveOptions.DisableFormatting));
        command.ExecuteNonQuery();
    }

    //

    private SqliteConnection Open()
    {
        Initialize();
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    // Creates the tables on first use, next to the codes'
    private void Initialize()
    {
        if (_initialized)
        {
            return;
        }

        lock (_initializeLock)
        {
            if (_initialized)
            {
                return;
            }

            var directory = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS youauth_logins (
                    state TEXT PRIMARY KEY,
                    identity TEXT NOT NULL,
                    host_hint TEXT NULL,
                    private_key TEXT NOT NULL,
                    expires_at INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS data_protection_keys (
                    name TEXT PRIMARY KEY,
                    xml TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS sign_outs (
                    identity TEXT PRIMARY KEY,
                    signed_out_at INTEGER NOT NULL
                );
                """;
            command.ExecuteNonQuery();
            _initialized = true;
        }
    }
}
