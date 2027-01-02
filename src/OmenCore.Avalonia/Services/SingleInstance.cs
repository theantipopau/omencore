namespace OmenCore.Avalonia.Services;

/// <summary>
/// Lets one GUI run per user. A Linux user ended up with three copies, each polling the hardware and able to write
/// the fans. The lock file is held open exclusively, so the system releases it when the process ends, even after a
/// crash. A second start leaves a request file that makes the first copy bring its window forward.
/// </summary>
internal static class SingleInstance
{
    private const string LockFileName = "gui.lock";
    private const string ShowFileName = "gui.show";

    private static FileStream? _lock;
    private static FileSystemWatcher? _watcher;

    /// <summary>False when another copy holds the lock; that copy has then been asked to show its window.</summary>
    public static bool TryAcquire(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // No place for a lock file: starting matters more than the guard.
        }

        try
        {
            _lock = new FileStream(Path.Combine(directory, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch (IOException)
        {
            try
            {
                File.WriteAllText(Path.Combine(directory, ShowFileName), string.Empty);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The running copy stays where it is.
            }
            return false;
        }
    }

    public static void OnShowRequested(string directory, Action show)
    {
        try
        {
            _watcher = new FileSystemWatcher(directory, ShowFileName);
            _watcher.Created += (_, _) => show();
            _watcher.Changed += (_, _) => show();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            // No watcher (inotify limit): a second start still exits, it just cannot raise this window.
        }
    }

    internal static void Release()
    {
        _watcher?.Dispose();
        _watcher = null;
        _lock?.Dispose();
        _lock = null;
    }
}
