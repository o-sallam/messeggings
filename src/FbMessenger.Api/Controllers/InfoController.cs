using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using FbMessenger.Api.Services;
using FbMessenger.Automation;

namespace FbMessenger.Api.Controllers;

/// <summary>
/// What this API is and what changed, for a system that integrates with it. Public (no API key), like health:
/// poll it and compare "version" with the one you last saw. Raise Version and add a Changelog entry with every
/// change a caller should know about.
/// </summary>
[ApiController]
[Route("api/info")]
public class InfoController : ControllerBase
{
    public const string Version = "1.9.1";

    private static readonly object[] Changelog =
    {
        new
        {
            version = "1.9.1",
            date = "2026-12-19",
            changes = new[]
            {
                "No daily send limit by default (Facebook:Pacing:MaxSendsPerDay 0; set it above 0 to bring a cap back), and the gap between sends is 1-3 s instead of 60-180 s."
            }
        },
        new
        {
            version = "1.9.0",
            date = "2026-12-18",
            changes = new[]
            {
                "Message and public-reply jobs are saved in the database (24 h) at every step: GET /api/Messages/jobs/{id} and /api/Comments/jobs/{id} answer across restarts and redeploys. After a restart a send that had not reached its send click is queued again under the same jobId; one that was at its send click becomes Failed with send_unconfirmed (never sent twice), unless it is a private reply already recorded as sent (Sent). A send job that cannot be saved is refused with 503 and nothing is sent.",
                "During a redeploy the new instance runs no job until the old one has stopped (a heartbeat in the database), and a stopping instance starts no new job.",
                "A comment scan stops loading when a message or reply has waited 2 minutes behind it, and returns what it read (complete false, the reason in notes).",
                "GET /api/info has queue: the running job (with a send's stage) and the number of queued sends and scans."
            }
        },
        new
        {
            version = "1.8.0",
            date = "2026-12-18",
            changes = new[]
            {
                "POST /api/Comments/scan takes optional mode (incremental, the default, or full; anything else is 400), newestFirst and knownCommentIds (up to 5000). Incremental with newestFirst sets the Newest order; with knownCommentIds it stops loading once min(3, their number) of them are loaded, only when the Newest order was really applied (else it falls back to All comments with no early stop and says so in notes). Full reads in the All comments order to the end, maxComments or the 12-minute limit. A request without these fields behaves as before.",
                "GET /api/Comments/jobs/{jobId} has mode, loadedCount (updated while the job runs), expectedCount (the count Facebook shows; null when not exact) and complete (full scans: true when the end was reached).",
                "Comments have age (as Facebook shows it) and createdAtUtc (only when Facebook's own data gives the exact time).",
                "POST /api/Posts/scan takes optional knownPostIds: the feed and the Reels tab stop once min(3, their number) known posts are read.",
                "POST /api/Comments/reply: the same pageId, commentId and message as a queued, running or done reply job returns that job instead of posting a second reply.",
                "Messages and public replies go before queued scans: they wait at most for the job already running.",
                "Faster scans: the login is checked on Facebook's home page at most every 10 minutes (a job that meets a login screen fails as not logged in and the next one checks again); no 8-second wait for comments in the reel viewer before its panel is opened; authors of comments already known are not looked up again; nothing is saved when a scan found nothing new; a post with no comments saves at most one comments-empty screenshot per 30 minutes.",
                "maxComments and maxCommentsPerPost go up to 3000.",
                "Large comment lists: each loading round reads only the comments not read yet (it re-read them all, which slowed a reel's panel with hundreds of comments more and more). A read the page does not answer within 45 s ends the scan with what was loaded (complete false, the reason in notes) instead of hanging the queue.",
                "Loading more comments finds the \"View more comments\" / \"View N replies\" control in the page itself: Playwright's role search took about a minute per round in a reel's panel with hundreds of comments.",
                "Less browser memory in jobs (a full scan of a reel with 300+ comments ran the container out of memory and restarted it): pictures and fonts are not downloaded, and Chromium runs without a GPU process or per-site renderers. Job error screenshots show grey boxes for pictures.",
                "A scan's profile look-ups (numeric IDs of new commenters) leave the post's page first and use the same tab (a second tab next to a big reel ran out of memory), and take at most 90 s per scan (20 s each).",
                "A scan stops loading when the container's used (anonymous) memory reaches 70% of its limit, and returns what it read (complete false, the reason in notes), instead of being killed with the whole service. GET /api/info memory shows containerAnonMb; the limit is the lower of memory.max and memory.high."
            }
        },
        new
        {
            version = "1.7.0",
            date = "2026-12-18",
            changes = new[]
            {
                "Fixed: a private reply failed with \"Locator.ClickAsync: Timeout 10000ms\" at \"open the private reply dialog\" although Facebook had opened the dialog (the click kept waiting for a page change). A click that times out now checks whether the dialog (or the reply box) opened, and never repeats the click. The same for Send Message (an unconfirmed send is still never retried).",
                "Fixed: a comment scan of a post with hundreds of comments took 10+ minutes (and could fail with \"The operation has timed out\"): every comment wrote the whole commenters list to the database. The commenters of a scan are now saved once.",
                "GET /api/info shows the container's memory (memory.containerUsedMb / containerLimitMb); a comment scan logs and notes it. The browser no longer downloads video (a reel's player), which was the bulk of its memory.",
                "GET /api/session/screenshot always returns a screenshot, with or without a login in progress (it used to answer 404 \"No login is in progress\"). X-Screenshot-Source tells where it comes from: login (the login browser), job (the browser of the job running now), idle-browser (no job: the saved profile is opened on Facebook's home page), latest-saved (the browser could not be reached: the newest saved screenshot). X-Screenshot-Url is the page shown; X-Logged-In says if the idle browser is logged in.",
                "Fixed: a comment scan of a post with many comments (a reel with ~700) stopped early and left hundreds out. Comments are now accumulated over the loading rounds (a read no longer replaces the earlier ones, so comments Facebook unmounts while scrolling are kept), loading goes on for up to 400 rounds / 12 minutes and gives up only after 5 rounds with nothing new, and comments are switched from \"Most relevant\" to \"All comments\" first.",
                "maxComments / maxCommentsPerPost go up to 3000 (were 500).",
                "A comment scan's notes now say how many comments were read next to the count Facebook shows (Facebook's count includes replies: use includeReplies to read those too)."
            }
        },
        new
        {
            version = "1.6.3",
            date = "2026-12-15",
            changes = new[]
            {
                "Fixed: a private reply failed with \"Comment not found: ... not shown on the page (1 hidden copies)\", and a public reply with \"ScrollIntoViewIfNeededAsync: Timeout ... element is not visible\", on a comment the page did show. A comment without an article (e.g. in a reel's panel, or a post's only comment) got a container that climbed up to a zero-size wrapper; it now stops at the largest ancestor that has a size, and never reaches past a landmark, dialog, feed unit or text box.",
                "Comments count as shown only when visible: a reel that holds hidden copies of its comments has its comments panel opened first. When a comment is still not shown, the comments are shown once more before giving up.",
                "Public replies click the Reply of the comment's own action row (never a reply nested in it), with no scroll first; \"No 'Reply' control\" lists the actions the row showed."
            }
        },
        new
        {
            version = "1.6.2",
            date = "2026-12-15",
            changes = new[]
            {
                "Less memory in the posts read: Facebook's responses about posts and reels (10+ MB each) are read one at a time and their memory is freed right after; other responses are not read. The .NET workstation GC is used (smaller heap). Meant to stop the container restarting during a posts read, which lost the running job.",
                "The memory in use is logged after every job."
            }
        },
        new
        {
            version = "1.6.1",
            date = "2026-12-15",
            changes = new[]
            {
                "Private reply: a comment that already got one and shows \"See response\" (Arabic \"عرض الرد\") now fails with already_replied, not not_allowed.",
                "Private reply: no hover or scroll on the comment before clicking. Send message is found in the comment's own action row (its visible copy, never a reply or another comment nested in it) and clicked directly. Before, a hidden copy of the comment could stall the job 30 s, and a reply nested in the comment could have its link picked.",
                "not_allowed now lists the actions the comment's row did show.",
                "Every private reply step is logged with its duration, and a failure's errorMessage ends with the step and the time spent: [failed at step: ..., after Ns in that step; job Ns: gap wait Ns, browser Ns]."
            }
        },
        new
        {
            version = "1.6.0",
            date = "2026-12-15",
            changes = new[]
            {
                "POST /api/Messages/send takes optional postId and commentId (as POST /api/Comments/reply). With commentId the message is sent as Facebook's private reply to that comment (the comment's Send message link and dialog), which works for a first contact. Reels (reel viewer panel) and posts, English and Arabic UI.",
                "Only the named comment's Send message is clicked; its author must be recipientId (else recipient_mismatch) and the dialog must quote the comment (else wrong_comment). Nothing is sent in either case.",
                "One private reply per comment: a second send fails at once with already_replied (remembered in the database, or as Facebook shows it). No Send message link: not_allowed. Deleted or hidden comment: Comment not found. Dialog still open after Send Message: send_unconfirmed (not retried).",
                "A failed private reply names the failed step in errorMessage ([failed at step: ...]) and in its error screenshot's note. Error screenshots now carry the error as their note.",
                "Without commentId, sending is unchanged (/messages/t/{recipientId}). The daily cap, the gap and the commenters-list check apply to both."
            }
        },
        new
        {
            version = "1.5.0",
            date = "2026-12-14",
            changes = new[]
            {
                "POST /api/Posts/scan also reads the page's Reels tab (includeReels, default true): every reel up to maxPosts is listed, also those the feed read did not reach, newest first together with the feed's posts, each post once.",
                "Reels come back as type \"reel\" with their videoId and their post's storyId (postId = storyId) in the posts read itself, without a comment scan opening them first. A feed video that is a reel is \"reel\", not \"video\". This comes from Facebook's data about the posts, which ties each reel ID to its post ID.",
                "Posts carry createdAtUtc (when they were published) when Facebook's data says; in the scan result and in GET /api/Posts.",
                "A read of 30 posts with the Reels tab takes about 30-60 s (one more page than before); set includeReels false for the feed only."
            }
        },
        new
        {
            version = "1.4.0",
            date = "2026-12-14",
            changes = new[]
            {
                "Storage in PostgreSQL (e.g. Supabase Session Pooler) when DATABASE_URL is set: commenters, posts and their comments, the daily send count, screenshots and the Facebook login survive redeploys. Tables are created in schema fbm on startup; nothing is dropped.",
                "The Facebook login (browser profile) is saved to the database encrypted with Facebook__SessionKey (AES-256-GCM) after a login, after jobs (at most every 10 minutes) and on shutdown, and restored on startup in a new container. The previous copy is kept.",
                "GET /api/Messages/health returns 503 with the reason when the storage cannot be used (database unreachable, DATABASE_URL or Facebook__SessionKey missing or invalid); the Docker image requires the database and never falls back to files.",
                "GET /api/info shows the storage status (mode, database host, pooler, whether a login is stored, restored and verified). No secrets are shown.",
                "DELETE /api/session also deletes the stored login.",
                "A reply or message that was sent is never reported as failed because the database could not be written afterwards."
            }
        },
        new
        {
            version = "1.3.1",
            date = "2026-12-14",
            changes = new[]
            {
                "Fixed: a comment scan of a reel returned 0 comments with \"No comments visible\". The reel viewer's button is named \"Comment, 182 comments\"; it is now recognized (English and Arabic UI), and the comments panel is scrolled to load more.",
                "Reels: only the open reel's comments are read (not the preloaded next/previous reels), the viewer is never scrolled on to the next reel, and storyId stays the post's own ID.",
                "A reel is listed as type \"reel\" with its videoId in GET /api/Posts once a scan has opened it; a feed post with a video player is \"video\".",
                "A scan that finds no comments says in notes what the page showed (comment links, comment controls with their names), next to the comments-empty screenshot.",
                "Login screens that wait for you (code, approval, CAPTCHA, unknown screen, timeout) are saved in GET /api/Diagnostics/screenshots as login-*."
            }
        },
        new
        {
            version = "1.3.0",
            date = "2026-12-13",
            changes = new[]
            {
                "Added POST /api/Posts/scan: reads the page's latest posts (reels, videos, photos, posts), optionally with each post's comments; GET /api/Posts/jobs/{jobId}.",
                "Added GET /api/Posts and GET /api/Posts/{postId}: the saved posts and their saved comments, without opening a browser.",
                "Fixed: comment scan and reply on a reel or video found no comments; the reel's comments panel or video page is now used.",
                "Fixed: a comment scan also picked up comments of the page's other posts shown below the post; only the post's own comments are kept.",
                "postId accepts a reel/video ID or the post's URL, and the scan result gives the post's numeric storyId.",
                "pageId is optional: Facebook:DefaultPageId (61560667386827) is used when it is empty.",
                "Commenters shown by a /people/{name}/pfbid... link get their numeric ID looked up.",
                "Added GET /api/Diagnostics/screenshots (+ /latest, /{name}): what the browser showed when a job failed or found nothing. Scan results include pageUrl and notes."
            }
        },
        new
        {
            version = "1.2.0",
            date = "2026-12-13",
            changes = new[]
            {
                "Login: new state ChallengeRequired for a CAPTCHA, solved by a person through screenshots.",
                "Added GET /api/session/challenge: screenshot with the CAPTCHA tiles numbered from the top-left.",
                "Added POST /api/session/challenge/click: clicks tiles by number ({\"tiles\": [2, 5]}) or a point ({\"x\", \"y\"}).",
                "POST /api/session/click also finds buttons inside frames (e.g. the CAPTCHA's start button).",
                "Each login action (code, click, challenge) gives the login 5 more minutes."
            }
        },
        new
        {
            version = "1.1.1",
            date = "2026-12-13",
            changes = new[]
            {
                "Login: Facebook's email-code screen (auth_platform/codesubmit) now reports CodeRequired, and POST /api/session/code can enter the code there.",
                "Login: when no code box is found, the error lists the page's fields, to diagnose new screens."
            }
        },
        new
        {
            version = "1.1.0",
            date = "2026-12-13",
            changes = new[]
            {
                "Added POST /api/Comments/reply: public reply, as the page, to a comment on one of its posts.",
                "Added POST /api/Comments/scan: reads a post's comments and records their authors.",
                "Added GET /api/Comments/jobs/{jobId}, GET /api/Comments/commenters, GET /api/Comments/commenters/{recipientId}.",
                "Breaking: POST /api/Messages/send returns 403 unless the recipient commented on a post of the page; pageId is now required."
            }
        },
        new
        {
            version = "1.0.0",
            date = "2026-12-12",
            changes = new[]
            {
                "Private messages as a page: POST /api/Messages/send, GET /api/Messages/jobs/{jobId}.",
                "Facebook login through /api/session."
            }
        }
    };

    private readonly IApiDescriptionGroupCollectionProvider _apiExplorer;
    private readonly IConfiguration _configuration;
    private readonly StateStorage _storage;
    private readonly SessionManager _session;
    private readonly JobQueue _queue;

    public InfoController(
        IApiDescriptionGroupCollectionProvider apiExplorer, IConfiguration configuration, StateStorage storage, SessionManager session,
        JobQueue queue)
    {
        _queue = queue;
        _apiExplorer = apiExplorer;
        _configuration = configuration;
        _storage = storage;
        _session = session;
    }

    [HttpGet]
    public IActionResult Get()
    {
        var messaging = _configuration.GetSection("Facebook:Messaging").Get<MessagingOptions>() ?? new MessagingOptions();
        var pacing = _configuration.GetSection("Facebook:Pacing").Get<PacingOptions>() ?? new PacingOptions();

        // Listed from the controllers themselves, so the list is always current.
        var endpoints = _apiExplorer.ApiDescriptionGroups.Items
            .SelectMany(g => g.Items)
            .Select(d => $"{d.HttpMethod} /{d.RelativePath}")
            .Distinct()
            .OrderBy(e => e.Split(' ')[1])
            .ThenBy(e => e)
            .ToList();

        return Ok(new
        {
            name = "Facebook Messenger API",
            version = Version,
            commit = Environment.GetEnvironmentVariable("RAILWAY_GIT_COMMIT_SHA") is { Length: >= 7 } sha ? sha[..7] : null,
            startedAtUtc = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(),
            storage = _storage.Status.ToView(),
            activity = _session.Activity,
            queue = _queue.Snapshot(),
            memory = MemoryInfo.Container() is var (used, limit)
                ? new { containerUsedMb = used, containerAnonMb = MemoryInfo.AnonMb(), containerLimitMb = limit }
                : null,
            rules = new
            {
                defaultPageId = _configuration["Facebook:DefaultPageId"],
                messagesOnlyToCommenters = messaging.OnlyToCommenters,
                maxSendsPerDay = pacing.MaxSendsPerDay,
                gapBetweenSendsSeconds = new { min = pacing.GapMinSec, max = pacing.GapMaxSec }
            },
            endpoints,
            changelog = Changelog
        });
    }
}
