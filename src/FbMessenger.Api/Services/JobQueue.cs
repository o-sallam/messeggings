using System.Collections.Concurrent;
using System.Text.Json;
using FbMessenger.Api.Models;
using FbMessenger.Automation;

namespace FbMessenger.Api.Services;

public enum JobKind { Message, CommentReply, CommentScan, PostScan }

public enum JobState { Queued, Running, Succeeded, Failed }

public class AutomationJob
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required JobKind Kind { get; init; }

    /// <summary>The request the job was created from (SendMessageRequest, ReplyToCommentRequest, ...).</summary>
    public required object Request { get; init; }

    /// <summary>The browser work. Runs on the worker; its return value becomes <see cref="Result"/>.</summary>
    public required Func<Task<object?>> Work { get; init; }

    /// <summary>What the job reports while it runs (e.g. a comment scan's CommentScanProgress), or null.</summary>
    public object? Progress { get; init; }

    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    /// <summary>When it was put in the queue (again, after a restart).</summary>
    public DateTime QueuedAtUtc { get; set; } = DateTime.UtcNow;

    public volatile JobState State = JobState.Queued;
    public volatile string? Error;
    public volatile object? Result;

    /// <summary>Send jobs: queued, started, committing (the send click is being done), done. See SendJobStore.</summary>
    public volatile string Stage = SendJobStore.StageQueued;

    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CommittedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
}

/// <summary>The job could not be recorded in the storage, so it was not queued (nothing will be sent).</summary>
public class JobNotRecordedException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Every browser action (message, comment reply, comment scan, posts scan) runs in the background, one at a time, through this
/// one queue: they share one Facebook session and one browser profile, and sends share the pacing and daily cap.
/// Messages and replies go before queued scans, so a send waits at most for the job already running.
/// Send jobs (messages and public replies) are saved in the state storage at every step (SendJobStore): after a
/// restart or a redeploy GET jobs/{id} still answers, a send that never reached its send click is queued again under
/// the same jobId, and one that did is never sent again. Scans are kept in memory only.
/// Jobs are kept for 24 hours.
/// </summary>
public class JobQueue
{
    private static readonly TimeSpan KeepFinishedJobs = TimeSpan.FromHours(24);
    private static readonly JsonSerializerOptions Json = new();

    private readonly ConcurrentQueue<AutomationJob> _sends = new();
    private readonly ConcurrentQueue<AutomationJob> _scans = new();
    private readonly SemaphoreSlim _waiting = new(0);
    private readonly ConcurrentDictionary<Guid, AutomationJob> _jobs = new();
    private readonly object _enqueueLock = new();
    private readonly SendJobStore? _store;
    private readonly SendJobFactory? _factory;
    private readonly PostStore? _posts;
    private readonly ILogger<JobQueue>? _logger;
    private volatile AutomationJob? _running;

    public JobQueue(SendJobStore? store = null, SendJobFactory? factory = null, PostStore? posts = null, ILogger<JobQueue>? logger = null)
    {
        _store = store;
        _factory = factory;
        _posts = posts;
        _logger = logger;
        SendQueueSignal.OldestWaitingSendUtc = () =>
            _sends.Where(j => j.State == JobState.Queued).Select(j => (DateTime?)j.QueuedAtUtc).Min();
    }

    public AutomationJob Enqueue(JobKind kind, object request, Func<Task<object?>> work, object? progress = null) =>
        EnqueueUnlessSame(kind, request, work, sameAs: null, progress).Job;

    /// <summary>
    /// Queues the job, unless a job of the same kind for which sameAs is true is queued, running or done (still kept):
    /// then that job is returned and nothing is queued. A failed job does not count. A send job is saved first:
    /// <see cref="JobNotRecordedException"/> when it cannot be (then nothing is queued).
    /// </summary>
    public (AutomationJob Job, bool Existing) EnqueueUnlessSame(
        JobKind kind, object request, Func<Task<object?>> work, Func<AutomationJob, bool>? sameAs, object? progress = null)
    {
        lock (_enqueueLock)
        {
            PruneOldJobs();
            if (sameAs is not null)
            {
                var existing = _jobs.Values
                    .Where(j => j.Kind == kind && j.State != JobState.Failed && sameAs(j))
                    .OrderBy(j => j.CreatedAtUtc)
                    .FirstOrDefault();
                if (existing is not null)
                {
                    return (existing, true);
                }
            }

            var job = new AutomationJob { Kind = kind, Request = request, Work = work, Progress = progress };
            if (IsSend(kind))
            {
                try
                {
                    Persist(job);
                }
                catch (Exception ex)
                {
                    throw new JobNotRecordedException($"The job could not be recorded, so it was not queued (nothing will be sent): {ex.Message}", ex);
                }
            }

            Add(job);
            return (job, false);
        }
    }

    /// <summary>The next job: a queued message or reply first, else the oldest queued scan.</summary>
    public async Task<AutomationJob> DequeueAsync(CancellationToken token)
    {
        await _waiting.WaitAsync(token);
        // Each Release matches one queued job, so one of the queues holds one.
        if (_sends.TryDequeue(out var job) || _scans.TryDequeue(out job))
        {
            return job;
        }

        throw new InvalidOperationException("The job queue lost a job");
    }

    /// <summary>Finds a job of one of the given kinds; a job of another kind is "not found".</summary>
    public AutomationJob? Find(Guid id, params JobKind[] kinds) =>
        _jobs.TryGetValue(id, out var job) && kinds.Contains(job.Kind) ? job : null;

    public static bool IsSend(JobKind kind) => kind is JobKind.Message or JobKind.CommentReply;

    /// <summary>What the queue holds now, for GET /api/info (to see whether a send would be cut by a redeploy).</summary>
    public object Snapshot()
    {
        var running = _running;
        return new
        {
            running = running is null ? null : new { jobId = running.Id, kind = running.Kind.ToString(), stage = IsSend(running.Kind) ? running.Stage : null, startedAtUtc = running.StartedAtUtc },
            queuedSends = _sends.Count(j => j.State == JobState.Queued),
            queuedScans = _scans.Count(j => j.State == JobState.Queued)
        };
    }

    // ---- The worker's steps (send jobs are saved at each) ----

    public void MarkStarted(AutomationJob job)
    {
        job.State = JobState.Running;
        job.Stage = SendJobStore.StageStarted;
        job.StartedAtUtc = DateTime.UtcNow;
        _running = job;
        TryPersist(job, "started");
    }

    /// <summary>
    /// The send's point of no return (right before its click or Enter). Must be saved: if it cannot be, this throws and
    /// the job fails with nothing sent, since after a restart nobody could tell whether it went out.
    /// </summary>
    public Task MarkCommittingAsync(AutomationJob job)
    {
        job.Stage = SendJobStore.StageCommitting;
        job.CommittedAtUtc = DateTime.UtcNow;
        try
        {
            Persist(job);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"The send's progress could not be recorded, so it was stopped before the send click. Nothing was sent: {ex.Message}", ex);
        }

        return Task.CompletedTask;
    }

    public void MarkFinished(AutomationJob job)
    {
        job.Stage = SendJobStore.StageDone;
        job.CompletedAtUtc = DateTime.UtcNow;
        _running = null;
        TryPersist(job, "finished");
    }

    /// <summary>
    /// After a restart: brings back the saved send jobs. Finished ones answer GET jobs/{id} again. One that never
    /// reached its send click is queued again (same jobId). One that did is never sent again: a private reply this
    /// service recorded as sent stays Sent; any other becomes Failed with send_unconfirmed.
    /// </summary>
    public void Recover()
    {
        if (_store is null || _factory is null)
        {
            return;
        }

        IReadOnlyList<SendJobRecord> records;
        try
        {
            records = _store.LoadAll();
        }
        catch (Exception ex)
        {
            _logger?.LogError("Could not read the saved send jobs: {Error}", ex.Message);
            return;
        }

        lock (_enqueueLock)
        {
            foreach (var record in records.OrderBy(r => r.CreatedAtUtc))
            {
                if (_jobs.ContainsKey(record.Id))
                {
                    continue;
                }

                AutomationJob job;
                try
                {
                    job = Rebuild(record);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
                {
                    _logger?.LogError("Saved send job {JobId} could not be read back: {Error}", record.Id, ex.Message);
                    continue;
                }

                if (record.State is JobState.Succeeded or JobState.Failed)
                {
                    _jobs[job.Id] = job;
                    continue;
                }

                if (record.Stage is SendJobStore.StageCommitting)
                {
                    // It may have gone out: never sent again.
                    if (job.Request is SendMessageRequest { CommentId: { Length: > 0 } commentId, PageId: var pageId } &&
                        _posts?.PrivateReplySentUtc(pageId, commentId) is not null)
                    {
                        job.State = JobState.Succeeded;
                    }
                    else
                    {
                        job.State = JobState.Failed;
                        job.Error = "send_unconfirmed: the service restarted while this was being sent (at its send click). " +
                                    "It may have been sent; it is not retried. " +
                                    (job.Kind == JobKind.CommentReply ? "Check the comment's replies." : "Check the page's inbox.");
                    }

                    job.CompletedAtUtc = DateTime.UtcNow;
                    job.Stage = SendJobStore.StageDone;
                    _jobs[job.Id] = job;
                    TryPersist(job, "recovered");
                    _logger?.LogWarning("Send job {JobId} was at its send click when the service stopped: {State}", job.Id, job.State);
                    continue;
                }

                // Never reached the send click: queued again, under the same jobId.
                job.State = JobState.Queued;
                job.Stage = SendJobStore.StageQueued;
                job.QueuedAtUtc = DateTime.UtcNow;
                TryPersist(job, "requeued");
                Add(job);
                _logger?.LogInformation("Send job {JobId} ({Kind}) queued again after a restart", job.Id, job.Kind);
            }
        }
    }

    private AutomationJob Rebuild(SendJobRecord record)
    {
        object request;
        Func<Task<object?>> work;
        switch (record.Kind)
        {
            case JobKind.Message:
                var message = JsonSerializer.Deserialize<SendMessageRequest>(record.RequestJson, Json) ?? throw new InvalidOperationException("empty request");
                request = message;
                work = _factory!.Message(message);
                break;
            case JobKind.CommentReply:
                var reply = JsonSerializer.Deserialize<ReplyToCommentRequest>(record.RequestJson, Json) ?? throw new InvalidOperationException("empty request");
                request = reply;
                work = _factory!.Reply(reply);
                break;
            default:
                throw new InvalidOperationException($"not a send job: {record.Kind}");
        }

        return new AutomationJob
        {
            Id = record.Id,
            Kind = record.Kind,
            Request = request,
            Work = work,
            CreatedAtUtc = record.CreatedAtUtc,
            State = record.State,
            Stage = record.Stage,
            Error = record.Error,
            Result = record.Kind == JobKind.CommentReply && record.ResultJson is { } result
                ? JsonSerializer.Deserialize<CommentReplyResult>(result, Json)
                : null,
            StartedAtUtc = record.StartedAtUtc,
            CommittedAtUtc = record.CommittedAtUtc,
            CompletedAtUtc = record.CompletedAtUtc
        };
    }

    private void Add(AutomationJob job)
    {
        _jobs[job.Id] = job;
        (IsSend(job.Kind) ? _sends : _scans).Enqueue(job);
        _waiting.Release();
    }

    private void Persist(AutomationJob job)
    {
        if (_store is null || !IsSend(job.Kind))
        {
            return;
        }

        _store.Save(new SendJobRecord
        {
            Id = job.Id,
            Kind = job.Kind,
            RequestJson = JsonSerializer.Serialize(job.Request, job.Request.GetType(), Json),
            State = job.State,
            Stage = job.Stage,
            Error = job.Error,
            ResultJson = job.Result is null ? null : JsonSerializer.Serialize(job.Result, job.Result.GetType(), Json),
            CreatedAtUtc = job.CreatedAtUtc,
            StartedAtUtc = job.StartedAtUtc,
            CommittedAtUtc = job.CommittedAtUtc,
            CompletedAtUtc = job.CompletedAtUtc
        });
    }

    /// <summary>Saves a step that may fail without harm (the next step or the restart rules cover it).</summary>
    private void TryPersist(AutomationJob job, string step)
    {
        try
        {
            Persist(job);
        }
        catch (Exception ex)
        {
            _logger?.LogError("Could not record send job {JobId} ({Step}): {Error}", job.Id, step, ex.Message);
        }
    }

    private void PruneOldJobs()
    {
        var cutoff = DateTime.UtcNow - KeepFinishedJobs;
        foreach (var (id, job) in _jobs)
        {
            if (job.CompletedAtUtc is { } done && done < cutoff)
            {
                _jobs.TryRemove(id, out _);
            }
        }
    }
}

public class JobWorker : BackgroundService
{
    private readonly JobQueue _queue;
    private readonly StateStorage _storage;
    private readonly ILogger<JobWorker> _logger;

    public JobWorker(JobQueue queue, StateStorage storage, ILogger<JobWorker> logger)
    {
        _queue = queue;
        _storage = storage;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Jobs need the storage (the login, the lists, the saved send jobs): wait for it, then bring back the sends
        // a restart interrupted.
        while (_storage.UsesDatabase && !_storage.Status.Ready && !stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ContinueWith(_ => { });
        }

        // During a redeploy the old instance runs on until the new one is healthy: one worker at a time, so a send
        // the old one is still doing is never started again here.
        var owner = new WorkerHeartbeat(_storage.Documents, _logger);
        if (!await owner.TakeOverAsync(stoppingToken))
        {
            return;
        }

        using var beat = owner.Start();
        try
        {
            await RunJobsAsync(stoppingToken);
        }
        finally
        {
            beat.Dispose();
            owner.Release(); // the next instance may start at once
        }
    }

    private async Task RunJobsAsync(CancellationToken stoppingToken)
    {
        _queue.Recover();

        while (!stoppingToken.IsCancellationRequested)
        {
            AutomationJob job;
            try
            {
                job = await _queue.DequeueAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (stoppingToken.IsCancellationRequested)
            {
                // Shutting down (a redeploy): not started. A send stays saved as queued and runs after the restart.
                _logger.LogInformation("Job {JobId} ({Kind}) not started: the service is stopping", job.Id, job.Kind);
                break;
            }

            _queue.MarkStarted(job);
            var started = DateTime.UtcNow;
            _logger.LogInformation("Job {JobId} ({Kind}): started after {Wait:0}s in the queue", job.Id, job.Kind,
                (started - job.QueuedAtUtc).TotalSeconds);

            SendCheckpoint.Set(JobQueue.IsSend(job.Kind) ? () => _queue.MarkCommittingAsync(job) : null);
            try
            {
                job.Result = await job.Work();
                job.State = JobState.Succeeded;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Job {JobId} ({Kind}) failed", job.Id, job.Kind);
                job.Error = ex.Message;
                job.State = JobState.Failed;
            }
            finally
            {
                SendCheckpoint.Set(null);
                _queue.MarkFinished(job);
                _logger.LogInformation("Job {JobId} ({Kind}): {State} in {Seconds:0.0}s", job.Id, job.Kind, job.State,
                    (job.CompletedAtUtc!.Value - started).TotalSeconds);
            }
        }
    }
}

/// <summary>
/// Which instance runs the jobs, saved in the state storage (document "job-worker") with a beat every 10 s. A new
/// instance (a redeploy) waits until the previous one has stopped beating before it runs or recovers any job.
/// </summary>
public sealed class WorkerHeartbeat
{
    private const string DocumentName = "job-worker";
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(35);

    private readonly IDocumentStore _store;
    private readonly ILogger _logger;
    private readonly string _instance = Guid.NewGuid().ToString("N");

    public WorkerHeartbeat(IDocumentStore store, ILogger logger)
    {
        _store = store;
        _logger = logger;
    }

    private sealed record Beat(string Instance, DateTime BeatUtc);

    /// <summary>Waits while another instance beats, then becomes the worker. False when stopping first.</summary>
    public async Task<bool> TakeOverAsync(CancellationToken token)
    {
        var loggedWait = false;
        while (!token.IsCancellationRequested)
        {
            Beat? other = null;
            try
            {
                var json = _store.Load(DocumentName);
                other = json is null ? null : JsonSerializer.Deserialize<Beat>(json);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not read the job worker's heartbeat: {Error}", ex.Message);
            }

            if (other is null || other.Instance == _instance || DateTime.UtcNow - other.BeatUtc > Stale)
            {
                if (TryBeat())
                {
                    _logger.LogInformation("This instance runs the jobs{After}", loggedWait ? " (the previous one stopped)" : "");
                    return true;
                }
            }
            else if (!loggedWait)
            {
                _logger.LogInformation("Waiting for the previous instance to stop before running jobs (it beat {Seconds:0}s ago)",
                    (DateTime.UtcNow - other.BeatUtc).TotalSeconds);
                loggedWait = true;
            }

            await Task.Delay(TimeSpan.FromSeconds(5), token).ContinueWith(_ => { });
        }

        return false;
    }

    /// <summary>Marks this instance as stopped (when the beat is still its own), so the next one need not wait.</summary>
    public void Release()
    {
        try
        {
            var json = _store.Load(DocumentName);
            if (json is not null && JsonSerializer.Deserialize<Beat>(json)?.Instance == _instance)
            {
                _store.Save(DocumentName, JsonSerializer.Serialize(new Beat(_instance, DateTime.MinValue)));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not release the job worker's heartbeat: {Error}", ex.Message);
        }
    }

    /// <summary>Beats every 10 s until disposed.</summary>
    public IDisposable Start() => new Timer(_ => TryBeat(), null, Every, Every);

    private bool TryBeat()
    {
        try
        {
            _store.Save(DocumentName, JsonSerializer.Serialize(new Beat(_instance, DateTime.UtcNow)));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not save the job worker's heartbeat: {Error}", ex.Message);
            return false;
        }
    }
}
