using System.Globalization;

namespace Raven.Hosting;

/// <summary>Unix ms as the site shows days, UTC: the one place their formats are</summary>
public static class Dates
{
    /// <summary>As people read it on the site and invoices: 23 October 2027</summary>
    public static string Day(long unixMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>As the admin pages, forms and logs have it: 2027-10-23</summary>
    public static string Iso(long unixMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
