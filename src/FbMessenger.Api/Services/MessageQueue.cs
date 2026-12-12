using System.Collections.Concurrent;
using System.Threading.Channels;
using FbMessenger.Api.Models;
using FbMessenger.Automation;

namespace FbMessenger.Api.Services;

public enum MessageJobStatus { Queued, Sending, Sent, Failed }

public class MessageJob
{
    public Guid Id { get; } = Guid.NewGuid();
    public required SendMessageRequest Request { get; init; }
    public DateTime CreatedAtUtc { get; } = DateTime.UtcNow;
    public volatile MessageJobStatus Status = MessageJobStatus.Queued;
    public volatile string? Error;
    public DateTime? CompletedAtUtc { get; set; }
}

/// <summary>
/// Sends run in the background, one at a time, so an HTTP request never waits minutes for pacing
/// (hosting proxies such as Railway's cut long requests). Jobs are kept in memory for 24 hours.
/// </summary>
public class MessageQueue
{
    private static readonly TimeSpan KeepFinishedJobs = TimeSpan.FromHours(24);

    private readonly Channel<MessageJob> _channel = Channel.CreateUnbounded<MessageJob>();
    private readonly ConcurrentDictionary<Guid, MessageJob> _jobs = new();

    public ChannelReader<MessageJob> Reader => _channel.Reader;

    public MessageJob Enqueue(SendMessageRequest request)
    {
        PruneOldJobs();
        var job = new MessageJob { Request = request };
        _jobs[job.Id] = job;
        _channel.Writer.TryWrite(job); // unbounded channel: always succeeds
        return job;
    }

    public MessageJob? Find(Guid id) => _jobs.TryGetValue(id, out var job) ? job : null;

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

public class MessageWorker : BackgroundService
{
    private readonly MessageQueue _queue;
    private readonly FacebookAutomation _automation;
    private readonly ILogger<MessageWorker> _logger;

    public MessageWorker(MessageQueue queue, FacebookAutomation automation, ILogger<MessageWorker> logger)
    {
        _queue = queue;
        _automation = automation;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            job.Status = MessageJobStatus.Sending;
            _logger.LogInformation("Job {JobId}: sending to {RecipientId}", job.Id, job.Request.RecipientId);

            try
            {
                await _automation.SendMessageAsync(
                    job.Request.PageId, job.Request.RecipientId, job.Request.Message, job.Request.TimeoutSeconds);
                job.Status = MessageJobStatus.Sent;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Job {JobId} failed", job.Id);
                job.Error = ex.Message;
                job.Status = MessageJobStatus.Failed;
            }
            finally
            {
                job.CompletedAtUtc = DateTime.UtcNow;
            }
        }
    }
}
