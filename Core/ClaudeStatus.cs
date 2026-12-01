using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;

namespace MacShell.Core;

internal enum ClaudeState
{
    Idle,       // nothing running
    Working,
    Finished,   // finished and not looked at yet: stays until the Claude page opens
    Seen,       // looked at: shown for a few seconds, then Idle
}

// What Claude Code is doing, from the status files its hooks write (tools/claude-status-hook.ps1): one JSON file per
// session in %LOCALAPPDATA%\MacShell\claude. Event-driven like the config file: a FileSystemWatcher, a short debounce
// on the UI thread, then one read. With several sessions: the newest one working, else the newest finished one.
internal sealed class ClaudeStatus : IDisposable
{
    public static readonly string[] StepNames = ["Read", "Edit", "Test", "Done"];

    // Interrupting Claude Code sends no event, so a job that went this long without any activity counts as gone.
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SeenShownFor = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan KeepFilesFor = TimeSpan.FromDays(2);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    // One status file, as the hook writes it. Times are Unix milliseconds. A record: two equal jobs compare equal,
    // so an unchanged read raises no Changed (and redraws nothing).
    internal sealed record Job
    {
        public string State { get; init; } = "";
        public string Project { get; init; } = "";
        public string Task { get; init; } = "";
        public int Step { get; init; }
        public string File { get; init; } = "";
        public string OldLine { get; init; } = "";
        public string NewLine { get; init; } = "";
        public string Summary { get; init; } = "";
        public long StartedAt { get; init; }
        public long EndedAt { get; init; }
        public long UpdatedAt { get; init; }
        public int Jobs { get; init; }
        public string JobsDate { get; init; } = "";
    }

    // Job is null only when nothing has run recently (Idle).
    internal sealed record Snapshot(ClaudeState State, Job? Job, int JobsToday);

    private readonly string _folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacShell", "claude");
    private readonly string _seenFile;
    private readonly FileSystemWatcher? _watcher;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _seenTimer = new();
    private long _seenUpTo;       // EndedAt of the newest job looked at
    private DateTime _seenUntil;

    public Snapshot Current { get; private set; } = new(ClaudeState.Idle, null, 0);
    public event Action? Changed;

    public ClaudeStatus()
    {
        _seenFile = System.IO.Path.Combine(_folder, "seen.txt");
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Refresh();
        };
        _seenTimer.Tick += (_, _) =>
        {
            _seenTimer.Stop();
            Refresh();
        };
        try
        {
            Directory.CreateDirectory(_folder);
            if (File.Exists(_seenFile)) long.TryParse(File.ReadAllText(_seenFile), CultureInfo.InvariantCulture, out _seenUpTo);
            var dispatcher = Dispatcher.CurrentDispatcher;
            void OnFileEvent(object sender, FileSystemEventArgs e) => dispatcher.BeginInvoke(() =>
            {
                _debounce.Stop();
                _debounce.Start();
            });
            _watcher = new FileSystemWatcher(_folder, "*.json") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
            _watcher.Created += OnFileEvent;
            _watcher.Changed += OnFileEvent;
            _watcher.Renamed += OnFileEvent;
            _watcher.Deleted += OnFileEvent;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception)
        {
            // No folder or no watcher: the island simply stays idle.
        }
        Refresh();
    }

    public void Refresh()
    {
        var jobs = ReadJobs();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        int jobsToday = jobs.Where(j => j.JobsDate == today).Sum(j => j.Jobs);
        var working = jobs.Where(j => j.State == "working" && now - j.UpdatedAt < StaleAfter.TotalMilliseconds).MaxBy(j => j.StartedAt);
        var finished = jobs.Where(j => j.State == "done").MaxBy(j => j.EndedAt);

        Snapshot next;
        if (working is not null) next = new(ClaudeState.Working, working, jobsToday);
        else if (finished is not null && finished.EndedAt > _seenUpTo) next = new(ClaudeState.Finished, finished, jobsToday);
        else if (finished is not null && DateTime.UtcNow < _seenUntil) next = new(ClaudeState.Seen, finished, jobsToday);
        else next = new(ClaudeState.Idle, finished is not null && finished.JobsDate == today ? finished : null, jobsToday);

        if (next == Current) return;
        Current = next;
        Changed?.Invoke();
    }

    // The Claude page is on screen: a finished job counts as looked at (blue turns green, then fades to idle).
    public void MarkSeen()
    {
        if (Current.State != ClaudeState.Finished || Current.Job is not Job job) return;
        _seenUpTo = job.EndedAt;
        _seenUntil = DateTime.UtcNow + SeenShownFor;
        try { File.WriteAllText(_seenFile, _seenUpTo.ToString(CultureInfo.InvariantCulture)); }
        catch (Exception) { }   // only means it may show blue once more after a restart
        _seenTimer.Stop();
        _seenTimer.Interval = SeenShownFor;
        _seenTimer.Start();
        Refresh();
    }

    // How long the job has run ("0:04", "1:02:33"), or ran.
    public static string Elapsed(Job job)
    {
        long end = job.State == "working" ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : job.EndedAt;
        var t = TimeSpan.FromMilliseconds(Math.Max(0, end - job.StartedAt));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }

    public static int ElapsedMinutes(Job job) =>
        Math.Max(1, (int)Math.Ceiling((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - job.StartedAt) / 60000.0));

    // Every readable status file; files of sessions long gone are deleted on the way. Never throws: a file being
    // replaced at this moment is simply picked up by the next change event.
    private List<Job> ReadJobs()
    {
        var jobs = new List<Job>();
        try
        {
            long oldest = DateTimeOffset.UtcNow.Subtract(KeepFilesFor).ToUnixTimeMilliseconds();
            foreach (string path in Directory.EnumerateFiles(_folder, "*.json"))
            {
                try
                {
                    if (JsonSerializer.Deserialize<Job>(File.ReadAllText(path), Json) is not Job job) continue;
                    if (job.UpdatedAt < oldest) File.Delete(path);
                    else jobs.Add(job);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
        return jobs;
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _debounce.Stop();
        _seenTimer.Stop();
    }
}
