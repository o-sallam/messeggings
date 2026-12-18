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

    // The "Send message" action under a comment: Facebook's private reply to the comment, as the page.
    private static readonly Regex SendMessageControlName =
        new(@"^\s*(send message|send a message|message|إرسال رسالة|ارسال رسالة|أرسل رسالة|إرسال رسالة خاصة|مراسلة)\s*$",
            RegexOptions.IgnoreCase);

    // What a comment's action row shows instead of "Send message" once a private reply was sent ("See response").
    private static readonly Regex PrivateReplySentControlName =
        new(@"^\s*(see response|view response|see reply|view message|message sent|sent|عرض الرد|عرض الرسالة|تم الإرسال|تم إرسال الرسالة|تم إرسال رسالة)\s*$",
            RegexOptions.IgnoreCase);

    // Finds an action in one comment's own action row and marks it with data-fbm-action. kinds is a list of
    // [kind, pattern] in priority order (e.g. "replied" before "send"). Only visible copies of the comment count
    // (Facebook can keep hidden copies), and only controls whose nearest comment is this one (never a reply or another
    // comment nested inside it). Returns the kind found (or none), whether that control is greyed out, the number of
    // copies of the comment and of shown copies, and the row's control names, for the logs.
    private const string FindCommentActionScript = @"([id, kinds]) => {
      const rules = kinds.map(([kind, pattern]) => [kind, new RegExp(pattern, 'i')]);
      const visible = el => {
        const r = el.getBoundingClientRect(), s = getComputedStyle(el);
        return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none' && !el.closest('[aria-hidden=""true""]');
      };
      document.querySelectorAll('[data-fbm-action]').forEach(e => e.removeAttribute('data-fbm-action'));
      const boxes = [...document.querySelectorAll('[data-fbm-comment]')].filter(b => b.getAttribute('data-fbm-comment') === id);
      const shown = boxes.filter(visible);
      const names = [];
      let best = null;
      for (const box of shown) {
        for (const el of box.querySelectorAll('a, button, [role=button], [role=link]')) {
          if (el.closest('[data-fbm-comment]') !== box || !visible(el)) continue;
          const name = (el.getAttribute('aria-label') || el.innerText || '').trim().replace(/\s+/g, ' ');
          if (!name || name.length > 40) continue;
          names.push(name);
          const rank = rules.findIndex(([, rx]) => rx.test(name));
          if (rank >= 0 && (!best || rank < best.rank)) best = { el, name, rank };
        }
        if (best) break;
      }
      if (best) best.el.setAttribute('data-fbm-action', rules[best.rank][0]);
      return {
        kind: best ? rules[best.rank][0] : 'none', name: best ? best.name : null,
        disabled: !!best && (best.el.getAttribute('aria-disabled') === 'true' || best.el.hasAttribute('disabled')),
        copies: boxes.length, shown: shown.length, names: names.join(', ')
      };
    }";

    // The private reply dialog: "Send a private reply to {name}'s comment in Messenger".
    private static readonly Regex PrivateReplyDialogText =
        new(@"private reply|رد خاص|ردًا خاصًا|ردا خاصا|رد بشكل خاص|ردًا بشكل خاص|رسالة خاصة", RegexOptions.IgnoreCase);

    // The dialog's send button ("Send Message").
    private static readonly Regex SendMessageButtonName =
        new(@"^\s*(send message|send|إرسال الرسالة|إرسال رسالة|إرسال|ارسال|أرسل)\s*$", RegexOptions.IgnoreCase);

    // Facebook saying this comment already got a private reply.
    private static readonly Regex AlreadyRepliedText =
        new(@"already (sent|replied|responded|messaged)|only send one|one private reply|can't send another|سبق أن|سبق وأن|بالفعل|رد واحد فقط|رسالة واحدة فقط",
            RegexOptions.IgnoreCase);

    // The dialog after a send: "Message sent" / "Sent".
    private static readonly Regex PrivateReplyDoneText =
        new(@"\bmessage sent\b|\bsent\b|تم الإرسال|تم إرسال", RegexOptions.IgnoreCase);

    // "View more comments", "View 12 more comments", "View previous comments" and their Arabic forms.
    private static readonly Regex MoreCommentsName =
        new(@"((view|see) (\d+ )?(more|previous) comments?)|(عرض (المزيد من )?(\d+ )?(التعليقات|تعليقات|تعليق|تعليقًا)( (أخرى|آخر|إضافية|السابقة))?)",
            RegexOptions.IgnoreCase);

    // "View all 3 replies", "View 1 reply", "عرض كل الردود الـ 3", "عرض رد واحد".
    private static readonly Regex MoreRepliesName =
        new(@"((view|see) (all )?(\d+ )?(more )?repl(y|ies))|(عرض (كل |جميع )?(الردود|ردود|رد|ردًا|الرد))",
            RegexOptions.IgnoreCase);

    // Controls that show a post's comments: the comment count ("12 comments", "١٢ تعليقًا") and the "Comment" button.
    // In the reel viewer that button opens the comments panel and is named with its count: "Comment, 182 comments"
    // (Arabic UI: "تعليق، ١٨٢ تعليقًا"). A comment itself ("Comment by ...") is an article, not a button.
    private static readonly Regex CommentCountName =
        new(@"^\s*[\d٠-٩][\d٠-٩.,]*\s*[KkMmألف]*\s*(comments?|تعليقات|تعليقًا|تعليق)\s*$", RegexOptions.IgnoreCase);

    private static readonly Regex CommentButtonName =
        new(@"^\s*(comment|comments|leave a comment|write a comment|تعليق|التعليقات|اكتب تعليقًا|أضف تعليقًا)\s*([,،:]\s*[\d٠-٩].*)?$",
            RegexOptions.IgnoreCase);

    // A reel or video ID in the URL the browser ended up on.
    private static readonly Regex VideoIdInUrl =
        new(@"facebook\.com/(?:reel/(\d+)|[^/?#]+/videos/(?:[^/?#]+/)?(\d+)|watch/?\?v=(\d+))", RegexOptions.IgnoreCase);

    // A video page of an owner: facebook.com/{ownerId}/videos/...
    private static readonly Regex VideoOwnerInUrl = new(@"facebook\.com/(\d+)/videos/", RegexOptions.IgnoreCase);

    private static readonly Regex UnavailableText =
        new(@"content isn't available|content is not available|المحتوى غير متاح", RegexOptions.IgnoreCase);

    private const string ComposerSelector =
        "div[aria-label='Message'][contenteditable='true'], " +
        "div[aria-label='رسالة'][contenteditable='true'], " +
        "div[contenteditable='true'][role='textbox'], " +
        "div[data-lexical-editor='true']";

    private const int MaxMoreCommentsClicks = 20;
    // A comment scan keeps loading until the post's comments are all shown, up to these limits.
    private const int MaxCommentScanRounds = 400;
    private const int MaxCommentScanStalls = 5;
    private static readonly TimeSpan MaxCommentScanTime = TimeSpan.FromMinutes(12);
    private const int MaxCommentsLimit = 3000;
    private const int MaxProfileLookupsPerScan = 15;
    private const int MaxFeedScrolls = 30;

    // Reads the comments rendered on a post page. Each link whose URL carries comment_id (and reply_comment_id for
    // replies) belongs to a comment; the comment's container is the innermost [role=article] around it or, where
    // Facebook renders comments without that role (e.g. a reel's comment panel), the largest ancestor that holds no
    // other comment. The author is the profile link that carries the comment's own ID (Facebook adds ?comment_id= to
    // the author link), else, in an article, its first profile link. Each container gets a data-fbm-comment
    // attribute, so it can be found again with a locator.
    private const string ReadCommentsScript = @"() => {
      const RESERVED = new Set(['profile.php','permalink.php','story.php','photo','photo.php','photos','hashtag',
        'watch','reel','reels','groups','events','pages','people','messages','notifications','marketplace','gaming',
        'stories','share','sharer','sharer.php','login','help','policies','privacy','settings','search','friends',
        'bookmarks','saved','ads','business','l.php','ufi','media','video','videos','posts','home.php']);
      // A comment ID in a link: numeric, or base64 of 'comment:{postId}_{commentId}' (which also names the post).
      const decode = v => {
        if (!v) return null;
        if (/^\d+$/.test(v)) return { id: v, post: null };
        try {
          const d = atob(decodeURIComponent(v).replace(/-/g, '+').replace(/_/g, '/'));
          const m = d.match(/^comment:(?:(\d+)_)?(\d+)$/) || d.match(/^comment:.*?()(\d+)$/);
          if (m) return { id: m[2], post: m[1] || null };
        } catch (e) {}
        const parts = v.split('_');
        const last = parts[parts.length - 1];
        if (!/^\d+$/.test(last)) return null;
        const prev = parts.length > 1 ? parts[parts.length - 2] : null;
        return { id: last, post: prev && /^\d+$/.test(prev) ? prev : null };
      };
      const parse = href => { try { return new URL(href, location.href); } catch (e) { return null; } };
      const commentIdOf = href => {
        const u = parse(href);
        if (!u) return null;
        const reply = decode(u.searchParams.get('reply_comment_id'));
        const top = decode(u.searchParams.get('comment_id'));
        if (reply) return { id: reply.id, parent: top ? top.id : null, post: reply.post || (top && top.post) || null };
        return top ? { id: top.id, parent: null, post: top.post } : null;
      };
      const identityOf = href => {
        const u = parse(href);
        if (!u || !/(^|\.)facebook\.com$/.test(u.hostname)) return null;
        const parts = u.pathname.split('/').filter(Boolean);
        if (parts[0] === 'profile.php') {
          const id = u.searchParams.get('id');
          return id && /^\d+$/.test(id) ? { id, username: null, path: null } : null;
        }
        if (parts[0] === 'people' && parts.length >= 3) {
          if (/^\d+$/.test(parts[2])) return { id: parts[2], username: null, path: null };
          if (/^pfbid\w+$/.test(parts[2])) return { id: null, username: null, path: '/' + parts.slice(0, 3).join('/') + '/' };
          return null;
        }
        if (parts.length === 1 && !RESERVED.has(parts[0].toLowerCase()) && !parts[0].endsWith('.php')) {
          return /^\d+$/.test(parts[0]) ? { id: parts[0], username: null, path: null }
                                         : { id: null, username: parts[0], path: null };
        }
        return null;
      };
      const same = (a, b) => (a.id && a.id === b.id) || (a.path && a.path === b.path) ||
        (a.username && b.username && a.username.toLowerCase() === b.username.toLowerCase());

      const links = [...document.querySelectorAll('a[href*=""comment_id=""]')];
      const idOfLink = new Map(links.map(a => [a, commentIdOf(a.getAttribute('href'))]));
      // Without an article: the largest ancestor that holds no other comment, does not reach a landmark, a dialog, a
      // feed unit or a text box (the comment composer), and has a size (a lone comment would otherwise climb up to a
      // zero-size wrapper, which can never be clicked or scrolled to).
      const BOUNDARY = '[role=""dialog""],[role=""main""],[role=""complementary""],[role=""banner""],[role=""navigation""],[aria-posinset],form';
      const sized = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
      const containerOf = link => {
        const article = link.closest('[role=""article""]');
        if (article) return { el: article, article: true };
        const own = idOfLink.get(link);
        let el = link, best = sized(link) ? link : null;
        for (let depth = 0; depth < 20 && el.parentElement && el.parentElement !== document.body; depth++) {
          const parent = el.parentElement;
          if (parent.matches(BOUNDARY) || parent.querySelector('[contenteditable=""true""]')) break;
          const other = [...parent.querySelectorAll('a[href*=""comment_id=""]')]
            .some(a => { const c = idOfLink.get(a) || commentIdOf(a.getAttribute('href')); return c && c.id !== own.id; });
          if (other) break;
          el = parent;
          if (sized(el)) best = el;
        }
        return { el: best || el, article: false };
      };

      const groups = new Map();
      for (const link of links) {
        if (!idOfLink.get(link)) continue;
        const box = containerOf(link);
        if (!groups.has(box.el)) groups.set(box.el, { article: box.article, links: [] });
        groups.get(box.el).links.push(link);
      }

      const byId = new Map();
      for (const [el, group] of groups) {
        const ids = group.links.map(l => idOfLink.get(l));
        const own = ids.find(c => c.parent) || ids[0];
        const parent = (ids.find(c => c.id === own.id && c.parent) || {}).parent || null;
        const post = (ids.find(c => c.post) || {}).post || null;
        const inside = a => !group.article || a.closest('[role=""article""]') === el;

        let author = null, first = null;
        for (const a of el.querySelectorAll('a[href]')) {
          if (!inside(a)) continue;
          const who = identityOf(a.getAttribute('href'));
          if (!who) continue;
          const c = commentIdOf(a.getAttribute('href'));
          if (c && c.id === own.id) { author = who; break; }
          if (!first) first = who;
        }
        author = author || (group.article ? first : null);
        if (!author) continue;

        let name = '';
        for (const a of el.querySelectorAll('a[href]')) {
          if (!inside(a)) continue;
          const who = identityOf(a.getAttribute('href'));
          if (!who || !same(author, who)) continue;
          name = ((a.innerText || '').trim().split('\n')[0] || '').trim();
          if (name) break;
        }

        const text = [...el.querySelectorAll('div[dir=""auto""][style*=""text-align""]')]
          .filter(inside)
          .map(e => (e.innerText || '').trim()).filter(t => t).join('\n');

        el.setAttribute('data-fbm-comment', own.id);
        if (!byId.has(own.id)) {
          byId.set(own.id, { commentId: own.id, parentCommentId: parent, postId: post, userId: author.id,
            username: author.username, profilePath: author.path, name: name || null, text: text || null });
        }
      }
      return [...byId.values()];
    }";

    // Reads the posts in a page's feed. A post is an [aria-posinset] unit (Facebook's feed item). Its IDs come from
    // its links: /reel/{id}, /videos/{id}, permalink.php?story_fbid=, /posts/, photo ?set=pcb.{postId}, and the
    // comment links under it, whose base64 comment_id names the post's numeric ID. Each unit gets a data-fbm-unit
    // number, so a post seen across scrolls is counted once.
    private const string ReadPostsScript = @"() => {
      const parse = href => { try { return new URL(href, location.href); } catch (e) { return null; } };
      const postOfComment = v => {
        try {
          const d = atob(decodeURIComponent(v).replace(/-/g, '+').replace(/_/g, '/'));
          const m = d.match(/^comment:(\d+)_\d+$/);
          return m ? m[1] : null;
        } catch (e) { return null; }
      };
      const clean = u => {
        const out = new URL(u.origin + u.pathname);
        for (const k of ['story_fbid', 'id', 'fbid', 'set', 'v']) {
          if (u.searchParams.has(k)) out.searchParams.set(k, u.searchParams.get(k));
        }
        return out.toString();
      };

      let units = [...document.querySelectorAll('[aria-posinset]')];
      if (!units.length) units = [...document.querySelectorAll('[data-pagelet^=""TimelineFeedUnit""]')];
      units = units.filter(u => !units.some(o => o !== u && o.contains(u)));

      let next = Number(document.body.getAttribute('data-fbm-units') || '0');
      const out = [];
      for (const unit of units) {
        if (!unit.hasAttribute('data-fbm-unit')) unit.setAttribute('data-fbm-unit', String(++next));
        let storyId = null, videoId = null, pfbid = null, photoId = null, type = null, url = null, age = null;
        for (const a of unit.querySelectorAll('a[href]')) {
          const x = parse(a.getAttribute('href'));
          if (!x || !/(^|\.)facebook\.com$/.test(x.hostname)) continue;
          const commentId = x.searchParams.get('comment_id');
          if (commentId) {
            storyId = storyId || postOfComment(commentId);
            continue;
          }
          const path = x.pathname;
          let m, isPost = false;
          if ((m = path.match(/^\/reel\/(\d+)/))) {
            videoId = videoId || m[1]; type = type || 'reel'; url = url || `https://www.facebook.com/reel/${m[1]}/`; isPost = true;
          } else if ((m = path.match(/\/videos\/(?:[^/]+\/)?(\d+)\/?$/))) {
            videoId = videoId || m[1]; type = type || 'video'; url = url || clean(x); isPost = true;
          } else if (/^\/watch\/?$/.test(path) && /^\d+$/.test(x.searchParams.get('v') || '')) {
            videoId = videoId || x.searchParams.get('v'); type = type || 'video'; url = url || clean(x); isPost = true;
          } else if (path === '/permalink.php' || path === '/story.php') {
            const s = x.searchParams.get('story_fbid') || '';
            if (/^\d+$/.test(s)) storyId = storyId || s;
            else if (/^pfbid\w+$/.test(s)) pfbid = pfbid || s;
            if (s) { url = url || clean(x); isPost = true; }
          } else if ((m = path.match(/\/posts\/(\w+)\/?$/))) {
            if (/^\d+$/.test(m[1])) storyId = storyId || m[1];
            else if (m[1].startsWith('pfbid')) pfbid = pfbid || m[1];
            url = url || clean(x); isPost = true;
          } else if (/^\/photo(\.php)?\/?$/.test(path)) {
            const pcb = (x.searchParams.get('set') || '').match(/^pcb\.(\d+)$/);
            if (pcb) storyId = storyId || pcb[1];
            const f = x.searchParams.get('fbid') || '';
            if (/^\d+$/.test(f)) photoId = photoId || f;
            type = type || 'photo'; isPost = true;
            if (!pcb && f) url = url || `https://www.facebook.com/photo/?fbid=${f}`;
          }
          if (isPost && !age) {
            const t = (a.innerText || '').trim();
            if (t && t.length <= 30 && !t.includes('\n')) age = t;
          }
        }

        const message = unit.querySelector('[data-ad-rendering-role=""story_message""], [data-ad-preview=""message""], [data-ad-comet-preview=""message""]');
        let text = message ? (message.innerText || '').trim() : '';
        text = text.replace(/[….\s]*(See more|عرض المزيد)\s*$/i, '…').trim();

        if (!(storyId || videoId || pfbid || photoId)) continue;
        // Logged in, a reel in the feed may carry no /reel/ link: its player still marks it as a video.
        if (!type && unit.querySelector('video')) type = 'video';
        out.push({ unit: Number(unit.getAttribute('data-fbm-unit')), storyId, videoId, pfbid, photoId,
          type: type || 'post', url, text: text || null, age });
      }
      document.body.setAttribute('data-fbm-units', String(next));
      return out;
    }";

    // Scrolls the box that holds the comments (e.g. a reel's comments panel) to its end, so the next comments load.
    // Only an inner scrolling box is scrolled, never the page: in the reel viewer, scrolling the page moves to
    // the next reel. Returns false when there is no such box or it is already at its end.
    private const string ScrollCommentsScript = @"() => {
      const marked = [...document.querySelectorAll('[data-fbm-comment]')];
      const last = marked[marked.length - 1] || [...document.querySelectorAll('a[href*=""comment_id=""]')].pop();
      if (!last) return false;
      for (let el = last.parentElement; el && el !== document.body && el !== document.documentElement; el = el.parentElement) {
        const style = getComputedStyle(el);
        if (!/(auto|scroll)/.test(style.overflowY) || el.scrollHeight <= el.clientHeight + 20) continue;
        const before = el.scrollTop;
        el.scrollTop = el.scrollHeight;
        return el.scrollTop > before;
      }
      return false;
    }";

    // Describes what a page shows about comments, for the notes of a scan that found none: how many comment
    // links, articles and dialogs there are, and the visible controls whose name mentions comments.
    private const string DescribeCommentsScript = @"() => {
      const name = e => (e.getAttribute('aria-label') || e.innerText || '').trim().replace(/\s+/g, ' ').slice(0, 60);
      const controls = [...document.querySelectorAll('[role=button], [role=link], a[href]')]
        .filter(e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && /comment|تعليق/i.test(name(e)); })
        .slice(0, 8)
        .map(e => { const r = e.getBoundingClientRect();
          return `${e.getAttribute('role') || e.tagName.toLowerCase()} '${name(e)}' at ${Math.round(r.left)},${Math.round(r.top)}`; });
      const count = s => document.querySelectorAll(s).length;
      return `comment links: ${count('a[href*=""comment_id=""]')}, articles: ${count('[role=article]')}, ` +
        `dialogs: ${count('[role=dialog]')}; comment controls: ${controls.length ? controls.join('; ') : 'none'}`;
    }";

    private readonly SessionManager _sessionManager;
    private readonly CommenterRegistry _commenters;
    private readonly PostStore _posts;
    private readonly ILogger<FacebookAutomation> _logger;
    private readonly PacingOptions _pacing;
    private readonly MessagingOptions _messaging;
    private readonly SendPacer _pacer;

    public FacebookAutomation(
        SessionManager sessionManager,
        CommenterRegistry commenters,
        PostStore posts,
        IConfiguration configuration,
        ILogger<FacebookAutomation> logger)
    {
        _sessionManager = sessionManager;
        _commenters = commenters;
        _posts = posts;
        var defaultPage = configuration["Facebook:DefaultPageId"]?.Trim();
        DefaultPageId = string.IsNullOrEmpty(defaultPage) ? null : FacebookIds.PageId(defaultPage);
        _logger = logger;
        _pacing = configuration.GetSection("Facebook:Pacing").Get<PacingOptions>() ?? new PacingOptions();
        _messaging = configuration.GetSection("Facebook:Messaging").Get<MessagingOptions>() ?? new MessagingOptions();
        _pacer = new SendPacer(_pacing, sessionManager.Storage.Documents, logger);
    }

    /// <summary>The page used when a request names none (setting Facebook:DefaultPageId).</summary>
    public string? DefaultPageId { get; }

    /// <summary>The request's pageId, or DefaultPageId when it is empty; validated. Throws ArgumentException.</summary>
    public string ResolvePageId(string? pageId) =>
        FacebookIds.PageId(string.IsNullOrWhiteSpace(pageId) ? DefaultPageId : pageId);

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
    /// Sends a private message as the page through a comment's "Send message" action (Facebook's private reply to a
    /// comment), which works for a first contact: /messages/t/{id} shows nothing for someone who never wrote to the
    /// page. Opens the post (a reel in the reel viewer, with its comments panel), finds the comment, checks it was
    /// written by recipientId, clicks "Send message" inside that comment only, checks the dialog quotes that comment,
    /// types the message and clicks "Send Message". Facebook allows one private reply per comment: a comment that got
    /// one (from this service, or as Facebook shows) fails with already_replied and nothing is sent. Same checks, daily
    /// cap and gap as SendMessageAsync. Errors start with a code: already_replied, not_allowed, recipient_mismatch,
    /// wrong_comment, send_unconfirmed, or "Comment not found"; each ends with the step that failed.
    /// </summary>
    public async Task SendPrivateReplyAsync(
        string pageId, string recipientId, string postId, string commentId, string message, int timeoutSec = 60)
    {
        timeoutSec = Math.Clamp(timeoutSec, 10, 120);
        pageId = FacebookIds.PageId(pageId);
        postId = FacebookIds.PostId(pageId, postId);
        commentId = FacebookIds.CommentId(commentId);
        recipientId = recipientId.Trim();

        EnsureRecipientAllowed(pageId, recipientId);
        if (_posts.PrivateReplySentUtc(pageId, commentId) is { } sentBefore)
        {
            throw new InvalidOperationException(
                $"already_replied: comment {commentId} already got a private reply at {sentBefore:yyyy-MM-dd HH:mm:ss} UTC. " +
                "Facebook allows one per comment; nothing was sent.");
        }

        _logger.LogInformation("Sending a private reply to comment {CommentId} on post {PostId} as page {PageId}",
            commentId, postId, pageId);

        _pacer.EnsureDailyQuota();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await _pacer.WaitForGapAsync();
        var gapSec = watch.Elapsed.TotalSeconds;

        await WithBrowserAsync(pageId, async (context, page) =>
        {
            // Every step is logged with the time since the job started, so a slow or failed send shows where.
            var browserSec = watch.Elapsed.TotalSeconds - gapSec;
            _logger.LogInformation(
                "Private reply to comment {CommentId}: browser ready as page {PageId} after {Browser:0.0}s (waited {Gap:0.0}s for the send gap)",
                commentId, pageId, browserSec, gapSec);
            var step = "open the post";
            var stepAt = watch.Elapsed.TotalSeconds;
            void Step(string name)
            {
                _logger.LogInformation("Private reply to comment {CommentId}: '{Done}' took {Seconds:0.0}s; now '{Step}' (+{Total:0.0}s)",
                    commentId, step, watch.Elapsed.TotalSeconds - stepAt, name, watch.Elapsed.TotalSeconds);
                step = name;
                stepAt = watch.Elapsed.TotalSeconds;
            }

            _logger.LogInformation("Private reply to comment {CommentId}: '{Step}' (+{Total:0.0}s)", commentId, step, watch.Elapsed.TotalSeconds);
            try
            {
                await PrivateReplyStepsAsync(context, page, pageId, recipientId, postId, commentId, message, timeoutSec, Step);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or PlaywrightException)
            {
                var timing = $"after {watch.Elapsed.TotalSeconds - stepAt:0}s in that step; job {watch.Elapsed.TotalSeconds:0}s: " +
                             $"gap wait {gapSec:0}s, browser {browserSec:0}s";
                _logger.LogWarning("Private reply to comment {CommentId} failed at step '{Step}' ({Timing}): {Error}",
                    commentId, step, timing, ex.Message);
                throw new InvalidOperationException($"{ex.Message.Split('\n')[0]} [failed at step: {step}, {timing}]", ex);
            }

            _logger.LogInformation("Private reply to comment {CommentId}: done in {Total:0.0}s", commentId, watch.Elapsed.TotalSeconds);
            return true;
        });
    }

    private async Task PrivateReplyStepsAsync(
        IBrowserContext context, IPage page, string pageId, string recipientId, string postId, string commentId,
        string message, int timeoutSec, Action<string> step)
    {
        var notes = new List<string>();
        await OpenCommentsAsync(page, pageId, postId, commentId, timeoutSec, notes);
        _logger.LogInformation("Private reply to comment {CommentId}: opened the post: {Notes}", commentId, string.Join(" | ", notes));

        step("find the comment");
        RawComment comment;
        try
        {
            comment = await WaitForCommentAsync(page, commentId, Math.Min(timeoutSec, 25), notes);
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"Comment not found: comment {commentId} is not on post {postId} (deleted, hidden, or a wrong ID). Nothing was sent.");
        }

        step("check the comment's author");
        if (IsPage(comment.Author, pageId))
        {
            throw new InvalidOperationException($"not_allowed: comment {commentId} was written by the page itself. Nothing was sent.");
        }

        var author = comment.Author;
        if (!IsRecipient(pageId, recipientId, author))
        {
            // Only when the comment shows neither the recipient's ID nor a username known for them: one profile look-up.
            _logger.LogInformation(
                "Private reply to comment {CommentId}: author {Author} not matched to {Recipient} yet; looking up their ID",
                commentId, author.UserId ?? author.Username ?? comment.ProfilePath, recipientId);
            author = await CompleteAuthorAsync(context, author, comment.ProfilePath, new LookupBudget(1));
        }

        if (!IsRecipient(pageId, recipientId, author))
        {
            throw new InvalidOperationException(
                $"recipient_mismatch: comment {commentId} was written by {author.Name ?? author.Username ?? author.UserId ?? "someone else"} " +
                $"({author.UserId ?? author.Username ?? "unknown ID"}), not by recipient {recipientId}. Nothing was sent.");
        }

        step("find the comment's Send message link");
        // No hover and no scrolling of the comment first: the link is found in the comment's own action row and
        // clicked directly (the click scrolls it into view).
        var action = await FindCommentActionAsync(page, commentId,
            new[] { ("replied", PrivateReplySentControlName), ("send", SendMessageControlName) }, notes);
        _logger.LogInformation(
            "Private reply to comment {CommentId}: action row [{Names}] -> {Kind} ({Shown} of {Copies} copies of the comment shown)",
            commentId, action.Names, action.Kind, action.Shown, action.Copies);
        switch (action.Kind)
        {
            case "replied":
                throw AlreadyReplied(pageId, postId, commentId, $"the comment shows '{action.Name}'");
            case "send" when action.Disabled:
                throw AlreadyReplied(pageId, postId, commentId, "its 'Send message' link is greyed out");
            case "none" when action.Shown == 0:
                throw new InvalidOperationException(
                    $"Comment not found: comment {commentId} is in the page but not shown, even after trying to show the " +
                    $"comments ({action.Copies} hidden copies; tried: {string.Join(" | ", notes)}). Nothing was sent.");
            case "none":
                throw new InvalidOperationException(
                    $"not_allowed: there is no 'Send message' link under comment {commentId} (its actions: {action.Names}). " +
                    "The comment may be too old, or the person does not accept messages from the page. Nothing was sent.");
        }

        step("open the private reply dialog");
        var dialogsBefore = await page.Locator("[role=dialog]").CountAsync();
        await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
        // Facebook can open the dialog and still keep the click "waiting" (a page change it makes at the same time), so a
        // click that times out is not a failure by itself: what counts is whether the dialog opened. The click is
        // never repeated.
        try
        {
            await page.Locator("[data-fbm-action='send']").First.ClickAsync(new() { Timeout = 10000, NoWaitAfter = true });
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning("Private reply to comment {CommentId}: the click on 'Send message' timed out ({Error}); checking whether the dialog opened",
                commentId, ex.Message.Split('\n')[0]);
        }

        var dialog = await WaitForPrivateReplyDialogAsync(page, dialogsBefore)
            ?? throw new InvalidOperationException(
                $"Clicked 'Send message' under comment {commentId}, but no private reply dialog opened. Nothing was sent.");

        // Facebook's own words in the dialog, without the quoted comment (which could say anything).
        var quoted = Normalize(comment.Text ?? string.Empty);
        string Own(string text) => quoted.Length > 0 ? text.Replace(quoted, " ", StringComparison.Ordinal) : text;

        var dialogText = Normalize(await dialog.InnerTextAsync(new() { Timeout = 5000 }));
        if (AlreadyRepliedText.IsMatch(Own(dialogText)))
        {
            await page.Keyboard.PressAsync("Escape");
            throw AlreadyReplied(pageId, postId, commentId, "Facebook's dialog says a private reply was already sent");
        }

        step("check the dialog is for this comment");
        if (!QuotesComment(dialogText, comment.Text, author.Name))
        {
            await page.Keyboard.PressAsync("Escape");
            throw new InvalidOperationException(
                $"wrong_comment: the private reply dialog does not quote comment {commentId} or name its author. Nothing was sent.");
        }

        step("type the message");
        var box = dialog.Locator("[contenteditable='true'], textarea").First;
        try
        {
            await box.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 8000 });
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The private reply dialog has no message box. Nothing was sent.");
        }

        await TypeAsync(box, message, clickFirst: true);

        step("click Send Message");
        var send = dialog.GetByRole(AriaRole.Button, new() { NameRegex = SendMessageButtonName }).Last;
        try
        {
            await send.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5000 });
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The private reply dialog has no 'Send Message' button. Nothing was sent.");
        }

        try
        {
            await send.ClickAsync(new() { Timeout = 10000, NoWaitAfter = true });
        }
        catch (TimeoutException ex)
        {
            // The click may have gone through (the page changes while sending). Treated as clicked: the check below
            // says whether the dialog closed, and a send that cannot be confirmed is never retried.
            _logger.LogWarning("Private reply to comment {CommentId}: the click on 'Send Message' timed out ({Error}); treated as clicked",
                commentId, ex.Message.Split('\n')[0]);
        }

        // Clicked: from here the message may be out. Counted and recorded now, so a retry can never send it twice.
        _pacer.RecordSent();
        try
        {
            _posts.RecordPrivateReply(pageId, postId, commentId, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogError("Sent a private reply to comment {CommentId}, but could not record it: {Error}", commentId, ex.Message);
        }

        step("confirm the message was sent");
        // Sent: the dialog closes, or shows "Message sent", or its box is emptied.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        var confirmed = false;
        while (!confirmed && DateTime.UtcNow < deadline)
        {
            await page.WaitForTimeoutAsync(1000);
            if (await dialog.CountAsync() == 0 || !await dialog.IsVisibleAsync())
            {
                confirmed = true;
                break;
            }

            var text = Own(Normalize(await dialog.InnerTextAsync(new() { Timeout = 3000 })));
            if (AlreadyRepliedText.IsMatch(text))
            {
                throw new InvalidOperationException(
                    $"already_replied: Facebook refused: comment {commentId} already had a private reply.");
            }

            confirmed = PrivateReplyDoneText.IsMatch(text) || !await BoxHoldsAsync(box, message);
        }

        if (!confirmed)
        {
            throw new InvalidOperationException(
                "send_unconfirmed: clicked 'Send Message', but the dialog stayed open with the message in it. It may " +
                "not have been sent; it is not retried (check the page's inbox).");
        }

        _logger.LogInformation("✅ Private reply sent to comment {CommentId} ({Recipient})", commentId, recipientId);
        await Human.PauseAsync(2000, 4000);
    }

    private sealed record CommentAction(string Kind, string? Name, bool Disabled, int Copies, int Shown, string Names);

    /// <summary>
    /// Looks for one of the actions (kind, name pattern) in the comment's own row for up to 6 seconds (the row can
    /// render late). If no copy of the comment is shown, tries once to show the comments (e.g. open a reel's comments
    /// panel) and looks again.
    /// </summary>
    private async Task<CommentAction> FindCommentActionAsync(
        IPage page, string commentId, IReadOnlyList<(string Kind, Regex Name)> kinds, List<string> notes)
    {
        var action = await PollCommentActionAsync(page, commentId, kinds);
        if (action.Shown > 0)
        {
            return action;
        }

        _logger.LogInformation(
            "Comment {CommentId} is in the page but not shown ({Copies} hidden copies); trying to show the comments",
            commentId, action.Copies);
        await TryShowCommentsAsync(page, notes);
        try
        {
            await WaitForCommentAsync(page, commentId, 15, notes);
        }
        catch (InvalidOperationException)
        {
            return action;
        }

        return await PollCommentActionAsync(page, commentId, kinds);
    }

    private static async Task<CommentAction> PollCommentActionAsync(
        IPage page, string commentId, IReadOnlyList<(string Kind, Regex Name)> kinds)
    {
        var rules = kinds.Select(k => new[] { k.Kind, k.Name.ToString() }).ToArray();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(6);
        while (true)
        {
            var found = await page.EvaluateAsync<JsonElement>(FindCommentActionScript, new object[] { commentId, rules });
            var action = new CommentAction(
                found.GetProperty("kind").GetString() ?? "none",
                found.GetProperty("name").ValueKind == JsonValueKind.String ? found.GetProperty("name").GetString() : null,
                found.GetProperty("disabled").GetBoolean(),
                found.GetProperty("copies").GetInt32(),
                found.GetProperty("shown").GetInt32(),
                found.GetProperty("names").GetString() ?? string.Empty);
            if (action.Kind != "none" || action.Shown == 0 || DateTime.UtcNow >= deadline)
            {
                return action;
            }

            await page.WaitForTimeoutAsync(500);
        }
    }

    /// <summary>The private reply dialog that opened: one whose text says "private reply", else a new dialog with a box.</summary>
    private static async Task<ILocator?> WaitForPrivateReplyDialogAsync(IPage page, int dialogsBefore)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await page.WaitForTimeoutAsync(500);
            var named = page.Locator("[role=dialog]").Filter(new() { HasTextRegex = PrivateReplyDialogText });
            if (await named.CountAsync() > 0 && await named.Last.IsVisibleAsync())
            {
                await named.Last.EvaluateAsync("el => el.setAttribute('data-fbm-private-reply', '1')");
                return page.Locator("[data-fbm-private-reply='1']").First;
            }

            var dialogs = page.Locator("[role=dialog]");
            var count = await dialogs.CountAsync();
            if (count > dialogsBefore)
            {
                var last = dialogs.Nth(count - 1);
                if (await last.Locator("[contenteditable='true'], textarea").CountAsync() > 0)
                {
                    await last.EvaluateAsync("el => el.setAttribute('data-fbm-private-reply', '1')");
                    return page.Locator("[data-fbm-private-reply='1']").First;
                }
            }
        }

        return null;
    }

    /// <summary>The dialog quotes the comment (its first words) or names its author.</summary>
    private static bool QuotesComment(string dialogText, string? commentText, string? authorName)
    {
        var quote = Normalize(commentText ?? string.Empty);
        quote = quote[..Math.Min(quote.Length, 15)];
        var name = Normalize(authorName ?? string.Empty);
        return (quote.Length > 0 && dialogText.Contains(quote, StringComparison.OrdinalIgnoreCase))
            || (name.Length > 0 && dialogText.Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    private static string Normalize(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    private static async Task<bool> BoxHoldsAsync(ILocator box, string message)
    {
        var probe = Normalize(message);
        probe = probe[..Math.Min(probe.Length, 20)];
        try
        {
            if (await box.CountAsync() == 0)
            {
                return false;
            }

            var value = await box.EvaluateAsync<string>("el => el.value ?? el.innerText ?? ''");
            return probe.Length > 0 && Normalize(value).Contains(probe, StringComparison.Ordinal);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    /// <summary>Records the comment as replied (so later sends fail at once) and returns the error to throw.</summary>
    private InvalidOperationException AlreadyReplied(string pageId, string postId, string commentId, string why)
    {
        try
        {
            _posts.RecordPrivateReply(pageId, postId, commentId, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not record comment {CommentId} as replied: {Error}", commentId, ex.Message);
        }

        return new InvalidOperationException(
            $"already_replied: comment {commentId} already got a private reply ({why}). Facebook allows one per comment; nothing was sent.");
    }

    /// <summary>The comment's author is the recipient: same numeric ID or username, or the same known commenter.</summary>
    private bool IsRecipient(string pageId, string recipientId, CommentAuthor author)
    {
        if (recipientId == author.UserId || string.Equals(recipientId, author.Username, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var known = _commenters.Find(pageId, recipientId);
        return known is not null
            && ((author.UserId is not null && known.UserId == author.UserId)
                || (author.Username is not null && string.Equals(known.Username, author.Username, StringComparison.OrdinalIgnoreCase)));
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

        return await WithBrowserAsync(pageId, (context, page) =>
            ReplyStepsAsync(context, page, pageId, postId, commentId, message, timeoutSec));
    }

    /// <summary>The public reply itself, in an open browser already acting as the page.</summary>
    private async Task<CommentReplyResult> ReplyStepsAsync(
        IBrowserContext context, IPage page, string pageId, string postId, string commentId, string message, int timeoutSec)
    {
        var notes = new List<string>();
        await OpenCommentsAsync(page, pageId, postId, commentId, timeoutSec, notes);

        var comment = await WaitForCommentAsync(page, commentId, Math.Min(timeoutSec, 60), notes);
        if (IsPage(comment.Author, pageId))
        {
            throw new InvalidOperationException($"Comment {commentId} was written by the page itself; not replying to it.");
        }

        // The post's own ID as the posts read saved it; a reel's comment links may name another ID.
        var storyId = _posts.Find(pageId, postId)?.StoryId ?? comment.PostId ?? postId;

        // The comment is on the page's post: record its author now, even if the reply below fails.
        if (comment.Author.UserId is not null || comment.Author.Username is not null)
        {
            _commenters.Record(pageId, comment.Author, storyId, commentId);
        }

        // The Reply control of this comment's own row (a shown copy, never a reply nested in it), clicked directly:
        // the click scrolls it into view.
        var action = await FindCommentActionAsync(page, commentId, new[] { ("reply", ReplyControlName) }, notes);
        _logger.LogInformation(
            "Reply to comment {CommentId}: action row [{Names}] -> {Kind} ({Shown} of {Copies} copies of the comment shown)",
            commentId, action.Names, action.Kind, action.Shown, action.Copies);
        if (action.Shown == 0)
        {
            throw new InvalidOperationException(
                $"Comment {commentId} was found in the page but is not shown, even after trying to show the comments " +
                $"({action.Copies} hidden copies; tried: {string.Join(" | ", notes)}). Nothing was posted.");
        }

        if (action.Kind == "none")
        {
            throw new InvalidOperationException(
                $"No 'Reply' control found under comment {commentId} (its actions: {action.Names}). Comments may be turned off for this post.");
        }

        await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
        try
        {
            await page.Locator("[data-fbm-action='reply']").First.ClickAsync(new() { Timeout = 10000, NoWaitAfter = true });
        }
        catch (TimeoutException ex)
        {
            // The click may have opened the reply box all the same: what counts is whether a box is open.
            _logger.LogWarning("Reply to comment {CommentId}: the click on 'Reply' timed out ({Error}); checking for the reply box",
                commentId, ex.Message.Split('\n')[0]);
        }

        var box = await WaitForReplyBoxAsync(page);

        // The box may already hold a tag of the commenter's name, with the caret after it: type at the caret.
        await TypeAndSubmitAsync(box, message, clickFirst: false);
        await EnsureSubmittedAsync(box, message);
        _logger.LogInformation("✅ Replied to comment {CommentId}", commentId);

        // An author shown only by username (or a /people/ link) gets their numeric ID looked up after the reply,
        // so the reply isn't delayed.
        // The reply is posted: nothing after this may fail the job, or a caller would retry and reply twice.
        var author = comment.Author;
        try
        {
            author = await CompleteAuthorAsync(context, comment.Author, comment.ProfilePath, new LookupBudget(1));
            if (author != comment.Author && !IsPage(author, pageId) && (author.UserId ?? author.Username) is not null)
            {
                _commenters.Record(pageId, author, storyId, commentId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Replied, but could not record the commenter's ID: {Error}", ex.Message);
        }

        return new CommentReplyResult(author, comment.Text);
    }

    /// <summary>
    /// Reads the comments of one of the page's posts and adds their authors to the commenters list. Nothing is
    /// typed or sent, so it does not count against the daily cap. Loads more comments (and, if asked, replies)
    /// until maxComments are shown or there is nothing more to load. The comments are also saved with the post.
    /// </summary>
    public async Task<CommentScanResult> ScanCommentsAsync(
        string pageId, string postId, int maxComments = 100, bool includeReplies = false, int timeoutSec = 60)
    {
        timeoutSec = Math.Clamp(timeoutSec, 10, 120);
        maxComments = Math.Clamp(maxComments, 1, MaxCommentsLimit);
        pageId = FacebookIds.PageId(pageId);
        postId = FacebookIds.PostId(pageId, postId);

        _logger.LogInformation("Scanning comments of post {PostId} as page {PageId}", postId, pageId);

        return await WithBrowserAsync(pageId, (context, page) => ScanPostCommentsAsync(
            context, page, pageId, postId, maxComments, includeReplies, timeoutSec, new LookupBudget(MaxProfileLookupsPerScan)));
    }

    /// <summary>
    /// Reads the page's latest posts from its feed and its Reels tab (as the page), saves them, and with
    /// includeComments also reads each post's comments (recording their authors as commenters). Nothing is posted,
    /// so it does not count against the daily cap. The feed shows a reel as a plain post; Facebook's data about the
    /// posts (see StoryHarvest) ties each reel to its post, so a reel comes back once, as type "reel" with its
    /// videoId and its post's storyId.
    /// </summary>
    public async Task<PostScanResult> ScanPostsAsync(
        string pageId, int maxPosts = 10, bool includeComments = false, int maxCommentsPerPost = 50,
        bool includeReplies = false, int timeoutSec = 60, bool includeReels = true)
    {
        timeoutSec = Math.Clamp(timeoutSec, 10, 120);
        maxPosts = Math.Clamp(maxPosts, 1, 50);
        maxCommentsPerPost = Math.Clamp(maxCommentsPerPost, 1, MaxCommentsLimit);
        pageId = FacebookIds.PageId(pageId);

        _logger.LogInformation("Reading up to {Max} posts of page {PageId}", maxPosts, pageId);

        return await WithBrowserAsync(pageId, async (context, page) =>
        {
            var notes = new List<string>();
            var harvest = new StoryHarvest();
            harvest.Watch(page);
            List<PagePost> posts;
            string feedUrl;
            try
            {
                var feed = await ReadFeedAsync(page, pageId, maxPosts, timeoutSec, notes, harvest);
                feedUrl = page.Url;
                var reels = new List<string>();
                if (includeReels)
                {
                    try
                    {
                        await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
                        reels = await ReadReelsTabAsync(page, pageId, maxPosts, timeoutSec, notes, harvest);
                    }
                    catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                    {
                        _logger.LogWarning("Could not read the Reels tab of page {PageId}: {Error}", pageId, ex.Message);
                        notes.Add($"Reels tab not read: {ex.Message.Split('\n')[0]}");
                    }
                }

                await harvest.SettleAsync(TimeSpan.FromSeconds(5));
                posts = MergePosts(feed, reels, harvest, id => _posts.Find(pageId, id), maxPosts, notes);
            }
            finally
            {
                harvest.Stop(page);
            }

            _posts.SaveFeed(pageId, posts);

            // A reel may look like a plain post in the feed; a comment scan that opened it learned its type.
            posts = posts.Select(post => WithStoredType(pageId, post)).ToList();
            _logger.LogInformation("✅ Found {Count} posts of page {PageId}", posts.Count, pageId);

            if (posts.Count == 0)
            {
                await SaveScreenshotAsync(page, "posts-empty", string.Join(" | ", notes));
            }

            var items = new List<PostScanItem>();
            var budget = new LookupBudget(MaxProfileLookupsPerScan);
            foreach (var post in posts)
            {
                if (!includeComments)
                {
                    items.Add(new PostScanItem(post, null, null));
                    continue;
                }

                try
                {
                    await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
                    var scan = await ScanPostCommentsAsync(
                        context, page, pageId, post.PostId, maxCommentsPerPost, includeReplies, timeoutSec, budget);
                    var updated = WithStoredType(pageId, scan.StoryId is not null && post.StoryId is null
                        ? post with { StoryId = scan.StoryId, PostId = scan.StoryId }
                        : post);
                    items.Add(new PostScanItem(updated, scan.Comments,
                        scan.Comments.Count == 0 && scan.Notes is { Count: > 0 } ? string.Join(" | ", scan.Notes) : null));
                }
                catch (Exception ex) when (ex is InvalidOperationException or PlaywrightException or TimeoutException)
                {
                    _logger.LogWarning("Could not read the comments of post {PostId}: {Error}", post.PostId, ex.Message);
                    await SaveScreenshotAsync(page, "error", ex.Message);
                    items.Add(new PostScanItem(post, null, ex.Message));
                }
            }

            return new PostScanResult(items, feedUrl, notes);
        });
    }

    /// <summary>The comment scan itself, in an open browser already acting as the page.</summary>
    private async Task<CommentScanResult> ScanPostCommentsAsync(
        IBrowserContext context, IPage page, string pageId, string postId, int maxComments, bool includeReplies,
        int timeoutSec, LookupBudget budget)
    {
        var notes = new List<string>();
        void Say(string what) => _sessionManager.Activity = $"scan {postId}: {what} ({DateTime.UtcNow:HH:mm:ss}Z)";
        Say("opening the post");
        await OpenCommentsAsync(page, pageId, postId, commentId: null, timeoutSec, notes);
        Say("post opened");

        // The reel or video the post opened as. The reel viewer can move to the next reel; its comments are not
        // this post's, so loading stops if that happens.
        var openedUrl = page.Url;
        var videoId = VideoIdOf(openedUrl);
        var inReelViewer = IsReelViewer(openedUrl);

        // A post page also shows more of the page's posts below it, with their comments. Comment links name their
        // post, so only the comments of this post are kept: the post is known from the feed, or is the post ID
        // asked for, or else the post of the first comment on the page (the post itself is at the top).
        // A post that opened in the reel viewer was asked for by its own ID (or by the reel's).
        var known = _posts.Find(pageId, postId);
        var storyId = known?.StoryId
            ?? (inReelViewer && postId != videoId && !postId.StartsWith("pfbid", StringComparison.Ordinal) ? postId : null);
        var ownIds = new HashSet<string?> { null, postId, known?.VideoId, videoId };
        var acceptedReelPost = false;
        async Task<List<RawComment>> ReadOwnCommentsAsync()
        {
            var all = await ReadCommentsAsync(page);
            storyId ??= all.Any(c => c.PostId == postId)
                ? postId
                : all.Select(c => c.PostId).FirstOrDefault(id => id is not null);
            var own = all.Where(c => ownIds.Contains(c.PostId) || c.PostId == storyId).ToList();

            // The reel viewer shows one comments panel, the open reel's. If its comment links name a post ID of
            // their own (one for all of them), they are still this reel's comments.
            var named = all.Select(c => c.PostId).Distinct().ToList();
            if (own.Count == 0 && inReelViewer && named is [{ } reelPost])
            {
                if (!acceptedReelPost)
                {
                    notes.Add($"Comments in the reel's panel name post {reelPost}; kept as this reel's");
                    acceptedReelPost = true;
                }

                ownIds.Add(reelPost);
                return all;
            }

            return own;
        }

        // Facebook's default order ("Most relevant") hides comments it ranks low; "All comments" shows every one.
        Say("switching to all comments");
        await TryShowAllCommentsAsync(page, notes);

        // The comments seen so far, in the order first seen. A round's read replaces nothing: the comments panel may
        // unmount the ones scrolled out of view, and a read that only counted what is in the page now would lose them.
        var seen = new Dictionary<string, RawComment>();
        int AddSeen(IEnumerable<RawComment> read)
        {
            var added = 0;
            foreach (var c in read)
            {
                if (seen.TryAdd(c.CommentId, c))
                {
                    added++;
                }
            }

            return added;
        }

        Say("first read");
        AddSeen(await ReadOwnCommentsAsync());
        var expected = await ExpectedCommentCountAsync(page);
        var started = DateTime.UtcNow;
        var stalls = 0;
        var rounds = 0;
        for (; rounds < MaxCommentScanRounds && seen.Count < maxComments; rounds++)
        {
            if (DateTime.UtcNow - started > MaxCommentScanTime)
            {
                notes.Add($"Stopped loading after {MaxCommentScanTime.TotalMinutes:0} minutes with {seen.Count} comments");
                break;
            }

            if (inReelViewer && VideoIdOf(page.Url) != videoId)
            {
                notes.Add($"The reel viewer moved on to {page.Url}; stopped loading comments");
                break;
            }

            Say($"round {rounds}: {seen.Count} comments, loading more");
            var loaded = await LoadMoreCommentsAsync(page, includeReplies);
            Say($"round {rounds}: {seen.Count} comments, reading");
            if (!loaded)
            {
                // Nothing to click and the panel did not scroll: maybe the next comments are still on their way.
                await Human.PauseAsync(2000, 3000);
            }

            if (inReelViewer && VideoIdOf(page.Url) != videoId)
            {
                notes.Add($"The reel viewer moved on to {page.Url}; stopped loading comments");
                break;
            }

            var added = AddSeen(await ReadOwnCommentsAsync());
            if (added > 0)
            {
                stalls = 0;
                if (rounds % 10 == 0)
                {
                    _logger.LogInformation("Loading comments of post {PostId}: {Count} so far (round {Round}); {Memory}",
                        postId, seen.Count, rounds, MemoryInfo.Describe());
                }

                continue;
            }

            if (expected is { } total && seen.Count >= total)
            {
                break;
            }

            if (++stalls >= MaxCommentScanStalls)
            {
                break;
            }

            await Human.PauseAsync(1500, 2500);
        }

        Say($"loaded {seen.Count} comments; looking up authors and saving");
        var comments = seen.Values.ToList();
        notes.Add(expected is { } n
            ? $"Read {comments.Count} comments after {rounds} loads in {(DateTime.UtcNow - started).TotalSeconds:0}s; Facebook says {n} (replies count in that number{(includeReplies ? "" : "; includeReplies is off")}); {MemoryInfo.Describe()}"
            : $"Read {comments.Count} comments after {rounds} loads in {(DateTime.UtcNow - started).TotalSeconds:0}s; {MemoryInfo.Describe()}");

        var result = new List<ScannedComment>();
        var toRecord = new List<(CommentAuthor Author, string PostId, string CommentId)>();
        foreach (var raw in comments.Take(maxComments))
        {
            // Profile lookups open pages, so a scan does only a few; the rest keep their username.
            var author = await CompleteAuthorAsync(context, raw.Author, raw.ProfilePath, budget);
            var byPage = IsPage(author, pageId);
            if (!byPage && (author.UserId ?? author.Username) is not null)
            {
                toRecord.Add((author, storyId ?? postId, raw.CommentId));
            }

            result.Add(new ScannedComment(raw.CommentId, raw.ParentCommentId, author, raw.Text, byPage));
        }

        // One save for all the commenters (not one per comment: each save writes the whole list to the database).
        _commenters.RecordMany(pageId, toRecord);

        var type = inReelViewer ? "reel" : videoId is not null ? "video" : null;
        _posts.SaveComments(pageId, postId, storyId, videoId, result, type);
        _logger.LogInformation("✅ Scanned {Count} comments on post {PostId}", result.Count, postId);

        if (result.Count == 0)
        {
            if (!notes.Any(n => n.StartsWith(NoCommentsVisible, StringComparison.Ordinal)))
            {
                notes.Add($"No comments of this post among those shown; {await DescribeCommentsAsync(page)}");
            }

            await SaveScreenshotAsync(page, "comments-empty", string.Join(" | ", notes));
        }

        return new CommentScanResult(result, storyId, openedUrl, notes);
    }

    // The comments sort control ("Most relevant" is Facebook's default and hides comments it ranks low) and the entry
    // of its menu that shows every comment.
    private static readonly Regex CommentSortName =
        new(@"^\s*(most relevant|top comments|newest|oldest|الأكثر صلة|الأحدث|الأقدم|الأكثر ملاءمة|التعليقات الأبرز)\s*$",
            RegexOptions.IgnoreCase);

    private static readonly Regex AllCommentsName =
        new(@"^\s*(all comments|كل التعليقات|جميع التعليقات|عرض كل التعليقات)", RegexOptions.IgnoreCase);

    /// <summary>
    /// Switches the comments' order from "Most relevant" to "All comments", which shows the comments Facebook would
    /// otherwise hide. Best effort: when the control or the entry is not found, the scan goes on with what is shown.
    /// </summary>
    private async Task TryShowAllCommentsAsync(IPage page, List<string> notes)
    {
        try
        {
            var sort = await FirstOnScreenAsync(page,
                page.GetByRole(AriaRole.Button, new() { NameRegex = CommentSortName })
                    .Or(page.GetByRole(AriaRole.Combobox, new() { NameRegex = CommentSortName })));
            if (sort is null)
            {
                var already = page.GetByRole(AriaRole.Button, new() { NameRegex = AllCommentsName });
                notes.Add(await already.CountAsync() > 0
                    ? "Comments are already shown as 'All comments'"
                    : "No comment order control found (comments are read in the order shown)");
                return;
            }

            var current = (await sort.InnerTextAsync(new() { Timeout = 3000 })).Trim();
            await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
            await sort.ClickAsync(new() { Timeout = 5000 });

            var entry = page.GetByRole(AriaRole.Menuitem, new() { NameRegex = AllCommentsName })
                .Or(page.GetByRole(AriaRole.Menuitemradio, new() { NameRegex = AllCommentsName }))
                .Or(page.GetByRole(AriaRole.Option, new() { NameRegex = AllCommentsName }));
            var item = await FirstOnScreenAsync(page, entry);
            if (item is null)
            {
                var shown = await page.EvaluateAsync<string[]>(@"() => [...document.querySelectorAll('[role=menuitem],[role=menuitemradio],[role=option],[role=menu] [role=button]')]
                    .filter(e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0; })
                    .slice(0, 8).map(e => (e.innerText || e.getAttribute('aria-label') || '').trim().replace(/\s+/g, ' ').slice(0, 60))");
                await page.Keyboard.PressAsync("Escape");
                notes.Add($"Comment order '{current}': the 'All comments' entry was not found; the menu showed: " +
                    (shown.Length > 0 ? string.Join(" | ", shown) : "nothing"));
                return;
            }

            await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
            await item.ClickAsync(new() { Timeout = 5000 });
            await Human.PauseAsync(2000, 3500); // the comments reload in the new order
            notes.Add($"Comment order changed from '{current}' to 'All comments'");
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            notes.Add($"Comment order not changed: {ex.Message.Split('\n')[0]}");
            try
            {
                await page.Keyboard.PressAsync("Escape");
            }
            catch (PlaywrightException)
            {
                // The menu was not open: nothing to close.
            }
        }
    }

    // The comment count Facebook shows on a post or reel: "12 comments", "Comment, 182 comments", "1.2K comments".
    private const string ExpectedCountScript = @"() => {
      const digits = t => t.replace(/[٠-٩]/g, d => String('٠١٢٣٤٥٦٧٨٩'.indexOf(d)));
      const re = /([\d٠-٩][\d٠-٩.,]*)\s*([KkMm]?)\s*(comments?|تعليقات|تعليقًا|تعليق)\s*$/i;
      let best = null;
      for (const e of document.querySelectorAll('[role=button],[role=link],a[href],span')) {
        const r = e.getBoundingClientRect();
        if (!(r.width > 0 && r.height > 0) || r.left < 0 || r.top < 0 || r.left > innerWidth || r.top > innerHeight) continue;
        const text = (e.getAttribute('aria-label') || e.innerText || '').trim();
        if (text.length > 60) continue;
        const m = digits(text).match(re);
        if (!m) continue;
        let n = parseFloat(m[1].replace(/,/g, ''));
        if (!isFinite(n)) continue;
        if (/k/i.test(m[2])) n *= 1000; else if (/m/i.test(m[2])) n *= 1000000;
        best = Math.max(best || 0, Math.round(n));
      }
      return best;
    }";

    /// <summary>How many comments Facebook says the open post has (replies included), or null when it shows no count.</summary>
    private static async Task<int?> ExpectedCommentCountAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<int?>(ExpectedCountScript);
        }
        catch (PlaywrightException)
        {
            return null;
        }
    }

    /// <summary>The post's type as a comment scan saved it (a reel can look like a plain post in the feed).</summary>
    private PagePost WithStoredType(string pageId, PagePost post)
    {
        var stored = _posts.Find(pageId, post.PostId);
        if (stored is null)
        {
            return post;
        }

        var type = stored.Type is "reel" or "video" && post.Type is "post" or "video" ? stored.Type : post.Type;
        return post with { Type = type, VideoId = post.VideoId ?? stored.VideoId };
    }

    /// <summary>
    /// Opens the page's profile and scrolls its feed until maxPosts posts are read or no new ones load.
    /// </summary>
    private async Task<List<PagePost>> ReadFeedAsync(
        IPage page, string pageId, int maxPosts, int timeoutSec, List<string> notes, StoryHarvest harvest)
    {
        var url = $"{FacebookHome}/profile.php?id={pageId}";
        _logger.LogInformation("Opening the page's feed: {Url}", url);
        await harvest.AddAsync(await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeoutSec * 1000 }));
        await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);

        try
        {
            await page.Locator("[aria-posinset], [data-pagelet^='TimelineFeedUnit']").First.WaitForAsync(new()
            {
                State = WaitForSelectorState.Attached,
                Timeout = 20000
            });
        }
        catch (TimeoutException)
        {
            notes.Add($"No feed posts appeared at {page.Url}");
            return new List<PagePost>();
        }

        // Keyed by the feed unit, so a post whose numeric ID shows up only later (when its comments load) is merged.
        var byUnit = new Dictionary<int, PagePost>();
        var idle = 0;
        await page.Mouse.MoveAsync(Human.Between(500, 760), Human.Between(350, 550));
        for (var round = 0; round < MaxFeedScrolls && idle < 4; round++)
        {
            var before = byUnit.Count;
            foreach (var (unit, post) in await ReadPostsAsync(page, pageId))
            {
                byUnit[unit] = post;
            }

            if (Distinct(byUnit.OrderBy(kv => kv.Key).Select(kv => kv.Value)).Count >= maxPosts)
            {
                break;
            }

            idle = byUnit.Count == before ? idle + 1 : 0;
            await page.Mouse.WheelAsync(0, Human.Between(1400, 2200));
            await Human.PauseAsync(1500, 3000);
        }

        var posts = Distinct(byUnit.OrderBy(kv => kv.Key).Select(kv => kv.Value)).Take(maxPosts).ToList();
        notes.Add($"Read {posts.Count} posts at {page.Url}");
        return posts;

        // The same post can show twice (e.g. pinned and in the timeline): keep the first.
        static List<PagePost> Distinct(IEnumerable<PagePost> posts)
        {
            var seen = new HashSet<string>();
            var list = new List<PagePost>();
            foreach (var post in posts)
            {
                var ids = post.Ids().ToList();
                if (ids.Any(seen.Contains))
                {
                    continue;
                }

                ids.ForEach(id => seen.Add(id));
                list.Add(post);
            }

            return list;
        }
    }

    /// <summary>
    /// Opens the page's Reels tab and scrolls it until maxReels reels are listed or no more load. Returns the reel
    /// IDs, newest first. The tab loads its reels (with their posts' IDs) through GraphQL, which harvest reads.
    /// </summary>
    private async Task<List<string>> ReadReelsTabAsync(
        IPage page, string pageId, int maxReels, int timeoutSec, List<string> notes, StoryHarvest harvest)
    {
        var url = $"{FacebookHome}/profile.php?id={pageId}&sk=reels_tab";
        _logger.LogInformation("Opening the page's Reels tab: {Url}", url);
        await harvest.AddAsync(await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeoutSec * 1000 }));

        try
        {
            await page.Locator("a[href*='/reel/']").First.WaitForAsync(new()
            {
                State = WaitForSelectorState.Attached,
                Timeout = 15000
            });
        }
        catch (TimeoutException)
        {
            notes.Add($"No reels on the Reels tab at {page.Url}");
            return new List<string>();
        }

        var reels = new List<string>();
        var idle = 0;
        await page.Mouse.MoveAsync(Human.Between(500, 760), Human.Between(350, 550));
        for (var round = 0; round < MaxFeedScrolls && idle < 3; round++)
        {
            var before = reels.Count;
            foreach (var id in await page.EvaluateAsync<string[]>(ReadReelsScript))
            {
                if (!reels.Contains(id))
                {
                    reels.Add(id);
                }
            }

            if (reels.Count >= maxReels)
            {
                break;
            }

            idle = reels.Count == before ? idle + 1 : 0;
            await page.Mouse.WheelAsync(0, Human.Between(1400, 2200));
            await Human.PauseAsync(1500, 3000);
        }

        reels = reels.Take(maxReels).ToList();
        notes.Add($"Read {reels.Count} reels at {page.Url}");
        return reels;
    }

    // The reel tiles of a page's Reels tab, in page order (newest first). Their links carry ?s=fb_shorts_profile;
    // when any does, only those count (other /reel/ links on the page are not the page's reels).
    private const string ReadReelsScript = @"() => {
      const root = document.querySelector('[role=main]') || document;
      const links = [...root.querySelectorAll('a[href*=""/reel/""]')];
      const tiles = links.filter(a => (a.getAttribute('href') || '').includes('fb_shorts_profile'));
      const ids = [];
      for (const a of (tiles.length ? tiles : links)) {
        const m = (a.getAttribute('href') || '').match(/\/reel\/(\d+)/);
        if (m && !ids.includes(m[1])) ids.push(m[1]);
      }
      return ids;
    }";

    /// <summary>
    /// Joins the feed's posts and the Reels tab's reels into one list, newest first, each post once. Facebook's
    /// data (harvest) names each post's video and when it was posted: a feed post whose video is a reel becomes
    /// type "reel" with its videoId, and a reel of the tab is the feed post of the same post ID. A reel the feed did
    /// not reach is listed by its post's ID when known (else by its reel ID). Posts are ordered by when they were
    /// posted; one without a time keeps its place after the post before it in its own list.
    /// </summary>
    public static List<PagePost> MergePosts(
        IReadOnlyList<PagePost> feed, IReadOnlyList<string> reelIds, StoryHarvest harvest,
        Func<string, StoredPost?> stored, int maxPosts, List<string> notes)
    {
        PagePost AsReel(PagePost post, string videoId) => post with
        {
            Type = "reel",
            VideoId = videoId,
            Url = $"{FacebookHome}/reel/{videoId}/"
        };

        var posts = new List<PagePost>();
        foreach (var raw in feed)
        {
            var post = raw;
            var facts = harvest.ByStory(post.StoryId) ?? harvest.ByVideo(post.VideoId);
            if (facts is not null)
            {
                post = post with
                {
                    StoryId = post.StoryId ?? facts.StoryId,
                    PostId = post.StoryId ?? facts.StoryId,
                    VideoId = post.VideoId ?? facts.VideoId,
                    CreatedUtc = post.CreatedUtc ?? facts.CreatedUtc
                };
            }

            if (post.VideoId is not null && post.Type != "reel" && (harvest.IsReel(post.VideoId) || reelIds.Contains(post.VideoId)))
            {
                post = AsReel(post, post.VideoId);
            }

            posts.Add(post);
        }

        var matched = 0;
        var reels = new List<PagePost>();
        foreach (var reelId in reelIds)
        {
            // A reel known from an earlier scan keeps the post ID that scan found, and its text.
            var facts = harvest.ByVideo(reelId);
            var known = stored(reelId);
            var storyId = facts?.StoryId ?? known?.StoryId;
            var index = posts.FindIndex(p => p.VideoId == reelId || (storyId is not null && p.StoryId == storyId));
            if (index >= 0)
            {
                var post = posts[index];
                posts[index] = (post.Type == "reel" ? post : AsReel(post, reelId)) with
                {
                    CreatedUtc = post.CreatedUtc ?? facts?.CreatedUtc
                };
                matched++;
                continue;
            }

            if (reels.Any(r => r.VideoId == reelId))
            {
                continue;
            }

            reels.Add(new PagePost
            {
                PostId = storyId ?? reelId,
                StoryId = storyId,
                VideoId = reelId,
                Type = "reel",
                Url = $"{FacebookHome}/reel/{reelId}/",
                Text = known?.Text,
                Age = known?.Age,
                CreatedUtc = facts?.CreatedUtc ?? known?.CreatedUtc
            });
        }

        if (reelIds.Count > 0)
        {
            notes.Add($"Reels tab: {reelIds.Count} reels, {matched} of them in the feed read, {reels.Count} added");
        }

        // Newest first. A post without a time sorts as the one before it in its own list (feed or Reels tab).
        var ordered = Keyed(posts, 0).Concat(Keyed(reels, 1))
            .OrderByDescending(x => x.Key)
            .ThenBy(x => x.Source)
            .ThenBy(x => x.Index)
            .Select(x => x.Post)
            .Take(maxPosts)
            .ToList();
        return ordered;

        static IEnumerable<(PagePost Post, DateTime Key, int Source, int Index)> Keyed(List<PagePost> list, int source)
        {
            var key = DateTime.MaxValue;
            for (var i = 0; i < list.Count; i++)
            {
                key = list[i].CreatedUtc ?? key;
                yield return (list[i], key, source, i);
            }
        }
    }

    private static async Task<List<(int Unit, PagePost Post)>> ReadPostsAsync(IPage page, string pageId)
    {
        var json = await page.EvaluateAsync<JsonElement>(ReadPostsScript);
        var posts = new List<(int, PagePost)>();
        foreach (var item in json.EnumerateArray())
        {
            string? Str(string name) =>
                item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            var storyId = Str("storyId");
            var videoId = Str("videoId");
            var pfbid = Str("pfbid");
            var photoId = Str("photoId");
            var postId = storyId ?? videoId ?? pfbid ?? photoId;
            if (postId is null)
            {
                continue;
            }

            var url = Str("url") ?? (storyId ?? pfbid) switch
            {
                { } id => $"{FacebookHome}/permalink.php?story_fbid={id}&id={pageId}",
                null => null
            };

            posts.Add((item.GetProperty("unit").GetInt32(), new PagePost
            {
                PostId = postId,
                StoryId = storyId,
                VideoId = videoId,
                Pfbid = pfbid,
                PhotoId = photoId,
                Type = Str("type") ?? "post",
                Url = url,
                Text = Str("text"),
                Age = Str("age")
            }));
        }

        return posts;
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
            // Video is never needed to read or reply to comments, and a reel's player streams it all the time: left
            // out, the browser uses far less memory (the container is restarted, and the job lost, when it runs out).
            await context.RouteAsync("**/*", route => route.Request.ResourceType == "media" ? route.AbortAsync() : route.ContinueAsync());
            var page = await GetPageAsync(context);
            _sessionManager.LivePage = page;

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
            catch (Exception ex)
            {
                await SaveScreenshotAsync(page, "error", ex.Message);
                throw;
            }
            finally
            {
                _sessionManager.LivePage = null;
                _sessionManager.Activity = null;
                await context.CloseAsync();

                // With a database, the used login is saved there now and then (never throws).
                await _sessionManager.PersistProfileAsync(force: false);

                // The container has a memory limit: log what the service holds after each job, to see a trend.
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                _logger.LogInformation("Memory after the job: {WorkingSet} MB in use, {Managed} MB managed",
                    self.WorkingSet64 / 1048576, GC.GetTotalMemory(false) / 1048576);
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
    /// A post already read from the page's feed is opened by its numeric ID, or by its URL when it has none.
    /// </summary>
    private async Task OpenPostAsync(IPage page, string pageId, string postId, string? commentId, int timeoutSec)
    {
        var known = _posts.Find(pageId, postId);
        var url = known is { StoryId: null, PhotoId: not null, Url: not null } && known.PhotoId == postId
            ? known.Url
            : $"{FacebookHome}/permalink.php?story_fbid={known?.StoryId ?? postId}&id={pageId}";
        if (commentId is not null)
        {
            url += (url.Contains('?') ? "&" : "?") + $"comment_id={commentId}";
        }

        _logger.LogInformation("Opening post: {Url}", url);
        await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeoutSec * 1000 });
        await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
        EnsureOwnedByPage(page.Url, pageId, postId);

        if (await page.GetByText(UnavailableText).First.IsVisibleAsync())
        {
            throw new InvalidOperationException(
                $"Post {postId} is not available on page {pageId} (wrong ID, deleted, or not a post of this page).");
        }
    }

    private static string? VideoIdOf(string url)
    {
        var match = VideoIdInUrl.Match(url);
        return match.Success
            ? new[] { match.Groups[1], match.Groups[2], match.Groups[3] }.First(g => g.Success).Value
            : null;
    }

    /// <summary>A video page names its owner in the URL: refuse a video of someone else.</summary>
    private static void EnsureOwnedByPage(string url, string pageId, string postId)
    {
        var owner = VideoOwnerInUrl.Match(url);
        if (owner.Success && owner.Groups[1].Value != pageId)
        {
            throw new InvalidOperationException($"Post {postId} belongs to {owner.Groups[1].Value}, not to page {pageId}.");
        }
    }

    /// <summary>
    /// Opens the post and makes its comments visible. A photo or text post shows them under the post. A reel opens
    /// in the reel viewer, where they stay hidden until the "Comment, N comments" button opens the comments panel.
    /// If no such control is found, the same video is opened as a video page (/{pageId}/videos/{id}), which lists
    /// comments beside it when Facebook does not send it back to the reel viewer.
    /// Returns false when no comment showed up (the post may have none). notes records what was tried and, then,
    /// what the page showed (comment controls, comment links), which goes with the comments-empty screenshot.
    /// </summary>
    private async Task<bool> OpenCommentsAsync(
        IPage page, string pageId, string postId, string? commentId, int timeoutSec, List<string> notes)
    {
        await OpenPostAsync(page, pageId, postId, commentId, timeoutSec);
        notes.Add($"Opened {page.Url}");
        if (await WaitForAnyCommentAsync(page, 8))
        {
            return true;
        }

        var (shown, clicked) = await TryShowCommentsAsync(page, notes);
        if (shown)
        {
            return true;
        }

        // Comments in the page that none of the controls showed: still readable (a scan reads them), so no detour.
        var hidden = await page.Locator("a[href*='comment_id=']").CountAsync();
        if (hidden > 0)
        {
            notes.Add($"{hidden} comment links are in the page but not shown");
            return true;
        }

        // A reel whose comments panel opened but shows no comment has none to show: its video page would only
        // send the browser back to the same reel.
        var videoId = VideoIdOf(page.Url) ?? _posts.Find(pageId, postId)?.VideoId;
        var reelPanelOpened = clicked && IsReelViewer(page.Url);
        if (videoId is not null && !reelPanelOpened && !page.Url.Contains($"/{pageId}/videos/", StringComparison.Ordinal))
        {
            var url = $"{FacebookHome}/{pageId}/videos/{videoId}/";
            if (commentId is not null)
            {
                url += $"?comment_id={commentId}";
            }

            _logger.LogInformation("No comments shown; trying the video page {Url}", url);
            await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
            await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeoutSec * 1000 });
            await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
            EnsureOwnedByPage(page.Url, pageId, postId);
            notes.Add($"Opened {page.Url}");
            if (await WaitForAnyCommentAsync(page, 8) || (await TryShowCommentsAsync(page, notes)).Shown)
            {
                return true;
            }
        }

        notes.Add($"{NoCommentsVisible}; {await DescribeCommentsAsync(page)}");
        return false;
    }

    private const string NoCommentsVisible = "No comments visible";

    /// <summary>
    /// Clicks what shows the comments: the comment count, the "Comment" button (in the reel viewer,
    /// "Comment, N comments", which opens the comments panel), or "View more comments". Outside the reel viewer it
    /// then scrolls, since comments under a video load when they come into view; in the reel viewer scrolling would
    /// move to the next reel. Shown: comments appeared. Clicked: a control was clicked.
    /// </summary>
    private async Task<(bool Shown, bool Clicked)> TryShowCommentsAsync(IPage page, List<string> notes)
    {
        var candidates = new[]
        {
            page.GetByRole(AriaRole.Button, new() { NameRegex = CommentCountName })
                .Or(page.GetByRole(AriaRole.Link, new() { NameRegex = CommentCountName })),
            page.GetByRole(AriaRole.Button, new() { NameRegex = CommentButtonName }),
            page.GetByRole(AriaRole.Button, new() { NameRegex = MoreCommentsName })
                .Or(page.GetByRole(AriaRole.Link, new() { NameRegex = MoreCommentsName }))
        };

        var clicked = false;
        foreach (var candidate in candidates)
        {
            var control = await FirstOnScreenAsync(page, candidate);
            if (control is null)
            {
                continue;
            }

            var name = (await control.GetAttributeAsync("aria-label") ?? await control.InnerTextAsync()).Trim();
            await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
            try
            {
                await control.ClickAsync(new() { Timeout = 5000 });
                notes.Add($"Clicked '{name}'");
                clicked = true;
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
            {
                notes.Add($"Could not click '{name}'");
                continue;
            }

            if (await WaitForAnyCommentAsync(page, IsReelViewer(page.Url) ? 10 : 6))
            {
                return (true, true);
            }
        }

        if (IsReelViewer(page.Url))
        {
            return (false, clicked);
        }

        for (var i = 0; i < 3; i++)
        {
            await page.Mouse.WheelAsync(0, 900);
            await Human.PauseAsync(800, 1500);
        }

        if (await WaitForAnyCommentAsync(page, 3))
        {
            notes.Add("Comments appeared after scrolling");
            return (true, clicked);
        }

        return (false, clicked);
    }

    /// <summary>
    /// The first visible match whose centre is on screen, else the first visible one. The reel viewer keeps the
    /// next and previous reels (with their own buttons) in the page, off screen.
    /// </summary>
    private static async Task<ILocator?> FirstOnScreenAsync(IPage page, ILocator locator)
    {
        var viewport = page.ViewportSize;
        ILocator? firstVisible = null;
        var count = Math.Min(await locator.CountAsync(), 10);
        for (var i = 0; i < count; i++)
        {
            var item = locator.Nth(i);
            if (!await item.IsVisibleAsync())
            {
                continue;
            }

            var box = await item.BoundingBoxAsync();
            if (viewport is null || (box is not null && CentreOnScreen(box, viewport)))
            {
                return item;
            }

            firstVisible ??= item;
        }

        return firstVisible;

        static bool CentreOnScreen(LocatorBoundingBoxResult box, PageViewportSizeResult viewport)
        {
            var x = box.X + box.Width / 2;
            var y = box.Y + box.Height / 2;
            return x >= 0 && x <= viewport.Width && y >= 0 && y <= viewport.Height;
        }
    }

    private static bool IsReelViewer(string url) => url.Contains("facebook.com/reel/", StringComparison.OrdinalIgnoreCase);

    private static async Task<string> DescribeCommentsAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<string>(DescribeCommentsScript);
        }
        catch (PlaywrightException ex)
        {
            return $"could not describe the page: {ex.Message.Split('\n')[0]}";
        }
    }

    /// <summary>Waits for the comment to be shown, loading more comments and replies while it is not.</summary>
    private async Task<RawComment> WaitForCommentAsync(IPage page, string commentId, int timeoutSec, List<string> notes)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSec);
        var loads = 0;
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
                    $"Comment {commentId} was not found on the post (deleted, hidden, or the ID is wrong). " +
                    $"Tried: {string.Join(" | ", notes)}. See GET /api/Diagnostics/screenshots.");
            }

            if (loads < MaxMoreCommentsClicks && await LoadMoreCommentsAsync(page, includeReplies: true))
            {
                loads++;
                continue;
            }

            await page.WaitForTimeoutAsync(1500);
        }
    }

    /// <summary>
    /// Loads more comments: clicks "View more comments" (or "View replies"), else scrolls the box that holds the
    /// comments, such as a reel's comments panel, which loads more as it scrolls. False when neither was possible.
    /// </summary>
    private async Task<bool> LoadMoreCommentsAsync(IPage page, bool includeReplies)
    {
        if (await ClickLoadMoreAsync(page, includeReplies))
        {
            return true;
        }

        if (!await page.EvaluateAsync<bool>(ScrollCommentsScript))
        {
            return false;
        }

        await Human.PauseAsync(1500, 3000); // let the next comments load
        return true;
    }

    /// <summary>
    /// Waits for a comment that is shown (a hidden copy does not count: the reel viewer can hold its comments in the
    /// page before its comments panel is opened, and such a comment cannot be clicked).
    /// </summary>
    private static async Task<bool> WaitForAnyCommentAsync(IPage page, int timeoutSec)
    {
        try
        {
            await page.Locator("a[href*='comment_id=']").Filter(new() { Visible = true }).First.WaitForAsync(new()
            {
                State = WaitForSelectorState.Attached,
                Timeout = timeoutSec * 1000
            });
            return true;
        }
        catch (TimeoutException)
        {
            return false;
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
            var profilePath = FacebookIds.ProfilePath(Str("profilePath"));
            if (id is null || (author.UserId is null && author.Username is null && profilePath is null))
            {
                continue;
            }

            comments.Add(new RawComment(id, Str("parentCommentId"), Str("postId"), author, profilePath, Str("text")));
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

            await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
            try
            {
                await first.ClickAsync(new() { Timeout = 10000 });
            }
            catch (TimeoutException)
            {
                continue;
            }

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
        await TypeAsync(box, message, clickFirst);
        await box.PressAsync("Enter");
        _pacer.RecordSent();

        // Give the send time to finish before the browser closes.
        await Human.PauseAsync(2000, 4000);
    }

    /// <summary>Types the message like a person: one character at a time, newlines as Shift+Enter. Does not send.</summary>
    private async Task TypeAsync(ILocator box, string message, bool clickFirst)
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
    /// A comment shows the author's numeric ID only for people without a username; some authors are shown only by a
    /// "/people/{name}/pfbid..." link. Private messages need the numeric ID, so it is looked up once (from the
    /// commenters list, or from the profile page in a second tab) while the budget allows.
    /// </summary>
    private async Task<CommentAuthor> CompleteAuthorAsync(
        IBrowserContext context, CommentAuthor author, string? profilePath, LookupBudget budget)
    {
        if (author.UserId is not null)
        {
            return author;
        }

        var userId = author.Username is null ? null : _commenters.FindUserIdByUsername(author.Username);
        if (userId is null && budget.TryTake())
        {
            var path = author.Username is not null ? "/" + Uri.EscapeDataString(author.Username) : profilePath;
            if (path is not null)
            {
                userId = await LookUpUserIdAsync(context, path);
            }
        }

        return userId is null ? author : author with { UserId = userId };
    }

    /// <summary>
    /// Reads the numeric ID from a profile page (path such as "/username" or "/people/name/pfbid.../"): the app link
    /// "fb://profile/{id}", else the first "userID" in the page data. The logged-in account's own ID and the page it
    /// acts as are skipped. Returns null when neither is found.
    /// </summary>
    private async Task<string?> LookUpUserIdAsync(IBrowserContext context, string path)
    {
        var self = new[] { await GetCookieValueAsync(context, "c_user"), await GetCookieValueAsync(context, "i_user") };
        var tab = await context.NewPageAsync();
        try
        {
            await Human.PauseAsync(_pacing.ActionDelayMinMs, _pacing.ActionDelayMaxMs);
            await tab.GotoAsync($"{FacebookHome}{path}", new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });
            var html = await tab.ContentAsync();

            foreach (var pattern in new[] { @"fb://profile/(\d+)", @"""userID"":""(\d+)""" })
            {
                var match = Regex.Match(html, pattern);
                if (match.Success && !self.Contains(match.Groups[1].Value))
                {
                    _logger.LogInformation("Profile {Path} is user {UserId}", path, match.Groups[1].Value);
                    return match.Groups[1].Value;
                }
            }

            _logger.LogWarning("Could not find the numeric ID of {Path}; keeping what the comment showed", path);
            return null;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            _logger.LogWarning(ex, "Profile lookup for {Path} failed; keeping what the comment showed", path);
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

    private async Task SaveScreenshotAsync(IPage page, string kind, string? note = null)
    {
        try
        {
            var name = await _sessionManager.Storage.Screenshots.SaveAsync(page, kind, note);
            _logger.LogInformation("Screenshot {Name} saved ({Url})", name, page.Url);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save a screenshot");
        }
    }

    private static async Task<IPage> GetPageAsync(IBrowserContext context) =>
        context.Pages.FirstOrDefault() ?? await context.NewPageAsync();

    private sealed record RawComment(
        string CommentId, string? ParentCommentId, string? PostId, CommentAuthor Author, string? ProfilePath, string? Text);

    /// <summary>How many profile pages a job may still open to look up numeric IDs.</summary>
    private sealed class LookupBudget(int remaining)
    {
        public bool TryTake()
        {
            if (remaining <= 0)
            {
                return false;
            }

            remaining--;
            return true;
        }
    }
}
