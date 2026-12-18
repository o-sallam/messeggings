using System.Text.Json;
using FbMessenger.Automation;

namespace FbMessenger.Api.Services;

/// <summary>
/// A send job (message or public reply) as saved in the state storage, so it outlives a restart or a redeploy.
/// Stage: "queued", "started" (the browser work began, nothing sent yet), "committing" (the send click or Enter is
/// being done: from here it may be out), "done".
/// </summary>
public sealed class SendJobRecord
{
    public Guid Id { get; set; }
    public JobKind Kind { get; set; }
    public string RequestJson { get; set; } = "{}";
    public JobState State { get; set; }
    public string Stage { get; set; } = SendJobStore.StageQueued;
    public string? Error { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CommittedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
}

/// <summary>
/// Saves send jobs (Messages/send and Comments/reply) for 24 hours in the state storage (document "send-jobs" in
/// fbm.documents with PostgreSQL), and every change of their state and stage. Small: only send jobs, and only one day.
/// </summary>
public sealed class SendJobStore
{
    public const string StageQueued = "queued";
    public const string StageStarted = "started";
    public const string StageCommitting = "committing";
    public const string StageDone = "done";

    private const string DocumentName = "send-jobs";
    private static readonly TimeSpan Keep = TimeSpan.FromHours(24);

    private readonly IDocumentStore _store;
    private readonly object _lock = new();
    private List<SendJobRecord>? _records;

    public SendJobStore(StateStorage storage)
    {
        _store = storage.Documents;
    }

    /// <summary>Adds or replaces the record. Throws when it cannot be saved.</summary>
    public void Save(SendJobRecord record)
    {
        lock (_lock)
        {
            var all = Load();
            all.RemoveAll(r => r.Id == record.Id);
            all.Add(record);
            var cutoff = DateTime.UtcNow - Keep;
            all.RemoveAll(r => r.CreatedAtUtc < cutoff && r.State is JobState.Succeeded or JobState.Failed);
            _store.Save(DocumentName, JsonSerializer.Serialize(all));
        }
    }

    /// <summary>The saved records of the last 24 hours (read again from the storage).</summary>
    public IReadOnlyList<SendJobRecord> LoadAll()
    {
        lock (_lock)
        {
            _records = null;
            var cutoff = DateTime.UtcNow - Keep;
            return Load().Where(r => r.CreatedAtUtc >= cutoff || r.State is JobState.Queued or JobState.Running).ToList();
        }
    }

    private List<SendJobRecord> Load()
    {
        if (_records is not null)
        {
            return _records;
        }

        var json = _store.Load(DocumentName);
        try
        {
            _records = json is null ? new() : JsonSerializer.Deserialize<List<SendJobRecord>>(json) ?? new();
        }
        catch (JsonException)
        {
            // A broken list must not stop the service; the jobs in it are lost (they were at most a day old).
            _records = new();
        }

        return _records;
    }
}
