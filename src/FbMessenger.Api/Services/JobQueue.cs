using System.Collections.Concurrent;
using System.Threading.Channels;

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

    public DateTime CreatedAtUtc { get; } = DateTime.UtcNow;
    public volatile JobState State = JobState.Queued;
    public volatile string? Error;
    public volatile object? Result;
    public DateTime? CompletedAtUtc { get; set; }
}

/// <summary>
/// Every browser action (message, comment reply, comment scan, posts scan) runs in the background, one at a time, through this
/// one queue: they share one Facebook session and one browser profile, and sends share the pacing and daily cap.
/// An HTTP request never waits minutes for pacing (hosting proxies such as Railway's cut long requests).
/// Jobs are kept in memory for 24 hours.
/// </summary>
public class JobQueue
{
    private static readonly TimeSpan KeepFinishedJobs = TimeSpan.FromHours(24);

    private readonly Channel<AutomationJob> _channel = Channel.CreateUnbounded<AutomationJob>();
    private readonly ConcurrentDictionary<Guid, AutomationJob> _jobs = new();

    public ChannelReader<AutomationJob> Reader => _channel.Reader;

    public AutomationJob Enqueue(JobKind kind, object request, Func<Task<object?>> work)
    {
        PruneOldJobs();
        var job = new AutomationJob { Kind = kind, Request = request, Work = work };
        _jobs[job.Id] = job;
        _channel.Writer.TryWrite(job); // unbounded channel: always succeeds
        return job;
    }

    /// <summary>Finds a job of one of the given kinds; a job of another kind is "not found".</summary>
    public AutomationJob? Find(Guid id, params JobKind[] kinds) =>
        _jobs.TryGetValue(id, out var job) && kinds.Contains(job.Kind) ? job : null;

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
        await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            job.State = JobState.Running;
            _logger.LogInformation("Job {JobId} ({Kind}): started", job.Id, job.Kind);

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
            }
        }
    }
}
