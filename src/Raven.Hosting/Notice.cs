using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Raven.Hosting;

/// <summary>
/// Back to a page, saying what was done or why not (?done=, ?error=). The text is sealed in the address, so a link made
/// anywhere else shows nothing on our pages.
/// </summary>
public sealed class Notice(string path, string? done = null, string? error = null) : IResult
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public Task ExecuteAsync(HttpContext context)
    {
        var (key, text) = done != null ? ("done", done) : ("error", error);
        if (text == null)
        {
            return Results.Redirect(path).ExecuteAsync(context);
        }
        // The message goes in the query, before any #anchor, which stays at the end
        var hash = path.IndexOf('#');
        var (address, anchor) = hash < 0 ? (path, "") : (path[..hash], path[hash..]);
        var sealedText = Uri.EscapeDataString(Protector(context).Protect(text, Lifetime));
        return Results.Redirect($"{address}{(address.Contains('?') ? '&' : '?')}{key}={sealedText}{anchor}")
            .ExecuteAsync(context);
    }

    /// <summary>The text of a ?done= or ?error= we sealed; null for none, or one made elsewhere or too old</summary>
    public static string? Read(HttpContext context, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        try
        {
            return Protector(context).Unprotect(value);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    // Made once for each key ring (one per app, a few in tests)
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IDataProtectionProvider,
        ITimeLimitedDataProtector> Protectors = new();

    private static ITimeLimitedDataProtector Protector(HttpContext context) =>
        Protectors.GetValue(context.RequestServices.GetRequiredService<IDataProtectionProvider>(),
            provider => provider.CreateProtector("notice").ToTimeLimitedDataProtector());
}
