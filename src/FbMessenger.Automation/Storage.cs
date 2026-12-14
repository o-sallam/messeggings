using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace FbMessenger.Automation;

/// <summary>
/// Where the service keeps what must survive a restart: the commenters list, the posts, the daily send count, the
/// diagnostic screenshots and the Facebook login (the browser profile).
///
/// Files (the default for local runs): everything lives in Facebook:StateDir, the profile in its chrome-profile
/// folder. Postgres (when DATABASE_URL is set): everything lives in the database, in schema "fbm"; the browser
/// profile is still used from a local folder, which is restored from the database on startup and saved back,
/// encrypted with Facebook:SessionKey, after a login and after browser jobs. When Postgres is configured or
/// required (Storage:RequireDatabase) and is not usable, the service reports itself unhealthy and never falls back
/// to files.
/// </summary>
public sealed class StateStorage
{
    public const string Schema = "fbm";

    private readonly ILogger _logger;
    private readonly NpgsqlDataSource? _dataSource;
    private readonly SessionCipher? _cipher;
    private DateTime _lastPingUtc = DateTime.MinValue;

    public StateStorage(IConfiguration configuration, ILogger<StateStorage> logger)
    {
        _logger = logger;
        StateDir = Path.GetFullPath(configuration["Facebook:StateDir"] ?? "state");

        var databaseUrl = configuration["DATABASE_URL"];
        if (string.IsNullOrWhiteSpace(databaseUrl))
        {
            databaseUrl = configuration["Storage:DatabaseUrl"];
        }

        var required = configuration.GetValue("Storage:RequireDatabase", false);
        if (string.IsNullOrWhiteSpace(databaseUrl))
        {
            if (required)
            {
                Status = StorageStatus.Postgres(null);
                Status.Fail("DATABASE_URL is not set, and this deployment requires PostgreSQL (Storage:RequireDatabase).");
                Documents = new UnavailableDocumentStore(Status);
                Screenshots = new ScreenshotStore(new UnavailableScreenshotBackend(Status));
            }
            else
            {
                Status = StorageStatus.Files(StateDir);
                Documents = new FileDocumentStore(StateDir);
                Screenshots = new ScreenshotStore(new FileScreenshotBackend(StateDir));
            }

            return;
        }

        NpgsqlConnectionStringBuilder connection;
        try
        {
            connection = DatabaseUrl.Parse(databaseUrl);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            // The message never contains the URL itself: it may hold the password.
            Status = StorageStatus.Postgres(null);
            Status.Fail($"DATABASE_URL could not be read: {ex.Message}");
            Documents = new UnavailableDocumentStore(Status);
            Screenshots = new ScreenshotStore(new UnavailableScreenshotBackend(Status));
            return;
        }

        Status = StorageStatus.Postgres(connection);
        _dataSource = NpgsqlDataSource.Create(connection.ConnectionString);
        Documents = new PostgresDocumentStore(_dataSource);
        Screenshots = new ScreenshotStore(new PostgresScreenshotBackend(_dataSource));

        try
        {
            _cipher = new SessionCipher(configuration["Facebook:SessionKey"]);
        }
        catch (ArgumentException ex)
        {
            Status.Fail(ex.Message);
        }
    }

    public StorageStatus Status { get; }

    /// <summary>The local folder (profile working copy, logs). With Postgres, nothing in it needs to survive.</summary>
    public string StateDir { get; }

    public bool UsesDatabase => Status.Mode == "postgres";

    public IDocumentStore Documents { get; }

    public ScreenshotStore Screenshots { get; }

    /// <summary>The database copy of the browser profile, or null when the profile is kept on disk (files mode).</summary>
    public ProfileVault? Profiles => _dataSource is not null && _cipher is not null
        ? _profiles ??= new ProfileVault(_dataSource, _cipher, Status, _logger)
        : null;

    private ProfileVault? _profiles;

    /// <summary>
    /// Creates schema fbm and its tables when missing (never drops or alters existing ones). Throws when the
    /// database cannot be reached; the caller retries.
    /// </summary>
    public async Task EnsureSchemaAsync(CancellationToken token)
    {
        if (_dataSource is null)
        {
            return;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);

        // Two instances starting together (a redeploy) must not race on CREATE.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('fbm.schema'))", connection, transaction))
        {
            await lockCommand.ExecuteNonQueryAsync(token);
        }

        const string ddl = $"""
            CREATE SCHEMA IF NOT EXISTS {Schema};

            CREATE TABLE IF NOT EXISTS {Schema}.documents (
                name        text PRIMARY KEY,
                data        jsonb NOT NULL,
                updated_at  timestamptz NOT NULL DEFAULT now()
            );

            CREATE TABLE IF NOT EXISTS {Schema}.screenshots (
                name      text PRIMARY KEY,
                kind      text NOT NULL,
                taken_at  timestamptz NOT NULL,
                url       text NOT NULL,
                note      text,
                png       bytea NOT NULL
            );

            CREATE TABLE IF NOT EXISTS {Schema}.browser_profile (
                slot        text PRIMARY KEY CHECK (slot IN ('current', 'previous')),
                data        bytea NOT NULL,
                size_bytes  bigint NOT NULL,
                files       integer NOT NULL,
                account     text,
                saved_at    timestamptz NOT NULL DEFAULT now()
            );

            -- Only the owner (this service's role) may read these: no policies, so other roles see nothing.
            ALTER TABLE {Schema}.documents ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {Schema}.screenshots ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {Schema}.browser_profile ENABLE ROW LEVEL SECURITY;
            """;

        await using (var command = new NpgsqlCommand(ddl, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(token);
        }

        await transaction.CommitAsync(token);
        _lastPingUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// For the health check: is the storage usable right now? Postgres is pinged at most every 15 seconds.
    /// </summary>
    public async Task<bool> CheckAsync(CancellationToken token)
    {
        if (!Status.Ready || _dataSource is null)
        {
            return Status.Ready;
        }

        if (DateTime.UtcNow - _lastPingUtc < TimeSpan.FromSeconds(15))
        {
            return Status.Reachable;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await using var command = _dataSource.CreateCommand("SELECT 1");
            await command.ExecuteScalarAsync(timeout.Token);
            Status.Reachable = true;
        }
        catch (Exception ex) when (ex is NpgsqlException or OperationCanceledException or TimeoutException)
        {
            Status.Reachable = false;
            Status.LastError = $"Database not reachable: {ex.Message}";
            _logger.LogWarning("Database ping failed: {Error}", ex.Message);
        }

        _lastPingUtc = DateTime.UtcNow;
        return Status.Reachable;
    }
}

/// <summary>What /api/info and the health check say about storage. Never holds secrets.</summary>
public sealed class StorageStatus
{
    private StorageStatus(string mode) => Mode = mode;

    /// <summary>"postgres" or "files".</summary>
    public string Mode { get; }

    public string? Schema { get; private init; }
    public string? DatabaseHost { get; private init; }
    public int? DatabasePort { get; private init; }

    /// <summary>"session" (Supabase Session Pooler, port 5432), "transaction" (port 6543) or null.</summary>
    public string? Pooler { get; private init; }

    public string? StateDir { get; private init; }

    /// <summary>The schema is in place and the configuration is valid.</summary>
    public bool Ready { get; set; }

    /// <summary>A configuration error: it stays not ready until the configuration is fixed and the service restarts.</summary>
    public string? ConfigurationError { get; private set; }

    /// <summary>The last database ping succeeded.</summary>
    public bool Reachable { get; set; }

    public string? LastError { get; set; }
    public DateTime? ReadyAtUtc { get; set; }

    public bool ProfileStored { get; set; }
    public DateTime? ProfileSavedAtUtc { get; set; }
    public long? ProfileSizeBytes { get; set; }
    public DateTime? ProfileRestoredAtUtc { get; set; }

    /// <summary>When a browser started from the restored profile was confirmed logged in to Facebook.</summary>
    public DateTime? ProfileVerifiedAtUtc { get; set; }

    public string? ProfileError { get; set; }

    internal static StorageStatus Files(string stateDir) =>
        new("files") { StateDir = stateDir, Ready = true, Reachable = true, ReadyAtUtc = DateTime.UtcNow };

    internal static StorageStatus Postgres(NpgsqlConnectionStringBuilder? connection) => new("postgres")
    {
        Schema = StateStorage.Schema,
        DatabaseHost = connection?.Host,
        DatabasePort = connection?.Port,
        Pooler = connection?.Host?.EndsWith(".pooler.supabase.com", StringComparison.OrdinalIgnoreCase) == true
            ? connection.Port == 6543 ? "transaction" : "session"
            : null
    };

    internal void Fail(string error)
    {
        ConfigurationError ??= error;
        LastError = error;
        Ready = false;
    }

    public object ToView() => new
    {
        mode = Mode,
        ready = Ready && Reachable,
        schema = Schema,
        database = DatabaseHost is null ? null : new { host = DatabaseHost, port = DatabasePort, pooler = Pooler },
        stateDir = StateDir,
        error = ConfigurationError ?? (Reachable ? null : LastError),
        readyAtUtc = ReadyAtUtc,
        facebookProfile = Mode == "files" ? null : new
        {
            stored = ProfileStored,
            savedAtUtc = ProfileSavedAtUtc,
            sizeBytes = ProfileSizeBytes,
            restoredAtUtc = ProfileRestoredAtUtc,
            verifiedAtUtc = ProfileVerifiedAtUtc,
            error = ProfileError
        }
    };
}

/// <summary>Reads DATABASE_URL: a postgres:// URI (as Supabase shows it) or an Npgsql connection string.</summary>
public static class DatabaseUrl
{
    public static NpgsqlConnectionStringBuilder Parse(string value)
    {
        value = value.Trim();
        NpgsqlConnectionStringBuilder builder;
        var sslGiven = false;

        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0)
        {
            var name = value[..scheme].ToLowerInvariant();
            if (name is not ("postgres" or "postgresql"))
            {
                throw new FormatException("the URL must start with postgresql:// or postgres://");
            }

            // postgresql://user:password@host:port/database?sslmode=require. The password is everything between the
            // first ':' of the user part and the last '@', so a password with '@', '#' or '?' still works.
            var rest = value[(scheme + 3)..];
            var at = rest.LastIndexOf('@');
            if (at <= 0)
            {
                throw new FormatException("the URL has no user and password (postgresql://user:password@host:5432/postgres)");
            }

            var userInfo = rest[..at];
            var hostPart = rest[(at + 1)..];
            var colon = userInfo.IndexOf(':');
            var user = colon < 0 ? userInfo : userInfo[..colon];
            var password = colon < 0 ? null : userInfo[(colon + 1)..];

            string? query = null;
            var q = hostPart.IndexOf('?');
            if (q >= 0)
            {
                query = hostPart[(q + 1)..];
                hostPart = hostPart[..q];
            }

            var database = "postgres";
            var slash = hostPart.IndexOf('/');
            if (slash >= 0)
            {
                var db = Uri.UnescapeDataString(hostPart[(slash + 1)..].Trim('/'));
                database = db.Length > 0 ? db : database;
                hostPart = hostPart[..slash];
            }

            var host = hostPart;
            var port = 5432;
            var portSep = hostPart.LastIndexOf(':');
            if (portSep > 0 && !hostPart.EndsWith(']'))
            {
                host = hostPart[..portSep];
                if (!int.TryParse(hostPart[(portSep + 1)..], out port) || port is <= 0 or > 65535)
                {
                    throw new FormatException("the port in the URL is not a number");
                }
            }

            host = host.Trim('[', ']');
            if (host.Length == 0)
            {
                throw new FormatException("the URL has no host");
            }

            builder = new NpgsqlConnectionStringBuilder
            {
                Host = host,
                Port = port,
                Database = database,
                Username = Uri.UnescapeDataString(user),
                Password = password is null ? null : Uri.UnescapeDataString(password)
            };

            foreach (var pair in (query ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var key = (eq < 0 ? pair : pair[..eq]).ToLowerInvariant();
                var val = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]);
                if (key == "sslmode")
                {
                    builder.SslMode = val.ToLowerInvariant() switch
                    {
                        "disable" => SslMode.Disable,
                        "allow" => SslMode.Allow,
                        "prefer" => SslMode.Prefer,
                        "require" => SslMode.Require,
                        "verify-ca" => SslMode.VerifyCA,
                        "verify-full" => SslMode.VerifyFull,
                        _ => throw new FormatException("sslmode in the URL is not one of disable, prefer, require, verify-ca, verify-full")
                    };
                    sslGiven = true;
                }
            }
        }
        else
        {
            builder = new NpgsqlConnectionStringBuilder(value);
            sslGiven = value.Contains("ssl", StringComparison.OrdinalIgnoreCase);
        }

        if (string.IsNullOrEmpty(builder.Host) || string.IsNullOrEmpty(builder.Username))
        {
            throw new FormatException("host and user are required");
        }

        // Supabase only accepts encrypted connections. Require encrypts without checking the certificate chain
        // (Supabase signs with its own CA); verify-full can be asked for in the URL with a trusted root.
        if (!sslGiven)
        {
            builder.SslMode = SslMode.Require;
        }

        // One browser job runs at a time: a few connections are plenty, and the Supabase pooler limits them.
        builder.MaxPoolSize = Math.Min(builder.MaxPoolSize, 5);
        builder.Timeout = 15;
        builder.CommandTimeout = 120;
        builder.KeepAlive = 30;
        builder.ApplicationName ??= "fb-messenger-api";
        return builder;
    }
}

/// <summary>
/// AES-256-GCM with the key from Facebook:SessionKey (32 random bytes, base64: openssl rand -base64 32).
/// Encrypts the browser profile before it goes to the database, so the database alone does not give the login.
/// </summary>
public sealed class SessionCipher
{
    private static readonly byte[] Magic = "FBM1"u8.ToArray();
    private readonly byte[] _key;

    public SessionCipher(string? base64Key)
    {
        if (string.IsNullOrWhiteSpace(base64Key))
        {
            throw new ArgumentException(
                "Facebook__SessionKey is not set. It encrypts the Facebook login in the database: generate one with " +
                "'openssl rand -base64 32' and set it as a variable.");
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(base64Key.Trim());
        }
        catch (FormatException)
        {
            throw new ArgumentException("Facebook__SessionKey is not base64. Generate one with 'openssl rand -base64 32'.");
        }

        if (key.Length != 32)
        {
            throw new ArgumentException(
                $"Facebook__SessionKey must be 32 bytes (it is {key.Length}). Generate one with 'openssl rand -base64 32'.");
        }

        _key = key;
    }

    public byte[] Encrypt(byte[] plain, string purpose)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(_key, 16))
        {
            aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(purpose));
        }

        return [.. Magic, .. nonce, .. tag, .. cipher];
    }

    /// <summary>Throws CryptographicException for another key, another purpose or damaged data.</summary>
    public byte[] Decrypt(byte[] data, string purpose)
    {
        if (data.Length < 32 || !data.AsSpan(0, 4).SequenceEqual(Magic))
        {
            throw new CryptographicException("not an encrypted profile");
        }

        var plain = new byte[data.Length - 32];
        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(data.AsSpan(4, 12), data.AsSpan(32), data.AsSpan(16, 16), plain, Encoding.UTF8.GetBytes(purpose));
        return plain;
    }
}

/// <summary>Named JSON documents: "commenters", "posts", "send-quota".</summary>
public interface IDocumentStore
{
    /// <summary>The saved JSON, or null when none was saved yet. Throws when the storage cannot be read.</summary>
    string? Load(string name);

    void Save(string name, string json);
}

/// <summary>{StateDir}/{name}.json, written atomically.</summary>
public sealed class FileDocumentStore(string stateDir) : IDocumentStore
{
    public string? Load(string name)
    {
        var path = PathOf(name);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public void Save(string name, string json)
    {
        var path = PathOf(name);
        Directory.CreateDirectory(stateDir);
        var temp = path + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, path, overwrite: true);
    }

    private string PathOf(string name) => Path.Combine(stateDir, name + ".json");
}

/// <summary>Rows of fbm.documents.</summary>
public sealed class PostgresDocumentStore(NpgsqlDataSource dataSource) : IDocumentStore
{
    public string? Load(string name)
    {
        using var command = dataSource.CreateCommand($"SELECT data::text FROM {StateStorage.Schema}.documents WHERE name = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = name });
        return command.ExecuteScalar() as string;
    }

    public void Save(string name, string json)
    {
        using var command = dataSource.CreateCommand(
            $"""
            INSERT INTO {StateStorage.Schema}.documents (name, data, updated_at) VALUES ($1, $2, now())
            ON CONFLICT (name) DO UPDATE SET data = excluded.data, updated_at = now()
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = name });
        command.Parameters.Add(new NpgsqlParameter { Value = json, NpgsqlDbType = NpgsqlDbType.Jsonb });
        command.ExecuteNonQuery();
    }
}

/// <summary>Used when Postgres is required but not configured: every read and write fails with the reason.</summary>
internal sealed class UnavailableDocumentStore(StorageStatus status) : IDocumentStore
{
    public string? Load(string name) => throw new InvalidOperationException($"Storage is not available: {status.LastError}");

    public void Save(string name, string json) => throw new InvalidOperationException($"Storage is not available: {status.LastError}");
}

/// <summary>
/// The Facebook browser profile in fbm.browser_profile, as an encrypted tar.gz of the profile folder without its
/// caches. Slot "current" is the newest copy; saving moves the copy it replaces to "previous", so one older login
/// is kept until the next save.
/// </summary>
public sealed class ProfileVault
{
    private const string Purpose = "fbm.browser_profile";
    private const long MaxArchiveBytes = 200L * 1024 * 1024;

    // Folders Chromium rebuilds by itself: caches, crash reports, downloaded models. Leaving them out keeps the
    // copy small (cookies, local storage and IndexedDB, which hold the login and Messenger's keys, are kept).
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "GrShaderCache", "GraphiteDawnCache", "ShaderCache", "DawnGraphiteCache",
        "DawnWebGPUCache", "CacheStorage", "ScriptCache", "Crashpad", "Crash Reports", "component_crx_cache",
        "extensions_crx_cache", "optimization_guide_model_store", "OptimizationGuidePredictionModels",
        "Safe Browsing", "segmentation_platform", "OnDeviceHeadSuggestModel", "hyphen-data", "ZxcvbnData",
        "WidevineCdm", "Download Service", "blob_storage"
    };

    private readonly NpgsqlDataSource _dataSource;
    private readonly SessionCipher _cipher;
    private readonly StorageStatus _status;
    private readonly ILogger _logger;

    internal ProfileVault(NpgsqlDataSource dataSource, SessionCipher cipher, StorageStatus status, ILogger logger)
    {
        _dataSource = dataSource;
        _cipher = cipher;
        _status = status;
        _logger = logger;
    }

    /// <summary>True when the folder already holds a browser profile with a cookie store.</summary>
    public static bool HasProfile(string userDataDir) =>
        File.Exists(Path.Combine(userDataDir, "Default", "Network", "Cookies")) ||
        File.Exists(Path.Combine(userDataDir, "Default", "Cookies"));

    /// <summary>Reads whether a copy is stored (for the status), without loading it.</summary>
    public async Task RefreshStatusAsync(CancellationToken token)
    {
        await using var command = _dataSource.CreateCommand(
            $"SELECT size_bytes, saved_at FROM {StateStorage.Schema}.browser_profile WHERE slot = 'current'");
        await using var reader = await command.ExecuteReaderAsync(token);
        if (await reader.ReadAsync(token))
        {
            _status.ProfileStored = true;
            _status.ProfileSizeBytes = reader.GetInt64(0);
            _status.ProfileSavedAtUtc = reader.GetDateTime(1);
        }
        else
        {
            _status.ProfileStored = false;
        }
    }

    /// <summary>
    /// Saves the profile folder (Chromium must be closed). account is the Facebook user ID it is logged in as.
    /// </summary>
    public async Task SaveAsync(string userDataDir, string? account, CancellationToken token = default)
    {
        var (archive, files) = Archive(userDataDir);
        if (archive.Length > MaxArchiveBytes)
        {
            throw new InvalidOperationException(
                $"The browser profile is too large to store ({archive.Length / 1024 / 1024} MB compressed).");
        }

        var encrypted = _cipher.Encrypt(archive, Purpose);

        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var keep = new NpgsqlCommand(
            $"""
            INSERT INTO {StateStorage.Schema}.browser_profile (slot, data, size_bytes, files, account, saved_at)
            SELECT 'previous', data, size_bytes, files, account, saved_at FROM {StateStorage.Schema}.browser_profile WHERE slot = 'current'
            ON CONFLICT (slot) DO UPDATE SET data = excluded.data, size_bytes = excluded.size_bytes, files = excluded.files,
                account = excluded.account, saved_at = excluded.saved_at
            """, connection, transaction))
        {
            await keep.ExecuteNonQueryAsync(token);
        }

        await using (var save = new NpgsqlCommand(
            $"""
            INSERT INTO {StateStorage.Schema}.browser_profile (slot, data, size_bytes, files, account, saved_at)
            VALUES ('current', $1, $2, $3, $4, now())
            ON CONFLICT (slot) DO UPDATE SET data = excluded.data, size_bytes = excluded.size_bytes, files = excluded.files,
                account = excluded.account, saved_at = excluded.saved_at
            """, connection, transaction))
        {
            save.Parameters.Add(new NpgsqlParameter { Value = encrypted });
            save.Parameters.Add(new NpgsqlParameter { Value = (long)encrypted.Length });
            save.Parameters.Add(new NpgsqlParameter { Value = files });
            save.Parameters.Add(new NpgsqlParameter { Value = (object?)account ?? DBNull.Value });
            await save.ExecuteNonQueryAsync(token);
        }

        await transaction.CommitAsync(token);
        _status.ProfileStored = true;
        _status.ProfileSavedAtUtc = DateTime.UtcNow;
        _status.ProfileSizeBytes = encrypted.Length;
        _status.ProfileError = null;
        _logger.LogInformation("Saved the Facebook browser profile to the database ({Files} files, {Kb} KB encrypted)",
            files, encrypted.Length / 1024);
    }

    /// <summary>
    /// Restores the stored profile into userDataDir, unless that folder already holds a profile (it is then kept as
    /// it is). Tries the newest copy, then the previous one. Returns true when a copy was restored.
    /// </summary>
    public async Task<bool> RestoreAsync(string userDataDir, CancellationToken token = default)
    {
        if (HasProfile(userDataDir))
        {
            _logger.LogInformation("A local browser profile exists in {Dir}; keeping it instead of the database copy", userDataDir);
            return false;
        }

        foreach (var slot in new[] { "current", "previous" })
        {
            byte[]? data;
            await using (var command = _dataSource.CreateCommand(
                $"SELECT data FROM {StateStorage.Schema}.browser_profile WHERE slot = $1"))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = slot });
                data = await command.ExecuteScalarAsync(token) as byte[];
            }

            if (data is null)
            {
                continue;
            }

            try
            {
                var archive = _cipher.Decrypt(data, Purpose);
                Extract(archive, userDataDir);
                _status.ProfileRestoredAtUtc = DateTime.UtcNow;
                _status.ProfileError = slot == "current" ? null : "The newest copy could not be used; restored the previous one.";
                _logger.LogInformation("Restored the Facebook browser profile ({Slot} copy) from the database", slot);
                return true;
            }
            catch (Exception ex) when (ex is CryptographicException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                _status.ProfileError = ex is CryptographicException
                    ? "The stored login could not be decrypted: Facebook__SessionKey differs from the key it was saved with. Log in again."
                    : $"The stored login could not be unpacked: {ex.Message}";
                _logger.LogWarning("Could not restore the {Slot} browser profile copy: {Error}", slot, ex.Message);
            }
        }

        return false;
    }

    /// <summary>Deletes both stored copies (a logout).</summary>
    public async Task DeleteAsync(CancellationToken token = default)
    {
        await using var command = _dataSource.CreateCommand($"DELETE FROM {StateStorage.Schema}.browser_profile");
        await command.ExecuteNonQueryAsync(token);
        _status.ProfileStored = false;
        _status.ProfileSavedAtUtc = null;
        _status.ProfileSizeBytes = null;
        _logger.LogInformation("Deleted the stored Facebook browser profile");
    }

    internal static (byte[] Archive, int Files) Archive(string userDataDir)
    {
        var root = new DirectoryInfo(userDataDir);
        var files = 0;
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            if (root.Exists)
            {
                AddFolder(root);
            }

            void AddFolder(DirectoryInfo folder)
            {
                foreach (var entry in folder.EnumerateFileSystemInfos())
                {
                    if (entry.LinkTarget is not null)
                    {
                        continue; // Chromium's Singleton* locks are symlinks
                    }

                    if (entry is DirectoryInfo sub)
                    {
                        if (!SkippedFolders.Contains(sub.Name))
                        {
                            AddFolder(sub);
                        }

                        continue;
                    }

                    if (entry.Name.StartsWith("Singleton", StringComparison.Ordinal) ||
                        entry.Name.StartsWith("BrowserMetrics", StringComparison.Ordinal) ||
                        entry.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var relative = Path.GetRelativePath(root.FullName, entry.FullName).Replace('\\', '/');
                    tar.WriteEntry(entry.FullName, relative);
                    files++;
                }
            }
        }

        return (buffer.ToArray(), files);
    }

    /// <summary>Unpacks into a new folder next to userDataDir, then moves it into place.</summary>
    internal static void Extract(byte[] archive, string userDataDir)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(userDataDir))!;
        Directory.CreateDirectory(parent);
        var temp = Path.Combine(parent, $".profile-restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            using (var gzip = new GZipStream(new MemoryStream(archive), CompressionMode.Decompress))
            {
                // Rejects entries that would land outside temp.
                TarFile.ExtractToDirectory(gzip, temp, overwriteFiles: true);
            }

            if (Directory.Exists(userDataDir))
            {
                // A profile folder without a cookie store (e.g. an empty one) is moved aside, not deleted.
                Directory.Move(userDataDir, $"{userDataDir}.before-restore-{DateTime.UtcNow:yyyyMMddHHmmss}");
            }

            Directory.Move(temp, userDataDir);
        }
        catch
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }

            throw;
        }
    }
}
