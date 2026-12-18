namespace FbMessenger.Automation;

/// <summary>
/// The container's memory (the browser's processes included), read from the cgroup files, to see how close a job
/// comes to the host's limit: a container that hits it is slowed down hard and then killed and restarted, which
/// loses the running job.
/// </summary>
public static class MemoryInfo
{
    /// <summary>
    /// Memory in use by the whole container (page cache included), the part that is really used (anonymous memory,
    /// which cannot be given back), and the limit (the lower of memory.max and memory.high), in MB; null where unknown.
    /// </summary>
    public static (long? UsedMb, long? LimitMb) Container()
    {
        var used = ReadMb("/sys/fs/cgroup/memory.current") ?? ReadMb("/sys/fs/cgroup/memory/memory.usage_in_bytes");
        return (used, Limit());
    }

    /// <summary>Anonymous memory of the container in MB (what really fills the limit), or null.</summary>
    public static long? AnonMb()
    {
        try
        {
            foreach (var line in File.ReadLines("/sys/fs/cgroup/memory.stat"))
            {
                if (line.StartsWith("anon ", StringComparison.Ordinal) && long.TryParse(line[5..], out var bytes))
                {
                    return bytes / 1048576;
                }

                // cgroup v1
                if (line.StartsWith("total_rss ", StringComparison.Ordinal) && long.TryParse(line[10..], out var rss))
                {
                    return rss / 1048576;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    /// <summary>The share of the limit that anonymous memory fills (0-1), or null when either is unknown.</summary>
    public static double? Pressure() => AnonMb() is { } anon && Limit() is { } limit ? (double)anon / limit : null;

    /// <summary>"anon 512 MB, 700 MB in use of 953 MB" (or what is known), for logs and notes.</summary>
    public static string Describe()
    {
        var (used, limit) = Container();
        var anon = AnonMb();
        if (used is null)
        {
            return "memory unknown";
        }

        return (anon is null ? "" : $"anon {anon} MB, ") + (limit is null ? $"{used} MB in use" : $"{used} MB of {limit} MB");
    }

    private static long? Limit()
    {
        long? Valid(long? mb) => mb is > 0 and < 1_000_000 ? mb : null; // "max" or a huge number: no limit
        var max = Valid(ReadMb("/sys/fs/cgroup/memory.max") ?? ReadMb("/sys/fs/cgroup/memory/memory.limit_in_bytes"));
        var high = Valid(ReadMb("/sys/fs/cgroup/memory.high"));
        return max is null ? high : high is null ? max : Math.Min(max.Value, high.Value);
    }

    private static long? ReadMb(string path)
    {
        try
        {
            return File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), out var bytes) ? bytes / 1048576 : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
