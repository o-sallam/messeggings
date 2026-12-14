# Facebook Messenger API with headless Chromium (Playwright).
# Persistent data (the Facebook login, commenters, posts, daily send count, screenshots) lives in PostgreSQL
# (e.g. Supabase, Session Pooler port 5432), schema "fbm", created on startup. Set two variables:
#   DATABASE_URL            postgresql://user:password@host:5432/postgres
#   Facebook__SessionKey    32 random bytes in base64 (openssl rand -base64 32): encrypts the login in the database
# Without them the service reports 503 on /api/Messages/health (Storage__RequireDatabase) and never falls back to
# files. /data only holds the browser's working copy of the profile.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY FbMessengerService.slnx ./
COPY src/FbMessenger.Automation/FbMessenger.Automation.csproj src/FbMessenger.Automation/
COPY src/FbMessenger.Api/FbMessenger.Api.csproj src/FbMessenger.Api/
RUN dotnet restore src/FbMessenger.Api/FbMessenger.Api.csproj
COPY src/ src/
RUN dotnet publish src/FbMessenger.Api/FbMessenger.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright \
    ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=8080 \
    Facebook__StateDir=/data \
    Storage__RequireDatabase=true \
    Facebook__LoginMode=Api \
    Facebook__Headless=true
WORKDIR /app
# Only the Playwright driver first: the browser layer below stays cached when just the app code changes.
COPY --from=build /app/.playwright ./.playwright

# Chromium and its system libraries, installed by the Playwright driver that ships in the publish output,
# so the browser always matches the Microsoft.Playwright package version. The driver's Node needs libatomic1;
# Noto fonts render Arabic text in screenshots.
RUN ARCH="$(uname -m)"; if [ "$ARCH" = "aarch64" ]; then NODE_ARCH=arm64; else NODE_ARCH=x64; fi; \
    apt-get update \
 && apt-get install -y --no-install-recommends libatomic1 fonts-noto-core \
 && ./.playwright/node/linux-$NODE_ARCH/node ./.playwright/package/cli.js install --with-deps chromium \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /data

COPY --from=build /app .

# Runs as root so it can write to hosting volumes, which are usually mounted root-owned (Railway's are).
EXPOSE 8080
ENTRYPOINT ["dotnet", "FbMessenger.Api.dll"]
