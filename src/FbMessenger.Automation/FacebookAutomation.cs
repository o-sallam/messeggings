using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace FbMessenger.Automation;

public class FacebookAutomation
{
    private const string FacebookHome = "https://www.facebook.com";

    // Accessible name of the "Switch Now" button on a Page's profile (English and Arabic UI).
    // Anchored on purpose: an unanchored match also hits the banner text ("يمكنك التبديل إلى صفحة...")
    // and the top-bar control ("التبديل إلى صفحة أو ملف شخصي آخر"), and clicking those never switches.
    private static readonly Regex SwitchControlName =
        new(@"^\s*(switch now|تبديل الآن|التبديل الآن)\s*$", RegexOptions.IgnoreCase);

    private const string ComposerSelector =
        "div[aria-label='Message'][contenteditable='true'], " +
        "div[aria-label='رسالة'][contenteditable='true'], " +
        "div[contenteditable='true'][role='textbox'], " +
        "div[data-lexical-editor='true']";

    private readonly SessionManager _sessionManager;
    private readonly ILogger<FacebookAutomation> _logger;
    private readonly PacingOptions _pacing;
    private readonly SendPacer _pacer;

    public FacebookAutomation(SessionManager sessionManager, IConfiguration configuration, ILogger<FacebookAutomation> logger)
    {
        _sessionManager = sessionManager;
        _logger = logger;
        _pacing = configuration.GetSection("Facebook:Pacing").Get<PacingOptions>() ?? new PacingOptions();
        _pacer = new SendPacer(_pacing, sessionManager.StateDir, logger);
    }

    /// <summary>
    /// Sends a message from the personal account, or as the page when pageId is set.
    /// Throws if it cannot finish. A page request never falls back to the personal account.
    /// timeoutSec is a ceiling for page loads and is clamped to 10-120 seconds.
    /// </summary>
    public async Task SendMessageAsync(string pageId, string recipientId, string message, int timeoutSec = 60)
    {
        timeoutSec = Math.Clamp(timeoutSec, 10, 120);

        var identity = string.IsNullOrEmpty(pageId) ? "personal account" : $"page {pageId}";
        _logger.LogInformation("Sending message to {RecipientId} as {Identity}", recipientId, identity);

        // Check the daily cap and wait out the gap before opening a browser.
        _pacer.EnsureDailyQuota();
        await _pacer.WaitForGapAsync();

        // An API login holds the profile while it waits for approval or a code; don't queue behind it.
        if (!await _sessionManager.ProfileGate.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            throw new InvalidOperationException(
                "A Facebook login is in progress. Finish or cancel it with /api/session first.");
        }

        try
        {
            await SendWithProfileAsync(pageId, recipientId, message, timeoutSec);
        }
        finally
        {
            _sessionManager.ProfileGate.Release();
        }
    }

    private async Task SendWithProfileAsync(string pageId, string recipientId, string message, int timeoutSec)
    {
        using var playwright = await Playwright.CreateAsync();
        var context = await _sessionManager.OpenAuthenticatedContextAsync(playwright);
        var page = await GetPageAsync(context);

        try
        {
            if (!string.IsNullOrEmpty(pageId))
            {
                await SwitchToPageAsync(context, page, pageId);
            }
            else
            {
                // The profile remembers the last page it switched to. Without a pageId the caller expects
                // the personal account, so refuse instead of silently sending as the page.
                var actingAs = await GetCookieValueAsync(context, "i_user");
                if (!string.IsNullOrEmpty(actingAs))
                {
                    throw new InvalidOperationException(
                        $"The session is acting as page {actingAs}. Pass that pageId to send as the page; " +
                        "sending from the personal account after a page switch is not supported yet.");
                }
            }

            await OpenConversationAsync(page, recipientId, timeoutSec);
            await TypeAndSendAsync(page, message);

            _logger.LogInformation("✅ Message sent successfully!");
        }
        catch
        {
            await SaveErrorScreenshotAsync(page);
            throw;
        }
        finally
        {
            await context.CloseAsync();
        }
    }

    private async Task SwitchToPageAsync(IBrowserContext context, IPage page, string pageId)
    {
        // Facebook records the acting identity in the i_user cookie. If it already points at the page, nothing to do.
        if (await GetCookieValueAsync(context, "i_user") == pageId)
        {
            _logger.LogInformation("Already acting as page {PageId}", pageId);
            return;
        }

        _logger.LogInformation("Switching to page {PageId}...", pageId);
        await page.GotoAsync($"{FacebookHome}/profile.php?id={pageId}",
            new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });

        var switchControl = page.GetByRole(AriaRole.Button, new() { NameRegex = SwitchControlName })
            .Or(page.GetByRole(AriaRole.Link, new() { NameRegex = SwitchControlName }))
            .First;

        try
        {
            await switchControl.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 15000 });
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException(
                $"No 'Switch' control found for page {pageId}. The logged-in account must be an admin of that page.");
        }

        await switchControl.ClickAsync(new() { Timeout = 15000 });

        // Facebook updates the i_user cookie shortly after the click; poll for it instead of a fixed wait.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        string? actingAs = null;
        while (DateTime.UtcNow < deadline)
        {
            actingAs = await GetCookieValueAsync(context, "i_user");
            if (actingAs == pageId)
            {
                break;
            }

            await page.WaitForTimeoutAsync(1000);
        }

        if (actingAs != pageId)
        {
            throw new InvalidOperationException(
                $"Clicked Switch, but the session is not acting as page {pageId} (i_user={actingAs ?? "none"}).");
        }

        _logger.LogInformation("✅ Now acting as page {PageId}", pageId);
    }

    private async Task OpenConversationAsync(IPage page, string recipientId, int timeoutSec)
    {
        var urls = new[]
        {
            $"{FacebookHome}/messages/t/{recipientId}",
            $"{FacebookHome}/messages/e2ee/t/{recipientId}"
        };

        foreach (var url in urls)
        {
            _logger.LogInformation("Opening conversation: {Url}", url);
            await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeoutSec * 1000 });

            if (await WaitForComposerAsync(page, Math.Min(timeoutSec, 30)))
            {
                return;
            }

            _logger.LogWarning("Message box not found at {Url}, trying next URL...", url);
        }

        throw new InvalidOperationException("Could not find the message box for this conversation.");
    }

    private static async Task<bool> WaitForComposerAsync(IPage page, int timeoutSec)
    {
        try
        {
            await page.Locator(ComposerSelector).First.WaitForAsync(new()
            {
                State = WaitForSelectorState.Visible,
                Timeout = timeoutSec * 1000
            });
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private async Task TypeAndSendAsync(IPage page, string message)
    {
        var composer = page.Locator(ComposerSelector).First;

        await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
        await composer.ClickAsync();
        await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);

        // Type one character at a time with a random delay, instead of filling the whole text at once.
        foreach (var rune in message.EnumerateRunes())
        {
            if (rune.Value == '\n')
            {
                // A plain Enter would send the message early, so a newline becomes Shift+Enter.
                await composer.PressAsync("Shift+Enter");
            }
            else if (rune.Value != '\r')
            {
                await composer.PressSequentiallyAsync(rune.ToString());
            }

            await Human.PauseAsync(_pacing.KeyDelayMinMs, _pacing.KeyDelayMaxMs);
        }

        await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
        await composer.PressAsync("Enter");
        _pacer.RecordSent();

        // Give the send time to finish before the browser closes.
        await Human.PauseAsync(2000, 4000);
    }

    private static async Task<string?> GetCookieValueAsync(IBrowserContext context, string name)
    {
        var cookies = await context.CookiesAsync(new[] { FacebookHome });
        return cookies.FirstOrDefault(c => c.Name == name)?.Value;
    }

    private async Task SaveErrorScreenshotAsync(IPage page)
    {
        try
        {
            Directory.CreateDirectory(_sessionManager.StateDir);
            var path = Path.Combine(_sessionManager.StateDir, $"error-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            await page.ScreenshotAsync(new() { Path = path });
            _logger.LogInformation("Screenshot saved to {Path}", path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save error screenshot");
        }
    }

    private static async Task<IPage> GetPageAsync(IBrowserContext context) =>
        context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
}
