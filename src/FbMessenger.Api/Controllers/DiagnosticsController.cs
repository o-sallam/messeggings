using Microsoft.AspNetCore.Mvc;
using FbMessenger.Automation;

namespace FbMessenger.Api.Controllers;

/// <summary>
/// Screenshots the browser saved when a job failed or a scan found nothing ("error", "comments-empty",
/// "posts-empty"), and each login screen that waits for a person ("login-code", "login-approval", "login-action",
/// "login-challenge", "login-timeout", "login-failed"), to see what Facebook showed on the server. The newest 30
/// are kept. For the login screen as it is right now, use GET /api/session/screenshot.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class DiagnosticsController : ControllerBase
{
    private readonly StateStorage _storage;

    public DiagnosticsController(StateStorage storage)
    {
        _storage = storage;
    }

    /// <summary>Saved screenshots, newest first: name, kind, time, the page's URL, and a note (what was tried).</summary>
    [HttpGet("screenshots")]
    [ProducesResponseType(typeof(IReadOnlyList<ScreenshotInfo>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> List() => Guard(async () => Ok(await _storage.Screenshots.ListAsync()));

    /// <summary>The newest screenshot (PNG).</summary>
    [HttpGet("screenshots/latest")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "image/png")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<IActionResult> Latest() => Guard(async () =>
    {
        var latest = (await _storage.Screenshots.ListAsync()).FirstOrDefault();
        return latest is null ? NotFound(new { error = "No screenshots saved" }) : await ImageAsync(latest.Name);
    });

    /// <summary>One screenshot (PNG) by its name from the list.</summary>
    [HttpGet("screenshots/{name}")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "image/png")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<IActionResult> Get(string name) => Guard(() => ImageAsync(name));

    private async Task<IActionResult> ImageAsync(string name)
    {
        var png = await _storage.Screenshots.GetAsync(name);
        return png is null ? NotFound(new { error = $"No screenshot named {name}" }) : File(png, "image/png");
    }

    private async Task<IActionResult> Guard(Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException or InvalidOperationException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = $"Screenshots are not available: {ex.Message}" });
        }
    }
}
