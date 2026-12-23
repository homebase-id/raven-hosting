using System.Text.RegularExpressions;
using System.Web;

namespace Raven.Hosting.Tests;

public static class BrowserForms
{
    /// <summary>Posts a form as the browser showing <paramref name="page"/> would, with the page's antiforgery token</summary>
    public static async Task<HttpResponseMessage> PostFormAsync(this HttpClient browser, string path, string page,
        params (string Name, string Value)[] fields)
    {
        var token = Regex.Match(page, "name=\"(?<name>__RequestVerificationToken)\" value=\"(?<value>[^\"]+)\"");
        Assert.That(token.Success, Is.True, "the page has an antiforgery token");
        var form = fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value))
            .Append(new(token.Groups["name"].Value, HttpUtility.HtmlDecode(token.Groups["value"].Value)));
        return await browser.PostAsync(path, new FormUrlEncodedContent(form));
    }
}
