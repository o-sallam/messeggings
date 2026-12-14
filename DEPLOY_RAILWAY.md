# Deploying to Railway (Docker)

The repo has a `Dockerfile` (.NET 10 + headless Chromium via Playwright) and a `railway.json`.
On a server there is no screen, so the Facebook login runs through the API (see "Log in" below).

## 1. Create the service

1. Push the repo to GitHub and create a Railway project from it. Railway reads `railway.json` and builds the `Dockerfile`.
2. **Give it a PostgreSQL database** (e.g. Supabase) and set two variables. Everything that must survive a
   redeploy lives there, in schema `fbm`: the Facebook login (the browser profile, encrypted), the daily send count,
   the commenters list, the saved posts and comments, and the diagnostic screenshots. No volume is needed.
   - **`DATABASE_URL`**: the connection string as Supabase shows it under *Connect* → **Session pooler** (port
     `5432`), e.g. `postgresql://postgres.<project-ref>:<password>@aws-0-<region>.pooler.supabase.com:5432/postgres`.
     The Session pooler works over IPv4 (Supabase's direct connection is IPv6 only). Characters such as `@ : / #`
     in the password may stay as they are or be URL-encoded. The connection is encrypted (`sslmode=require` unless
     the URL says otherwise).
   - **`Facebook__SessionKey`**: 32 random bytes in base64, from `openssl rand -base64 32`. It encrypts the login
     in the database, so the database alone does not give access to the Facebook account. Keep it: with another
     key, the stored login cannot be read and you log in again.

   The image requires both (`Storage__RequireDatabase=true`). If one is missing or the database cannot be reached,
   `/api/Messages/health` returns `503` with the reason, Railway's health check fails, and **the running version
   stays live**: the service never falls back to local files. The tables are created on the first start
   (`CREATE ... IF NOT EXISTS`; nothing is ever dropped). `GET /api/info` shows the storage status under `storage`.
3. **Set the variable `Api__Key`** to a long random string (for example `openssl rand -hex 32`).
   The app refuses to start without it. Every `/api` call except `/api/Messages/health` and `/api/info` needs the
   header `X-Api-Key`.
4. Keep the service at **one replica**: only one browser can use the profile at a time.
5. Generate a public domain. Swagger is at `https://<your-domain>/swagger` (use its **Authorize** button for the key).

Everything else is set in the image: `Facebook__StateDir=/data` (the browser's working copy only),
`Storage__RequireDatabase=true`, `Facebook__LoginMode=Api`, headless, and port `$PORT`.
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
| `LoggedIn` | Done. The login is saved (encrypted) in the database and restored after a redeploy. |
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
docker run -p 8080:8080 -e Api__Key=dev-key \
  -e DATABASE_URL='postgresql://postgres:pw@host.docker.internal:5432/postgres?sslmode=disable' \
  -e Facebook__SessionKey="$(openssl rand -base64 32)" fbmessenger-api
```

Outside Docker (`dotnet run`), without `DATABASE_URL` the service keeps everything as files in `Facebook:StateDir`.

## How the login is kept

Chromium needs a profile folder, so the service still uses one (`/data/chrome-profile`). With a database:

- **On startup**, if that folder has no profile (a new container), the saved copy is restored from
  `fbm.browser_profile`. A folder that already holds a profile is kept as it is.
- **After a login**, and **after browser jobs** (at most every 10 minutes) and **on shutdown**, the folder is saved
  back: a tar.gz without caches, encrypted with AES-256-GCM. The copy it replaces is kept as `previous`; if the
  newest copy cannot be read, the previous one is restored.
- `storage.facebookProfile` in `GET /api/info` shows when it was saved, restored, and confirmed logged in
  (`verifiedAtUtc`, set by the first job after a restore).
- `DELETE /api/session` (logout) deletes the folder and both stored copies.

## Known risks

- **Facebook and datacenter IPs.** Facebook often challenges or ends sessions that come from cloud servers.
  Expect a security check on the first login from Railway, and possibly later ones.
- **Facebook's terms.** Automating a personal account through a browser is against them and can get the account
  restricted. The official route is the Messenger Platform (Graph API with a Page access token).
- **Untested challenge screens.** Approval-number and code detection was tested on mock pages, not on Facebook's
  real challenge screens. If a state looks wrong, the screenshot and `click` endpoints still let you finish.
