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
    public int GapMinSec { get; set; } = 60;          // minimum wait between two sends
    public int GapMaxSec { get; set; } = 180;
    public int MaxSendsPerDay { get; set; } = 30;     // 0 or less = no daily limit
}

public static class Human
{
    public static int Between(int min, int max) =>
        Random.Shared.Next(Math.Min(min, max), Math.Max(min, max) + 1);

    public static Task PauseAsync(int minMs, int maxMs) => Task.Delay(Between(minMs, maxMs));
}

public sealed record SendQuota(string Date, int Count);

/// <summary>
/// Spaces sends out and enforces a daily cap. The daily count is saved to disk so a restart
/// does not reset it. The wait between sends is kept in memory only.
/// Callers must serialize sends (PlaywrightMessageService does this with its lock).
/// </summary>
public class SendPacer
{
    private readonly string _quotaPath;
    private readonly PacingOptions _options;
    private readonly ILogger _logger;
    private DateTime _nextSendAtUtc = DateTime.MinValue;

    public SendPacer(PacingOptions options, string stateDir, ILogger logger)
    {
        _options = options;
        _logger = logger;
        _quotaPath = Path.Combine(stateDir, "send-quota.json");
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
        var quota = LoadQuota();
        quota = quota with { Count = quota.Count + 1 };
        SaveQuota(quota);

        var gapSec = Human.Between(_options.GapMinSec, _options.GapMaxSec);
        _nextSendAtUtc = DateTime.UtcNow.AddSeconds(gapSec);
        _logger.LogInformation("Pacing: {Count} sent today; next send not before {Gap}s from now", quota.Count, gapSec);
    }

    private SendQuota LoadQuota()
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        try
        {
            if (File.Exists(_quotaPath))
            {
                var saved = JsonSerializer.Deserialize<SendQuota>(File.ReadAllText(_quotaPath));
                if (saved is not null && saved.Date == today)
                {
                    return saved;
                }
            }
        }
        catch (JsonException)
        {
            // Corrupt file: start today's count again. The file is rewritten on the next send.
        }

        return new SendQuota(today, 0);
    }

    private void SaveQuota(SendQuota quota)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_quotaPath)!);
        File.WriteAllText(_quotaPath, JsonSerializer.Serialize(quota));
    }
}
