using System.Globalization;
using Domain.FeedImports;
using Domain.Primitives;
using HtmlAgilityPack;

namespace Application.FeedImports.Download;

// The form to post next on a free download page (XFileSharing pages: dailyuploads.net...), and the countdown
// to wait before posting it.
public sealed record FreeDownloadForm(IReadOnlyList<KeyValuePair<string, string>> Fields, int WaitSeconds);

// Reads the free download pages of a host: "Free Download" (op=download1), then "Create Download Link"
// (op=download2) once the countdown is over.
public static class FreeDownloadPage
{
    public const string StartOp = "download1";
    public const string LinkOp = "download2";

    private const string FreeMethodField = "method_free";

    // The ads are shown to a browser: it sends 0 (the page script sets 1 when an ad blocker hid them).
    private const string AdblockField = "adblock_detected";

    private static readonly string[] s_fileGoneTexts = ["File Not Found", "file was removed", "file was deleted", "No such file"];

    // Elements of the captchas MCM never answers: XFileSharing code, reCAPTCHA, hCaptcha, Turnstile.
    private const string CaptchaXPath =
        "//input[@name='code' or @name='captcha_code' or contains(@class, 'captcha_code')]"
        + " | //*[@data-sitekey]"
        + " | //*[contains(@class, 'g-recaptcha') or contains(@class, 'h-captcha') or contains(@class, 'cf-turnstile')]"
        + " | //iframe[contains(@src, 'recaptcha') or contains(@src, 'hcaptcha') or contains(@src, 'turnstile')]";

    private const string SecondsXPath = "//*[contains(concat(' ', normalize-space(@class), ' '), ' seconds ')]";

    // op: StartOp or LinkOp, the form expected on the page.
    public static Result<FreeDownloadForm> ReadForm(string? html, string op)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(op);

        var document = new HtmlDocument();
        document.LoadHtml(html ?? string.Empty);
        var root = document.DocumentNode;
        if (HasCaptcha(root))
        {
            return FeedImportError.FreeDownloadCaptcha;
        }

        var form = root.SelectNodes("//form")?.FirstOrDefault(f => HasOp(f, op));
        if (form is null)
        {
            return IsFileGone(root)
                ? FeedImportError.DebridLinkFileUnavailable
                : new TError(FeedImportError.FreeDownloadFailed.Code, $"{FeedImportError.FreeDownloadFailed.Description} (no {op} form)");
        }

        return new FreeDownloadForm(ReadFields(form), ReadWaitSeconds(root));
    }

    public static bool HasCaptcha(string? html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html ?? string.Empty);
        return HasCaptcha(document.DocumentNode);
    }

    private static bool HasCaptcha(HtmlNode root) => root.SelectNodes(CaptchaXPath) is { Count: > 0 };

    private static bool HasOp(HtmlNode form, string op) =>
        form.SelectNodes(".//input[@name='op']")?.Any(input => input.GetAttributeValue("value", string.Empty) == op) == true;

    private static bool IsFileGone(HtmlNode root)
    {
        var text = HtmlEntity.DeEntitize(root.InnerText);
        return s_fileGoneTexts.Any(gone => text.Contains(gone, StringComparison.OrdinalIgnoreCase));
    }

    // The fields a browser posts when the Free Download button is clicked: every named input except the other
    // submit buttons (Premium Download), plus that button.
    private static List<KeyValuePair<string, string>> ReadFields(HtmlNode form)
    {
        var fields = new List<KeyValuePair<string, string>>();
        foreach (var node in form.SelectNodes(".//input[@name] | .//button[@name]") ?? Enumerable.Empty<HtmlNode>())
        {
            var name = node.GetAttributeValue("name", string.Empty);
            var type = node.GetAttributeValue("type", node.Name == "button" ? "submit" : "text");
            var isButton = type.Equals("submit", StringComparison.OrdinalIgnoreCase) || type.Equals("button", StringComparison.OrdinalIgnoreCase);
            if (isButton && name != FreeMethodField)
            {
                continue;
            }

            var value = name == AdblockField ? "0" : HtmlEntity.DeEntitize(node.GetAttributeValue("value", string.Empty));
            fields.Add(new KeyValuePair<string, string>(name, value));
        }

        return fields;
    }

    // "Seconds remaining: <span class="seconds">60</span>"; no countdown = nothing to wait.
    private static int ReadWaitSeconds(HtmlNode root)
    {
        var text = root.SelectSingleNode(SecondsXPath)?.InnerText.Trim();
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ? seconds : 0;
    }
}
