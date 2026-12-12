using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace FbMessenger.Automation;

public enum LoginState
{
    Idle,             // no login started since the API started
    InProgress,       // working: submitting the form, or waiting for Facebook to react
    ApprovalRequired, // Facebook shows a number; tap the same number in the notification on your phone
    CodeRequired,     // Facebook asks for a code; send it with POST /api/session/code
    ActionRequired,   // an unrecognized screen; check the screenshot and the button names, then click one
    LoggedIn,
    Failed,
    Cancelled,
    TimedOut
}

public sealed record LoginStatus(
    LoginState State,
    string? Message,
    string? ApprovalNumber,
    IReadOnlyList<string> Buttons,
    string? Url,
    DateTime UpdatedAtUtc);

/// <summary>
/// Logs in to Facebook without a screen, driven through the API. It fills in the login form, then watches the
/// page and reports what Facebook wants next: approve on another device (with the number shown), a code,
/// or another prompt. While a login runs it holds the browser profile, so sends wait or fail fast.
/// </summary>
public sealed class LoginService : IAsyncDisposable
{
    private static readonly Regex LoginButtonName =
        new(@"^\s*(log in|log into facebook|تسجيل الدخول)\s*$", RegexOptions.IgnoreCase);

    private static readonly Regex SubmitButtonName =
        new(@"^\s*(continue|submit|confirm|next|متابعة|استمرار|إرسال|تأكيد|التالي)\s*$", RegexOptions.IgnoreCase);

    private const string CodeInputSelector =
        "input[autocomplete='one-time-code'], input[name='approvals_code'], input[name*='code' i], " +
        "input[id*='code' i], input[inputmode='numeric'], input[type='tel'], input[type='number'], " +
        "input[type='text']:not([name='email'])";

    // Reads the challenge page: heading, the big approval number, visible buttons, and whether a code box is shown.
    private const string InspectPageScript = @"() => {
      const visible = el => {
        const r = el.getBoundingClientRect();
        const s = getComputedStyle(el);
        return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none';
      };
      const heading = [...document.querySelectorAll('h1,h2,[role=heading]')]
        .filter(visible).map(h => (h.innerText || '').trim()).find(t => t) || '';

      // The approval number is a short run of digits shown in a large font. Badges (notification counts) are small.
      let number = null, size = 0;
      for (const el of document.querySelectorAll('body *')) {
        if (el.children.length) continue;
        const t = (el.innerText || '').trim();
        if (!/^\d{1,3}$/.test(t) || !visible(el)) continue;
        const fs = parseFloat(getComputedStyle(el).fontSize) || 0;
        if (fs > size) { size = fs; number = t; }
      }
      if (size < 18) number = null;

      const codeInput = [...document.querySelectorAll('input')].filter(visible).some(i =>
        !['password','hidden','checkbox','radio','submit','search','email'].includes(i.type) && i.name !== 'email');
      const passwordVisible = [...document.querySelectorAll('input[type=password]')].some(visible);
      const buttons = [...new Set([...document.querySelectorAll('button,[role=button],[role=link],input[type=submit]')]
        .filter(visible)
        .map(b => (b.getAttribute('aria-label') || b.innerText || b.value || '').trim())
        .filter(t => t && t.length <= 60))].slice(0, 30);
      return { heading, number, codeInput, passwordVisible, buttons };
    }";

    private readonly SessionManager _session;
    private readonly ILogger<LoginService> _logger;
    private readonly TimeSpan _loginTimeout;
    private readonly SemaphoreSlim _opLock = new(1, 1); // serializes page work: the watcher vs API actions

    private IPlaywright? _playwright;
    private IBrowserContext? _context;
    private IPage? _page;
    private CancellationTokenSource? _watcherCts;
    private bool _holdsProfile;
    private DateTime _deadlineUtc;
    private DateTime _lastSubmitUtc;
    private volatile LoginStatus _status = NewStatus(LoginState.Idle, "No login started.");

    public LoginService(SessionManager session, IConfiguration configuration, ILogger<LoginService> logger)
    {
        _session = session;
        _logger = logger;
        _loginTimeout = TimeSpan.FromSeconds(configuration.GetValue("Facebook:ApiLoginTimeoutSeconds", 600));
    }

    public LoginStatus Status => _status;

    public bool IsActive => _context is not null;

    /// <summary>
    /// Starts a login with email and password. Cancels any login already running.
    /// Returns the first status Facebook gives (waits up to ~25 seconds for it).
    /// </summary>
    public async Task<LoginStatus> StartAsync(string email, string password)
    {
        await _opLock.WaitAsync();
        try
        {
            await CloseAsync(null);

            if (!await _session.ProfileGate.WaitAsync(TimeSpan.Zero))
            {
                throw new InvalidOperationException("A message is being sent right now. Try the login again in a minute.");
            }

            _holdsProfile = true;
            SetStatus(LoginState.InProgress, "Opening the login page...");

            try
            {
                _playwright = await Playwright.CreateAsync();
                _context = await _session.LaunchAsync(_playwright, headless: true);
                _page = await SessionManager.GetPageAsync(_context);
                await _page.GotoAsync(SessionManager.LoginUrl,
                    new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });
                await _page.WaitForTimeoutAsync(2500);

                if (await SessionManager.HasSessionCookiesAsync(_context) && !SessionManager.IsLoginOrChallenge(_page.Url))
                {
                    SetStatus(LoginState.LoggedIn, "Already logged in. To switch accounts, call DELETE /api/session first.");
                    await CloseAsync(null);
                    return _status;
                }

                var emailBox = _page.Locator("input[name='email']").First;
                var passwordBox = _page.Locator("input[name='pass']").First;
                await emailBox.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 15000 });

                await emailBox.ClickAsync();
                await emailBox.PressSequentiallyAsync(email, new() { Delay = Human.Between(50, 120) });
                await Human.PauseAsync(400, 1200);
                await passwordBox.ClickAsync();
                await passwordBox.PressSequentiallyAsync(password, new() { Delay = Human.Between(50, 120) });
                await Human.PauseAsync(400, 1200);

                var loginButton = _page.GetByRole(AriaRole.Button, new() { NameRegex = LoginButtonName }).First;
                if (await loginButton.IsVisibleAsync())
                {
                    await loginButton.ClickAsync();
                }
                else
                {
                    await passwordBox.PressAsync("Enter");
                }

                _logger.LogInformation("Login form submitted; watching for Facebook's response");
                _lastSubmitUtc = DateTime.UtcNow;
                _deadlineUtc = DateTime.UtcNow + _loginTimeout;
                SetStatus(LoginState.InProgress, "Login submitted. Waiting for Facebook...");

                _watcherCts = new CancellationTokenSource();
                _ = WatchAsync(_watcherCts.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Login could not be started");
                await CloseAsync(NewStatus(LoginState.Failed, $"Login could not be started: {ex.Message}"));
                throw;
            }
        }
        finally
        {
            _opLock.Release();
        }

        return await WaitWhileInProgressAsync(TimeSpan.FromSeconds(25));
    }

    /// <summary>Types a security code (SMS, authenticator app, email) into the challenge page and submits it.</summary>
    public async Task<LoginStatus> SubmitCodeAsync(string code)
    {
        await _opLock.WaitAsync();
        try
        {
            var page = RequireActivePage();
            var input = page.Locator(CodeInputSelector).Filter(new() { Visible = true }).First;
            if (!await input.IsVisibleAsync())
            {
                throw new InvalidOperationException("No code box is visible. Check GET /api/session/screenshot.");
            }

            await input.ClickAsync();
            await input.FillAsync("");
            await input.PressSequentiallyAsync(code.Trim(), new() { Delay = Human.Between(80, 160) });
            await Human.PauseAsync(500, 1200);

            var submit = page.GetByRole(AriaRole.Button, new() { NameRegex = SubmitButtonName })
                .Filter(new() { Visible = true }).First;
            if (await submit.IsVisibleAsync())
            {
                await submit.ClickAsync();
            }
            else
            {
                await input.PressAsync("Enter");
            }

            _logger.LogInformation("Security code submitted");
            _lastSubmitUtc = DateTime.UtcNow;
            SetStatus(LoginState.InProgress, "Code submitted. Waiting for Facebook...");
        }
        finally
        {
            _opLock.Release();
        }

        return await WaitWhileInProgressAsync(TimeSpan.FromSeconds(20));
    }

    /// <summary>Clicks a visible button or link by its exact name, e.g. "Try another way" or "Trust this device".</summary>
    public async Task<LoginStatus> ClickAsync(string name)
    {
        await _opLock.WaitAsync();
        try
        {
            var page = RequireActivePage();
            var exact = new Regex($@"^\s*{Regex.Escape(name.Trim())}\s*$", RegexOptions.IgnoreCase);
            var target = page.GetByRole(AriaRole.Button, new() { NameRegex = exact })
                .Or(page.GetByRole(AriaRole.Link, new() { NameRegex = exact }))
                .Or(page.GetByText(name.Trim(), new() { Exact = true }))
                .Filter(new() { Visible = true })
                .First;

            if (!await target.IsVisibleAsync())
            {
                throw new ArgumentException(
                    $"No visible button or link named '{name}'. Visible buttons: {string.Join(" | ", _status.Buttons)}");
            }

            await Human.PauseAsync(400, 1200);
            await target.ClickAsync();
            _logger.LogInformation("Clicked '{Name}' on the login page", name);
            _lastSubmitUtc = DateTime.UtcNow;
            SetStatus(LoginState.InProgress, $"Clicked '{name}'. Waiting for Facebook...");
        }
        finally
        {
            _opLock.Release();
        }

        return await WaitWhileInProgressAsync(TimeSpan.FromSeconds(20));
    }

    /// <summary>PNG of what the login browser shows now.</summary>
    public async Task<byte[]> ScreenshotAsync()
    {
        await _opLock.WaitAsync();
        try
        {
            return await RequireActivePage().ScreenshotAsync();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<LoginStatus> CancelAsync()
    {
        await _opLock.WaitAsync();
        try
        {
            if (IsActive)
            {
                await CloseAsync(NewStatus(LoginState.Cancelled, "Login cancelled."));
            }

            return _status;
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync(null);

    private async Task WatchAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, token);
                await _opLock.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (token.IsCancellationRequested || _context is null || _page is null)
                {
                    return;
                }

                if (DateTime.UtcNow > _deadlineUtc)
                {
                    _logger.LogWarning("Login timed out");
                    await CloseAsync(NewStatus(LoginState.TimedOut,
                        $"The login was not finished within {_loginTimeout.TotalMinutes:0} minutes. Start again."));
                    return;
                }

                await InspectAsync();

                if (_status.State == LoginState.LoggedIn)
                {
                    _logger.LogInformation("✅ API login finished; session saved to {Dir}", _session.UserDataDir);
                    await CloseAsync(_status); // closing the browser flushes the cookies to the profile
                    return;
                }
            }
            catch (Exception ex)
            {
                // A navigation in progress can break one inspection; the next round retries.
                _logger.LogDebug(ex, "Login page inspection failed; retrying");
            }
            finally
            {
                _opLock.Release();
            }
        }
    }

    private async Task InspectAsync()
    {
        var page = _page!;
        var url = page.Url;

        if (await SessionManager.HasSessionCookiesAsync(_context!) && !SessionManager.IsLoginOrChallenge(url))
        {
            SetStatus(LoginState.LoggedIn, "Logged in. The session is saved.", url: url);
            return;
        }

        var info = await page.EvaluateAsync<JsonElement>(InspectPageScript);
        var heading = info.GetProperty("heading").GetString();
        var number = info.GetProperty("number").ValueKind == JsonValueKind.String ? info.GetProperty("number").GetString() : null;
        var codeInput = info.GetProperty("codeInput").GetBoolean();
        var passwordVisible = info.GetProperty("passwordVisible").GetBoolean();
        var buttons = info.GetProperty("buttons").EnumerateArray().Select(b => b.GetString() ?? "").Where(b => b != "").ToList();
        var sinceSubmit = DateTime.UtcNow - _lastSubmitUtc;

        if (passwordVisible && url.Contains("/login", StringComparison.OrdinalIgnoreCase))
        {
            if (sinceSubmit < TimeSpan.FromSeconds(8))
            {
                return; // the form is still submitting
            }

            SetStatus(LoginState.ActionRequired,
                "Still on the login page: the email or password may be wrong, or Facebook shows a prompt. " +
                "Check GET /api/session/screenshot, then start the login again or click a button.",
                buttons: buttons, url: url);
        }
        else if (codeInput)
        {
            SetStatus(LoginState.CodeRequired,
                $"Facebook asks for a code{Describe(heading)}. Send it with POST /api/session/code.",
                buttons: buttons, url: url);
        }
        else if (number is not null)
        {
            SetStatus(LoginState.ApprovalRequired,
                $"Open the Facebook notification on your other device and tap {number}{Describe(heading)}.",
                number, buttons, url);
        }
        else if (sinceSubmit >= TimeSpan.FromSeconds(8))
        {
            SetStatus(LoginState.ActionRequired,
                $"Facebook shows a screen this API doesn't recognize{Describe(heading)}. " +
                "Check GET /api/session/screenshot, then POST /api/session/click with a button name.",
                buttons: buttons, url: url);
        }
    }

    private static string Describe(string? heading) => string.IsNullOrWhiteSpace(heading) ? "" : $" (\"{heading}\")";

    private IPage RequireActivePage() =>
        _page ?? throw new InvalidOperationException("No login is in progress. Start one with POST /api/session/login.");

    private async Task<LoginStatus> WaitWhileInProgressAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (_status.State == LoginState.InProgress && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500);
        }

        return _status;
    }

    /// <summary>Closes the login browser and releases the profile. Callers hold _opLock (or are disposing).</summary>
    private async Task CloseAsync(LoginStatus? finalStatus)
    {
        _watcherCts?.Cancel();
        _watcherCts = null;

        if (_context is not null)
        {
            try
            {
                await _context.CloseAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Closing the login browser failed");
            }
        }

        _context = null;
        _page = null;
        _playwright?.Dispose();
        _playwright = null;

        if (_holdsProfile)
        {
            _holdsProfile = false;
            _session.ProfileGate.Release();
        }

        if (finalStatus is not null)
        {
            _status = finalStatus;
        }
    }

    private void SetStatus(LoginState state, string message, string? number = null,
        IReadOnlyList<string>? buttons = null, string? url = null)
    {
        if (_status.State != state || _status.ApprovalNumber != number)
        {
            _logger.LogInformation("Login state: {State}{Number}", state, number is null ? "" : $" (number {number})");
        }

        _status = new LoginStatus(state, message, number, buttons ?? Array.Empty<string>(), url, DateTime.UtcNow);
    }

    private static LoginStatus NewStatus(LoginState state, string message) =>
        new(state, message, null, Array.Empty<string>(), null, DateTime.UtcNow);
}
