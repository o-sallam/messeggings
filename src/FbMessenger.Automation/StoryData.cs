using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace FbMessenger.Automation;

/// <summary>What Facebook's own data says about one post: its reel or video, and when it was posted.</summary>
public sealed record StoryFacts(string StoryId, string? VideoId, DateTime? CreatedUtc);

/// <summary>
/// Reads the data Facebook sends the browser with a page's feed and Reels tab (the page's HTML and its GraphQL
/// responses). Each post there is a story object: "post_id" (the post's numeric ID), "creation_time", and its
/// attachment, e.g. {"__typename":"Video","id":"{videoId}", ... "shareable_url":".../reel/{videoId}"}. That ties a
/// reel's ID to its post's ID, which the page itself does not show: the feed shows a reel as a permalink.php post,
/// and the Reels tab only links /reel/{id}.
/// </summary>
public sealed class StoryHarvest
{
    private const string PostIdKey = "\"post_id\":\"";

    // A story's attachment and creation time come within a few thousand characters after its post_id.
    private const int StoryWindow = 10000;

    private static readonly Regex CreationTime = new(@"""creation_time"":(\d{9,11})\b", RegexOptions.Compiled);

    private static readonly Regex VideoAttachment =
        new(@"""attachments"":\[\{""media"":\{""__typename"":""Video""[^{}]*?""id"":""(\d+)""", RegexOptions.Compiled);

    // A feed unit's tracking string (JSON inside a string, so its quotes are escaped) names the post and its video.
    private static readonly Regex TrackingPair = new(
        @"top_level_post_id\\*"":\\*""(\d+)\\*""[^{}]{0,600}?\bvideo_id\\*"":\\*""(\d+)", RegexOptions.Compiled);

    private static readonly Regex ReelLink = new(@"\\?/reel\\?/(\d+)", RegexOptions.Compiled);

    private readonly object _lock = new();
    private readonly Dictionary<string, StoryFacts> _byStory = new();
    private readonly Dictionary<string, string> _storyOfVideo = new();
    private readonly HashSet<string> _reelIds = new();
    private readonly List<Task> _pending = new();

    /// <summary>Starts reading the page's GraphQL responses (the feed and Reels tab load their posts through them).</summary>
    public void Watch(IPage page) => page.Response += OnResponse;

    public void Stop(IPage page) => page.Response -= OnResponse;

    /// <summary>Waits (up to max) for the responses received so far to be read.</summary>
    public async Task SettleAsync(TimeSpan max)
    {
        Task[] pending;
        lock (_lock)
        {
            pending = _pending.ToArray();
        }

        await Task.WhenAny(Task.WhenAll(pending), Task.Delay(max));
    }

    /// <summary>Reads a navigation's HTML (the first posts come inside it).</summary>
    public async Task AddAsync(IResponse? response)
    {
        if (response is null)
        {
            return;
        }

        try
        {
            Add(await response.TextAsync());
        }
        catch (PlaywrightException)
        {
            // The body is gone (e.g. the page navigated on); the GraphQL responses still count.
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _byStory.Count;
            }
        }
    }

    public StoryFacts? ByStory(string? storyId)
    {
        lock (_lock)
        {
            return storyId is not null && _byStory.TryGetValue(storyId, out var facts) ? facts : null;
        }
    }

    public StoryFacts? ByVideo(string? videoId)
    {
        lock (_lock)
        {
            return videoId is not null && _storyOfVideo.TryGetValue(videoId, out var story) ? _byStory[story] : null;
        }
    }

    /// <summary>True when the data links this video as a reel (/reel/{id}).</summary>
    public bool IsReel(string? videoId)
    {
        lock (_lock)
        {
            return videoId is not null && _reelIds.Contains(videoId);
        }
    }

    /// <summary>Reads the stories in one response's text.</summary>
    public void Add(string text)
    {
        var found = new List<StoryFacts>();
        var at = text.IndexOf(PostIdKey, StringComparison.Ordinal);
        while (at >= 0)
        {
            var idStart = at + PostIdKey.Length;
            var idEnd = idStart;
            while (idEnd < text.Length && char.IsAsciiDigit(text[idEnd]))
            {
                idEnd++;
            }

            var next = text.IndexOf(PostIdKey, idEnd, StringComparison.Ordinal);
            if (idEnd > idStart && idEnd < text.Length && text[idEnd] == '"')
            {
                // The story's own fields: up to the next story, at most StoryWindow characters on.
                var end = Math.Min(next < 0 ? text.Length : next, Math.Min(text.Length, idEnd + StoryWindow));
                var window = text.AsSpan(idEnd, end - idEnd).ToString();
                var video = VideoAttachment.Match(window);
                var created = CreationTime.Match(window);
                if (video.Success || created.Success)
                {
                    found.Add(new StoryFacts(
                        text[idStart..idEnd],
                        video.Success ? video.Groups[1].Value : null,
                        created.Success ? DateTime.UnixEpoch.AddSeconds(long.Parse(created.Groups[1].Value)) : null));
                }
            }

            at = next;
        }

        foreach (Match pair in TrackingPair.Matches(text))
        {
            if (pair.Groups[1].Value != pair.Groups[2].Value)
            {
                found.Add(new StoryFacts(pair.Groups[1].Value, pair.Groups[2].Value, null));
            }
        }

        var reels = ReelLink.Matches(text).Select(m => m.Groups[1].Value).ToList();
        lock (_lock)
        {
            _reelIds.UnionWith(reels);
            foreach (var facts in found)
            {
                // The same post shows several times (with and without its attachment): keep what each told.
                var merged = _byStory.TryGetValue(facts.StoryId, out var known)
                    ? new StoryFacts(facts.StoryId, known.VideoId ?? facts.VideoId, known.CreatedUtc ?? facts.CreatedUtc)
                    : facts;
                _byStory[facts.StoryId] = merged;
                if (merged.VideoId is not null)
                {
                    _storyOfVideo.TryAdd(merged.VideoId, merged.StoryId);
                }
            }
        }
    }

    private void OnResponse(object? sender, IResponse response)
    {
        if (!response.Url.Contains("/api/graphql", StringComparison.Ordinal))
        {
            return;
        }

        var read = Task.Run(async () =>
        {
            try
            {
                Add(await response.TextAsync());
            }
            catch (Exception)
            {
                // Not every response keeps its body (e.g. after a navigation or when the browser closed).
            }
        });

        lock (_lock)
        {
            _pending.Add(read);
        }
    }
}
