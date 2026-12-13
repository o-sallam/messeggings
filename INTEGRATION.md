# Integration Guide: Sending Smart Replies through the Messenger API

This guide is for a system that decides **what** to reply (a smart-reply / AI system) and uses this API to
**send** the reply as a Facebook Page: publicly, under a comment on one of the page's posts, or privately, on
Messenger.

> **Important:** this API does not receive incoming messages or comment notifications. Your smart-reply system
> must learn about a new comment or message from its own source, decide the reply, then call this API to send it.
> The API can read the comments of a given post (`POST /api/Comments/scan`), but it does not watch for new ones.

> **Rule: private messages go only to commenters.** A private message is accepted only for someone who
> commented on a post of the page it is sent from. The API knows a commenter once it has read their comment:
> by replying to it (`POST /api/Comments/reply`) or by scanning the post (`POST /api/Comments/scan`).
> Anyone else is refused with `403`. See section 4.

---

## 1. Basics

| Item | Value |
|------|-------|
| Base URL | `https://messeggings-production.up.railway.app` (your Railway domain) |
| Auth | Header `X-Api-Key: <Api__Key>` on every `/api` call except health |
| Format | JSON, camelCase property names, enums as strings |
| Swagger | `<base>/swagger` (use **Authorize** to enter the key) |

Every call without a valid key returns:

```json
401 { "error": "Missing or invalid X-Api-Key header" }
```

Keep the key on the server side of your system (environment variable or secret store). Never put it in a browser
or mobile app.

---

## 2. How sending works

Sending is **asynchronous**:

1. `POST /api/Messages/send` puts the message in a queue and returns at once with a `jobId` (HTTP 202).
2. A background worker sends the queued messages **one at a time**, with human-like pacing.
3. You poll `GET /api/Messages/jobs/{jobId}` until the status is `Sent` or `Failed`.

```
Queued ──► Sending ──► Sent
                  └──► Failed (errorMessage says why)
```

### Timing you must plan for

| Setting (default) | Effect |
|-------------------|--------|
| Gap between sends: 60–180 s (random) | After each send, the next one waits this long. |
| Typing: 60–180 ms per character | A 200-character reply takes about 25 s to type. |
| Pauses before clicks: 1–4 s | A few seconds per send. |
| Daily cap: 30 sends | After 30 sends in a day, jobs fail until the next day. |

So **one send takes about 1.5–4 minutes**, and jobs queue up: with 5 jobs queued, the last one may finish
15+ minutes later. The settings can be changed on the server (`Facebook__Pacing__*` variables).

---

## 3. Endpoints for sending

### Send a message

`POST /api/Messages/send`

```json
{
  "pageId": "61597051743674",
  "recipientId": "100006012242994",
  "message": "Hello! Thanks for your message.\nWe'll get back to you shortly.",
  "timeoutSeconds": 60
}
```

| Field | Required | Notes |
|-------|----------|-------|
| `pageId` | Yes | The Facebook Page ID. The logged-in account must be an admin or editor of this page. |
| `recipientId` | Yes | The person's Facebook ID (the number in `facebook.com/messages/t/<id>`). They must be in the page's commenters list (section 4): use the `userId` the comment job returned. |
| `message` | Yes | Plain text. `\n` makes a new line in the same message. Emoji and Arabic work. |
| `timeoutSeconds` | No (60) | Max time to load a page. Clamped to 10–120. It does **not** limit the whole send. |

Response `202 Accepted` (also has a `Location` header pointing at the job):

```json
{
  "jobId": "747324f5-cdf7-4bda-9495-f77ada3dbaa1",
  "status": "Queued",
  "errorMessage": null,
  "pageId": "61597051743674",
  "recipientId": "100006012242994",
  "createdAtUtc": "2026-12-12T16:29:18.367Z",
  "completedAtUtc": null
}
```

`400` when `recipientId` or `message` is empty: `{ "error": "message is required" }`.

`403` when the recipient has not commented on a post of the page (or `pageId` is missing). Nothing is queued:

```json
403 { "error": "Recipient 100006012242994 has not commented on a post of page 61597051743674 (as far as this service knows). Reply to their comment (POST /api/Comments/reply) or scan the post (POST /api/Comments/scan) first." }
```

The rule is checked again just before the message is sent.

### Get a job

`GET /api/Messages/jobs/{jobId}`

Returns the same shape as above, with `status` = `Queued`, `Sending`, `Sent` or `Failed`.
`404` if the job is unknown. Jobs are kept **in memory for 24 hours** and are **lost if the server restarts**.

### Health

`GET /api/Messages/health` (no key) returns `200 { "status": "healthy", ... }`.

### Version and changes

`GET /api/info` (no key) says what the running API is and what changed. Check it periodically (for example once
a day, or at startup): when `version` differs from the one you last saw, read `changelog`. Entries marked
**Breaking** need a change on your side.

```json
{
  "name": "Facebook Messenger API",
  "version": "1.1.0",
  "commit": "a3c728a",
  "startedAtUtc": "2026-12-13T16:56:11Z",
  "rules": { "messagesOnlyToCommenters": true, "maxSendsPerDay": 30, "gapBetweenSendsSeconds": { "min": 60, "max": 180 } },
  "endpoints": ["POST /api/Comments/reply", "POST /api/Messages/send", "..."],
  "changelog": [ { "version": "1.1.0", "date": "2026-12-13", "changes": ["..."] } ]
}
```

`commit` is the deployed git commit (on Railway); `endpoints` is generated from the running code.

---

## 4. Comments: public replies and the commenters list

Comment jobs run in the **same queue** as messages: one browser action at a time, in the order queued.
A reply is paced like a message and **counts against the same daily cap**. A scan only reads, so it does not
count and does not wait for the gap between sends.

Comment job statuses: `Queued` → `Running` → `Done` or `Failed` (`errorMessage` says why).

### IDs

| Field | Accepted forms |
|-------|----------------|
| `pageId` | The page's numeric ID. |
| `postId` | Numeric post ID, a `pfbid...` ID, or the Graph API form `{pageId}_{postId}` (its page part must equal `pageId`). |
| `commentId` | Numeric comment ID, the Graph API form `{postId}_{commentId}`, or the base64 form from some Facebook links (`Y29tbWVudDo...`). |

The post is always opened as a post **of `pageId`** (`permalink.php?story_fbid={postId}&id={pageId}`), so comments
on another page's or person's post are never counted as comments on your page.

### Reply to a comment

`POST /api/Comments/reply`

```json
{
  "pageId": "61597051743674",
  "postId": "61597051743674_1234567890",
  "commentId": "1234567890_9876543210",
  "message": "شكراً لتعليقك! بعتنالك التفاصيل في رسالة.",
  "timeoutSeconds": 60
}
```

The worker opens the post at that comment, checks the comment is there (and not written by the page itself),
clicks **Reply**, types the text like a person and presses Enter. `\n` makes a new line. It then checks the reply box
emptied, which means Facebook posted it.

Response `202 Accepted` with a job. Poll `GET /api/Comments/jobs/{jobId}`. When `Done`:

```json
{
  "jobId": "0f8f0c1e-...",
  "type": "Reply",
  "status": "Done",
  "errorMessage": null,
  "pageId": "61597051743674",
  "postId": "1234567890",
  "commentId": "9876543210",
  "commenter": { "userId": "100006012242994", "username": null, "name": "Sara Ali" },
  "commentText": "سعر المنتج كام؟",
  "comments": null,
  "createdAtUtc": "2026-12-13T12:00:00Z",
  "completedAtUtc": "2026-12-13T12:02:41Z"
}
```

The commenter is now in the commenters list: send `commenter.userId` as `recipientId` to message them privately.

### Scan a post's comments

`POST /api/Comments/scan`

```json
{ "pageId": "61597051743674", "postId": "1234567890", "maxComments": 100, "includeReplies": false }
```

| Field | Default | Notes |
|-------|---------|-------|
| `maxComments` | 100 | 1–500. The scan clicks "View more comments" until it has this many or there are no more. |
| `includeReplies` | false | Also opens collapsed reply threads, so people who only replied to a comment are found too. |

When `Done`, `comments` lists what was read, and every author (except the page) is added to the commenters list:

```json
"comments": [
  { "commentId": "9876543210", "parentCommentId": null,
    "author": { "userId": "100006012242994", "username": null, "name": "Sara Ali" },
    "text": "سعر المنتج كام؟", "byPage": false },
  { "commentId": "9876543299", "parentCommentId": "9876543210",
    "author": { "userId": "61597051743674", "username": null, "name": "My Page" },
    "text": "Check your inbox", "byPage": true }
]
```

Use it to find comments your system has not answered yet, then queue a reply for each.

### Commenter IDs and usernames

A comment shows the author's numeric ID only for people without a username. For people with a username, the API
opens their profile once to find the numeric ID (a reply always tries; a scan tries for at most 15 new people,
the rest keep only their `username` until a later scan or reply finds the ID). Messaging works by numeric ID,
so prefer `userId`; when it is `null`, a reply to that person's comment fills it in.

### Commenters list

| Call | Purpose |
|------|---------|
| `GET /api/Comments/commenters?pageId=...` | Everyone seen commenting on the page's posts, newest first. |
| `GET /api/Comments/commenters/{recipientId}?pageId=...` | `200` with the entry if a message to them is allowed, `404` if not. `recipientId` is a numeric ID or a username. |

```json
{ "pageId": "61597051743674", "userId": "100006012242994", "username": null, "name": "Sara Ali",
  "lastPostId": "1234567890", "lastCommentId": "9876543210",
  "firstSeenUtc": "2026-12-13T12:02:41Z", "lastSeenUtc": "2026-12-13T12:02:41Z" }
```

The list is saved on the server's volume (`commenters.json` in the state folder) and survives restarts. It can
only grow from comments the API read itself; there is no endpoint to add someone by hand.

The rule can be turned off on the server with `Facebook__Messaging__OnlyToCommenters=false` (not recommended).

---

## 5. Errors in failed jobs

When `status` is `Failed`, `errorMessage` says why. What your system should do:

| `errorMessage` starts with | Meaning | What to do |
|-----------------------------|---------|-----------|
| `Daily send limit reached` | Daily cap hit. | Don't retry today. Hold the reply, or hand it to a human. |
| `Not logged in to Facebook` | No valid session (logged out, or Facebook ended it). | Alert an admin to log in (section 7). Retry after login. |
| `A Facebook login is in progress` | An admin is logging in right now. | Retry in a few minutes. |
| `No 'Switch' control found for page` | The account isn't an admin of `pageId`, or the page ID is wrong. | Fix the configuration. Don't retry. |
| `Clicked Switch, but the session is not acting as page` | The page switch didn't take effect. | Retry once; if it repeats, alert an admin. |
| `The session is acting as page` | You sent without `pageId` while the account is on a page. | Always send `pageId`. |
| `Could not find the message box` | No conversation with `recipientId`, or Facebook didn't load it. | Check the recipient ID. Retry once at most. |
| `Recipient ... has not commented` / `pageId is required` | The messaging rule refused it (normally caught earlier, as `403`). | Reply to or scan their comment first. |
| `Post ... is not available on page` | Wrong post ID, deleted post, or not a post of this page. | Fix the IDs. Don't retry. |
| `Comment ... was not found on the post` | Deleted or hidden comment, or wrong comment ID. | Don't retry, or retry once if the comment is very new. |
| `Comment ... was written by the page itself` | You tried to reply to the page's own comment. | Don't retry. |
| `No 'Reply' control found under comment` | Comments are turned off, or Facebook's layout changed. | Alert an admin; check the screenshot. |
| `Clicked Reply, but no reply box opened` / `the reply text is still in the box` | The reply was not posted. | Retry once later; then alert an admin. |
| anything else | Unexpected (timeouts, Facebook layout change). | Retry once later; then alert an admin. The server saves a screenshot. |

### Retrying safely

There is **no idempotency key**: two requests with the same text send two messages.

- Retry only for the errors marked "retry" above.
- Never resend because polling timed out or because `GET /jobs/{id}` returned 404 after a server restart.
  The message may already have been sent. Treat that as "unknown" and let a human check the conversation.
- `Sent` means the reply was typed and Enter was pressed without an error. It is not a delivery or read receipt.

---

## 6. Recommended integration flow

```
incoming message (from your own source)
        │
        ▼
smart-reply engine decides the text
        │
        ▼
POST /api/Messages/send ──► store jobId with the conversation
        │
        ▼
poll GET /api/Messages/jobs/{jobId} every 10 s
        │
        ├─ Sent   → mark the conversation as answered
        └─ Failed → handle by errorMessage (section 5)
```

For comments:

```
new comment on a page post (from your own source, or found by POST /api/Comments/scan)
        │
        ▼
smart-reply engine decides the public reply (and, if needed, a private follow-up)
        │
        ▼
POST /api/Comments/reply ──► poll GET /api/Comments/jobs/{jobId}
        │
        ├─ Done   → commenter.userId is now allowed: POST /api/Messages/send with it, if needed
        └─ Failed → handle by errorMessage (section 5)
```

Guidelines:

- **Store the `jobId`** with your conversation record, so a restart of your system can resume polling.
- **Poll every 5–10 seconds.** Give up polling after about 30 minutes and mark the reply "unknown".
- **One reply per incoming message.** Don't queue several replies for the same person in a row; merge them.
- **Respect the daily cap** in your own logic too: prioritize which conversations get an automatic reply.
- **Keep replies short.** Long texts take longer to type and hold up the queue.
- **Check readiness** before a batch: `GET /api/session/check` returns `{ "loggedIn": true, "actingAsPageId": "..." }`.

---

## 7. Session endpoints (for an admin, not for the smart-reply engine)

The Facebook login is done once by a person, through these endpoints. Your system only needs `check`
to know whether sending will work. Full steps are in `DEPLOY_RAILWAY.md`.

| Call | Purpose |
|------|---------|
| `GET /api/session/check` | `{ loggedIn, actingAsPageId }`. Launches a browser; takes a few seconds. `409` if a login or send is running. |
| `GET /api/session` | Status of the current login: `state`, `message`, `approvalNumber`, `buttons`. |
| `POST /api/session/login` | `{ "email", "password" }`. Starts a login. |
| `POST /api/session/code` | `{ "code": "123456" }`. Enters a security code. |
| `POST /api/session/click` | `{ "text": "Trust this device" }`. Clicks a button by its exact name (also inside frames). |
| `GET /api/session/challenge` | CAPTCHA screenshot with the tiles numbered 1, 2, 3... from the top-left, row by row. |
| `POST /api/session/challenge/click` | `{ "tiles": [3] }` or `{ "x": 640, "y": 420 }`. Clicks CAPTCHA tiles or a point. |
| `GET /api/session/screenshot` | PNG of the login browser. `404` when no login is running. |
| `POST /api/session/cancel` | Cancels a login. |
| `DELETE /api/session` | Logs out (deletes the saved session). |

Login states: `Idle`, `InProgress`, `ApprovalRequired` (tap `approvalNumber`, e.g. 84, in the Facebook
notification on your phone), `CodeRequired`, `ActionRequired`, `ChallengeRequired` (a CAPTCHA: see
`DEPLOY_RAILWAY.md`), `LoggedIn`, `Failed`, `Cancelled`, `TimedOut`.

Don't let an automated system send credentials or codes, or answer a CAPTCHA, on its own. A person should handle login.

---

## 8. Code examples

### curl

```bash
BASE=https://messeggings-production.up.railway.app
KEY=your-api-key

JOB=$(curl -s -X POST "$BASE/api/Messages/send" \
  -H "X-Api-Key: $KEY" -H "Content-Type: application/json" \
  -d '{"pageId":"61597051743674","recipientId":"100006012242994","message":"Hello!"}')
ID=$(echo "$JOB" | jq -r .jobId)

curl -s "$BASE/api/Messages/jobs/$ID" -H "X-Api-Key: $KEY"
```

### C# (.NET)

```csharp
using System.Net.Http.Json;

public record SendRequest(string PageId, string RecipientId, string Message, int TimeoutSeconds = 60);
public record JobResponse(Guid JobId, string Status, string? ErrorMessage, DateTime CreatedAtUtc, DateTime? CompletedAtUtc);

public class MessengerClient
{
    private readonly HttpClient _http;

    public MessengerClient(HttpClient http, string baseUrl, string apiKey)
    {
        _http = http;
        _http.BaseAddress = new Uri(baseUrl);
        _http.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
    }

    public async Task<JobResponse> QueueAsync(SendRequest request, CancellationToken ct = default)
    {
        var response = await _http.PostAsJsonAsync("/api/Messages/send", request, ct);
        response.EnsureSuccessStatusCode(); // 202
        return (await response.Content.ReadFromJsonAsync<JobResponse>(cancellationToken: ct))!;
    }

    /// <summary>Polls until Sent or Failed. Returns null if it is still unknown after maxWait.</summary>
    public async Task<JobResponse?> WaitAsync(Guid jobId, TimeSpan maxWait, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + maxWait;
        while (DateTime.UtcNow < deadline)
        {
            var response = await _http.GetAsync($"/api/Messages/jobs/{jobId}", ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null; // server restarted: outcome unknown, do not resend automatically
            }

            var job = await response.Content.ReadFromJsonAsync<JobResponse>(cancellationToken: ct);
            if (job!.Status is "Sent" or "Failed")
            {
                return job;
            }

            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }

        return null;
    }
}
```

### Python

```python
import time
import requests

BASE = "https://messeggings-production.up.railway.app"
HEADERS = {"X-Api-Key": "your-api-key"}

def queue_reply(page_id: str, recipient_id: str, text: str) -> str:
    r = requests.post(f"{BASE}/api/Messages/send", headers=HEADERS, timeout=30,
                      json={"pageId": page_id, "recipientId": recipient_id, "message": text})
    r.raise_for_status()  # 202
    return r.json()["jobId"]

def wait_for_job(job_id: str, max_wait_s: int = 1800):
    """Returns the final job, or None if the outcome is unknown (don't resend automatically)."""
    deadline = time.time() + max_wait_s
    while time.time() < deadline:
        r = requests.get(f"{BASE}/api/Messages/jobs/{job_id}", headers=HEADERS, timeout=30)
        if r.status_code == 404:
            return None
        job = r.json()
        if job["status"] in ("Sent", "Failed"):
            return job
        time.sleep(10)
    return None
```

### Node.js

```javascript
const BASE = "https://messeggings-production.up.railway.app";
const HEADERS = { "X-Api-Key": process.env.MESSENGER_API_KEY, "Content-Type": "application/json" };

async function queueReply(pageId, recipientId, message) {
  const res = await fetch(`${BASE}/api/Messages/send`, {
    method: "POST", headers: HEADERS, body: JSON.stringify({ pageId, recipientId, message }),
  });
  if (res.status !== 202) throw new Error(`send failed: ${res.status} ${await res.text()}`);
  return (await res.json()).jobId;
}

async function waitForJob(jobId, maxWaitMs = 30 * 60 * 1000) {
  const deadline = Date.now() + maxWaitMs;
  while (Date.now() < deadline) {
    const res = await fetch(`${BASE}/api/Messages/jobs/${jobId}`, { headers: HEADERS });
    if (res.status === 404) return null; // outcome unknown: don't resend automatically
    const job = await res.json();
    if (job.status === "Sent" || job.status === "Failed") return job;
    await new Promise(r => setTimeout(r, 10_000));
  }
  return null;
}
```

---

## 9. Limits and risks to know

- **One message at a time.** All sends share one Facebook session and one browser, so throughput is low
  (roughly 15–40 per hour at default pacing, and at most the daily cap). This is not built for bulk messaging.
- **Jobs live in memory.** A server restart loses queued and finished jobs (the daily count and the
  commenters list are kept).
- **Comments are read from Facebook's web page.** Finding comments, their authors and the Reply button depends on
  Facebook's page layout, which changes without notice. When that happens, comment jobs fail with the errors in
  section 5 and need a code update.
- **Facebook can end the session at any time** (security checks, password change, datacenter IP checks).
  Watch for `Not logged in to Facebook` and alert an admin.
- **Facebook's terms.** Automating a personal account through a browser is against them and can get the account
  restricted. For high volume or business-critical replies, the official Messenger Platform (Graph API with a
  Page access token) is the supported route.
