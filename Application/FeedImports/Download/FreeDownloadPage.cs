using System.Globalization;
using System.Text.RegularExpressions;
using Domain.FeedImports;
using Domain.Primitives;
using HtmlAgilityPack;

namespace Application.FeedImports.Download;

// The form to post next on a free download page (XFileSharing pages: dailyuploads.net...), and the countdown
// to wait before posting it.
public sealed record FreeDownloadForm(IReadOnlyList<KeyValuePair<string, string>> Fields, int WaitSeconds);

// Why the host shows a page instead of the next step: a wait before the next download, a download limit,
// or its message (null when none is found).
public sealed record FreeDownloadRefusal(TimeSpan? Wait, bool IsLimit, string? Message);

// Reads the free download pages of a host: "Free Download" (op=download1), then "Create Download Link"
// (op=download2) once the countdown is over.
public static partial class FreeDownloadPage
{
    private const int MaxMessageLength = 200;

    // Elements holding the message of an XFileSharing page (<div class="err">, Bootstrap alerts).
    private const string MessageXPath = "//*[contains(concat(' ', normalize-space(@class), ' '), ' err ') or contains(@class, 'alert')]";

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

    public static FreeDownloadRefusal ReadRefusal(string? html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html ?? string.Empty);
        var root = document.DocumentNode;
        foreach (var code in root.SelectNodes("//script | //style | //noscript")?.ToList() ?? [])
        {
            code.Remove();
        }

        var waitText = TextOfElementMatching(root, WaitRegex());
        var limitText = waitText is null ? TextOfElementMatching(root, LimitRegex()) : null;
        var message = root.SelectNodes(MessageXPath)?.Select(n => Normalize(n.InnerText)).FirstOrDefault(t => t.Length > 0)
                      ?? waitText
                      ?? limitText;
        return new FreeDownloadRefusal(waitText is null ? null : ToWait(WaitRegex().Match(waitText)), limitText is not null,
            message is { Length: > MaxMessageLength } ? message[..MaxMessageLength] : message);
    }

    // Text of the element whose own text matches ("You have to wait <b>2 minutes</b>": the whole sentence).
    private static string? TextOfElementMatching(HtmlNode root, Regex regex)
    {
        var node = root.SelectNodes("//text()[normalize-space()]")?.FirstOrDefault(n => regex.IsMatch(HtmlEntity.DeEntitize(n.InnerText)));
        return node is null ? null : Normalize((node.ParentNode ?? node).InnerText);
    }

    private static TimeSpan? ToWait(Match match)
    {
        static int Read(Group group) =>
            group.Success ? int.Parse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture) : 0;

        var wait = new TimeSpan(Read(match.Groups["h"]), Read(match.Groups["m"]), Read(match.Groups["s"]));
        return wait > TimeSpan.Zero ? wait : null;
    }

    private static string Normalize(string text) =>
        WhitespaceRegex().Replace(HtmlEntity.DeEntitize(text), " ").Trim();

    // "You have to wait 2 minutes, 30 seconds till next download" (XFileSharing).
    [GeneratedRegex(@"You have to wait\s*(?:(?<h>\d{1,2})\s*hours?)?[\s,]*(?:(?<m>\d{1,2})\s*minutes?)?[\s,]*(?:(?<s>\d{1,2})\s*seconds?)?",
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WaitRegex();

    // "You have reached the download-limit: 5000 Mb for last 1 days" (XFileSharing).
    [GeneratedRegex(@"download[- ]limit|reached the (?:daily )?limit", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LimitRegex();

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WhitespaceRegex();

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
