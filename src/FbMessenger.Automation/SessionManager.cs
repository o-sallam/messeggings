using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
/// With PostgreSQL storage the folder is a working copy: it is restored from the database on startup and saved
/// back (encrypted) after a login and after browser jobs, so a redeploy keeps the login.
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
    // A used session is saved to the database at most this often (and always after a login and at shutdown).
    private static readonly TimeSpan ProfileSaveInterval = TimeSpan.FromMinutes(10);

    private readonly ILogger<SessionManager> _logger;
    private DateTime _lastProfileSaveUtc = DateTime.MinValue;

    // When Facebook last confirmed the login by loading its home page. Within VerifiedFor, a job skips that check
    // (5-8 s) and goes straight to its page; a job that lands on a login screen forgets it (ForgetVerification).
    private static readonly TimeSpan VerifiedFor = TimeSpan.FromMinutes(10);
    private DateTime _verifiedUtc = DateTime.MinValue;
    private bool _profileUsed;
    private string? _account;

    public SessionManager(IConfiguration configuration, ILogger<SessionManager> logger, StateStorage? storage = null)
    {
        _logger = logger;
        Storage = storage ?? new StateStorage(configuration, NullLogger<StateStorage>.Instance);
        _headless = configuration.GetValue("Facebook:Headless", true);
        _loginTimeout = TimeSpan.FromSeconds(configuration.GetValue("Facebook:LoginTimeoutSeconds", 180));

        StateDir = Storage.StateDir;
        UserDataDir = Path.GetFullPath(configuration["Facebook:UserDataDir"] ?? Path.Combine(StateDir, "chrome-profile"));

        // Auto: open a login window only when there is a display (a desktop). Api: never (servers, Docker).
        var loginMode = configuration["Facebook:LoginMode"] ?? "Auto";
        _windowLoginAllowed =
            loginMode.Equals("Window", StringComparison.OrdinalIgnoreCase) ||
            (loginMode.Equals("Auto", StringComparison.OrdinalIgnoreCase) && HasDisplay());

        _logger.LogInformation("Facebook state dir: {StateDir}, profile: {Profile}, window login: {Window}",
            StateDir, UserDataDir, _windowLoginAllowed);
    }

    /// <summary>Folder for the profile and, without a database, the saved lists and screenshots.</summary>
    public string StateDir { get; }

    /// <summary>Where the lists, screenshots and (with a database) the login are kept.</summary>
    public StateStorage Storage { get; }

    public string UserDataDir { get; }

    /// <summary>
    /// Only one browser can use the profile at a time. Sends and API logins both take this gate
    /// before launching Chromium.
    /// </summary>
    public SemaphoreSlim ProfileGate { get; } = new(1, 1);

    /// <summary>
    /// The page of the browser job that is running right now (a send, a reply, a scan), or null when none is. Lets
    /// GET /api/session/screenshot show what a running job's browser shows, which a second browser cannot do:
    /// only one browser can use the profile at a time.
    /// </summary>
    public IPage? LivePage { get; set; }

    /// <summary>What the running browser job is doing right now (shown by GET /api/info), to see where a slow job is.</summary>
    public volatile string? Activity;

    /// <summary>
    /// A screenshot of Facebook in the saved profile with no job or login running: opens the profile headlessly, loads
    /// Facebook's home page (never requires a login: a login screen is a valid answer) and captures it. The caller
    /// must hold <see cref="ProfileGate"/>. Returns the PNG, the URL it ended on and whether a Facebook login is saved.
    /// </summary>
    public async Task<(byte[] Png, string Url, bool LoggedIn)> CaptureIdleScreenshotAsync(IPlaywright playwright)
    {
        var context = await LaunchAsync(playwright, headless: true);
        try
        {
            var page = await GetPageAsync(context);
            try
            {
                await page.GotoAsync(FacebookHome, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });
                await page.WaitForTimeoutAsync(3000);
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
            {
                // Whatever the browser shows is still the answer ("net::ERR..." pages included).
                _logger.LogWarning("Screenshot: Facebook did not finish loading: {Error}", ex.Message.Split('\n')[0]);
            }

            var loggedIn = await HasSessionCookiesAsync(context) && !IsLoginOrChallenge(page.Url);
            return (await page.ScreenshotAsync(new() { Timeout = 15000 }), page.Url, loggedIn);
        }
        finally
        {
            await context.CloseAsync();
        }
    }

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
            if (DateTime.UtcNow - _verifiedUtc < VerifiedFor && await HasSessionCookiesAsync(context))
            {
                // Confirmed a moment ago: the job's own page will show if Facebook asks to log in again.
                await MarkSessionUsedAsync(context);
                return context;
            }

            if (await IsLoggedInAsync(context))
            {
                _verifiedUtc = DateTime.UtcNow;
                _logger.LogInformation("✅ Saved Facebook session is valid");
                await MarkSessionUsedAsync(context);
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
            await MarkSessionUsedAsync(context);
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
            if (loggedIn)
            {
                _verifiedUtc = DateTime.UtcNow;
                await MarkSessionUsedAsync(context);
            }
            else
            {
                ForgetVerification();
            }

            var cookies = await context.CookiesAsync(new[] { FacebookHome });
            return (loggedIn, cookies.FirstOrDefault(c => c.Name == "i_user")?.Value);
        }
        finally
        {
            await context.CloseAsync();
        }
    }

    /// <summary>
    /// Deletes the saved profile (and its database copy), which logs the account out.
    /// The caller must hold <see cref="ProfileGate"/>.
    /// </summary>
    public async Task DeleteProfileAsync()
    {
        if (Storage.Profiles is { } vault)
        {
            await vault.DeleteAsync();
        }

        _profileUsed = false;
        _account = null;
        ForgetVerification();
        if (Directory.Exists(UserDataDir))
        {
            Directory.Delete(UserDataDir, recursive: true);
            _logger.LogInformation("Deleted Facebook profile {Dir}", UserDataDir);
        }
    }

    /// <summary>The next job checks the login on Facebook's home page again (a job met a login screen).</summary>
    public void ForgetVerification() => _verifiedUtc = DateTime.MinValue;

    /// <summary>
    /// Records that the profile holds a working Facebook login (checked by the caller), so it is saved to the
    /// database. The first time after a restore, this confirms the restored login works.
    /// </summary>
    public async Task MarkSessionUsedAsync(IBrowserContext context)
    {
        var cookies = await context.CookiesAsync(new[] { FacebookHome });
        _account = cookies.FirstOrDefault(c => c.Name == "c_user")?.Value ?? _account;
        _profileUsed = true;

        var status = Storage.Status;
        if (status.ProfileRestoredAtUtc is not null && status.ProfileVerifiedAtUtc is null)
        {
            status.ProfileVerifiedAtUtc = DateTime.UtcNow;
            _logger.LogInformation("✅ The Facebook login restored from the database works");
        }
    }

    /// <summary>
    /// Saves the profile to the database when it was used with a working login since the last save, and force is
    /// set or the last save is older than 10 minutes. The caller must hold <see cref="ProfileGate"/> with the
    /// browser closed. Never throws: a failed save is logged and shown in the storage status.
    /// </summary>
    public async Task PersistProfileAsync(bool force)
    {
        if (Storage.Profiles is not { } vault || !Storage.Status.Ready || !_profileUsed)
        {
            return;
        }

        if (!force && DateTime.UtcNow - _lastProfileSaveUtc < ProfileSaveInterval)
        {
            return;
        }

        try
        {
            await vault.SaveAsync(UserDataDir, _account);
            _lastProfileSaveUtc = DateTime.UtcNow;
            _profileUsed = false;
        }
        catch (Exception ex)
        {
            Storage.Status.ProfileError = $"The login could not be saved to the database: {ex.Message}";
            _logger.LogError("Could not save the Facebook browser profile to the database: {Error}", ex.Message);
        }
    }

    /// <summary>Takes <see cref="ProfileGate"/> (waiting up to wait) and saves the used profile now.</summary>
    public async Task PersistProfileNowAsync(TimeSpan wait)
    {
        if (Storage.Profiles is null || !_profileUsed)
        {
            return;
        }

        if (!await ProfileGate.WaitAsync(wait))
        {
            _logger.LogWarning("The browser profile is busy; it will be saved after the next job");
            return;
        }

        try
        {
            await PersistProfileAsync(force: true);
        }
        finally
        {
            ProfileGate.Release();
        }
    }

    /// <summary>
    /// On startup with a database: brings back the saved login when this machine has no profile yet (a new
    /// container). A local profile that exists is kept as it is. The caller must hold <see cref="ProfileGate"/>.
    /// </summary>
    public async Task RestoreProfileAsync(CancellationToken token)
    {
        if (Storage.Profiles is not { } vault)
        {
            return;
        }

        await vault.RefreshStatusAsync(token);
        if (!Storage.Status.ProfileStored)
        {
            _logger.LogInformation("No Facebook login is stored in the database yet; log in with POST /api/session/login");
            return;
        }

        await vault.RestoreAsync(UserDataDir, token);
    }

    internal async Task<IBrowserContext> LaunchAsync(IPlaywright playwright, bool headless)
    {
        Directory.CreateDirectory(UserDataDir);
        RemoveStaleProfileLocks();
        _logger.LogInformation("Launching Chromium (headless: {Headless}), profile: {Dir}", headless, UserDataDir);

        var args = new List<string>
        {
            "--disable-blink-features=AutomationControlled",
            // Docker gives /dev/shm only 64 MB by default, which crashes Chromium tabs.
            "--disable-dev-shm-usage",
            // Less memory (the container's limit is under 1 GB, and a reel with hundreds of comments used to reach it,
            // which restarts the service): no GPU process, no extra renderer per site, no audio.
            "--disable-gpu",
            "--disable-site-isolation-trials",
            "--disable-features=IsolateOrigins,site-per-process,Translate,MediaRouter,OptimizationHints",
            "--renderer-process-limit=2",
            "--mute-audio"
        };
        if (Storage.Profiles is not null)
        {
            // The profile moves between containers through the database: keep its cookies encrypted with Chromium's
            // built-in key, not a desktop keyring that only one machine has.
            args.Add("--password-store=basic");
        }

        return await playwright.Chromium.LaunchPersistentContextAsync(UserDataDir, new()
        {
            Headless = headless,
            // The "chromium" channel is full Chromium's new headless mode. It looks much more like a
            // normal browser to Facebook than the default headless shell.
            Channel = headless ? "chromium" : null,
            // Chromium still puts "HeadlessChrome" in its default UA. Replace it with a normal Chrome UA
            // whose major version matches the bundled Chromium (160).
            UserAgent = UserAgent,
            Args = args,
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
