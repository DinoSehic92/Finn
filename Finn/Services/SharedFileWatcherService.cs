using Finn.Model;
using Finn.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Finn.Services;

/// <summary>
/// Watches shared project server files for changes using <see cref="FileSystemWatcher"/>
/// with a periodic polling fallback for network shares where FSW is unreliable.
/// Fires <see cref="ServerFileChanged"/> when a server JSON file is modified by another user.
/// Uses per-directory watchers with filename filters for efficiency.
/// </summary>
public sealed class SharedFileWatcherService : IDisposable
{
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private Timer? _debounceTimer;
    private Timer? _pollTimer;
    private readonly HashSet<string> _changedFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Tracked file paths and their last-known metadata snapshots.
    /// Updated after each poll cycle so we only fire on actual changes.
    /// </summary>
    private readonly Dictionary<string, FileSnapshot?> _lastKnownSnapshots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Raised (on a thread-pool thread) after server file changes settle.
    /// The argument is the set of full file paths that changed.
    /// </summary>
    public event Action<IReadOnlySet<string>>? ServerFileChanged;

    public TimeSpan DebounceInterval { get; set; } = TimeSpan.FromMilliseconds(800);

    /// <summary>
    /// How often the polling fallback checks server files for changes.
    /// Covers cases where <see cref="FileSystemWatcher"/> misses events
    /// on network/UNC paths.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Rebuilds watchers from shared project files and group manifests.
    /// One watcher per directory, filtering for .json files.
    /// </summary>
    public void Refresh(IEnumerable<ProjectData> projects, IEnumerable<GroupData> groups)
    {
        var trackedFiles = projects
            .Select(project => project.SharedPath)
            .Concat(groups.Select(group => group.SharedPath))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => NormalizePath(path!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var activePaths = trackedFiles
            .Select(Path.GetDirectoryName)
            .Where(directory => !string.IsNullOrEmpty(directory))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<string> filesToSeed;
        lock (_lock)
        {
            var toRemove = _watchers.Keys
                .Where(directory => !activePaths.Contains(directory, StringComparer.OrdinalIgnoreCase))
                .ToList();
            foreach (var directory in toRemove)
            {
                var watcher = _watchers[directory];
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
                _watchers.Remove(directory);
            }

            foreach (var directory in activePaths)
            {
                if (_watchers.ContainsKey(directory!)) continue;

                try
                {
                    // Skip Directory.Exists here — it blocks on slow/unreachable
                    // servers. The FileSystemWatcher constructor will throw if the
                    // directory is inaccessible; we catch that below.
                    var watcher = new FileSystemWatcher(directory!, "*.json")
                    {
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                        IncludeSubdirectories = false,
                        EnableRaisingEvents = true
                    };

                    watcher.Changed += OnFileEvent;
                    watcher.Created += OnFileEvent;
                    watcher.Renamed += OnFileEvent;
                    watcher.Deleted += OnFileEvent;
                    watcher.Error += OnWatcherError;
                    _watchers[directory!] = watcher;
                }
                catch (Exception ex) { ErrorLogger.Log(ex, $"SharedFileWatcherService: FSW creation failed for {directory}"); }
            }

            var staleKeys = _lastKnownSnapshots.Keys
                .Except(trackedFiles, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var key in staleKeys)
                _lastKnownSnapshots.Remove(key);

            foreach (var file in trackedFiles)
            {
                if (!_lastKnownSnapshots.ContainsKey(file))
                    _lastKnownSnapshots[file] = null;
            }

            filesToSeed = trackedFiles
                .Where(file => _lastKnownSnapshots[file] == null)
                .ToList();

            if (trackedFiles.Count == 0)
            {
                _pollTimer?.Dispose();
                _pollTimer = null;
            }
            else if (_pollTimer == null)
            {
                _pollTimer = new Timer(_ => PollForChanges(), null, PollInterval, PollInterval);
            }
        }

        // Seed baselines off the UI thread because reading network-share metadata can block.
        if (filesToSeed.Count > 0)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                foreach (var file in filesToSeed)
                {
                    try
                    {
                        var snapshot = ReadSnapshot(file);
                        lock (_lock)
                        {
                            if (_lastKnownSnapshots.TryGetValue(file, out var current) && current == null)
                                _lastKnownSnapshots[file] = snapshot;
                        }
                    }
                    catch { /* server unavailable — the next poll will retry */ }
                }
            });
        }
    }

    public void StopAll()
    {
        lock (_lock)
        {
            foreach (var watcher in _watchers.Values)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            _watchers.Clear();
            _lastKnownSnapshots.Clear();
            _pollTimer?.Dispose();
            _pollTimer = null;
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        lock (_lock)
            _changedFiles.Add(NormalizePath(e.FullPath));
        ResetDebounce();
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        if (sender is FileSystemWatcher watcher)
        {
            var error = e.GetException();
            if (error != null)
                ErrorLogger.Log(error, $"SharedFileWatcherService: watcher error in '{watcher.Path}'");

            try
            {
                lock (_lock)
                {
                    // Flag the directory so all its files get re-checked
                    foreach (var file in Directory.EnumerateFiles(watcher.Path, "*.json"))
                        _changedFiles.Add(file);
                }
                ResetDebounce();
            }
            catch (Exception ex)
            {
                ErrorLogger.Log(ex, $"SharedFileWatcherService: failed to enumerate changed files in '{watcher.Path}'");
            }
        }
    }

    /// <summary>
    /// Periodic fallback: compares current file metadata against the last-known
    /// baselines. Catches changes that <see cref="FileSystemWatcher"/> missed
    /// (common on network/UNC paths).
    /// </summary>
    private void PollForChanges()
    {
        KeyValuePair<string, FileSnapshot?>[] trackedFiles;
        lock (_lock)
            trackedFiles = _lastKnownSnapshots.ToArray();

        List<string>? changed = null;
        foreach (var (path, baseline) in trackedFiles)
        {
            try
            {
                var current = ReadSnapshot(path);
                lock (_lock)
                {
                    if (!_lastKnownSnapshots.TryGetValue(path, out var latestBaseline))
                        continue;

                    if (latestBaseline == null)
                    {
                        _lastKnownSnapshots[path] = current;
                    }
                    else if (latestBaseline.Value != current)
                    {
                        _lastKnownSnapshots[path] = current;
                        changed ??= [];
                        changed.Add(path);
                    }
                }
            }
            catch { /* server temporarily unavailable — retry on the next poll */ }
        }

        if (changed is { Count: > 0 })
        {
            lock (_lock)
            {
                foreach (var path in changed)
                    _changedFiles.Add(path);
            }
            ResetDebounce();
        }
    }

    private static FileSnapshot ReadSnapshot(string path)
    {
        if (!File.Exists(path))
            return new FileSnapshot(false, default, 0);

        var info = new FileInfo(path);
        return new FileSnapshot(true, info.LastWriteTimeUtc, info.Length);
    }

    private static string NormalizePath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private readonly record struct FileSnapshot(bool Exists, DateTime LastWriteUtc, long Length);

    private void ResetDebounce()
    {
        var existing = _debounceTimer;
        if (existing != null)
        {
            try { existing.Change(DebounceInterval, Timeout.InfiniteTimeSpan); return; }
            catch (ObjectDisposedException) { }
        }
        var newTimer = new Timer(_ => FireChanged(), null, DebounceInterval, Timeout.InfiniteTimeSpan);
        var old = Interlocked.Exchange(ref _debounceTimer, newTimer);
        old?.Dispose();
    }

    private void FireChanged()
    {
        HashSet<string> snapshot;
        lock (_lock)
        {
            if (_changedFiles.Count == 0) return;
            snapshot = new HashSet<string>(_changedFiles, StringComparer.OrdinalIgnoreCase);
            _changedFiles.Clear();
        }
        ServerFileChanged?.Invoke(snapshot);
    }

    public void Dispose()
    {
        var timer = Interlocked.Exchange(ref _debounceTimer, null);
        timer?.Dispose();
        _pollTimer?.Dispose();
        _pollTimer = null;
        StopAll();
    }
}
