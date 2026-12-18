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
        var url = text == null
            ? path
            : $"{path}{(path.Contains('?') ? '&' : '?')}{key}={Uri.EscapeDataString(Protector(context).Protect(text, Lifetime))}";
        return Results.Redirect(url).ExecuteAsync(context);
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

    private static ITimeLimitedDataProtector Protector(HttpContext context) =>
        context.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("notice")
            .ToTimeLimitedDataProtector();
}
