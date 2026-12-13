namespace FbMessenger.Api.Models;

public class LoginRequest
{
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public class CodeRequest
{
    public string Code { get; set; } = string.Empty;
}

public class ClickRequest
{
    /// <summary>Exact name of a button or link from the status' "buttons" list.</summary>
    public string Text { get; set; } = string.Empty;
}

public class ChallengeClickRequest
{
    /// <summary>
    /// Tile numbers from GET /api/session/challenge, clicked in this order. 1 is the top-left tile; numbers go left to
    /// right, then down to the next row.
    /// </summary>
    public List<int>? Tiles { get; set; }

    /// <summary>Instead of tiles: a point of the screenshot (pixels from its left and top edges).</summary>
    public int? X { get; set; }

    public int? Y { get; set; }
}
