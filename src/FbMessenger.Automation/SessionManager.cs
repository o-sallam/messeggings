using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace FbMessenger.Automation;

/// <summary>Thrown when there is no valid Facebook session and no window can be opened to log in.</summary>
public class NotLoggedInException : Exception
{
    public NotLoggedInException(string message) : base(message) { }
}

/// <summary>
/// Owns the Facebook browser profile. Cookies live in a persistent Chromium profile directory.
/// Unlike a storageState JSON file, the profile also keeps IndexedDB (needed by Messenger E2EE chats),
/// so the login is only needed once: later runs reuse the profile headlessly.
/// </summary>
public class SessionManager
{
    internal const string FacebookHome = "https://www.facebook.com/";
    internal const string LoginUrl = "https://www.facebook.com/login";

    // c_user and xs are only set after a successful Facebook login.
    private static readonly string[] SessionCookies = { "c_user", "xs" };

    private const string UserAgent =
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/160.0.0.0 Safari/537.36";

    private readonly bool _headless;
    private readonly bool _windowLoginAllowed;
    private readonly TimeSpan _loginTimeout;
    private readonly ILogger<SessionManager> _logger;

    public SessionManager(IConfiguration configuration, ILogger<SessionManager> logger)
    {
        _logger = logger;
        _headless = configuration.GetValue("Facebook:Headless", true);
        _loginTimeout = TimeSpan.FromSeconds(configuration.GetValue("Facebook:LoginTimeoutSeconds", 180));

        StateDir = Path.GetFullPath(configuration["Facebook:StateDir"] ?? "state");
        UserDataDir = Path.GetFullPath(configuration["Facebook:UserDataDir"] ?? Path.Combine(StateDir, "chrome-profile"));

        // Auto: open a login window only when there is a display (a desktop). Api: never (servers, Docker).
        var loginMode = configuration["Facebook:LoginMode"] ?? "Auto";
        _windowLoginAllowed =
            loginMode.Equals("Window", StringComparison.OrdinalIgnoreCase) ||
            (loginMode.Equals("Auto", StringComparison.OrdinalIgnoreCase) && HasDisplay());

        _logger.LogInformation("Facebook state dir: {StateDir}, profile: {Profile}, window login: {Window}",
            StateDir, UserDataDir, _windowLoginAllowed);
    }

    /// <summary>Folder for the profile, the daily send count and error screenshots.</summary>
    public string StateDir { get; }

    public string UserDataDir { get; }

    /// <summary>
    /// Only one browser can use the profile at a time. Sends and API logins both take this gate
    /// before launching Chromium.
    /// </summary>
    public SemaphoreSlim ProfileGate { get; } = new(1, 1);

    /// <summary>
    /// Returns a browser context logged in to Facebook. Uses the saved profile headlessly.
    /// Without a valid login it opens a visible window when a display exists; otherwise it throws
    /// <see cref="NotLoggedInException"/>. The caller must hold <see cref="ProfileGate"/> and close the context.
    /// </summary>
    public async Task<IBrowserContext> OpenAuthenticatedContextAsync(IPlaywright playwright)
    {
        var context = await LaunchAsync(playwright, _headless);
        try
        {
            if (await IsLoggedInAsync(context))
            {
                _logger.LogInformation("✅ Saved Facebook session is valid");
                return context;
            }

            if (!_windowLoginAllowed)
            {
                throw new NotLoggedInException(
                    "Not logged in to Facebook. Start a login with POST /api/session/login.");
            }

            if (_headless)
            {
                _logger.LogWarning("⚠️ No valid Facebook session in {Dir}. Opening a visible window for a one-time login...", UserDataDir);
                await context.CloseAsync();
                context = await LaunchAsync(playwright, headless: false);
            }
            else
            {
                _logger.LogWarning("⚠️ No valid Facebook session. Log in in the opened browser window...");
            }

            await WaitForManualLoginAsync(context);
            _logger.LogInformation("✅ Login detected. Session saved to {Dir}", UserDataDir);
            return context;
        }
        catch
        {
            await context.CloseAsync();
            throw;
        }
    }

    /// <summary>
    /// Checks the saved session headlessly. Returns whether it is logged in and which page it acts as (if any).
    /// The caller must hold <see cref="ProfileGate"/>.
    /// </summary>
    public async Task<(bool LoggedIn, string? ActingAsPageId)> CheckSessionAsync(IPlaywright playwright)
    {
        var context = await LaunchAsync(playwright, headless: true);
        try
        {
            var loggedIn = await IsLoggedInAsync(context);
            var cookies = await context.CookiesAsync(new[] { FacebookHome });
            return (loggedIn, cookies.FirstOrDefault(c => c.Name == "i_user")?.Value);
        }
        finally
        {
            await context.CloseAsync();
        }
    }

    /// <summary>Deletes the saved profile, which logs the account out. The caller must hold <see cref="ProfileGate"/>.</summary>
    public void DeleteProfile()
    {
        if (Directory.Exists(UserDataDir))
        {
            Directory.Delete(UserDataDir, recursive: true);
            _logger.LogInformation("Deleted Facebook profile {Dir}", UserDataDir);
        }
    }

    internal async Task<IBrowserContext> LaunchAsync(IPlaywright playwright, bool headless)
    {
        Directory.CreateDirectory(UserDataDir);
        RemoveStaleProfileLocks();
        _logger.LogInformation("Launching Chromium (headless: {Headless}), profile: {Dir}", headless, UserDataDir);

        return await playwright.Chromium.LaunchPersistentContextAsync(UserDataDir, new()
        {
            Headless = headless,
            // The "chromium" channel is full Chromium's new headless mode. It looks much more like a
            // normal browser to Facebook than the default headless shell.
            Channel = headless ? "chromium" : null,
            // Chromium still puts "HeadlessChrome" in its default UA. Replace it with a normal Chrome UA
            // whose major version matches the bundled Chromium (160).
            UserAgent = UserAgent,
            Args = new[]
            {
                "--disable-blink-features=AutomationControlled",
                // Docker gives /dev/shm only 64 MB by default, which crashes Chromium tabs.
                "--disable-dev-shm-usage"
            },
            ViewportSize = new ViewportSize { Width = 1280, Height = 800 },
            Locale = "ar-EG",
            TimezoneId = "Africa/Cairo"
        });
    }

    /// <summary>
    /// If a container is killed while Chromium is open, its lock files stay in the profile on the volume. The next
    /// container has a different hostname, so Chromium treats the profile as in use and refuses to start.
    /// Only one browser ever uses this profile (ProfileGate, one replica), so leftover locks are always stale.
    /// </summary>
    private void RemoveStaleProfileLocks()
    {
        foreach (var name in new[] { "SingletonLock", "SingletonSocket", "SingletonCookie" })
        {
            var path = Path.Combine(UserDataDir, name);
            try
            {
                if (File.Exists(path) || new FileInfo(path).LinkTarget is not null)
                {
                    File.Delete(path); // deletes the symlink itself, not its target
                    _logger.LogInformation("Removed stale Chromium lock {Name}", name);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove stale Chromium lock {Name}", name);
            }
        }
    }

    private async Task<bool> IsLoggedInAsync(IBrowserContext context)
    {
        if (!await HasSessionCookiesAsync(context))
        {
            return false;
        }

        // Cookies can outlive the server-side session, so confirm Facebook still lets us in.
        var page = await GetPageAsync(context);
        await page.GotoAsync(FacebookHome, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });
        await page.WaitForTimeoutAsync(3000); // allow client-side redirects to /login to happen

        return !IsLoginOrChallenge(page.Url);
    }

    private async Task WaitForManualLoginAsync(IBrowserContext context)
    {
        var page = await GetPageAsync(context);
        await page.GotoAsync(LoginUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });

        var deadline = DateTime.UtcNow + _loginTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsLoginOrChallenge(page.Url) && await HasSessionCookiesAsync(context))
            {
                return;
            }

            await page.WaitForTimeoutAsync(2000);
        }

        throw new TimeoutException($"Facebook login was not completed within {_loginTimeout.TotalSeconds:0} seconds.");
    }

    internal static async Task<bool> HasSessionCookiesAsync(IBrowserContext context)
    {
        var cookies = await context.CookiesAsync(new[] { FacebookHome });
        return SessionCookies.All(name => cookies.Any(c => c.Name == name));
    }

    /// <summary>True for the login page and for security challenges (checkpoint, two-step verification, auth_platform).</summary>
    internal static bool IsLoginOrChallenge(string url) =>
        url.Contains("/login", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/checkpoint", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("two_step_verification", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/auth_platform", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("two_factor", StringComparison.OrdinalIgnoreCase);

    internal static async Task<IPage> GetPageAsync(IBrowserContext context) =>
        context.Pages.FirstOrDefault() ?? await context.NewPageAsync();

    private static bool HasDisplay() =>
        !OperatingSystem.IsLinux() ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
}
