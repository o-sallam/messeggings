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

/// <summary>
/// A comment read from a post. Age is the comment's age as Facebook shows it ("3h", "2w", "١ ي"). CreatedAtUtc is set
/// only when Facebook's own data about the comment gives its exact time; it is never worked out from Age.
/// </summary>
public sealed record ScannedComment(
    string CommentId,
    string? ParentCommentId,
    CommentAuthor Author,
    string? Text,
    bool ByPage,
    string? Age = null,
    DateTime? CreatedAtUtc = null);

/// <summary>
/// Incremental: find the comments written since the last scan (the default; the old behaviour when no other option
/// is set). Full: read the post's whole list, in the "All comments" order, to the end.
/// </summary>
public enum CommentScanMode { Incremental, Full }

/// <summary>A running comment scan's progress, read by GET /api/Comments/jobs/{jobId} while the job runs.</summary>
public sealed class CommentScanProgress
{
    private int _loaded;
    private int _expected = -1;

    public int LoadedCount
    {
        get => Volatile.Read(ref _loaded);
        set => Volatile.Write(ref _loaded, value);
    }

    /// <summary>The comment count Facebook shows for the post; null until (or unless) it is read.</summary>
    public int? ExpectedCount
    {
        get => Volatile.Read(ref _expected) is var n and >= 0 ? n : null;
        set => Volatile.Write(ref _expected, value ?? -1);
    }
}

/// <summary>
/// How to scan. NewestFirst (incremental only) sets the "Newest" order; KnownCommentIds (incremental only) are
/// top-level comments the caller already has: once min(3, their number) of them are loaded, no more are loaded,
/// but only when the Newest order was really applied (in another order an early stop would miss new comments).
/// </summary>
public sealed record CommentScanOptions(
    CommentScanMode Mode = CommentScanMode.Incremental,
    bool NewestFirst = false,
    IReadOnlyCollection<string>? KnownCommentIds = null,
    CommentScanProgress? Progress = null);

public sealed record CommentReplyResult(CommentAuthor Commenter, string? CommentText);

/// <summary>
/// What a comment scan read. StoryId is the post's numeric ID when the comments revealed it (a reel or video is
/// opened by its video ID, but its comments carry the post's own ID). PageUrl and Notes say where the browser ended
/// up and what it tried, to diagnose a scan that found nothing.
/// </summary>
public sealed record CommentScanResult(
    IReadOnlyList<ScannedComment> Comments,
    string? StoryId = null,
    string? PageUrl = null,
    IReadOnlyList<string>? Notes = null,
    CommentScanMode Mode = CommentScanMode.Incremental,
    int? ExpectedCount = null,
    bool? Complete = null);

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
            throw new ArgumentException(value.Length == 0
                ? "pageId is required (and no Facebook:DefaultPageId is set)"
                : "pageId must be the page's numeric ID");
        }

        return value;
    }

    /// <summary>
    /// Accepts a post ID (numeric, "pfbid...", or a reel/video ID), the Graph API form "{pageId}_{postId}", or the
    /// post's Facebook URL (permalink.php, /posts/, /reel/, /videos/, watch?v=, a photo of a multi-photo post).
    /// A page part, where there is one, must match pageId: the post has to belong to the page.
    /// </summary>
    public static string PostId(string pageId, string? postId)
    {
        var value = postId?.Trim() ?? string.Empty;
        if (value.Contains('/') || value.Contains('?'))
        {
            value = PostIdFromUrl(pageId, value);
        }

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
            throw new ArgumentException(
                "postId must be a numeric post ID, a reel/video ID, a pfbid ID, \"{pageId}_{postId}\", or the post's URL");
        }

        return value;
    }

    private static readonly Regex ReelPath = new(@"^/reel/(\d+)/?$");
    private static readonly Regex VideoPath = new(@"^/([^/]+)/videos/(?:[^/]+/)?(\d+)/?$");
    private static readonly Regex PostsPath = new(@"^/([^/]+)/posts/(\w+)/?$");
    private static readonly Regex PhotoSet = new(@"^pcb\.(\d+)$");

    private static string PostIdFromUrl(string pageId, string value)
    {
        var text = value.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? value
            : value.StartsWith('/') ? "https://www.facebook.com" + value
            : "https://" + value;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            !(uri.Host.Equals("facebook.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".facebook.com", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("postId: only facebook.com post URLs are accepted");
        }

        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var path = uri.AbsolutePath;

        void CheckOwner(string? owner)
        {
            if (owner is not null && Digits.IsMatch(owner) && owner != pageId)
            {
                throw new ArgumentException($"postId: this URL is a post of {owner}, not of page {pageId}");
            }
        }

        string? found = null;
        Match m;
        if (path is "/permalink.php" or "/story.php")
        {
            CheckOwner(query["id"]);
            found = query["story_fbid"];
        }
        else if ((m = ReelPath.Match(path)).Success)
        {
            found = m.Groups[1].Value;
        }
        else if ((m = VideoPath.Match(path)).Success)
        {
            CheckOwner(m.Groups[1].Value);
            found = m.Groups[2].Value;
        }
        else if ((m = PostsPath.Match(path)).Success)
        {
            CheckOwner(m.Groups[1].Value);
            found = m.Groups[2].Value;
        }
        else if (path.TrimEnd('/') is "/watch")
        {
            found = query["v"];
        }
        else if (path.TrimEnd('/') is "/photo" or "/photo.php" && PhotoSet.Match(query["set"] ?? string.Empty) is { Success: true } set)
        {
            found = set.Groups[1].Value; // a photo of a multi-photo post: the set is the post
        }

        if (string.IsNullOrEmpty(found) || !Token.IsMatch(found))
        {
            throw new ArgumentException(
                "postId: no post ID found in this URL. Open the post on Facebook and copy the URL from the address bar " +
                "(share links such as /share/p/... are not supported), or take postId from GET /api/Posts.");
        }

        return found;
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

    private static readonly Regex PeoplePath = new(@"^/people/[A-Za-z0-9%._~-]+/(pfbid[A-Za-z0-9]+|\d+)/?$");

    /// <summary>A "/people/{name}/{pfbid or id}" profile path, as comment links show some authors. Null if it isn't one.</summary>
    public static string? ProfilePath(string? path) =>
        path is not null && PeoplePath.IsMatch(path) ? path : null;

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
/// People this service has seen commenting on a page's posts, per page. Saved in the state storage (commenters.json
/// in the state folder, or the database), so it survives restarts. Only the automation adds to it, from comments it read itself.
/// </summary>
public sealed class CommenterRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private const string DocumentName = "commenters";

    private readonly IDocumentStore _store;
    private readonly object _lock = new();
    private List<Commenter>? _commenters;

    /// <summary>Kept as commenters.json in stateDir (no database).</summary>
    public CommenterRegistry(string stateDir) : this(new FileDocumentStore(stateDir))
    {
    }

    public CommenterRegistry(IDocumentStore store)
    {
        _store = store;
    }

    public Commenter Record(string pageId, CommentAuthor author, string postId, string commentId)
    {
        lock (_lock)
        {
            var all = Load();
            var entry = RecordUnlocked(all, pageId, author, postId, commentId);
            Save(all);
            return Copy(entry);
        }
    }

    /// <summary>
    /// Records many commenters with one save. A scan of a post with hundreds of comments would otherwise write the
    /// whole list to the database once per comment, which takes minutes.
    /// </summary>
    public void RecordMany(string pageId, IEnumerable<(CommentAuthor Author, string PostId, string CommentId)> seen)
    {
        lock (_lock)
        {
            var all = Load();
            var any = false;
            foreach (var (author, postId, commentId) in seen)
            {
                if (author.UserId is null && author.Username is null)
                {
                    continue;
                }

                RecordUnlocked(all, pageId, author, postId, commentId);
                any = true;
            }

            if (any)
            {
                Save(all);
            }
        }
    }

    private static Commenter RecordUnlocked(List<Commenter> all, string pageId, CommentAuthor author, string postId, string commentId)
    {
        if (author.UserId is null && author.Username is null)
        {
            throw new ArgumentException("A commenter needs a user ID or a username");
        }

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
        return entry;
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

        var json = _store.Load(DocumentName);
        try
        {
            _commenters = json is null ? new() : JsonSerializer.Deserialize<List<Commenter>>(json) ?? new();
        }
        catch (JsonException ex)
        {
            // Refuse to start over silently: that would drop everyone and then overwrite the file.
            throw new InvalidOperationException($"The saved commenters are corrupt; fix or delete them: {ex.Message}", ex);
        }

        return _commenters;
    }

    private void Save(List<Commenter> all)
    {
        _store.Save(DocumentName, JsonSerializer.Serialize(all, JsonOptions));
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
