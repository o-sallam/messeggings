namespace FbMessenger.Automation;

/// <summary>
/// The container's memory (the browser's processes included), read from the cgroup files, to see how close a job
/// comes to the host's limit: a container that hits it is killed and restarted, which loses the running job.
/// </summary>
public static class MemoryInfo
{
    /// <summary>Memory in use by the whole container and its limit, in MB (null where unknown, e.g. no cgroup).</summary>
    public static (long? UsedMb, long? LimitMb) Container()
    {
        var used = ReadMb("/sys/fs/cgroup/memory.current") ?? ReadMb("/sys/fs/cgroup/memory/memory.usage_in_bytes");
        var limit = ReadMb("/sys/fs/cgroup/memory.max") ?? ReadMb("/sys/fs/cgroup/memory/memory.limit_in_bytes");
        // "max" or a huge number means no limit.
        return (used, limit is > 0 and < 1_000_000 ? limit : null);
    }

    /// <summary>"512 MB of 1024 MB" (or what is known), for logs and notes.</summary>
    public static string Describe()
    {
        var (used, limit) = Container();
        return used is null ? "memory unknown" : limit is null ? $"{used} MB in use" : $"{used} MB of {limit} MB";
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
