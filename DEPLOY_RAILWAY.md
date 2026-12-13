# Deploying to Railway (Docker)

The repo has a `Dockerfile` (.NET 10 + headless Chromium via Playwright) and a `railway.json`.
On a server there is no screen, so the Facebook login runs through the API (see "Log in" below).

## 1. Create the service

1. Push the repo to GitHub and create a Railway project from it. Railway reads `railway.json` and builds the `Dockerfile`.
2. **Add a Volume mounted at `/data`.** It holds the browser profile (your Facebook login), the daily send count,
   the commenters list, the saved posts and comments, and the diagnostic screenshots. Without it, every redeploy
   logs you out.
3. **Set the variable `Api__Key`** to a long random string (for example `openssl rand -hex 32`).
   The app refuses to start without it. Every `/api` call except `/api/Messages/health` needs the header `X-Api-Key`.
4. Keep the service at **one replica**: only one browser can use the profile at a time.
5. Generate a public domain. Swagger is at `https://<your-domain>/swagger` (use its **Authorize** button for the key).

Everything else is set in the image: `Facebook__StateDir=/data`, `Facebook__LoginMode=Api`, headless, and port `$PORT`.
Pacing settings can be overridden the same way, e.g. `Facebook__Pacing__MaxSendsPerDay=20`.
The default page (used when a request has no `pageId`) is `61560667386827`; change it with `Facebook__DefaultPageId`.

## 2. Log in (once)

```bash
API=https://<your-domain>; KEY=<your Api__Key>

curl -s -X POST $API/api/session/login -H "X-Api-Key: $KEY" -H 'Content-Type: application/json' \
  -d '{"email":"you@example.com","password":"..."}'
```

The answer has a `state`. Repeat `GET /api/session` until it is `LoggedIn`:

| state | what to do |
|-------|-----------|
| `ApprovalRequired` | Open the Facebook notification on your phone and tap the number in `approvalNumber` (e.g. `84`). |
| `CodeRequired` | `POST /api/session/code` with `{"code":"123456"}` (SMS, authenticator app or email code). |
| `ActionRequired` | Look at `GET /api/session/screenshot`, then `POST /api/session/click` with `{"text":"<button name>"}` using a name from `buttons` (e.g. "Try another way", "Trust this device"). |
| `ChallengeRequired` | A CAPTCHA ("prove you're human"). You solve it; the API only clicks. See below. |
| `LoggedIn` | Done. The session is saved in the volume. |
| `Failed` / `TimedOut` / `Cancelled` | Start again with `POST /api/session/login`. |

```bash
curl -s $API/api/session -H "X-Api-Key: $KEY"                                    # status
curl -s $API/api/session/screenshot -H "X-Api-Key: $KEY" -o login.png             # what the browser shows
curl -s -X POST $API/api/session/code -H "X-Api-Key: $KEY" -H 'Content-Type: application/json' -d '{"code":"123456"}'
curl -s $API/api/session/check -H "X-Api-Key: $KEY"                               # {"loggedIn":true,"actingAsPageId":...}
```

### Solving a CAPTCHA (`ChallengeRequired`)

1. Start it: `POST /api/session/click` with its button from `buttons`, e.g. `{"text":"البدء"}`.
2. Look at `GET /api/session/challenge`: a screenshot with every picture tile outlined and numbered
   **1 at the top-left, then left to right, then the next row** (header `X-Tile-Count` = number of tiles).
3. Click your answer: `POST /api/session/challenge/click` with `{"tiles":[3]}` (several: `[2,5]`, clicked in order).
   For anything that is not a tile (arrows, Submit), send a point of the screenshot instead: `{"x":640,"y":420}`.
4. Repeat 2–3 for every round, until `GET /api/session` leaves `ChallengeRequired`.

```bash
curl -s $API/api/session/challenge -H "X-Api-Key: $KEY" -o challenge.png
curl -s -X POST $API/api/session/challenge/click -H "X-Api-Key: $KEY" -H 'Content-Type: application/json' -d '{"tiles":[3]}'
```

Facebook shows a CAPTCHA when it doubts the login (a datacenter IP, an automated browser, several attempts in a
short time). Don't start logins again and again: each attempt makes the next one more suspicious.

A login waits up to 10 minutes (`Facebook__ApiLoginTimeoutSeconds`); each code, click or challenge action gives it
at least 5 more minutes. The password is only typed into Facebook's
form; it is not stored or logged.

To switch accounts: `DELETE /api/session` (deletes the profile), then log in again.

## 3. Send

```bash
curl -s -X POST $API/api/Messages/send -H "X-Api-Key: $KEY" -H 'Content-Type: application/json' \
  -d '{"pageId":"61597051743674","recipientId":"100006012242994","message":"hello"}'
# → 202 {"jobId":"...","status":"Queued",...}

curl -s $API/api/Messages/jobs/<jobId> -H "X-Api-Key: $KEY"
# → status: Queued | Sending | Sent | Failed (errorMessage says why)
```

Sends are queued and run one at a time, because pacing can make one take minutes, longer than hosting proxies
keep a request open. Jobs are kept in memory for 24 hours and are lost on restart; the daily send count is not.

Read the page's posts and their comments (the authors become allowed message recipients):

```bash
curl -s -X POST $API/api/Posts/scan -H "X-Api-Key: $KEY" -H 'Content-Type: application/json' \
  -d '{"maxPosts":5,"includeComments":true}'
curl -s $API/api/Posts/jobs/<jobId> -H "X-Api-Key: $KEY"    # posts with their comments when Done
curl -s $API/api/Posts -H "X-Api-Key: $KEY"                 # saved posts, any time
```

If a job fails or a scan finds nothing, see what the browser showed:

```bash
curl -s $API/api/Diagnostics/screenshots -H "X-Api-Key: $KEY"                       # list, with URL and note
curl -s $API/api/Diagnostics/screenshots/latest -H "X-Api-Key: $KEY" -o latest.png   # newest screenshot
```

## Running the image locally

```bash
docker build -t fbmessenger-api .
docker run -p 8080:8080 -e Api__Key=dev-key -v fbm-data:/data fbmessenger-api
```

## Known risks

- **Facebook and datacenter IPs.** Facebook often challenges or ends sessions that come from cloud servers.
  Expect a security check on the first login from Railway, and possibly later ones.
- **Facebook's terms.** Automating a personal account through a browser is against them and can get the account
  restricted. The official route is the Messenger Platform (Graph API with a Page access token).
- **Untested challenge screens.** Approval-number and code detection was tested on mock pages, not on Facebook's
  real challenge screens. If a state looks wrong, the screenshot and `click` endpoints still let you finish.
