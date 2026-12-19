using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace FbMessenger.Automation;

/// <summary>
/// Bound from configuration section "Facebook:Pacing". Every range is inclusive,
/// and a reversed range (min above max) is accepted.
/// </summary>
public class PacingOptions
{
    public int ActionDelayMinMs { get; set; } = 1000; // pause before clicks and before pressing Enter
    public int ActionDelayMaxMs { get; set; } = 4000;
    public int KeyDelayMinMs { get; set; } = 60;      // delay between typed characters
    public int KeyDelayMaxMs { get; set; } = 180;
    public int GapMinSec { get; set; } = 1;           // minimum wait between two sends
    public int GapMaxSec { get; set; } = 3;
    public int MaxSendsPerDay { get; set; } = 0;      // 0 or less = no daily limit (the default)
}

public static class Human
{
    public static int Between(int min, int max) =>
        Random.Shared.Next(Math.Min(min, max), Math.Max(min, max) + 1);

    public static Task PauseAsync(int minMs, int maxMs) => Task.Delay(Between(minMs, maxMs));
}

public sealed record SendQuota(string Date, int Count);

/// <summary>
/// Spaces sends out and enforces a daily cap. The daily count is saved (send-quota.json in the state folder, or the
/// database) so a restart does not reset it. The wait between sends is kept in memory only.
/// Callers must serialize sends (PlaywrightMessageService does this with its lock).
/// </summary>
public class SendPacer
{
    private const string DocumentName = "send-quota";

    private readonly IDocumentStore _store;
    private readonly PacingOptions _options;
    private readonly ILogger _logger;
    private DateTime _nextSendAtUtc = DateTime.MinValue;
    private SendQuota? _lastKnown;

    public SendPacer(PacingOptions options, string stateDir, ILogger logger)
        : this(options, new FileDocumentStore(stateDir), logger)
    {
    }

    public SendPacer(PacingOptions options, IDocumentStore store, ILogger logger)
    {
        _options = options;
        _logger = logger;
        _store = store;
    }

    /// <summary>Throws when today's send count has reached the daily limit.</summary>
    public void EnsureDailyQuota()
    {
        var quota = LoadQuota();
        if (_options.MaxSendsPerDay > 0 && quota.Count >= _options.MaxSendsPerDay)
        {
            throw new InvalidOperationException(
                $"Daily send limit reached ({quota.Count}/{_options.MaxSendsPerDay} today). Try again tomorrow.");
        }
    }

    public async Task WaitForGapAsync()
    {
        var wait = _nextSendAtUtc - DateTime.UtcNow;
        if (wait <= TimeSpan.Zero)
        {
            return;
        }

        _logger.LogInformation("Pacing: waiting {Seconds:0}s before the next send", wait.TotalSeconds);
        await Task.Delay(wait);
    }

    /// <summary>Counts a send that reached the Enter key and schedules the next allowed send.</summary>
    public void RecordSent()
    {
        // The message is already out: a storage error must not turn it into a failed job (which a caller would
        // retry, sending twice). The count is kept in memory too and saved again with the next send.
        SendQuota quota;
        try
        {
            quota = LoadQuota();
        }
        catch (Exception ex)
        {
            _logger.LogError("Could not read today's send count: {Error}", ex.Message);
            quota = _lastKnown is { } known && known.Date == Today() ? known : new SendQuota(Today(), 0);
        }

        quota = quota with { Count = quota.Count + 1 };
        _lastKnown = quota;
        try
        {
            SaveQuota(quota);
        }
        catch (Exception ex)
        {
            _logger.LogError("Could not save today's send count ({Count}): {Error}", quota.Count, ex.Message);
        }

        var gapSec = Human.Between(_options.GapMinSec, _options.GapMaxSec);
        _nextSendAtUtc = DateTime.UtcNow.AddSeconds(gapSec);
        _logger.LogInformation("Pacing: {Count} sent today; next send not before {Gap}s from now", quota.Count, gapSec);
    }

    private static string Today() => DateTime.Now.ToString("yyyy-MM-dd");

    /// <summary>Today's count: the saved one, or the one counted in memory if that is higher (a save failed).</summary>
    private SendQuota LoadQuota()
    {
        var today = Today();
        var saved = LoadSavedQuota(today);
        return _lastKnown is { } known && known.Date == today && known.Count > saved.Count ? known : saved;
    }

    private SendQuota LoadSavedQuota(string today)
    {
        // A storage that cannot be read throws: sending without knowing today's count could pass the daily cap.
        var json = _store.Load(DocumentName);
        try
        {
            var saved = json is null ? null : JsonSerializer.Deserialize<SendQuota>(json);
            if (saved is not null && saved.Date == today)
            {
                return saved;
            }
        }
        catch (JsonException)
        {
            // Corrupt document: start today's count again. It is rewritten on the next send.
        }

        return new SendQuota(today, 0);
    }

    private void SaveQuota(SendQuota quota)
    {
        _store.Save(DocumentName, JsonSerializer.Serialize(quota));
    }
}
