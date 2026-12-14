using Microsoft.AspNetCore.Mvc;
using Microsoft.Playwright;
using FbMessenger.Api.Models;
using FbMessenger.Automation;

namespace FbMessenger.Api.Controllers;

/// <summary>
/// Facebook login without a screen. Typical flow:
/// POST login → if "ApprovalRequired", tap the shown number in the Facebook notification on your phone;
/// if "CodeRequired", POST code; if "ActionRequired", look at GET screenshot and POST click;
/// if "ChallengeRequired" (CAPTCHA), POST click its start button, then GET challenge and POST challenge/click.
/// Poll GET /api/session until the state is "LoggedIn".
/// </summary>
[ApiController]
[Route("api/session")]
public class SessionController : ControllerBase
{
    private readonly LoginService _login;
    private readonly SessionManager _session;

    public SessionController(LoginService login, SessionManager session)
    {
        _login = login;
        _session = session;
    }

    /// <summary>Current login status (no browser is launched).</summary>
    [HttpGet]
    public ActionResult<LoginStatus> Status() => Ok(_login.Status);

    /// <summary>Checks the saved session in a headless browser: logged in, and which page it acts as.</summary>
    [HttpGet("check")]
    public async Task<IActionResult> Check()
    {
        if (!await _session.ProfileGate.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            return Conflict(new { error = "The browser profile is busy (a login or a send is running). Try again shortly." });
        }

        try
        {
            using var playwright = await Playwright.CreateAsync();
            var (loggedIn, actingAs) = await _session.CheckSessionAsync(playwright);
            return Ok(new { loggedIn, actingAsPageId = actingAs });
        }
        finally
        {
            _session.ProfileGate.Release();
        }
    }

    [HttpPost("login")]
    public Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrEmpty(request.Password))
        {
            return Task.FromResult<IActionResult>(BadRequest(new { error = "email and password are required" }));
        }

        return Run(() => _login.StartAsync(request.Email.Trim(), request.Password));
    }

    /// <summary>Enters a security code (SMS, authenticator app or email code) that Facebook asked for.</summary>
    [HttpPost("code")]
    public Task<IActionResult> Code([FromBody] CodeRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return Task.FromResult<IActionResult>(BadRequest(new { error = "code is required" }));
        }

        return Run(() => _login.SubmitCodeAsync(request.Code));
    }

    /// <summary>Clicks a button or link by exact name, e.g. "Try another way" or "Trust this device".</summary>
    [HttpPost("click")]
    public Task<IActionResult> Click([FromBody] ClickRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            return Task.FromResult<IActionResult>(BadRequest(new { error = "text is required" }));
        }

        return Run(() => _login.ClickAsync(request.Text));
    }

    /// <summary>Screenshot of the login browser, to see a challenge the API doesn't recognize.</summary>
    [HttpGet("screenshot")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "image/png")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Screenshot()
    {
        if (!_login.IsActive)
        {
            return NotFound(new { error = "No login is in progress." });
        }

        return File(await _login.ScreenshotAsync(), "image/png");
    }

    /// <summary>
    /// For a CAPTCHA (state "ChallengeRequired"): a screenshot with each picture tile outlined and numbered 1, 2, 3...
    /// from the top-left, left to right, row by row. The X-Tile-Count header gives the number of tiles (0 when the
    /// screen has none, e.g. before the challenge starts).
    /// </summary>
    [HttpGet("challenge")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "image/png")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ChallengeScreenshot()
    {
        if (!_login.IsActive)
        {
            return NotFound(new { error = "No login is in progress." });
        }

        var (png, tiles) = await _login.ChallengeScreenshotAsync();
        Response.Headers["X-Tile-Count"] = tiles.ToString();
        return File(png, "image/png");
    }

    /// <summary>
    /// Clicks CAPTCHA tiles by number, e.g. {"tiles": [2, 5]}, or one point of the screenshot, e.g. {"x": 640, "y": 420}
    /// (for arrows or a Submit button). A person decides what to click; the API only clicks.
    /// </summary>
    [HttpPost("challenge/click")]
    public Task<IActionResult> ChallengeClick([FromBody] ChallengeClickRequest request) =>
        Run(() => _login.ClickChallengeAsync(request.Tiles, request.X, request.Y));

    [HttpPost("cancel")]
    public async Task<ActionResult<LoginStatus>> Cancel() => Ok(await _login.CancelAsync());

    /// <summary>
    /// Logs out by deleting the saved browser profile (and, with PostgreSQL storage, its copy in the database).
    /// Use it to switch to another Facebook account.
    /// </summary>
    [HttpDelete]
    public async Task<IActionResult> Logout()
    {
        await _login.CancelAsync();

        if (!await _session.ProfileGate.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            return Conflict(new { error = "A message is being sent right now. Try again shortly." });
        }

        try
        {
            await _session.DeleteProfileAsync();
            return Ok(new { loggedOut = true });
        }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException or InvalidOperationException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = $"The stored login could not be deleted, so nothing was logged out: {ex.Message}" });
        }
        finally
        {
            _session.ProfileGate.Release();
        }
    }

    private async Task<IActionResult> Run(Func<Task<LoginStatus>> action)
    {
        try
        {
            return Ok(await action());
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message, status = _login.Status });
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message, status = _login.Status });
        }
    }
}
