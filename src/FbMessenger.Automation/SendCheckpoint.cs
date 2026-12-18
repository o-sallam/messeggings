namespace FbMessenger.Automation;

/// <summary>
/// The point of no return of a send (a message, a private reply, a public reply): called right before the click or
/// the key press that sends. The job runner records it (in the database), so after a restart a send that never got
/// this far is queued again, and one that did is never sent again. If it cannot be recorded, it throws and nothing is
/// sent.
/// </summary>
public static class SendCheckpoint
{
    private static readonly AsyncLocal<Func<Task>?> OnCommit = new();

    /// <summary>Set by the job runner for the job it is about to run (flows into the job's awaited calls).</summary>
    public static void Set(Func<Task>? onCommit) => OnCommit.Value = onCommit;

    public static async Task CommitAsync()
    {
        if (OnCommit.Value is { } commit)
        {
            await commit();
        }
    }
}

/// <summary>
/// Lets a long scan see that a message or reply is waiting behind it in the job queue (one browser at a time), so it
/// can stop loading and let the send go first.
/// </summary>
public static class SendQueueSignal
{
    /// <summary>When the oldest waiting send was queued, or null when none waits. Set by the job queue.</summary>
    public static Func<DateTime?>? OldestWaitingSendUtc { get; set; }

    /// <summary>How long the oldest waiting send has waited, or null when none waits.</summary>
    public static TimeSpan? Waited() => OldestWaitingSendUtc?.Invoke() is { } since ? DateTime.UtcNow - since : null;
}
