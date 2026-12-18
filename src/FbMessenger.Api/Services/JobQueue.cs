using System.Collections.Concurrent;

namespace FbMessenger.Api.Services;

public enum JobKind { Message, CommentReply, CommentScan, PostScan }

public enum JobState { Queued, Running, Succeeded, Failed }

public class AutomationJob
{
    public Guid Id { get; } = Guid.NewGuid();
    public required JobKind Kind { get; init; }

    /// <summary>The request the job was created from (SendMessageRequest, ReplyToCommentRequest, ...).</summary>
    public required object Request { get; init; }

    /// <summary>The browser work. Runs on the worker; its return value becomes <see cref="Result"/>.</summary>
    public required Func<Task<object?>> Work { get; init; }

    /// <summary>What the job reports while it runs (e.g. a comment scan's CommentScanProgress), or null.</summary>
    public object? Progress { get; init; }

    public DateTime CreatedAtUtc { get; } = DateTime.UtcNow;
    public volatile JobState State = JobState.Queued;
    public volatile string? Error;
    public volatile object? Result;
    public DateTime? CompletedAtUtc { get; set; }
}

/// <summary>
/// Every browser action (message, comment reply, comment scan, posts scan) runs in the background, one at a time, through this
/// one queue: they share one Facebook session and one browser profile, and sends share the pacing and daily cap.
/// Messages and replies go before queued scans, so a send waits at most for the job already running.
/// An HTTP request never waits minutes for pacing (hosting proxies such as Railway's cut long requests).
/// Jobs are kept in memory for 24 hours.
/// </summary>
public class JobQueue
{
    private static readonly TimeSpan KeepFinishedJobs = TimeSpan.FromHours(24);

    private readonly ConcurrentQueue<AutomationJob> _sends = new();
    private readonly ConcurrentQueue<AutomationJob> _scans = new();
    private readonly SemaphoreSlim _waiting = new(0);
    private readonly ConcurrentDictionary<Guid, AutomationJob> _jobs = new();
    private readonly object _enqueueLock = new();

    public AutomationJob Enqueue(JobKind kind, object request, Func<Task<object?>> work, object? progress = null) =>
        EnqueueUnlessSame(kind, request, work, sameAs: null, progress).Job;

    /// <summary>
    /// Queues the job, unless a job of the same kind for which sameAs is true is queued, running or done (still in
    /// memory): then that job is returned and nothing is queued. A failed job does not count.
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
            _jobs[job.Id] = job;
            (IsSend(kind) ? _sends : _scans).Enqueue(job);
            _waiting.Release();
            return (job, false);
        }
    }

    /// <summary>The next job: a queued message or reply first, else the oldest queued scan.</summary>
    public async Task<AutomationJob> DequeueAsync(CancellationToken token)
    {
        await _waiting.WaitAsync(token);
        // Each Release above matches one queued job, so one of the queues holds one.
        if (_sends.TryDequeue(out var job) || _scans.TryDequeue(out job))
        {
            return job;
        }

        throw new InvalidOperationException("The job queue lost a job");
    }

    /// <summary>Finds a job of one of the given kinds; a job of another kind is "not found".</summary>
    public AutomationJob? Find(Guid id, params JobKind[] kinds) =>
        _jobs.TryGetValue(id, out var job) && kinds.Contains(job.Kind) ? job : null;

    private static bool IsSend(JobKind kind) => kind is JobKind.Message or JobKind.CommentReply;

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
    private readonly ILogger<JobWorker> _logger;

    public JobWorker(JobQueue queue, ILogger<JobWorker> logger)
    {
        _queue = queue;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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

            job.State = JobState.Running;
            var started = DateTime.UtcNow;
            _logger.LogInformation("Job {JobId} ({Kind}): started after {Wait:0}s in the queue", job.Id, job.Kind,
                (started - job.CreatedAtUtc).TotalSeconds);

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
                job.CompletedAtUtc = DateTime.UtcNow;
                _logger.LogInformation("Job {JobId} ({Kind}): {State} in {Seconds:0.0}s", job.Id, job.Kind, job.State,
                    (job.CompletedAtUtc.Value - started).TotalSeconds);
            }
        }
    }
}
