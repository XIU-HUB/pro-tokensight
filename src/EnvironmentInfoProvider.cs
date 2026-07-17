using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace CodexQuotaWidget
{
    internal sealed class EnvironmentSnapshot
    {
        public string WorkspacePath { get; set; }
        public string RepositoryPath { get; set; }
        public string RepositoryName { get; set; }
        public string BranchName { get; set; }
        public int ChangedFiles { get; set; }
        public int UntrackedFiles { get; set; }
        public int AddedLines { get; set; }
        public int DeletedLines { get; set; }
        public bool GitAvailable { get; set; }
        public bool GhAvailable { get; set; }
        public bool IsGitRepository { get; set; }
        public bool HasOrigin { get; set; }
        public bool OriginIsGitHub { get; set; }
        public string OriginHost { get; set; }
        public DateTime RefreshedAtLocal { get; set; }
        public string ErrorMessage { get; set; }
    }

    internal sealed class EnvironmentSnapshotEventArgs : EventArgs
    {
        public EnvironmentSnapshotEventArgs(EnvironmentSnapshot snapshot)
        {
            Snapshot = snapshot;
        }

        public EnvironmentSnapshot Snapshot { get; private set; }
    }

    internal sealed class EnvironmentInfoProvider : IDisposable
    {
        private const int RefreshIntervalMilliseconds = 5 * 1000;
        private const int MetadataCacheMilliseconds = 60 * 1000;
        private const int CommandTimeoutMilliseconds = 4000;
        private const int MaxCommandOutputChars = 64 * 1024;
        private readonly object _sync = new object();
        private readonly Timer _timer;
        private bool _started;
        private bool _disposed;
        private bool _refreshRunning;
        private bool _refreshPending;
        private string _cachedGitPath;
        private string _cachedGhPath;
        private bool _cachedGitAvailable;
        private bool _cachedGhAvailable;
        private DateTime _toolCacheExpiresUtc = DateTime.MinValue;
        private string _originCacheRepository;
        private bool _cachedHasOrigin;
        private bool _cachedOriginIsGitHub;
        private string _cachedOriginHost;
        private DateTime _originCacheExpiresUtc = DateTime.MinValue;

        public EnvironmentInfoProvider()
        {
            _timer = new Timer(TimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
        }

        public event EventHandler<EnvironmentSnapshotEventArgs> SnapshotReceived;

        public void Start()
        {
            lock (_sync)
            {
                if (_disposed || _started)
                {
                    return;
                }

                _started = true;
                _timer.Change(0, RefreshIntervalMilliseconds);
            }
        }

        public void ForceRefresh()
        {
            QueueRefresh();
        }

        private void TimerElapsed(object state)
        {
            QueueRefresh();
        }

        private void QueueRefresh()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                if (_refreshRunning)
                {
                    _refreshPending = true;
                    return;
                }

                _refreshRunning = true;
            }

            ThreadPool.QueueUserWorkItem(RefreshWorker);
        }

        private void RefreshWorker(object state)
        {
            while (true)
            {
                EnvironmentSnapshot snapshot;
                try
                {
                    snapshot = CollectSnapshot();
                }
                catch
                {
                    snapshot = CreateEmptySnapshot("环境信息读取失败");
                }

                bool deliver;
                lock (_sync)
                {
                    deliver = !_disposed;
                }

                if (deliver)
                {
                    RaiseSnapshot(snapshot);
                }

                lock (_sync)
                {
                    if (_disposed)
                    {
                        _refreshRunning = false;
                        _refreshPending = false;
                        return;
                    }

                    if (_refreshPending)
                    {
                        _refreshPending = false;
                        continue;
                    }

                    _refreshRunning = false;
                    return;
                }
            }
        }

        private EnvironmentSnapshot CollectSnapshot()
        {
            EnvironmentSnapshot snapshot = CreateEmptySnapshot(null);
            RefreshToolCacheIfNeeded();
            string gitPath = _cachedGitPath;
            snapshot.GitAvailable = _cachedGitAvailable;
            snapshot.GhAvailable = _cachedGhAvailable;

            string workspaceError;
            string workspace = ResolveWorkspace(out workspaceError);
            snapshot.WorkspacePath = workspace;
            snapshot.RepositoryName = GetDirectoryName(workspace);

            if (workspace == null)
            {
                snapshot.ErrorMessage = workspaceError ?? "未检测到工作区";
                snapshot.RefreshedAtLocal = DateTime.Now;
                return snapshot;
            }

            string repositoryRoot = FindRepositoryRoot(workspace);
            if (repositoryRoot == null)
            {
                snapshot.ErrorMessage = workspaceError ?? "未检测到 Git 仓库";
                snapshot.RefreshedAtLocal = DateTime.Now;
                return snapshot;
            }

            snapshot.WorkspacePath = repositoryRoot;
            snapshot.RepositoryPath = repositoryRoot;
            snapshot.RepositoryName = GetDirectoryName(repositoryRoot);
            snapshot.IsGitRepository = true;

            if (!snapshot.GitAvailable)
            {
                snapshot.ErrorMessage = "未找到可用的 Git";
                snapshot.RefreshedAtLocal = DateTime.Now;
                return snapshot;
            }

            CommandResult rootResult = RunCommand(
                gitPath,
                "--no-optional-locks rev-parse --show-toplevel",
                repositoryRoot);
            string canonicalRoot = FirstLine(rootResult.Output);
            if (rootResult.Succeeded && IsLocalAbsoluteDirectory(canonicalRoot))
            {
                repositoryRoot = Path.GetFullPath(canonicalRoot);
                snapshot.RepositoryPath = repositoryRoot;
                snapshot.RepositoryName = GetDirectoryName(repositoryRoot);
            }

            CommandResult branchResult = RunCommand(
                gitPath,
                "--no-optional-locks rev-parse --abbrev-ref HEAD",
                repositoryRoot);
            snapshot.BranchName = NormalizeBranchName(branchResult.Output);
            if (snapshot.BranchName == "HEAD")
            {
                CommandResult commitResult = RunCommand(
                    gitPath,
                    "--no-optional-locks rev-parse --short HEAD",
                    repositoryRoot);
                string commit = FirstLine(commitResult.Output);
                snapshot.BranchName = commitResult.Succeeded && !string.IsNullOrEmpty(commit)
                    ? "detached@" + SanitizeToken(commit, 16)
                    : "detached";
            }

            CommandResult statusResult = RunCommand(
                gitPath,
                "--no-optional-locks status --porcelain=v1 --untracked-files=normal",
                repositoryRoot);
            if (statusResult.Succeeded)
            {
                int changedFiles;
                int untrackedFiles;
                ParseStatusPorcelain(statusResult.Output, out changedFiles, out untrackedFiles);
                snapshot.ChangedFiles = changedFiles;
                snapshot.UntrackedFiles = untrackedFiles;
            }

            CommandResult diffResult = RunCommand(
                gitPath,
                "--no-optional-locks diff --no-ext-diff --no-textconv --numstat HEAD --",
                repositoryRoot);
            if (diffResult.Succeeded)
            {
                int addedLines;
                int deletedLines;
                ParseNumStat(diffResult.Output, out addedLines, out deletedLines);
                snapshot.AddedLines = addedLines;
                snapshot.DeletedLines = deletedLines;
            }

            if (!string.Equals(_originCacheRepository, repositoryRoot, StringComparison.OrdinalIgnoreCase) ||
                DateTime.UtcNow >= _originCacheExpiresUtc)
            {
                CommandResult originResult = RunCommand(
                    gitPath,
                    "--no-optional-locks config --get remote.origin.url",
                    repositoryRoot);
                string origin = FirstLine(originResult.Output);
                _originCacheRepository = repositoryRoot;
                _cachedHasOrigin = originResult.Succeeded && !string.IsNullOrWhiteSpace(origin);
                _cachedOriginHost = _cachedHasOrigin ? (ParseOriginHost(origin) ?? "本地") : null;
                _cachedOriginIsGitHub = IsGitHubHost(_cachedOriginHost);
                _originCacheExpiresUtc = DateTime.UtcNow.AddMilliseconds(MetadataCacheMilliseconds);
            }

            snapshot.HasOrigin = _cachedHasOrigin;
            snapshot.OriginHost = _cachedOriginHost ?? "—";
            snapshot.OriginIsGitHub = _cachedOriginIsGitHub;

            if (!branchResult.Succeeded || !statusResult.Succeeded || !diffResult.Succeeded)
            {
                snapshot.ErrorMessage = "部分 Git 信息读取失败";
            }

            snapshot.RefreshedAtLocal = DateTime.Now;
            return snapshot;
        }

        private void RefreshToolCacheIfNeeded()
        {
            if (DateTime.UtcNow < _toolCacheExpiresUtc)
            {
                return;
            }

            _cachedGitPath = ResolveExecutable("git.exe", GetGitCandidates());
            _cachedGhPath = ResolveExecutable("gh.exe", GetGhCandidates());
            _cachedGitAvailable = IsWorkingExecutable(_cachedGitPath, "--version");
            _cachedGhAvailable = IsWorkingExecutable(_cachedGhPath, "--version");
            _toolCacheExpiresUtc = DateTime.UtcNow.AddMilliseconds(MetadataCacheMilliseconds);
        }

        private static EnvironmentSnapshot CreateEmptySnapshot(string errorMessage)
        {
            return new EnvironmentSnapshot
            {
                RepositoryName = "未检测到仓库",
                BranchName = "—",
                OriginHost = "—",
                RefreshedAtLocal = DateTime.Now,
                ErrorMessage = errorMessage
            };
        }

        private static string ResolveWorkspace(out string errorMessage)
        {
            errorMessage = null;
            string overrideValue = Environment.GetEnvironmentVariable("CODEX_WIDGET_WORKSPACE");
            if (!string.IsNullOrWhiteSpace(overrideValue))
            {
                string overrideDirectory = NormalizeAbsoluteDirectory(overrideValue);
                if (overrideDirectory == null)
                {
                    errorMessage = "CODEX_WIDGET_WORKSPACE 必须是存在的本机绝对目录";
                    return null;
                }

                return overrideDirectory;
            }

            List<string> candidates = new List<string>();
            AddDirectoryCandidate(candidates, AppDomain.CurrentDomain.BaseDirectory);
            try
            {
                AddDirectoryCandidate(candidates, Environment.CurrentDirectory);
            }
            catch
            {
                // The process current directory can disappear while the widget is running.
            }

            foreach (string candidate in candidates)
            {
                string repositoryRoot = FindRepositoryRoot(candidate);
                if (repositoryRoot != null)
                {
                    return repositoryRoot;
                }
            }

            return candidates.Count > 0 ? candidates[0] : null;
        }

        private static void AddDirectoryCandidate(ICollection<string> candidates, string candidate)
        {
            string normalized = NormalizeAbsoluteDirectory(candidate);
            if (normalized == null)
            {
                return;
            }

            foreach (string existing in candidates)
            {
                if (string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            candidates.Add(normalized);
        }

        private static string FindRepositoryRoot(string startDirectory)
        {
            string current = NormalizeAbsoluteDirectory(startDirectory);
            while (current != null)
            {
                try
                {
                    string marker = Path.Combine(current, ".git");
                    if (Directory.Exists(marker) || File.Exists(marker))
                    {
                        return current;
                    }

                    DirectoryInfo parent = Directory.GetParent(current);
                    if (parent == null)
                    {
                        return null;
                    }

                    string next = parent.FullName;
                    if (string.Equals(current, next, StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }

                    current = next;
                }
                catch
                {
                    return null;
                }
            }

            return null;
        }

        private static IEnumerable<string> GetGitCandidates()
        {
            List<string> candidates = new List<string>();
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            AddExecutableCandidate(candidates, programFiles, "Git", "cmd", "git.exe");
            AddExecutableCandidate(candidates, programFiles, "Git", "bin", "git.exe");
            AddExecutableCandidate(candidates, programFilesX86, "Git", "cmd", "git.exe");
            AddExecutableCandidate(candidates, localAppData, "Programs", "Git", "cmd", "git.exe");
            AddPathCandidates(candidates, "git.exe");
            return candidates;
        }

        private static IEnumerable<string> GetGhCandidates()
        {
            List<string> candidates = new List<string>();
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            AddExecutableCandidate(candidates, programFiles, "GitHub CLI", "gh.exe");
            AddExecutableCandidate(candidates, programFilesX86, "GitHub CLI", "gh.exe");
            AddExecutableCandidate(candidates, localAppData, "Programs", "GitHub CLI", "gh.exe");
            AddPathCandidates(candidates, "gh.exe");
            return candidates;
        }

        private static void AddExecutableCandidate(ICollection<string> candidates, string root, params string[] parts)
        {
            string normalizedRoot = NormalizeAbsoluteDirectory(root);
            if (normalizedRoot == null)
            {
                return;
            }

            string candidate = normalizedRoot;
            foreach (string part in parts)
            {
                candidate = Path.Combine(candidate, part);
            }

            candidates.Add(candidate);
        }

        private static void AddPathCandidates(ICollection<string> candidates, string executableName)
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] entries = path.Split(new char[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string entry in entries)
            {
                string directory = NormalizeAbsoluteDirectory(entry);
                if (directory != null)
                {
                    candidates.Add(Path.Combine(directory, executableName));
                }
            }
        }

        private static string ResolveExecutable(string executableName, IEnumerable<string> candidates)
        {
            foreach (string candidate in candidates)
            {
                try
                {
                    string fullPath = Path.GetFullPath(candidate);
                    if (IsLocalAbsolutePath(fullPath) &&
                        string.Equals(Path.GetFileName(fullPath), executableName, StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(fullPath))
                    {
                        return fullPath;
                    }
                }
                catch
                {
                    // Ignore malformed or inaccessible PATH entries.
                }
            }

            return null;
        }

        private static bool IsWorkingExecutable(string executablePath, string arguments)
        {
            return executablePath != null &&
                RunCommand(executablePath, arguments, AppDomain.CurrentDomain.BaseDirectory).Succeeded;
        }

        private static CommandResult RunCommand(string executablePath, string arguments, string workingDirectory)
        {
            if (!IsLocalAbsolutePath(executablePath) || !File.Exists(executablePath))
            {
                return CommandResult.Failed;
            }

            string normalizedWorkingDirectory = NormalizeAbsoluteDirectory(workingDirectory);
            if (normalizedWorkingDirectory == null)
            {
                return CommandResult.Failed;
            }

            Process process = null;
            StringBuilder output = new StringBuilder();
            object outputSync = new object();
            try
            {
                ProcessStartInfo startInfo = new ProcessStartInfo();
                startInfo.FileName = Path.GetFullPath(executablePath);
                startInfo.Arguments = arguments;
                startInfo.WorkingDirectory = normalizedWorkingDirectory;
                startInfo.UseShellExecute = false;
                startInfo.CreateNoWindow = true;
                startInfo.WindowStyle = ProcessWindowStyle.Hidden;
                startInfo.RedirectStandardOutput = true;
                startInfo.RedirectStandardError = true;

                process = new Process();
                process.StartInfo = startInfo;
                process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs eventArgs)
                {
                    if (eventArgs.Data == null)
                    {
                        return;
                    }

                    lock (outputSync)
                    {
                        int remaining = MaxCommandOutputChars - output.Length;
                        if (remaining <= 0)
                        {
                            return;
                        }

                        string line = eventArgs.Data;
                        if (line.Length > remaining)
                        {
                            line = line.Substring(0, remaining);
                        }

                        output.Append(line);
                        if (output.Length < MaxCommandOutputChars)
                        {
                            output.Append('\n');
                        }
                    }
                };
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs eventArgs)
                {
                    // Intentionally drained and discarded. Paths and remote details must not reach UI or logs.
                };

                if (!process.Start())
                {
                    return CommandResult.Failed;
                }

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(CommandTimeoutMilliseconds))
                {
                    TryKill(process);
                    return CommandResult.Failed;
                }

                process.WaitForExit();
                string captured;
                lock (outputSync)
                {
                    captured = output.ToString();
                }

                return new CommandResult(process.ExitCode == 0, captured);
            }
            catch
            {
                TryKill(process);
                return CommandResult.Failed;
            }
            finally
            {
                if (process != null)
                {
                    process.Dispose();
                }
            }
        }

        private static void TryKill(Process process)
        {
            try
            {
                if (process != null && !process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(1000);
                }
            }
            catch
            {
                // Timeout cleanup is best effort.
            }
        }

        internal static void ParseStatusPorcelain(string output, out int changedFiles, out int untrackedFiles)
        {
            changedFiles = 0;
            untrackedFiles = 0;
            foreach (string line in SplitLines(output))
            {
                if (line.Length < 2)
                {
                    continue;
                }

                changedFiles = SaturatingAdd(changedFiles, 1);
                if (line[0] == '?' && line[1] == '?')
                {
                    untrackedFiles = SaturatingAdd(untrackedFiles, 1);
                }
            }
        }

        internal static void ParseNumStat(string output, out int addedLines, out int deletedLines)
        {
            addedLines = 0;
            deletedLines = 0;
            foreach (string line in SplitLines(output))
            {
                int firstTab = line.IndexOf('\t');
                if (firstTab <= 0)
                {
                    continue;
                }

                int secondTab = line.IndexOf('\t', firstTab + 1);
                if (secondTab <= firstTab + 1)
                {
                    continue;
                }

                int additions;
                if (TryParseNonNegativeInt(line.Substring(0, firstTab), out additions))
                {
                    addedLines = SaturatingAdd(addedLines, additions);
                }

                int deletions;
                if (TryParseNonNegativeInt(line.Substring(firstTab + 1, secondTab - firstTab - 1), out deletions))
                {
                    deletedLines = SaturatingAdd(deletedLines, deletions);
                }
            }
        }

        internal static string ParseOriginHost(string origin)
        {
            string value = FirstLine(origin);
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            Uri uri;
            if (Uri.TryCreate(value, UriKind.Absolute, out uri) && !string.IsNullOrEmpty(uri.Host))
            {
                return SanitizeHost(uri.Host);
            }

            int at = value.LastIndexOf('@');
            int hostStart = at >= 0 ? at + 1 : 0;
            int colon = value.IndexOf(':', hostStart);
            if (colon > hostStart && !IsLocalAbsolutePath(value))
            {
                return SanitizeHost(value.Substring(hostStart, colon - hostStart));
            }

            return null;
        }

        internal static string NormalizeBranchName(string output)
        {
            string branch = FirstLine(output);
            return string.IsNullOrEmpty(branch) ? "—" : SanitizeToken(branch, 160);
        }

        private static bool IsGitHubHost(string host)
        {
            return string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(host) && host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase));
        }

        private static string SanitizeHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return null;
            }

            StringBuilder safe = new StringBuilder();
            foreach (char character in host.Trim())
            {
                if (char.IsLetterOrDigit(character) || character == '.' || character == '-')
                {
                    safe.Append(character);
                }
            }

            return safe.Length == 0 ? null : safe.ToString();
        }

        private static string SanitizeToken(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            StringBuilder safe = new StringBuilder(Math.Min(value.Length, maxLength));
            foreach (char character in value)
            {
                if (safe.Length >= maxLength)
                {
                    break;
                }

                if (!char.IsControl(character))
                {
                    safe.Append(character);
                }
            }

            return safe.ToString().Trim();
        }

        private static IEnumerable<string> SplitLines(string value)
        {
            return (value ?? string.Empty).Split(
                new string[] { "\r\n", "\n", "\r" },
                StringSplitOptions.RemoveEmptyEntries);
        }

        private static bool TryParseNonNegativeInt(string value, out int parsed)
        {
            parsed = 0;
            long number;
            if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) || number < 0)
            {
                return false;
            }

            parsed = number > int.MaxValue ? int.MaxValue : (int)number;
            return true;
        }

        private static int SaturatingAdd(int left, int right)
        {
            if (right > 0 && left > int.MaxValue - right)
            {
                return int.MaxValue;
            }

            return left + right;
        }

        private static string FirstLine(string value)
        {
            foreach (string line in SplitLines(value))
            {
                return line.Trim();
            }

            return null;
        }

        private static string GetDirectoryName(string directory)
        {
            if (string.IsNullOrEmpty(directory))
            {
                return "未检测到仓库";
            }

            try
            {
                string trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string name = Path.GetFileName(trimmed);
                return string.IsNullOrEmpty(name) ? trimmed : SanitizeToken(name, 120);
            }
            catch
            {
                return "未检测到仓库";
            }
        }

        private static string NormalizeAbsoluteDirectory(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return null;
            }

            try
            {
                string expanded = Environment.ExpandEnvironmentVariables(candidate.Trim().Trim('"'));
                if (!IsLocalAbsolutePath(expanded))
                {
                    return null;
                }

                string fullPath = Path.GetFullPath(expanded);
                return IsLocalAbsoluteDirectory(fullPath) ? fullPath : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsLocalAbsoluteDirectory(string path)
        {
            return IsLocalAbsolutePath(path) && Directory.Exists(path);
        }

        private static bool IsLocalAbsolutePath(string path)
        {
            return !string.IsNullOrEmpty(path) &&
                path.Length >= 3 &&
                char.IsLetter(path[0]) &&
                path[1] == Path.VolumeSeparatorChar &&
                (path[2] == Path.DirectorySeparatorChar || path[2] == Path.AltDirectorySeparatorChar);
        }

        private void RaiseSnapshot(EnvironmentSnapshot snapshot)
        {
            EventHandler<EnvironmentSnapshotEventArgs> handler = SnapshotReceived;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler(this, new EnvironmentSnapshotEventArgs(snapshot));
            }
            catch
            {
                // A consumer failure must not terminate a ThreadPool worker or stop later refreshes.
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _refreshPending = false;
            }

            _timer.Dispose();
        }

        private sealed class CommandResult
        {
            internal static readonly CommandResult Failed = new CommandResult(false, string.Empty);

            internal CommandResult(bool succeeded, string output)
            {
                Succeeded = succeeded;
                Output = output ?? string.Empty;
            }

            internal bool Succeeded { get; private set; }
            internal string Output { get; private set; }
        }
    }
}
