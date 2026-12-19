# Integration Guide: Sending Smart Replies through the Messenger API

This guide is for a system that decides **what** to reply (a smart-reply / AI system) and uses this API to
**send** the reply as a Facebook Page: publicly, under a comment on one of the page's posts, or privately, on
Messenger.

> **Important:** this API does not receive incoming messages or comment notifications. Your smart-reply system
> must learn about a new comment or message from its own source, decide the reply, then call this API to send it.
> The API can read the page's posts (`POST /api/Posts/scan`) and a post's comments (`POST /api/Comments/scan`),
> but it does not watch for new ones: scan on a schedule to find new comments.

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
| Default page | `61560667386827` (setting `Facebook:DefaultPageId`, shown in `GET /api/info` → `rules.defaultPageId`). Every `pageId` may be left out; this page is used. |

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
| Gap between sends: 1–3 s (random) | After each send, the next one waits this long. |
| Typing: 60–180 ms per character | A 200-character reply takes about 25 s to type. |
| Pauses before clicks: 1–4 s | A few seconds per send. |
| Daily cap: none (`MaxSendsPerDay` 0) | Set `MaxSendsPerDay` above 0 to cap sends per day; past it, jobs fail until the next day. |

So **one send takes about 15–60 seconds** (mostly typing), and jobs queue up: with 5 jobs queued, the last one may finish
a few minutes later. The settings can be changed on the server (`Facebook__Pacing__*` variables).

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
| `pageId` | No (default page) | The Facebook Page ID. The logged-in account must be an admin or editor of this page. Empty: the default page. |
| `recipientId` | Yes | The person's Facebook ID (the number in `facebook.com/messages/t/<id>`). They must be in the page's commenters list (section 4): use the `userId` the comment job returned. |
| `message` | Yes | Plain text. `\n` makes a new line in the same message. Emoji and Arabic work. |
| `postId` | With `commentId` | The post of the comment, in any form `POST /api/Comments/reply` takes. Can be left out when `commentId` is `{postId}_{commentId}`. |
| `commentId` | No | The recipient's comment: numeric, or `{postId}_{commentId}`. **Send it for anyone who has not written to the page yet** (see below). |
| `timeoutSeconds` | No (60) | Max time to load a page. Clamped to 10–120. It does **not** limit the whole send. |

**Two ways to send:**

- **With `commentId` (private reply to a comment).** The service opens the post (a reel in the reel viewer, with
  its comments panel), finds the comment, checks it was written by `recipientId`, clicks **Send message** under that
  comment only, checks the dialog ("Send a private reply to …'s comment in Messenger") quotes that comment, types the
  message and clicks **Send Message**. This works for a first contact. Facebook allows **one private reply per
  comment**: a second send for the same comment fails at once with `already_replied`, nothing is sent. English and
  Arabic Facebook UI.
- **Without `commentId`.** As before: `facebook.com/messages/t/{recipientId}`. Works only for people who already have
  a chat with the page; for anyone else Facebook shows "This content isn't available" and the job fails with
  `Could not find the message box`.

```json
{
  "pageId": "61560667386827",
  "recipientId": "100006012242994",
  "postId": "122244548684355579",
  "commentId": "122244548684355579_1198752262552447",
  "message": "Hello! Thanks for your comment.",
  "timeoutSeconds": 60
}
```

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

`400` when `recipientId` or `message` is empty: `{ "error": "message is required" }`; with `commentId`, also when
`postId` is missing (and `commentId` is not `{postId}_{commentId}`), or an ID is malformed or of another page.

`403` when the recipient has not commented on a post of the page (or `pageId` is missing). Nothing is queued:

```json
403 { "error": "Recipient 100006012242994 has not commented on a post of page 61597051743674 (as far as this service knows). Reply to their comment (POST /api/Comments/reply) or scan the post (POST /api/Comments/scan) first." }
```

The rule is checked again just before the message is sent.

### Get a job

`GET /api/Messages/jobs/{jobId}`

Returns the same shape as above, with `status` = `Queued`, `Sending`, `Sent` or `Failed`.
`404` if the job is unknown. Message and public-reply jobs are **saved in the database for 24 hours** and survive a
restart or a redeploy (from version 1.9.0):

- A job that had not reached its send click when the service stopped is **queued again under the same `jobId`** and
  runs after the restart.
- A job that was at its send click becomes `Failed` with `send_unconfirmed: ...` (it may have gone out; never retried),
  except a private reply the service had already recorded as sent, which stays `Sent`.
- During a redeploy the new instance runs no job until the old one has stopped, so nothing is sent twice.

A job that cannot be saved is not queued: `503` with `error`, and nothing is sent. Scan jobs are still kept in memory
only and are lost on a restart.

### Health

`GET /api/Messages/health` (no key) returns `200 { "status": "healthy", ... }`, or `503 { "status": "unhealthy",
"storage": {...} }` when the server's storage (PostgreSQL) cannot be used; `storage.error` says why. It says nothing
about the Facebook login: use `GET /api/session/check` for that.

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
| `pageId` | The page's numeric ID. Optional: the default page when empty. |
| `postId` | `postId` from `GET /api/Posts` (best), a numeric post ID, a reel or video ID, a `pfbid...` ID, the Graph API form `{pageId}_{postId}`, or the post's URL as copied from the browser (`/reel/...`, `/videos/...`, `permalink.php?...`, `/posts/...`, `watch?v=`). A URL or ID of another page is refused with `400`. Short share links (`/share/p/...`) are not accepted. |
| `commentId` | Numeric comment ID, the Graph API form `{postId}_{commentId}`, or the base64 form from some Facebook links (`Y29tbWVudDo...`). |

The post is always opened as a post **of `pageId`** (`permalink.php?story_fbid={postId}&id={pageId}`), so comments
on another page's or person's post are never counted as comments on your page. A post page also shows more of the
page's posts below it; only the comments of the requested post are kept (each comment link names its post).

**Reels and videos:** Facebook opens a reel in its reel viewer, where comments are hidden until the comment button
(named "Comment, 182 comments") opens the comments panel. The API presses it and scrolls the panel to load more
comments, up to `maxComments`; it reads only the open reel's comments, not those of the next reels. If there is no
such button, it opens the same video as a video page (`/{pageId}/videos/{id}`). A reel has two IDs: the reel/video ID
(in its URL) and the post's own numeric ID. Either works as `postId`; a scan returns the post's own ID as `storyId`.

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

Response `202 Accepted` with a job. Poll `GET /api/Comments/jobs/{jobId}`.

**Never twice.** A request with the same `pageId`, `commentId` and `message` as a reply job that is `Queued`, `Running`
or `Done` (jobs are kept in memory 24 hours) returns **that job** (`202`, same `jobId`) instead of queueing a second
reply, so a retried request cannot post the same reply twice. After a `Failed` job, the same request queues a new
one. (Private replies have their own rule: one per comment, remembered in the database; a second one fails with
`already_replied`.)

When `Done`:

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

`POST /api/Comments/scan` reads a post's comments. It only reads: it never types, replies or messages. There are
two modes; keep them apart:

| | `incremental` (default): monitoring | `full`: manual pull of a post's history |
|---|---|---|
| Purpose | find the comments written since the last scan | import the whole list |
| Order | **Newest** with `newestFirst: true` (else All comments) | **All comments** (never "Most relevant") |
| Stops | at comments you already have (`knownCommentIds`) | only at the end, `maxComments` or the 12-minute limit |
| Replies | as `includeReplies` (usually off) | as `includeReplies` (usually on) |

```json
{ "pageId": "61597051743674", "postId": "1234567890", "mode": "incremental", "maxComments": 100,
  "includeReplies": false, "newestFirst": true, "knownCommentIds": ["9876543210", "9876543111"] }
```

```json
{ "pageId": "61597051743674", "postId": "1234567890", "mode": "full", "maxComments": 3000, "includeReplies": true }
```

| Field | Default | Notes |
|-------|---------|-------|
| `mode` | `incremental` | `incremental` or `full` (any case); anything else is `400`. |
| `maxComments` | 100 | 1–3000. Loading stops at this many. |
| `includeReplies` | false | Also opens collapsed reply threads, so people who only replied to a comment are found too. |
| `newestFirst` | false | Incremental only: sets the order to **Newest** («الأحدث»), on posts and in the reel viewer's panel. |
| `knownCommentIds` | `[]` | Incremental only: numeric IDs (or `{postId}_{commentId}`) of top-level comments you already have, up to 5000, any order. The first batch shown is always read and returned; after that no more comments are loaded once at least `min(3, number of known IDs)` of them are loaded. **Only when the Newest order was really applied** (the order control names it after the switch): otherwise the scan falls back to All comments with no early stop and says so in `notes`, since stopping early in another order would miss the new comments. |

A request without the new fields (`mode`, `newestFirst`, `knownCommentIds`) behaves as before: All comments,
loaded up to `maxComments`.

`GET /api/Comments/jobs/{jobId}` (either mode) has, besides the fields below, these, updated **while the job runs**:

```json
{ "status": "Running", "mode": "full", "loadedCount": 40, "expectedCount": 182, "complete": null }
```

| Field | Meaning |
|-------|---------|
| `mode` | `incremental` or `full`. |
| `loadedCount` | Comments loaded so far; final (= the number returned) when `Done`. |
| `expectedCount` | The post's comment count as Facebook shows it (it includes replies). `null` when not shown or not exact (e.g. "1.2K"). |
| `complete` | Full scans, when `Done`: `true` = the end of the list was reached; `false` = stopped by `maxComments`, the time limit, or loading stalled. `null` for incremental scans and while running. |

When `Done`, `comments` lists what was read (each `commentId` once), and every author not seen before (except the
page) is added to the commenters list. The comments are also saved with the post (`GET /api/Posts/{postId}`).
`storyId` is the post's own numeric ID, `pageUrl` where the comments were read, and `notes` what the browser tried
and why loading stopped:

```json
"comments": [
  { "commentId": "9876543210", "parentCommentId": null,
    "author": { "userId": "100006012242994", "username": null, "name": "Sara Ali" },
    "text": "سعر المنتج كام؟", "byPage": false, "age": "3h", "createdAtUtc": "2026-12-18T09:12:40Z" },
  { "commentId": "9876543299", "parentCommentId": "9876543210",
    "author": { "userId": "61597051743674", "username": null, "name": "My Page" },
    "text": "Check your inbox", "byPage": true, "age": "2h", "createdAtUtc": null }
]
```

| Comment field | Meaning |
|---------------|---------|
| `commentId` | Numeric, the same in every scan, in both modes, whether the post was asked for by its post ID or its reel ID. |
| `parentCommentId` | Set for replies: the top-level comment they answer. |
| `age` | The comment's age exactly as Facebook shows it (`3h`, `2w`, `١ ي`), relative to the time of the scan; `null` if not found. |
| `createdAtUtc` | Only when Facebook's own data about the comment gives its exact time (the page's data or its GraphQL responses); never worked out from `age`. `null` otherwise. |

```json
"storyId": "122244405068355579",
"pageUrl": "https://www.facebook.com/reel/1648910123599480",
"notes": ["Opened https://www.facebook.com/reel/1648910123599480", "Clicked 'Comment, 182 comments'",
          "Comment order changed from 'Most relevant' to 'Newest'",
          "Incremental scan: read 12 comments (2 not in knownCommentIds) after 0 loads; stopped at known comments (3 of the caller's loaded); Facebook shows 182 …; 21.4s in the browser; …"]
```

When nothing is found, a note says what the page showed, for example
`No comments visible; comment links: 0, articles: 0, dialogs: 0; comment controls: button 'Comment' at 820,600`.

**Speed.** Scans run one at a time in the browser queue, so a monitoring round of several posts takes the sum of
their scans. A scan that finds nothing new is kept short: no comments are loaded past the stop rule, authors of
comments you (or the service) already have are not looked up again, nothing is saved when nothing changed, and the
login is checked on Facebook's home page only every 10 minutes (a job that meets a login screen fails with "not
logged in" and the next one checks again). Messages and public replies go before queued scans: they wait at most for
the job already running. A full scan may take up to the 12-minute limit; poll it for up to 30 minutes.

### Commenter IDs and usernames

A comment shows the author's numeric ID only for people without a username. For people with a username (or shown
only by a `/people/{name}/pfbid...` link), the API opens their profile once to find the numeric ID (a reply always tries; a scan tries for at most 15 new people,
the rest keep only their `username` until a later scan or reply finds the ID). Messaging works by numeric ID,
so prefer `userId`; when it is `null`, a reply to that person's comment fills it in.

### Commenters list

| Call | Purpose |
|------|---------|
| `GET /api/Comments/commenters[?pageId=...]` | Everyone seen commenting on the page's posts, newest first. |
| `GET /api/Comments/commenters/{recipientId}[?pageId=...]` | `200` with the entry if a message to them is allowed, `404` if not. `recipientId` is a numeric ID or a username. |

```json
{ "pageId": "61597051743674", "userId": "100006012242994", "username": null, "name": "Sara Ali",
  "lastPostId": "1234567890", "lastCommentId": "9876543210",
  "firstSeenUtc": "2026-12-13T12:02:41Z", "lastSeenUtc": "2026-12-13T12:02:41Z" }
```

The list is saved in the server's database and survives restarts and redeploys. It can
only grow from comments the API read itself; there is no endpoint to add someone by hand.

The rule can be turned off on the server with `Facebook__Messaging__OnlyToCommenters=false` (not recommended).

---

## 5. Posts: the page's posts and their saved comments

`POST /api/Posts/scan` reads the page's latest posts from its feed and its Reels tab, as the page. With `includeComments` it also
opens each post and reads its comments, like `POST /api/Comments/scan` for every post: their authors join the
commenters list. Nothing is posted, so it does not count against the daily cap. It runs in the same queue.

```json
{ "pageId": "61560667386827", "maxPosts": 10, "includeComments": true, "maxCommentsPerPost": 50, "includeReplies": false }
```

| Field | Default | Notes |
|-------|---------|-------|
| `pageId` | default page | |
| `maxPosts` | 10 | 1–50. The feed and the Reels tab are each scrolled until this many are read or no more load; the newest `maxPosts` of both together are returned, each post once. |
| `includeReels` | true | Also read the page's Reels tab: reels the feed did not reach are listed, and each reel is tied to its post (see `type`). `false` reads the feed only (faster). |
| `includeComments` | false | Also read each post's comments. Takes about 20–60 s per post. |
| `maxCommentsPerPost` | 50 | 1–3000. |
| `knownPostIds` | `[]` | Every ID form (post ID, reel/video ID, pfbid, photo ID) of the newest posts you already have, up to 5000. The feed and the Reels tab stop scrolling once at least `min(3, number of known IDs)` known posts are read, so a pinned post alone does not stop the read. The posts read up to that point are returned (new ones and some known ones). |
| `includeReplies` | false | Also open collapsed reply threads. |

Poll `GET /api/Posts/jobs/{jobId}` (statuses as for comments). When `Done`:

```json
{
  "jobId": "…", "status": "Done", "pageId": "61560667386827",
  "posts": [
    { "postId": "122244405068355579", "storyId": "122244405068355579", "videoId": "1648910123599480",
      "pfbid": null, "photoId": null, "type": "reel",
      "url": "https://www.facebook.com/reel/1648910123599480/",
      "text": "13 مليون و500 ألف… فرصة تملك ما لازم تمرق عليك!…", "age": "3h",
      "createdAtUtc": "2026-12-13T17:44:43Z",
      "comments": [ { "commentId": "1712981567196172", "parentCommentId": null,
                      "author": { "userId": "100…", "username": "ab.lwy.alhwrany", "name": "اب لؤي الحوراني" },
                      "text": "شو يعني مليار و300مليون بيطلعو", "byPage": false } ],
      "commentsError": null }
  ],
  "pageUrl": "https://www.facebook.com/profile.php?id=61560667386827",
  "notes": ["Read 8 posts at …", "Read 10 reels at …?sk=reels_tab", "Reels tab: 10 reels, 7 of them in the feed read, 3 added"]
}
```

**How long:** the Reels tab is one more page: a read of 10 posts takes about 20–40 s, of 30 posts about 30–60 s
(without comments). Poll the job for at least 2 minutes before giving up; `timeoutSeconds` is the limit per page
load, not for the whole job.

| Post field | Meaning |
|------------|---------|
| `postId` | Pass this as `postId` to `/api/Comments/scan` and `/api/Comments/reply`. The post's own numeric ID when known, else its reel/video ID, else its pfbid. |
| `storyId` | The post's own numeric ID (comment IDs refer to it). |
| `videoId` | The reel or video ID (`type` `reel` or `video`). |
| `type` | `reel`, `video`, `photo` or `post`. The feed shows a reel as a plain post with a player; Facebook's data about the posts (sent with the feed and the Reels tab) ties each reel ID to its post ID, so a reel comes back as `reel` with its `videoId`, and with `storyId` = `postId` = its post's own ID. A reel whose post ID was not found is listed with `postId` = its reel ID (comment scans accept it). |
| `createdAtUtc` | When the post was published, when Facebook's data says (e.g. for every reel of the Reels tab); else `null`. Posts are returned newest first by it. |
| `text` | As the feed shows it; Facebook cuts long texts (they end with `…`). |
| `age` | As Facebook shows it (`3h`, `2d`, or a date). It is relative to the time of the scan. |
| `comments` / `commentsError` | Only with `includeComments`. `commentsError` says why a post's comments could not be read. |

### Saved posts and comments

Every posts scan and comment scan is saved in the server's database, so it survives restarts and can be read at
once, without opening a browser:

| Call | Purpose |
|------|---------|
| `GET /api/Posts[?pageId=...]` | The saved posts, in the order of the last scan (newest first), without comments (`commentCount` says how many are saved). |
| `GET /api/Posts/{postId}[?pageId=...]` | One post with every comment saved for it. `postId` may be any of its IDs (`postId`, `storyId`, `videoId`, `pfbid`, `photoId`) or its URL. `404` if not saved yet. |

Comments are added up across scans: a comment seen once stays saved even if a later scan stops before reaching it.
These saved lists show what the API has read; they are not live: scan again to see new posts and comments.

A typical schedule: every 15–30 minutes, `POST /api/Posts/scan` with `includeComments: true` and a small
`maxPosts` (e.g. 5), then compare the comments with the ones your system already answered.

---

## 6. Errors in failed jobs

When `status` is `Failed`, `errorMessage` says why. What your system should do:

| `errorMessage` starts with | Meaning | What to do |
|-----------------------------|---------|-----------|
| `Daily send limit reached` | Daily cap hit. | Don't retry today. Hold the reply, or hand it to a human. |
| `Not logged in to Facebook` | No valid session (logged out, or Facebook ended it). | Alert an admin to log in (section 8). Retry after login. |
| `A Facebook login is in progress` | An admin is logging in right now. | Retry in a few minutes. |
| `No 'Switch' control found for page` | The account isn't an admin of `pageId`, or the page ID is wrong. | Fix the configuration. Don't retry. |
| `Clicked Switch, but the session is not acting as page` | The page switch didn't take effect. | Retry once; if it repeats, alert an admin. |
| `The session is acting as page` | You sent without `pageId` while the account is on a page. | Always send `pageId`. |
| `Could not find the message box` | (Without `commentId`.) No conversation with `recipientId`: they never wrote to the page. | Send again **with `postId` and `commentId`** (their comment). |
| `already_replied` | (With `commentId`.) The comment already got a private reply: from this service, or Facebook shows one ("See response" / "عرض الرد", "View message", a greyed-out link, or the dialog says so). Nothing was sent. | Don't retry. Mark the comment as messaged. |
| `not_allowed` | (With `commentId`.) No **Send message** under the comment (too old, the person does not accept messages, or Facebook's layout changed), or the comment is the page's own. Nothing was sent. | Don't retry. Hand to a human; check the screenshot. |
| `recipient_mismatch` | (With `commentId`.) The comment was written by someone else than `recipientId`. Nothing was sent. | Fix the IDs. Don't retry. |
| `wrong_comment` | (With `commentId`.) The dialog that opened does not quote that comment or name its author. Nothing was sent. | Retry once later; then alert an admin. |
| `Comment not found` | (With `commentId`.) The comment is deleted or hidden, or the ID is wrong. Nothing was sent. | Don't retry. |
| `send_unconfirmed` | (With `commentId`.) Send Message was clicked but the dialog stayed open. The message **may** have gone out. The comment is marked as replied. | Don't retry; a human checks the page's inbox. |
| `Recipient ... has not commented` / `pageId is required` | The messaging rule refused it (normally caught earlier, as `403`). | Reply to or scan their comment first. |
| `Post ... is not available on page` / `Post ... belongs to` | Wrong post ID, deleted post, or not a post of this page. | Fix the IDs. Don't retry. |
| `Comment ... was not found on the post` | Deleted or hidden comment, or wrong comment ID. The message lists what was tried. | Don't retry, or retry once if the comment is very new. Check the screenshot. |
| `Comment ... was written by the page itself` | You tried to reply to the page's own comment. | Don't retry. |
| `No 'Reply' control found under comment` | Comments are turned off, or Facebook's layout changed. | Alert an admin; check the screenshot. |
| `Clicked Reply, but no reply box opened` / `the reply text is still in the box` | The reply was not posted. | Retry once later; then alert an admin. |
| anything else | Unexpected (timeouts, Facebook layout change). | Retry once later; then alert an admin. The server saves a screenshot. |

A failed private reply (with `commentId`) ends its `errorMessage` with the step that failed, e.g.
`… [failed at step: find the comment's Send message link, after 6s in that step; job 41s: gap wait 0s, browser 9s]`.
Match on the start of the message, not the end. "gap wait" is the pacing pause after the previous send; time a job
spent queued behind other jobs is not in it (compare `createdAtUtc` with when you saw it start `Sending`).

### Screenshots

When a job fails, or a scan finds no comments or no posts, the server saves a screenshot of what the browser
showed. A login saves each screen that waits for you (a code, an approval, a CAPTCHA). The newest 30 are kept:

| Call | Purpose |
|------|---------|
| `GET /api/Diagnostics/screenshots` | List, newest first: `name`, `kind` (`error`, `comments-empty`, `posts-empty`, and during a login `login-code`, `login-approval`, `login-challenge`, `login-action`, `login-timeout`, `login-failed`), `takenAtUtc`, `url`, `note` (the error or what was tried). |
| `GET /api/Diagnostics/screenshots/latest` | The newest screenshot (PNG). |
| `GET /api/Diagnostics/screenshots/{name}` | One screenshot (PNG). |

### Retrying safely

There is **no idempotency key**: two requests with the same text send two messages.

- Retry only for the errors marked "retry" above.
- Never resend because polling timed out or because `GET /jobs/{id}` returned 404 (from 1.9.0 a send job answers
  for 24 hours, restarts included, so a 404 means a wrong ID or a job older than a day). The message may already have
  been sent. Treat that as "unknown" and let a human check the conversation.
- `send_unconfirmed` is never retried automatically, for the same reason.
- `Sent` means the reply was typed and Enter (or, for a private reply, Send Message) was pressed without an error, and
  for a private reply that the dialog closed or emptied. It is not a delivery or read receipt.
- A private reply (with `commentId`) can never be sent twice for the same comment: the service remembers it (in the
  database) and refuses a second one with `already_replied`.

---

## 7. Recommended integration flow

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
        └─ Failed → handle by errorMessage (section 6)
```

For comments:

```
new comment on a page post (from your own source, or found by POST /api/Posts/scan with includeComments)
        │
        ▼
smart-reply engine decides the public reply (and, if needed, a private follow-up)
        │
        ▼
POST /api/Comments/reply ──► poll GET /api/Comments/jobs/{jobId}
        │
        ├─ Done   → commenter.userId is now allowed: POST /api/Messages/send with it, if needed
        └─ Failed → handle by errorMessage (section 6)
```

Guidelines:

- **Store the `jobId`** with your conversation record, so a restart of your system can resume polling.
- **Poll every 5–10 seconds.** Give up polling after about 30 minutes and mark the reply "unknown".
- **One reply per incoming message.** Don't queue several replies for the same person in a row; merge them.
- **Respect the daily cap** in your own logic too: prioritize which conversations get an automatic reply.
- **Keep replies short.** Long texts take longer to type and hold up the queue.
- **Check readiness** before a batch: `GET /api/session/check` returns `{ "loggedIn": true, "actingAsPageId": "..." }`.

---

## 8. Session endpoints (for an admin, not for the smart-reply engine)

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

## 9. Code examples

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

## 10. Limits and risks to know

- **One message at a time.** All sends share one Facebook session and one browser, so throughput is low
  (roughly 60–200 per hour at default pacing, depending on message length). This is not built for bulk messaging.
- **Jobs live in memory.** A server restart loses queued and finished jobs (the daily count, the commenters list,
  the saved posts, the screenshots and the Facebook login are kept in the database).
- **Comments are read from Facebook's web page.** Finding comments, their authors and the Reply button depends on
  Facebook's page layout, which changes without notice. When that happens, comment jobs fail with the errors in
  section 6 and need a code update.
- **Facebook can end the session at any time** (security checks, password change, datacenter IP checks).
  Watch for `Not logged in to Facebook` and alert an admin.
- **Facebook's terms.** Automating a personal account through a browser is against them and can get the account
  restricted. For high volume or business-critical replies, the official Messenger Platform (Graph API with a
  Page access token) is the supported route.
