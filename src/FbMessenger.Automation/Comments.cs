using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FbMessenger.Automation;

/// <summary>Bound from configuration section "Facebook:Messaging".</summary>
public class MessagingOptions
{
    /// <summary>
    /// When true (the default), a private message may go only to someone who commented on a post of the page it is
    /// sent from. Commenters become known when this service reads their comment (a reply or a scan).
    /// </summary>
    public bool OnlyToCommenters { get; set; } = true;
}

/// <summary>Who wrote a comment. Facebook shows a numeric ID or a username (vanity URL), sometimes both after a lookup.</summary>
public sealed record CommentAuthor(string? UserId, string? Username, string? Name);

public sealed record ScannedComment(
    string CommentId,
    string? ParentCommentId,
    CommentAuthor Author,
    string? Text,
    bool ByPage);

public sealed record CommentReplyResult(CommentAuthor Commenter, string? CommentText);

public sealed record CommentScanResult(IReadOnlyList<ScannedComment> Comments);

/// <summary>Thrown when a private message is refused by <see cref="MessagingOptions.OnlyToCommenters"/>.</summary>
public class MessagingPolicyException : InvalidOperationException
{
    public MessagingPolicyException(string message) : base(message) { }
}

/// <summary>Validates and normalizes the IDs a caller passes, so they are safe to put in a Facebook URL.</summary>
public static class FacebookIds
{
    private static readonly Regex Digits = new(@"^\d+$");
    private static readonly Regex Token = new(@"^[A-Za-z0-9]+$");

    public static string PageId(string? pageId)
    {
        var value = pageId?.Trim() ?? string.Empty;
        if (!Digits.IsMatch(value))
        {
            throw new ArgumentException("pageId must be the page's numeric ID");
        }

        return value;
    }

    /// <summary>
    /// Accepts a post ID (numeric or "pfbid..."), or the Graph API form "{pageId}_{postId}", whose page part must
    /// match pageId: the post has to belong to the page.
    /// </summary>
    public static string PostId(string pageId, string? postId)
    {
        var value = postId?.Trim() ?? string.Empty;
        var underscore = value.IndexOf('_');
        if (underscore >= 0)
        {
            if (value[..underscore] != pageId)
            {
                throw new ArgumentException($"postId {value} belongs to another page, not {pageId}");
            }

            value = value[(underscore + 1)..];
        }

        if (!Token.IsMatch(value))
        {
            throw new ArgumentException("postId must be a numeric post ID, a pfbid ID, or \"{pageId}_{postId}\"");
        }

        return value;
    }

    /// <summary>
    /// Accepts a numeric comment ID, the Graph API form "{postId}_{commentId}", or the base64 form Facebook uses in
    /// some links ("Y29tbWVudDo..." = "comment:{postId}_{commentId}"). Returns the numeric comment ID.
    /// </summary>
    public static string CommentId(string? commentId)
    {
        var value = commentId?.Trim() ?? string.Empty;
        if (!Digits.IsMatch(value) && TryDecodeBase64(value) is { } decoded &&
            decoded.StartsWith("comment:", StringComparison.Ordinal))
        {
            value = decoded["comment:".Length..];
        }

        var underscore = value.LastIndexOf('_');
        if (underscore >= 0)
        {
            value = value[(underscore + 1)..];
        }

        if (!Digits.IsMatch(value))
        {
            throw new ArgumentException("commentId must be a numeric comment ID or \"{postId}_{commentId}\"");
        }

        return value;
    }

    private static string? TryDecodeBase64(string value)
    {
        try
        {
            var padded = value.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

public sealed class Commenter
{
    public string PageId { get; set; } = string.Empty;
    public string? UserId { get; set; }
    public string? Username { get; set; }
    public string? Name { get; set; }
    public string LastPostId { get; set; } = string.Empty;
    public string LastCommentId { get; set; } = string.Empty;
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
}

/// <summary>
/// People this service has seen commenting on a page's posts, per page. Saved to commenters.json in the state
/// folder, so it survives restarts. Only the automation adds to it, from comments it read itself.
/// </summary>
public sealed class CommenterRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _lock = new();
    private List<Commenter>? _commenters;

    public CommenterRegistry(string stateDir)
    {
        _path = Path.Combine(stateDir, "commenters.json");
    }

    public Commenter Record(string pageId, CommentAuthor author, string postId, string commentId)
    {
        if (author.UserId is null && author.Username is null)
        {
            throw new ArgumentException("A commenter needs a user ID or a username");
        }

        lock (_lock)
        {
            var all = Load();
            var now = DateTime.UtcNow;
            var entry = FindUnlocked(all, pageId, author.UserId) ?? FindUnlocked(all, pageId, author.Username);
            if (entry is null)
            {
                entry = new Commenter { PageId = pageId, FirstSeenUtc = now };
                all.Add(entry);
            }

            entry.UserId = author.UserId ?? entry.UserId;
            entry.Username = author.Username ?? entry.Username;
            entry.Name = string.IsNullOrWhiteSpace(author.Name) ? entry.Name : author.Name;
            entry.LastPostId = postId;
            entry.LastCommentId = commentId;
            entry.LastSeenUtc = now;

            // A username seen first and its numeric ID seen later can leave two entries for one person: merge them.
            all.RemoveAll(other => !ReferenceEquals(other, entry) && other.PageId == pageId &&
                                   ((entry.UserId is not null && other.UserId == entry.UserId) ||
                                    (entry.Username is not null && SameName(other.Username, entry.Username))));

            Save(all);
            return Copy(entry);
        }
    }

    /// <summary>Finds a commenter of the page by numeric ID or by username.</summary>
    public Commenter? Find(string pageId, string recipient)
    {
        lock (_lock)
        {
            var entry = FindUnlocked(Load(), pageId, recipient.Trim());
            return entry is null ? null : Copy(entry);
        }
    }

    public IReadOnlyList<Commenter> List(string? pageId)
    {
        lock (_lock)
        {
            return Load()
                .Where(c => string.IsNullOrEmpty(pageId) || c.PageId == pageId)
                .OrderByDescending(c => c.LastSeenUtc)
                .Select(Copy)
                .ToList();
        }
    }

    /// <summary>A numeric ID already learned for this username on any page, to avoid looking the profile up again.</summary>
    public string? FindUserIdByUsername(string username)
    {
        lock (_lock)
        {
            return Load().FirstOrDefault(c => c.UserId is not null && SameName(c.Username, username))?.UserId;
        }
    }

    private static Commenter? FindUnlocked(List<Commenter> all, string pageId, string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        return all.FirstOrDefault(c => c.PageId == pageId && (c.UserId == key || SameName(c.Username, key)));
    }

    private static bool SameName(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private List<Commenter> Load()
    {
        if (_commenters is not null)
        {
            return _commenters;
        }

        try
        {
            _commenters = File.Exists(_path)
                ? JsonSerializer.Deserialize<List<Commenter>>(File.ReadAllText(_path)) ?? new()
                : new();
        }
        catch (JsonException ex)
        {
            // Refuse to start over silently: that would drop everyone and then overwrite the file.
            throw new InvalidOperationException($"{_path} is corrupt; fix or delete it: {ex.Message}", ex);
        }

        return _commenters;
    }

    private void Save(List<Commenter> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(all, JsonOptions));
        File.Move(temp, _path, overwrite: true);
    }

    private static Commenter Copy(Commenter c) => new()
    {
        PageId = c.PageId,
        UserId = c.UserId,
        Username = c.Username,
        Name = c.Name,
        LastPostId = c.LastPostId,
        LastCommentId = c.LastCommentId,
        FirstSeenUtc = c.FirstSeenUtc,
        LastSeenUtc = c.LastSeenUtc
    };
}
