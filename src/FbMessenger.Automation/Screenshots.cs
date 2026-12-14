using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace FbMessenger.Automation;

/// <summary>
/// Screenshots of what the browser showed when something failed, a scan found nothing, or a login waits for a
/// person, so a problem on the server can be seen. Only the newest 30 are kept. Stored in the state folder's
/// "screenshots" directory, or in fbm.screenshots with PostgreSQL storage.
/// </summary>
public sealed class ScreenshotStore
{
    internal const int Keep = 30;
    private static readonly Regex ValidName = new(@"^\d{8}-\d{6}-[a-z-]+$");

    private readonly IScreenshotBackend _backend;

    internal ScreenshotStore(IScreenshotBackend backend)
    {
        _backend = backend;
    }

    /// <summary>A store in a folder (stateDir/screenshots), as used without a database.</summary>
    public static ScreenshotStore InFolder(string stateDir) => new(new FileScreenshotBackend(stateDir));

    public async Task<string> SaveAsync(Microsoft.Playwright.IPage page, string kind, string? note = null)
    {
        var png = await page.ScreenshotAsync();
        var name = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{kind}";
        await _backend.SaveAsync(new ScreenshotInfo(name, kind, DateTime.UtcNow, SafeUrl(page.Url), note), png);
        return name;
    }

    /// <summary>Saved screenshots, newest first.</summary>
    public Task<IReadOnlyList<ScreenshotInfo>> ListAsync() => _backend.ListAsync();

    /// <summary>The PNG of a listed screenshot; null for an unknown or invalid name.</summary>
    public Task<byte[]?> GetAsync(string name) =>
        ValidName.IsMatch(name) ? _backend.GetAsync(name) : Task.FromResult<byte[]?>(null);

    private static string SafeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : url;
}

public sealed record ScreenshotInfo(string Name, string Kind, DateTime TakenAtUtc, string Url, string? Note);

internal interface IScreenshotBackend
{
    Task SaveAsync(ScreenshotInfo info, byte[] png);
    Task<IReadOnlyList<ScreenshotInfo>> ListAsync();
    Task<byte[]?> GetAsync(string name);
}

internal sealed class FileScreenshotBackend(string stateDir) : IScreenshotBackend
{
    private string Dir => Path.Combine(stateDir, "screenshots");

    public async Task SaveAsync(ScreenshotInfo info, byte[] png)
    {
        Directory.CreateDirectory(Dir);
        await File.WriteAllBytesAsync(Path.Combine(Dir, info.Name + ".png"), png);
        await File.WriteAllTextAsync(Path.Combine(Dir, info.Name + ".json"), JsonSerializer.Serialize(info));

        foreach (var old in Directory.GetFiles(Dir, "*.png").OrderByDescending(f => f, StringComparer.Ordinal).Skip(ScreenshotStore.Keep))
        {
            File.Delete(old);
            File.Delete(Path.ChangeExtension(old, ".json"));
        }
    }

    public Task<IReadOnlyList<ScreenshotInfo>> ListAsync()
    {
        if (!Directory.Exists(Dir))
        {
            return Task.FromResult<IReadOnlyList<ScreenshotInfo>>(Array.Empty<ScreenshotInfo>());
        }

        IReadOnlyList<ScreenshotInfo> list = Directory.GetFiles(Dir, "*.json")
            .OrderByDescending(f => f, StringComparer.Ordinal)
            .Select(f =>
            {
                try
                {
                    return JsonSerializer.Deserialize<ScreenshotInfo>(File.ReadAllText(f));
                }
                catch (JsonException)
                {
                    return null;
                }
            })
            .Where(i => i is not null && File.Exists(Path.Combine(Dir, i.Name + ".png")))
            .Select(i => i!)
            .ToList();
        return Task.FromResult(list);
    }

    public async Task<byte[]?> GetAsync(string name)
    {
        var path = Path.Combine(Dir, name + ".png");
        return File.Exists(path) ? await File.ReadAllBytesAsync(path) : null;
    }
}

internal sealed class PostgresScreenshotBackend(NpgsqlDataSource dataSource) : IScreenshotBackend
{
    private const string Table = $"{StateStorage.Schema}.screenshots";

    public async Task SaveAsync(ScreenshotInfo info, byte[] png)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand(
            $"""
            INSERT INTO {Table} (name, kind, taken_at, url, note, png) VALUES ($1, $2, $3, $4, $5, $6)
            ON CONFLICT (name) DO UPDATE SET kind = excluded.kind, taken_at = excluded.taken_at, url = excluded.url,
                note = excluded.note, png = excluded.png
            """, connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = info.Name });
            insert.Parameters.Add(new NpgsqlParameter { Value = info.Kind });
            insert.Parameters.Add(new NpgsqlParameter { Value = DateTime.SpecifyKind(info.TakenAtUtc, DateTimeKind.Utc) });
            insert.Parameters.Add(new NpgsqlParameter { Value = info.Url });
            insert.Parameters.Add(new NpgsqlParameter { Value = (object?)info.Note ?? DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter { Value = png });
            await insert.ExecuteNonQueryAsync();
        }

        // Same retention as the folder: the newest 30 by name (names start with the UTC time).
        await using (var trim = new NpgsqlCommand(
            $"DELETE FROM {Table} WHERE name NOT IN (SELECT name FROM {Table} ORDER BY name DESC LIMIT {ScreenshotStore.Keep})",
            connection, transaction))
        {
            await trim.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    public async Task<IReadOnlyList<ScreenshotInfo>> ListAsync()
    {
        await using var command = dataSource.CreateCommand($"SELECT name, kind, taken_at, url, note FROM {Table} ORDER BY name DESC");
        await using var reader = await command.ExecuteReaderAsync();
        var list = new List<ScreenshotInfo>();
        while (await reader.ReadAsync())
        {
            list.Add(new ScreenshotInfo(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return list;
    }

    public async Task<byte[]?> GetAsync(string name)
    {
        await using var command = dataSource.CreateCommand($"SELECT png FROM {Table} WHERE name = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = name });
        return await command.ExecuteScalarAsync() as byte[];
    }
}

/// <summary>Postgres is required but not usable: saving fails (callers log it), listing says why.</summary>
internal sealed class UnavailableScreenshotBackend(StorageStatus status) : IScreenshotBackend
{
    public Task SaveAsync(ScreenshotInfo info, byte[] png) =>
        throw new InvalidOperationException($"Storage is not available: {status.LastError}");

    public Task<IReadOnlyList<ScreenshotInfo>> ListAsync() =>
        throw new InvalidOperationException($"Storage is not available: {status.LastError}");

    public Task<byte[]?> GetAsync(string name) =>
        throw new InvalidOperationException($"Storage is not available: {status.LastError}");
}
