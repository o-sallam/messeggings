using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace FbMessenger.Automation;

/// <summary>
/// The exact time of comments, from Facebook's own data about them: a comment object there carries its numeric ID
/// ("legacy_fbid") and its creation time ("created_time", Unix seconds) side by side. Comments loaded after the page
/// opened (more comments, a reel's comments panel) come in GraphQL responses, read here as they arrive; the first
/// ones come in the page's own JSON, read by <see cref="ReadPageAsync"/>. A time is taken only from one object that
/// holds both keys, so it is never another comment's, and never worked out from the shown age.
/// </summary>
public sealed class CommentTimes
{
    // Responses larger than this are not read (they are not comment lists, and reading them costs memory).
    private const int MaxBodyBytes = 6 * 1024 * 1024;

    private static readonly Regex CommentQuery = new(@"Comment", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly DateTime Earliest = new(2004, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly object _lock = new();
    private readonly Dictionary<string, DateTime> _times = new();
    private readonly List<Task> _pending = new();
    private readonly SemaphoreSlim _reading = new(1, 1);

    public void Watch(IPage page) => page.Response += OnResponse;

    public void Stop(IPage page) => page.Response -= OnResponse;

    /// <summary>The exact time of a comment, when Facebook's data gave it.</summary>
    public DateTime? Of(string commentId)
    {
        lock (_lock)
        {
            return _times.TryGetValue(commentId, out var time) ? time : null;
        }
    }

    /// <summary>Waits (up to max) for the responses received so far to be read.</summary>
    public async Task SettleAsync(TimeSpan max)
    {
        Task[] pending;
        lock (_lock)
        {
            pending = _pending.ToArray();
        }

        if (pending.Length > 0)
        {
            await Task.WhenAny(Task.WhenAll(pending), Task.Delay(max));
        }
    }

    // Walks the page's JSON scripts (those that mention both keys) for comment objects whose ID is wanted.
    private const string PageScript = @"(ids) => {
      const want = new Set(ids);
      const out = {};
      const walk = (o, depth) => {
        if (!o || typeof o !== 'object' || depth > 200) return;
        if (Array.isArray(o)) { for (const x of o) walk(x, depth + 1); return; }
        const id = o.legacy_fbid, t = o.created_time;
        if (typeof id === 'string' && typeof t === 'number' && want.has(id)) out[id] = t;
        for (const k in o) { const v = o[k]; if (v && typeof v === 'object') walk(v, depth + 1); }
      };
      for (const s of document.querySelectorAll('script[type=""application/json""]')) {
        const text = s.textContent || '';
        if (text.length > 4000000 || !text.includes('""created_time""') || !text.includes('""legacy_fbid""')) continue;
        try { walk(JSON.parse(text), 0); } catch (e) {}
      }
      return out;
    }";

    /// <summary>Reads the times of the wanted comments from the page's own JSON (where the first comments come).</summary>
    public async Task ReadPageAsync(IPage page, IReadOnlyCollection<string> commentIds)
    {
        lock (_lock)
        {
            commentIds = commentIds.Where(id => !_times.ContainsKey(id)).ToList();
        }

        if (commentIds.Count == 0)
        {
            return;
        }

        try
        {
            var found = await page.EvaluateAsync<Dictionary<string, double>>(PageScript, commentIds.ToArray());
            foreach (var (id, seconds) in found)
            {
                Add(id, (long)seconds);
            }
        }
        catch (PlaywrightException)
        {
            // Best effort: without the page's data the comments simply have no exact time.
        }
    }

    private void OnResponse(object? sender, IResponse response)
    {
        var request = response.Request;
        if (!response.Url.Contains("/api/graphql", StringComparison.Ordinal) || request.Method != "POST")
        {
            return;
        }

        var name = request.Headers.TryGetValue("x-fb-friendly-name", out var header) ? header : request.PostData ?? string.Empty;
        if (!CommentQuery.IsMatch(name))
        {
            return;
        }

        var task = ReadAsync(response);
        lock (_lock)
        {
            _pending.RemoveAll(t => t.IsCompleted);
            _pending.Add(task);
        }
    }

    private async Task ReadAsync(IResponse response)
    {
        await _reading.WaitAsync();
        try
        {
            var body = await response.BodyAsync();
            if (body.Length > MaxBodyBytes)
            {
                return;
            }

            // A GraphQL response can be several JSON documents, one per line.
            var text = System.Text.Encoding.UTF8.GetString(body);
            foreach (var line in text.Split('\n'))
            {
                if (!line.Contains("\"created_time\"", StringComparison.Ordinal) ||
                    !line.Contains("\"legacy_fbid\"", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 512 });
                    Walk(doc.RootElement, 0);
                }
                catch (JsonException)
                {
                    // Not JSON (or cut): skip it.
                }
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException)
        {
            // The page moved on, or the body is gone: those comments have no exact time.
        }
        finally
        {
            _reading.Release();
        }
    }

    private void Walk(JsonElement element, int depth)
    {
        if (depth > 400)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, depth + 1);
                }

                break;
            case JsonValueKind.Object:
                if (element.TryGetProperty("legacy_fbid", out var id) && id.ValueKind == JsonValueKind.String &&
                    element.TryGetProperty("created_time", out var time) && time.ValueKind == JsonValueKind.Number &&
                    time.TryGetInt64(out var seconds) && id.GetString() is { } commentId)
                {
                    Add(commentId, seconds);
                }

                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        Walk(property.Value, depth + 1);
                    }
                }

                break;
        }
    }

    private void Add(string commentId, long seconds)
    {
        if (!commentId.All(char.IsAsciiDigit))
        {
            return;
        }

        DateTime time;
        try
        {
            time = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return;
        }

        if (time < Earliest || time > DateTime.UtcNow.AddDays(1))
        {
            return;
        }

        lock (_lock)
        {
            _times[commentId] = time;
        }
    }
}
