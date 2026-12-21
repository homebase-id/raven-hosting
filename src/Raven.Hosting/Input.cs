namespace Raven.Hosting;

/// <summary>What a form field says, as the pages read it</summary>
public static class Input
{
    /// <summary>Trimmed; null when nothing but spaces was typed</summary>
    public static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
