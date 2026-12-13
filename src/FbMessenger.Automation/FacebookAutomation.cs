using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace FbMessenger.Automation;

public class FacebookAutomation
{
    private const string FacebookHome = "https://www.facebook.com";

    // Accessible name of the "Switch Now" button on a Page's profile (English and Arabic UI).
    // Anchored on purpose: an unanchored match also hits the banner text ("يمكنك التبديل إلى صفحة...")
    // and the top-bar control ("التبديل إلى صفحة أو ملف شخصي آخر"), and clicking those never switches.
    private static readonly Regex SwitchControlName =
        new(@"^\s*(switch now|تبديل الآن|التبديل الآن)\s*$", RegexOptions.IgnoreCase);

    // The "Reply" action under a comment. Anchored so it does not hit "View 3 replies" or "Reply to ...".
    private static readonly Regex ReplyControlName =
        new(@"^\s*(reply|رد|الرد|ردّ)\s*$", RegexOptions.IgnoreCase);

    // "View more comments", "View 12 more comments", "View previous comments" and their Arabic forms.
    private static readonly Regex MoreCommentsName =
        new(@"((view|see) (\d+ )?(more|previous) comments?)|(عرض (المزيد من )?(\d+ )?(التعليقات|تعليقات|تعليق|تعليقًا)( (أخرى|آخر|إضافية|السابقة))?)",
            RegexOptions.IgnoreCase);

    // "View all 3 replies", "View 1 reply", "عرض كل الردود الـ 3", "عرض رد واحد".
    private static readonly Regex MoreRepliesName =
        new(@"((view|see) (all )?(\d+ )?(more )?repl(y|ies))|(عرض (كل |جميع )?(الردود|ردود|رد|ردًا|الرد))",
            RegexOptions.IgnoreCase);

    private static readonly Regex UnavailableText =
        new(@"content isn't available|content is not available|المحتوى غير متاح", RegexOptions.IgnoreCase);

    private const string ComposerSelector =
        "div[aria-label='Message'][contenteditable='true'], " +
        "div[aria-label='رسالة'][contenteditable='true'], " +
        "div[contenteditable='true'][role='textbox'], " +
        "div[data-lexical-editor='true']";

    private const int MaxMoreCommentsClicks = 20;
    private const int MaxProfileLookupsPerScan = 15;

    // Reads the comments rendered on a post page. A comment is the innermost [role=article] around a link whose
    // URL carries comment_id (and reply_comment_id for replies). Each comment article gets a data-fbm-comment
    // attribute, so it can be found again with a locator. The author is the first profile link in the article.
    private const string ReadCommentsScript = @"() => {
      const RESERVED = new Set(['profile.php','permalink.php','story.php','photo','photo.php','photos','hashtag',
        'watch','reel','reels','groups','events','pages','people','messages','notifications','marketplace','gaming',
        'stories','share','sharer','sharer.php','login','help','policies','privacy','settings','search','friends',
        'bookmarks','saved','ads','business','l.php','ufi','media','video','videos','posts','home.php']);
      const decodeId = v => {
        if (!v) return null;
        if (/^\d+$/.test(v)) return v;
        try {
          const d = atob(decodeURIComponent(v).replace(/-/g, '+').replace(/_/g, '/'));
          const m = d.match(/^comment:.*?(\d+)$/);
          if (m) return m[1];
        } catch (e) {}
        const parts = v.split('_');
        const last = parts[parts.length - 1];
        return /^\d+$/.test(last) ? last : null;
      };
      const parse = href => { try { return new URL(href, location.href); } catch (e) { return null; } };
      const commentIdOf = href => {
        const u = parse(href);
        if (!u) return null;
        const reply = decodeId(u.searchParams.get('reply_comment_id'));
        const top = decodeId(u.searchParams.get('comment_id'));
        return reply ? { id: reply, parent: top } : (top ? { id: top, parent: null } : null);
      };
      const identityOf = href => {
        const u = parse(href);
        if (!u || !/(^|\.)facebook\.com$/.test(u.hostname)) return null;
        const parts = u.pathname.split('/').filter(Boolean);
        if (parts[0] === 'profile.php') {
          const id = u.searchParams.get('id');
          return id && /^\d+$/.test(id) ? { id, username: null } : null;
        }
        if (parts[0] === 'people' && parts.length >= 3 && /^\d+$/.test(parts[2])) return { id: parts[2], username: null };
        if (parts.length === 1 && !RESERVED.has(parts[0].toLowerCase()) && !parts[0].endsWith('.php')) {
          return /^\d+$/.test(parts[0]) ? { id: parts[0], username: null } : { id: null, username: parts[0] };
        }
        return null;
      };
      const same = (a, b) => (a.id && a.id === b.id) || (a.username && b.username &&
        a.username.toLowerCase() === b.username.toLowerCase());

      const seen = new Map();
      for (const link of document.querySelectorAll('a[href*=""comment_id=""]')) {
        const own = commentIdOf(link.getAttribute('href'));
        const article = link.closest('[role=""article""]');
        if (!own || !article || seen.has(article)) continue;

        let author = null, name = '';
        for (const a of article.querySelectorAll('a[href]')) {
          if (a.closest('[role=""article""]') !== article) continue;
          const who = identityOf(a.getAttribute('href'));
          if (!who) continue;
          if (!author) author = who;
          if (same(author, who) && !name) name = ((a.innerText || '').trim().split('\n')[0] || '').trim();
          if (name) break;
        }
        if (!author) continue;

        const text = [...article.querySelectorAll('div[dir=""auto""][style*=""text-align""]')]
          .filter(e => e.closest('[role=""article""]') === article)
          .map(e => (e.innerText || '').trim()).filter(t => t).join('\n');

        article.setAttribute('data-fbm-comment', own.id);
        seen.set(article, { commentId: own.id, parentCommentId: own.parent, userId: author.id,
          username: author.username, name: name || null, text: text || null });
      }

      const byId = new Map();
      for (const c of seen.values()) if (!byId.has(c.commentId)) byId.set(c.commentId, c);
      return [...byId.values()];
    }";

    private readonly SessionManager _sessionManager;
    private readonly CommenterRegistry _commenters;
    private readonly ILogger<FacebookAutomation> _logger;
    private readonly PacingOptions _pacing;
    private readonly MessagingOptions _messaging;
    private readonly SendPacer _pacer;

    public FacebookAutomation(
        SessionManager sessionManager,
        CommenterRegistry commenters,
        IConfiguration configuration,
        ILogger<FacebookAutomation> logger)
    {
        _sessionManager = sessionManager;
        _commenters = commenters;
        _logger = logger;
        _pacing = configuration.GetSection("Facebook:Pacing").Get<PacingOptions>() ?? new PacingOptions();
        _messaging = configuration.GetSection("Facebook:Messaging").Get<MessagingOptions>() ?? new MessagingOptions();
        _pacer = new SendPacer(_pacing, sessionManager.StateDir, logger);
    }

    /// <summary>
    /// Throws <see cref="MessagingPolicyException"/> when a private message to recipientId is not allowed:
    /// with OnlyToCommenters on, the recipient must be a known commenter on a post of pageId.
    /// </summary>
    public void EnsureRecipientAllowed(string pageId, string recipientId)
    {
        if (!_messaging.OnlyToCommenters)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(pageId))
        {
            throw new MessagingPolicyException(
                "pageId is required: private messages may only be sent as a page, to people who commented on its posts.");
        }

        if (_commenters.Find(pageId.Trim(), recipientId) is null)
        {
            throw new MessagingPolicyException(
                $"Recipient {recipientId} has not commented on a post of page {pageId} (as far as this service knows). " +
                "Reply to their comment (POST /api/Comments/reply) or scan the post (POST /api/Comments/scan) first.");
        }
    }

    /// <summary>
    /// Sends a message from the personal account, or as the page when pageId is set.
    /// Throws if it cannot finish. A page request never falls back to the personal account.
    /// timeoutSec is a ceiling for page loads and is clamped to 10-120 seconds.
    /// </summary>
    public async Task SendMessageAsync(string pageId, string recipientId, string message, int timeoutSec = 60)
    {
        timeoutSec = Math.Clamp(timeoutSec, 10, 120);

        // Checked again here, not only when queued: this is the last step before the message goes out.
        EnsureRecipientAllowed(pageId, recipientId);

        var identity = string.IsNullOrEmpty(pageId) ? "personal account" : $"page {pageId}";
        _logger.LogInformation("Sending message to {RecipientId} as {Identity}", recipientId, identity);

        // Check the daily cap and wait out the gap before opening a browser.
        _pacer.EnsureDailyQuota();
        await _pacer.WaitForGapAsync();

        await WithBrowserAsync(pageId, async (_, page) =>
        {
            await OpenConversationAsync(page, recipientId, timeoutSec);
            await TypeAndSubmitAsync(page.Locator(ComposerSelector).First, message, clickFirst: true);
            _logger.LogInformation("✅ Message sent successfully!");
            return true;
        });
    }

    /// <summary>
    /// Replies publicly, as the page, to a comment on one of the page's posts. Counts against the same daily cap and
    /// gap as messages. The comment's author is added to the commenters list, which makes them eligible for a
    /// private message.
    /// </summary>
    public async Task<CommentReplyResult> ReplyToCommentAsync(
        string pageId, string postId, string commentId, string message, int timeoutSec = 60)
    {
        timeoutSec = Math.Clamp(timeoutSec, 10, 120);
        pageId = FacebookIds.PageId(pageId);
        postId = FacebookIds.PostId(pageId, postId);
        commentId = FacebookIds.CommentId(commentId);

        _logger.LogInformation("Replying to comment {CommentId} on post {PostId} as page {PageId}", commentId, postId, pageId);

        _pacer.EnsureDailyQuota();
        await _pacer.WaitForGapAsync();

        return await WithBrowserAsync(pageId, async (context, page) =>
        {
            await OpenPostAsync(page, pageId, postId, commentId, timeoutSec);

            var comment = await WaitForCommentAsync(page, commentId, Math.Min(timeoutSec, 30));
            if (IsPage(comment.Author, pageId))
            {
                throw new InvalidOperationException($"Comment {commentId} was written by the page itself; not replying to it.");
            }

            // The comment is on the page's post: record its author now, even if the reply below fails.
            _commenters.Record(pageId, comment.Author, postId, commentId);

            var article = page.Locator($"[data-fbm-comment='{commentId}']").First;
            await article.ScrollIntoViewIfNeededAsync();
            await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);

            var replyControl = article.GetByRole(AriaRole.Button, new() { NameRegex = ReplyControlName })
                .Or(article.GetByRole(AriaRole.Link, new() { NameRegex = ReplyControlName }))
                .First;
            try
            {
                await replyControl.ClickAsync(new() { Timeout = 15000 });
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException(
                    $"No 'Reply' control found under comment {commentId}. Comments may be turned off for this post.");
            }

            var box = await WaitForReplyBoxAsync(page);

            // The box may already hold a tag of the commenter's name, with the caret after it: type at the caret.
            await TypeAndSubmitAsync(box, message, clickFirst: false);
            await EnsureSubmittedAsync(box, message);
            _logger.LogInformation("✅ Replied to comment {CommentId}", commentId);

            // A username-only author gets their numeric ID looked up after the reply, so the reply isn't delayed.
            var author = await CompleteAuthorAsync(context, comment.Author);
            if (author.UserId is not null && author != comment.Author && !IsPage(author, pageId))
            {
                _commenters.Record(pageId, author, postId, commentId);
            }

            return new CommentReplyResult(author, comment.Text);
        });
    }

    /// <summary>
    /// Reads the comments of one of the page's posts and adds their authors to the commenters list. Nothing is
    /// typed or sent, so it does not count against the daily cap. Loads more comments (and, if asked, replies)
    /// until maxComments are shown or there is nothing more to load.
    /// </summary>
    public async Task<CommentScanResult> ScanCommentsAsync(
        string pageId, string postId, int maxComments = 100, bool includeReplies = false, int timeoutSec = 60)
    {
        timeoutSec = Math.Clamp(timeoutSec, 10, 120);
        maxComments = Math.Clamp(maxComments, 1, 500);
        pageId = FacebookIds.PageId(pageId);
        postId = FacebookIds.PostId(pageId, postId);

        _logger.LogInformation("Scanning comments of post {PostId} as page {PageId}", postId, pageId);

        return await WithBrowserAsync(pageId, async (context, page) =>
        {
            await OpenPostAsync(page, pageId, postId, commentId: null, timeoutSec);
            await WaitForAnyCommentAsync(page, 10);

            var comments = await ReadCommentsAsync(page);
            for (var round = 0; round < MaxMoreCommentsClicks && comments.Count < maxComments; round++)
            {
                if (!await ClickLoadMoreAsync(page, includeReplies))
                {
                    break;
                }

                comments = await ReadCommentsAsync(page);
            }

            var result = new List<ScannedComment>();
            var lookups = 0;
            foreach (var raw in comments.Take(maxComments))
            {
                var author = raw.Author;
                if (author.UserId is null)
                {
                    // Profile lookups open pages, so a scan does only a few; the rest keep their username.
                    var allowLookup = lookups < MaxProfileLookupsPerScan;
                    var known = _commenters.FindUserIdByUsername(author.Username!);
                    if (known is null && allowLookup)
                    {
                        lookups++;
                    }

                    author = await CompleteAuthorAsync(context, author, allowLookup);
                }

                var byPage = IsPage(author, pageId);
                if (!byPage)
                {
                    _commenters.Record(pageId, author, postId, raw.CommentId);
                }

                result.Add(new ScannedComment(raw.CommentId, raw.ParentCommentId, author, raw.Text, byPage));
            }

            _logger.LogInformation("✅ Scanned {Count} comments on post {PostId}", result.Count, postId);
            return new CommentScanResult(result);
        });
    }

    /// <summary>
    /// Takes the profile, opens the logged-in browser, switches to the page (or checks the personal account is
    /// active), runs the action, saves a screenshot when it fails, and always closes the browser.
    /// </summary>
    private async Task<T> WithBrowserAsync<T>(string pageId, Func<IBrowserContext, IPage, Task<T>> action)
    {
        // An API login holds the profile while it waits for approval or a code; don't queue behind it.
        if (!await _sessionManager.ProfileGate.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            throw new InvalidOperationException(
                "A Facebook login is in progress. Finish or cancel it with /api/session first.");
        }

        try
        {
            using var playwright = await Playwright.CreateAsync();
            var context = await _sessionManager.OpenAuthenticatedContextAsync(playwright);
            var page = await GetPageAsync(context);

            try
            {
                if (!string.IsNullOrEmpty(pageId))
                {
                    await SwitchToPageAsync(context, page, pageId);
                }
                else
                {
                    // The profile remembers the last page it switched to. Without a pageId the caller expects
                    // the personal account, so refuse instead of silently sending as the page.
                    var actingAs = await GetCookieValueAsync(context, "i_user");
                    if (!string.IsNullOrEmpty(actingAs))
                    {
                        throw new InvalidOperationException(
                            $"The session is acting as page {actingAs}. Pass that pageId to send as the page; " +
                            "sending from the personal account after a page switch is not supported yet.");
                    }
                }

                return await action(context, page);
            }
            catch
            {
                await SaveErrorScreenshotAsync(page);
                throw;
            }
            finally
            {
                await context.CloseAsync();
            }
        }
        finally
        {
            _sessionManager.ProfileGate.Release();
        }
    }

    private async Task SwitchToPageAsync(IBrowserContext context, IPage page, string pageId)
    {
        // Facebook records the acting identity in the i_user cookie. If it already points at the page, nothing to do.
        if (await GetCookieValueAsync(context, "i_user") == pageId)
        {
            _logger.LogInformation("Already acting as page {PageId}", pageId);
            return;
        }

        _logger.LogInformation("Switching to page {PageId}...", pageId);
        await page.GotoAsync($"{FacebookHome}/profile.php?id={pageId}",
            new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });

        var switchControl = page.GetByRole(AriaRole.Button, new() { NameRegex = SwitchControlName })
            .Or(page.GetByRole(AriaRole.Link, new() { NameRegex = SwitchControlName }))
            .First;

        try
        {
            await switchControl.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 15000 });
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException(
                $"No 'Switch' control found for page {pageId}. The logged-in account must be an admin of that page.");
        }

        await switchControl.ClickAsync(new() { Timeout = 15000 });

        // Facebook updates the i_user cookie shortly after the click; poll for it instead of a fixed wait.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        string? actingAs = null;
        while (DateTime.UtcNow < deadline)
        {
            actingAs = await GetCookieValueAsync(context, "i_user");
            if (actingAs == pageId)
            {
                break;
            }

            await page.WaitForTimeoutAsync(1000);
        }

        if (actingAs != pageId)
        {
            throw new InvalidOperationException(
                $"Clicked Switch, but the session is not acting as page {pageId} (i_user={actingAs ?? "none"}).");
        }

        _logger.LogInformation("✅ Now acting as page {PageId}", pageId);
    }

    private async Task OpenConversationAsync(IPage page, string recipientId, int timeoutSec)
    {
        var escaped = Uri.EscapeDataString(recipientId);
        var urls = new[]
        {
            $"{FacebookHome}/messages/t/{escaped}",
            $"{FacebookHome}/messages/e2ee/t/{escaped}"
        };

        foreach (var url in urls)
        {
            _logger.LogInformation("Opening conversation: {Url}", url);
            await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeoutSec * 1000 });

            if (await WaitForComposerAsync(page, Math.Min(timeoutSec, 30)))
            {
                return;
            }

            _logger.LogWarning("Message box not found at {Url}, trying next URL...", url);
        }

        throw new InvalidOperationException("Could not find the message box for this conversation.");
    }

    private static async Task<bool> WaitForComposerAsync(IPage page, int timeoutSec)
    {
        try
        {
            await page.Locator(ComposerSelector).First.WaitForAsync(new()
            {
                State = WaitForSelectorState.Visible,
                Timeout = timeoutSec * 1000
            });
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens the post through the page's own permalink (story_fbid + the page's id), so a post of another page or
    /// person is not shown as one of this page's posts. With commentId, Facebook brings that comment into view.
    /// </summary>
    private async Task OpenPostAsync(IPage page, string pageId, string postId, string? commentId, int timeoutSec)
    {
        var url = $"{FacebookHome}/permalink.php?story_fbid={postId}&id={pageId}";
        if (commentId is not null)
        {
            url += $"&comment_id={commentId}";
        }

        _logger.LogInformation("Opening post: {Url}", url);
        await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeoutSec * 1000 });
        await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);

        if (await page.GetByText(UnavailableText).First.IsVisibleAsync())
        {
            throw new InvalidOperationException(
                $"Post {postId} is not available on page {pageId} (wrong ID, deleted, or not a post of this page).");
        }
    }

    private async Task<RawComment> WaitForCommentAsync(IPage page, string commentId, int timeoutSec)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSec);
        while (true)
        {
            var found = (await ReadCommentsAsync(page)).FirstOrDefault(c => c.CommentId == commentId);
            if (found is not null)
            {
                return found;
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new InvalidOperationException(
                    $"Comment {commentId} was not found on the post (deleted, hidden, or the ID is wrong).");
            }

            await page.WaitForTimeoutAsync(1500);
        }
    }

    private static async Task WaitForAnyCommentAsync(IPage page, int timeoutSec)
    {
        try
        {
            await page.Locator("[role='article'] a[href*='comment_id=']").First.WaitForAsync(new()
            {
                State = WaitForSelectorState.Attached,
                Timeout = timeoutSec * 1000
            });
        }
        catch (TimeoutException)
        {
            // A post without comments, or comments hidden behind a "View more" link: the scan handles both.
        }
    }

    private async Task<List<RawComment>> ReadCommentsAsync(IPage page)
    {
        var json = await page.EvaluateAsync<JsonElement>(ReadCommentsScript);
        var comments = new List<RawComment>();
        foreach (var item in json.EnumerateArray())
        {
            string? Str(string name) =>
                item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            var id = Str("commentId");
            var author = new CommentAuthor(Str("userId"), Str("username"), Str("name"));
            if (id is null || (author.UserId is null && author.Username is null))
            {
                continue;
            }

            comments.Add(new RawComment(id, Str("parentCommentId"), author, Str("text")));
        }

        return comments;
    }

    /// <summary>Clicks one visible "View more comments" (or "View replies") control. False when there is none.</summary>
    private async Task<bool> ClickLoadMoreAsync(IPage page, bool includeReplies)
    {
        var controls = new List<ILocator>
        {
            page.GetByRole(AriaRole.Button, new() { NameRegex = MoreCommentsName })
                .Or(page.GetByRole(AriaRole.Link, new() { NameRegex = MoreCommentsName }))
        };
        if (includeReplies)
        {
            controls.Add(page.GetByRole(AriaRole.Button, new() { NameRegex = MoreRepliesName }));
        }

        foreach (var control in controls)
        {
            var first = control.First;
            if (await first.CountAsync() == 0 || !await first.IsVisibleAsync())
            {
                continue;
            }

            await first.ScrollIntoViewIfNeededAsync();
            await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
            await first.ClickAsync(new() { Timeout = 10000 });
            await Human.PauseAsync(1500, 3000); // let the new comments render
            return true;
        }

        return false;
    }

    /// <summary>
    /// After clicking Reply, Facebook opens a reply box under the comment and focuses it. The box is marked with an
    /// attribute, so typing keeps targeting it even if focus moves.
    /// </summary>
    private static async Task<ILocator> WaitForReplyBoxAsync(IPage page)
    {
        var focused = page.Locator("[contenteditable='true']:focus").First;
        try
        {
            await focused.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 10000 });
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("Clicked Reply, but no reply box opened.");
        }

        await focused.EvaluateAsync("el => el.setAttribute('data-fbm-reply-box', '1')");
        return page.Locator("[data-fbm-reply-box='1']").First;
    }

    private async Task TypeAndSubmitAsync(ILocator box, string message, bool clickFirst)
    {
        await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
        if (clickFirst)
        {
            await box.ClickAsync();
            await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
        }

        // Type one character at a time with a random delay, instead of filling the whole text at once.
        foreach (var rune in message.EnumerateRunes())
        {
            if (rune.Value == '\n')
            {
                // A plain Enter would send early (in Messenger and in comment boxes), so a newline becomes Shift+Enter.
                await box.PressAsync("Shift+Enter");
            }
            else if (rune.Value != '\r')
            {
                await box.PressSequentiallyAsync(rune.ToString());
            }

            await Human.PauseAsync(_pacing.KeyDelayMinMs, _pacing.KeyDelayMaxMs);
        }

        await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
        await box.PressAsync("Enter");
        _pacer.RecordSent();

        // Give the send time to finish before the browser closes.
        await Human.PauseAsync(2000, 4000);
    }

    /// <summary>A posted comment empties the reply box (or Facebook replaces the box). Text still there means it failed.</summary>
    private static async Task EnsureSubmittedAsync(ILocator box, string message)
    {
        var probe = message.Trim().Split('\n')[0];
        probe = probe[..Math.Min(probe.Length, 20)];
        if (probe.Length == 0)
        {
            return;
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (await box.CountAsync() == 0 || !(await box.InnerTextAsync(new() { Timeout = 2000 })).Contains(probe))
                {
                    return;
                }
            }
            catch (TimeoutException)
            {
                return; // the box went away: Facebook re-rendered it after posting
            }

            await Task.Delay(1000);
        }

        throw new InvalidOperationException(
            "Pressed Enter, but the reply text is still in the box: Facebook did not post the reply.");
    }

    /// <summary>
    /// A comment shows the author's numeric ID only for people without a username. Private messages need the numeric
    /// ID, so for a username it is looked up once (from the list, or from the profile page in a second tab).
    /// </summary>
    private async Task<CommentAuthor> CompleteAuthorAsync(
        IBrowserContext context, CommentAuthor author, bool allowLookup = true)
    {
        if (author.UserId is not null || author.Username is null)
        {
            return author;
        }

        var userId = _commenters.FindUserIdByUsername(author.Username);
        if (userId is null && allowLookup)
        {
            userId = await LookUpUserIdAsync(context, author.Username);
        }

        return userId is null ? author : author with { UserId = userId };
    }

    /// <summary>
    /// Reads the numeric ID from the profile page: the app link "fb://profile/{id}", else the first "userID" in the
    /// page data. The logged-in account's own ID is skipped. Returns null when neither is found.
    /// </summary>
    private async Task<string?> LookUpUserIdAsync(IBrowserContext context, string username)
    {
        var self = await GetCookieValueAsync(context, "c_user");
        var tab = await context.NewPageAsync();
        try
        {
            await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
            await tab.GotoAsync($"{FacebookHome}/{Uri.EscapeDataString(username)}",
                new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });
            var html = await tab.ContentAsync();

            foreach (var pattern in new[] { @"fb://profile/(\d+)", @"""userID"":""(\d+)""" })
            {
                var match = Regex.Match(html, pattern);
                if (match.Success && match.Groups[1].Value != self)
                {
                    _logger.LogInformation("Username {Username} is user {UserId}", username, match.Groups[1].Value);
                    return match.Groups[1].Value;
                }
            }

            _logger.LogWarning("Could not find the numeric ID of {Username}; keeping the username only", username);
            return null;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            _logger.LogWarning(ex, "Profile lookup for {Username} failed; keeping the username only", username);
            return null;
        }
        finally
        {
            await tab.CloseAsync();
        }
    }

    private static bool IsPage(CommentAuthor author, string pageId) => author.UserId == pageId;

    private static async Task<string?> GetCookieValueAsync(IBrowserContext context, string name)
    {
        var cookies = await context.CookiesAsync(new[] { FacebookHome });
        return cookies.FirstOrDefault(c => c.Name == name)?.Value;
    }

    private async Task SaveErrorScreenshotAsync(IPage page)
    {
        try
        {
            Directory.CreateDirectory(_sessionManager.StateDir);
            var path = Path.Combine(_sessionManager.StateDir, $"error-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            await page.ScreenshotAsync(new() { Path = path });
            _logger.LogInformation("Screenshot saved to {Path}", path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save error screenshot");
        }
    }

    private static async Task<IPage> GetPageAsync(IBrowserContext context) =>
        context.Pages.FirstOrDefault() ?? await context.NewPageAsync();

    private sealed record RawComment(string CommentId, string? ParentCommentId, CommentAuthor Author, string? Text);
}
