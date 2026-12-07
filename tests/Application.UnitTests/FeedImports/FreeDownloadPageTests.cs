using Application.FeedImports.Download;
using Domain.FeedImports;

namespace Application.UnitTests.FeedImports;

public class FreeDownloadPageTests
{
    // Shape of the dailyuploads.net pages (2026-12-06): CSS mentions the captcha classes without any captcha.
    private const string StartPage = """
        <html><head><style>.captcha_code{width:100%} .captcha-field{display:block}</style></head><body>
        <Form method="POST" action=''>
          <input type="hidden" name="op" value="download1">
          <input type="hidden" name="usr_login" value="">
          <input type="hidden" name="id" value="r4o2q99kc0bp">
          <input type="hidden" name="fname" value="Buck &amp; Danny.cbz">
          <input type="hidden" name="referer" value="">
          <button type="submit" class="du-dl-opt is-prem" name="method_premium" value="Premium Download">Premium</button>
          <button type="submit" class="du-dl-opt is-free" name="method_free" value="Free Download">Free</button>
        </Form></body></html>
        """;

    private const string CountdownPage = """
        <html><body>
        <form name="F29" method="POST" action="" id="F29">
          <input type="hidden" name="op" value="download2">
          <input type="hidden" name="id" value="r4o2q99kc0bp">
          <input type="hidden" name="rand" value="">
          <input type="hidden" name="method_free" value="Free Download">
          <input type="hidden" name="method_premium" value="">
          <input type="hidden" id="adblock_detected" name="adblock_detected">
          <span id="countdown">Seconds remaining: <span class="seconds">60</span></span>
          <button id="downloadbtn" class="downloadbtn">Create Download Link</button>
        </form></body></html>
        """;

    [Fact]
    public void ReadForm_Should_ReturnTheFieldsOfTheFreeDownloadButton_WhenTheStartPageIsServed()
    {
        var form = FreeDownloadPage.ReadForm(StartPage, FreeDownloadPage.StartOp);

        form.IsSuccess.Should().BeTrue();
        form.Value!.Fields.Should().Equal(
            new KeyValuePair<string, string>("op", "download1"),
            new KeyValuePair<string, string>("usr_login", ""),
            new KeyValuePair<string, string>("id", "r4o2q99kc0bp"),
            new KeyValuePair<string, string>("fname", "Buck & Danny.cbz"),
            new KeyValuePair<string, string>("referer", ""),
            new KeyValuePair<string, string>("method_free", "Free Download"));
        form.Value.WaitSeconds.Should().Be(0);
    }

    [Fact]
    public void ReadForm_Should_ReturnTheCountdownAndTheLinkFields_WhenTheCountdownPageIsServed()
    {
        var form = FreeDownloadPage.ReadForm(CountdownPage, FreeDownloadPage.LinkOp);

        form.IsSuccess.Should().BeTrue();
        form.Value!.WaitSeconds.Should().Be(60);
        form.Value.Fields.Should().Equal(
            new KeyValuePair<string, string>("op", "download2"),
            new KeyValuePair<string, string>("id", "r4o2q99kc0bp"),
            new KeyValuePair<string, string>("rand", ""),
            new KeyValuePair<string, string>("method_free", "Free Download"),
            new KeyValuePair<string, string>("method_premium", ""),
            new KeyValuePair<string, string>("adblock_detected", "0"));
    }

    [Theory]
    [InlineData("<input type=\"text\" name=\"code\" class=\"captcha_code\">")]
    [InlineData("<div class=\"g-recaptcha\" data-sitekey=\"k\"></div>")]
    [InlineData("<div class=\"h-captcha\"></div>")]
    [InlineData("<div class=\"cf-turnstile\"></div>")]
    [InlineData("<iframe src=\"https://www.google.com/recaptcha/api2/anchor\"></iframe>")]
    public void ReadForm_Should_ReturnCaptcha_WhenThePageAsksForOne(string captcha)
    {
        var html = CountdownPage.Replace("<button", captcha + "<button", StringComparison.Ordinal);

        var form = FreeDownloadPage.ReadForm(html, FreeDownloadPage.LinkOp);

        form.Error.Should().Be(FeedImportError.FreeDownloadCaptcha);
    }

    [Fact]
    public void ReadForm_Should_ReturnFileUnavailable_WhenTheHostSaysTheFileIsGone()
    {
        var form = FreeDownloadPage.ReadForm("<html><body><h2>File Not Found</h2></body></html>", FreeDownloadPage.StartOp);

        form.Error.Should().Be(FeedImportError.DebridLinkFileUnavailable);
    }

    [Fact]
    public void ReadForm_Should_SayWhichFormIsMissing_WhenThePageChanged()
    {
        var form = FreeDownloadPage.ReadForm(StartPage, FreeDownloadPage.LinkOp);

        form.Error!.Code.Should().Be(FeedImportError.FreeDownloadFailed.Code);
        form.Error.Description.Should().Be("The free download page of the host could not be followed. (no download2 form)");
    }

    [Fact]
    public void ReadForm_Should_WaitNothing_WhenTheCountdownIsNotANumber()
    {
        var html = CountdownPage.Replace(">60<", ">soon<", StringComparison.Ordinal);

        var form = FreeDownloadPage.ReadForm(html, FreeDownloadPage.LinkOp);

        form.Value!.WaitSeconds.Should().Be(0);
    }

    [Theory]
    [InlineData("You have to wait 2 minutes, 30 seconds till next download", 0, 2, 30)]
    [InlineData("You have to wait 45 seconds till next download", 0, 0, 45)]
    [InlineData("You have to wait 1 hour, 5 minutes till next download", 1, 5, 0)]
    public void ReadRefusal_Should_ReturnTheWait_WhenTheHostAsksToWait(string message, int hours, int minutes, int seconds)
    {
        var refusal = FreeDownloadPage.ReadRefusal($"<html><body><div class=\"err\">{message}</div></body></html>");

        refusal.Wait.Should().Be(new TimeSpan(hours, minutes, seconds));
        refusal.IsLimit.Should().BeFalse();
        refusal.Message.Should().Be(message);
    }

    [Fact]
    public void ReadRefusal_Should_ReturnTheLimit_WhenTheDailyLimitIsReached()
    {
        var refusal = FreeDownloadPage.ReadRefusal("<p>Sorry. You have reached the download-limit: 5000 Mb for last 1 days</p>");

        refusal.IsLimit.Should().BeTrue();
        refusal.Wait.Should().BeNull();
        refusal.Message.Should().Be("Sorry. You have reached the download-limit: 5000 Mb for last 1 days");
    }

    [Fact]
    public void ReadRefusal_Should_FindNothing_WhenThePageHasNoMessage()
    {
        var refusal = FreeDownloadPage.ReadRefusal(StartPage + "<script>var e = 'download-limit';</script>");

        refusal.Should().Be(new FreeDownloadRefusal(null, false, null));
    }

    [Fact]
    public void ReadRefusal_Should_ShortenTheMessage_WhenItIsLong()
    {
        var refusal = FreeDownloadPage.ReadRefusal($"<div class=\"alert\">{new string('x', 300)}</div>");

        refusal.Message.Should().HaveLength(200);
    }

    [Fact]
    public void ReadRefusal_Should_IgnoreAWaitOfZero_WhenTheHostSaysSo()
    {
        FreeDownloadPage.ReadRefusal("<div class=\"err\">You have to wait 0 seconds till next download</div>").Wait.Should().BeNull();
    }

    [Fact]
    public void HasCaptcha_Should_IgnoreTheCaptchaStyles_WhenNoCaptchaIsShown()
    {
        FreeDownloadPage.HasCaptcha(StartPage).Should().BeFalse();
        FreeDownloadPage.HasCaptcha(null).Should().BeFalse();
    }
}
