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
    private readonly SessionManager _session;

    public DiagnosticsController(SessionManager session)
    {
        _session = session;
    }

    /// <summary>Saved screenshots, newest first: name, kind, time, the page's URL, and a note (what was tried).</summary>
    [HttpGet("screenshots")]
    [ProducesResponseType(typeof(IReadOnlyList<ScreenshotInfo>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<ScreenshotInfo>> List() => Ok(Screenshots.List(_session.StateDir));

    /// <summary>The newest screenshot (PNG).</summary>
    [HttpGet("screenshots/latest")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "image/png")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Latest()
    {
        var latest = Screenshots.List(_session.StateDir).FirstOrDefault();
        return latest is null ? NotFound(new { error = "No screenshots saved" }) : Image(latest.Name);
    }

    /// <summary>One screenshot (PNG) by its name from the list.</summary>
    [HttpGet("screenshots/{name}")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "image/png")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Get(string name) => Image(name);

    private IActionResult Image(string name)
    {
        var path = Screenshots.PathOf(_session.StateDir, name);
        return path is null
            ? NotFound(new { error = $"No screenshot named {name}" })
            : PhysicalFile(path, "image/png");
    }
}
