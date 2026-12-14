using System.Text.Json;

namespace FbMessenger.Automation;

/// <summary>A post of the page, as read from the page's feed.</summary>
public sealed record PagePost
{
    /// <summary>
    /// The ID to pass as postId to the comment endpoints: the post's numeric ID when it is known, else the reel or
    /// video ID, else the pfbid, else the photo ID.
    /// </summary>
    public required string PostId { get; init; }

    /// <summary>The post's own numeric ID (what comment IDs refer to), when the feed showed it.</summary>
    public string? StoryId { get; init; }

    public string? VideoId { get; init; }
    public string? Pfbid { get; init; }
    public string? PhotoId { get; init; }

    /// <summary>"reel", "video", "photo" or "post".</summary>
    public required string Type { get; init; }

    public string? Url { get; init; }

    /// <summary>The post's text as the feed shows it (long texts are cut by Facebook, ending in "…").</summary>
    public string? Text { get; init; }

    /// <summary>The post's age as Facebook shows it ("3h", "2d", a date), when it could be read.</summary>
    public string? Age { get; init; }

    public IEnumerable<string> Ids()
    {
        foreach (var id in new[] { StoryId, VideoId, Pfbid, PhotoId })
        {
            if (!string.IsNullOrEmpty(id))
            {
                yield return id;
            }
        }
    }
}

/// <summary>One post of a posts scan, with its comments when the scan read them.</summary>
public sealed record PostScanItem(PagePost Post, IReadOnlyList<ScannedComment>? Comments, string? CommentsError);

public sealed record PostScanResult(IReadOnlyList<PostScanItem> Posts, string? PageUrl, IReadOnlyList<string> Notes);

/// <summary>A post as saved in posts.json: what the last scans saw of it, and the comments read so far.</summary>
public sealed class StoredPost
{
    public string PageId { get; set; } = string.Empty;
    public string PostId { get; set; } = string.Empty;
    public string? StoryId { get; set; }
    public string? VideoId { get; set; }
    public string? Pfbid { get; set; }
    public string? PhotoId { get; set; }
    public string? Type { get; set; }
    public string? Url { get; set; }
    public string? Text { get; set; }
    public string? Age { get; set; }

    /// <summary>Place in the page's feed at the last posts scan (0 = top). Null for a post only seen by a comment scan.</summary>
    public int? FeedPosition { get; set; }

    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public DateTime? CommentsScannedUtc { get; set; }
    public List<ScannedComment> Comments { get; set; } = new();

    public bool Matches(string id) =>
        id == PostId || id == StoryId || id == VideoId || id == Pfbid || id == PhotoId;
}

/// <summary>
/// The page's posts and their comments as this service last read them, per page. Saved to posts.json in the state
/// folder, so they survive restarts and can be read without opening a browser.
/// </summary>
public sealed class PostStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _lock = new();
    private List<StoredPost>? _posts;

    public PostStore(string stateDir)
    {
        _path = Path.Combine(stateDir, "posts.json");
    }

    /// <summary>Saves the posts of one feed read, in feed order. Posts seen before keep their comments.</summary>
    public void SaveFeed(string pageId, IReadOnlyList<PagePost> posts)
    {
        lock (_lock)
        {
            var all = Load();
            var now = DateTime.UtcNow;
            for (var i = 0; i < posts.Count; i++)
            {
                var post = posts[i];
                var entry = FindUnlocked(all, pageId, post.Ids());
                if (entry is null)
                {
                    entry = new StoredPost { PageId = pageId, FirstSeenUtc = now };
                    all.Add(entry);
                }

                entry.StoryId = post.StoryId ?? entry.StoryId;
                entry.VideoId = post.VideoId ?? entry.VideoId;
                entry.Pfbid = post.Pfbid ?? entry.Pfbid;
                entry.PhotoId = post.PhotoId ?? entry.PhotoId;
                entry.PostId = entry.StoryId ?? post.PostId;
                // A reel can show in the feed as a plain post or a video: keep what opening it showed.
                entry.Type = entry.Type is "reel" or "video" && post.Type is "post" or "video" ? entry.Type : post.Type;
                entry.Url = post.Url ?? entry.Url;
                entry.Text = post.Text ?? entry.Text;
                entry.Age = post.Age ?? entry.Age;
                entry.FeedPosition = i;
                entry.LastSeenUtc = now;
            }

            Save(all);
        }
    }

    /// <summary>
    /// Saves the comments read from a post: new ones are added, known ones updated, and comments not shown this
    /// time are kept (a scan may stop before the end). storyId is the post's numeric ID if the comments revealed it;
    /// videoId the reel/video ID the browser showed, so the post can be found by the ID it was asked for; type
    /// "reel" or "video" when the post opened as one (the feed may show a reel as a plain post).
    /// </summary>
    public void SaveComments(
        string pageId, string postId, string? storyId, string? videoId, IReadOnlyList<ScannedComment> comments,
        string? type = null)
    {
        lock (_lock)
        {
            var all = Load();
            var now = DateTime.UtcNow;
            var entry = FindUnlocked(all, pageId, new[] { postId, storyId, videoId });
            if (entry is null)
            {
                entry = new StoredPost { PageId = pageId, PostId = storyId ?? postId, FirstSeenUtc = now, LastSeenUtc = now };
                all.Add(entry);
            }

            if (storyId is not null)
            {
                entry.StoryId = storyId;
                entry.PostId = storyId;
            }

            if (videoId is not null && videoId != entry.StoryId)
            {
                entry.VideoId ??= videoId;
                entry.Type = type == "reel" || entry.Type is null or "post" ? type ?? "video" : entry.Type;
            }

            if (postId.StartsWith("pfbid", StringComparison.Ordinal))
            {
                entry.Pfbid ??= postId;
            }

            foreach (var comment in comments)
            {
                var index = entry.Comments.FindIndex(c => c.CommentId == comment.CommentId);
                if (index >= 0)
                {
                    entry.Comments[index] = comment;
                }
                else
                {
                    entry.Comments.Add(comment);
                }
            }

            entry.CommentsScannedUtc = now;
            Save(all);
        }
    }

    /// <summary>The page's posts: the last feed read in feed order, then older ones, newest first.</summary>
    public IReadOnlyList<StoredPost> List(string pageId)
    {
        lock (_lock)
        {
            return Load()
                .Where(p => p.PageId == pageId)
                .OrderByDescending(p => p.LastSeenUtc.Ticks / TimeSpan.TicksPerMinute)
                .ThenBy(p => p.FeedPosition ?? int.MaxValue)
                .Select(Copy)
                .ToList();
        }
    }

    /// <summary>Finds a post of the page by any of its IDs (numeric post ID, reel/video ID, pfbid, photo ID).</summary>
    public StoredPost? Find(string pageId, string id)
    {
        lock (_lock)
        {
            var entry = FindUnlocked(Load(), pageId, new[] { id });
            return entry is null ? null : Copy(entry);
        }
    }

    private static StoredPost? FindUnlocked(List<StoredPost> all, string pageId, IEnumerable<string?> ids)
    {
        var wanted = ids.Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).ToList();
        return all.FirstOrDefault(p => p.PageId == pageId && wanted.Any(p.Matches));
    }

    private List<StoredPost> Load()
    {
        if (_posts is not null)
        {
            return _posts;
        }

        try
        {
            _posts = File.Exists(_path)
                ? JsonSerializer.Deserialize<List<StoredPost>>(File.ReadAllText(_path)) ?? new()
                : new();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{_path} is corrupt; fix or delete it: {ex.Message}", ex);
        }

        return _posts;
    }

    private void Save(List<StoredPost> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(all, JsonOptions));
        File.Move(temp, _path, overwrite: true);
    }

    private static StoredPost Copy(StoredPost p) => new()
    {
        PageId = p.PageId,
        PostId = p.PostId,
        StoryId = p.StoryId,
        VideoId = p.VideoId,
        Pfbid = p.Pfbid,
        PhotoId = p.PhotoId,
        Type = p.Type,
        Url = p.Url,
        Text = p.Text,
        Age = p.Age,
        FeedPosition = p.FeedPosition,
        FirstSeenUtc = p.FirstSeenUtc,
        LastSeenUtc = p.LastSeenUtc,
        CommentsScannedUtc = p.CommentsScannedUtc,
        Comments = p.Comments.ToList()
    };
}

/// <summary>
/// Screenshots of what the browser showed when something failed or a scan found nothing, so a problem on the server
/// can be seen. Kept in the state folder's "screenshots" directory; only the newest are kept.
/// </summary>
public static class Screenshots
{
    private const int Keep = 30;

    public static string Dir(string stateDir) => Path.Combine(stateDir, "screenshots");

    public static async Task<string?> SaveAsync(Microsoft.Playwright.IPage page, string stateDir, string kind, string? note = null)
    {
        var dir = Dir(stateDir);
        Directory.CreateDirectory(dir);
        var name = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{kind}";
        await page.ScreenshotAsync(new() { Path = Path.Combine(dir, name + ".png") });
        var info = new ScreenshotInfo(name, kind, DateTime.UtcNow, SafeUrl(page.Url), note);
        await File.WriteAllTextAsync(Path.Combine(dir, name + ".json"), JsonSerializer.Serialize(info));

        foreach (var old in Directory.GetFiles(dir, "*.png").OrderByDescending(f => f, StringComparer.Ordinal).Skip(Keep))
        {
            File.Delete(old);
            File.Delete(Path.ChangeExtension(old, ".json"));
        }

        return name;
    }

    /// <summary>Saved screenshots, newest first.</summary>
    public static IReadOnlyList<ScreenshotInfo> List(string stateDir)
    {
        var dir = Dir(stateDir);
        if (!Directory.Exists(dir))
        {
            return Array.Empty<ScreenshotInfo>();
        }

        return Directory.GetFiles(dir, "*.json")
            .OrderByDescending(f => f, StringComparer.Ordinal)
            .Select(f =>
            {
                try
                {
                    return JsonSerializer.Deserialize<ScreenshotInfo>(File.ReadAllText(f));
                }
                catch (JsonException)
                {
                    return null;
                }
            })
            .Where(i => i is not null && File.Exists(Path.Combine(dir, i.Name + ".png")))
            .Select(i => i!)
            .ToList();
    }

    /// <summary>The PNG file of a listed screenshot; null for an unknown name.</summary>
    public static string? PathOf(string stateDir, string name)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^\d{8}-\d{6}-[a-z-]+$"))
        {
            return null;
        }

        var path = Path.Combine(Dir(stateDir), name + ".png");
        return File.Exists(path) ? path : null;
    }

    private static string SafeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : url;
}

public sealed record ScreenshotInfo(string Name, string Kind, DateTime TakenAtUtc, string Url, string? Note);
