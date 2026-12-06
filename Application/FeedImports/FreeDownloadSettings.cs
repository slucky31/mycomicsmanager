namespace Application.FeedImports;

// Hosts whose free download page MCM follows on its own (Free Download, countdown, Create Download Link)
// when Debrid-Link refuses the link (FEED422D, e.g. notDebrid). The page must not ask for a captcha.
public class FreeDownloadSettings
{
    // Hoster domains (subdomains included) whose free download page is followed; empty = never.
    public IReadOnlyList<string> Hosts { get; set; } = [];

    // Domains serving the files of those hosts once the countdown is over (subdomains included).
    public IReadOnlyList<string> DownloadHosts { get; set; } = [];

    // A page asking to wait longer is not followed.
    public TimeSpan MaxWait { get; set; } = TimeSpan.FromMinutes(2);

    // Delay the host asks between two free downloads, counted from the end of the previous one.
    public TimeSpan MinInterval { get; set; } = TimeSpan.FromMinutes(3);
}
