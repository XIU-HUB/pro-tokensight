using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexQuotaWidget
{
    internal sealed class CodexQuotaProvider : IDisposable
    {
        private const int InitializeRequestId = 1;
        private readonly object _sync = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private readonly Timer _maintenanceTimer;
        private Process _process;
        private ProcessJob _processJob;
        private StreamWriter _writer;
        private bool _starting;
        private bool _initialized;
        private bool _requestPending;
        private bool _refreshAfterPending;
        private bool _stopping;
        private int _pendingRequestId;
        private int _nextRequestId = 100;
        private int _restartDelaySeconds = 3;
        private int _readFailureCount;
        private DateTime _nextStartUtc = DateTime.MinValue;
        private DateTime _processStartedUtc = DateTime.MinValue;
        private DateTime _lastRequestUtc = DateTime.MinValue;
        private DateTime _lastSnapshotUtc = DateTime.MinValue;

        public CodexQuotaProvider()
        {
            _json.MaxJsonLength = 1024 * 1024;
            _maintenanceTimer = new Timer(Maintain, null, Timeout.Infinite, Timeout.Infinite);
        }

        public event EventHandler<QuotaSnapshotEventArgs> SnapshotReceived;
        public event EventHandler<ProviderStatusEventArgs> StatusChanged;

        public void Start()
        {
            lock (_sync)
            {
                if (_stopping)
                {
                    return;
                }

                _nextStartUtc = DateTime.UtcNow;
            }

            _maintenanceTimer.Change(0, 1000);
        }

        public void ForceRefresh()
        {
            bool startNeeded = false;
            Process failedProcess = null;
            lock (_sync)
            {
                if (_stopping)
                {
                    return;
                }

                if (_process == null || SafeHasExited(_process))
                {
                    _nextStartUtc = DateTime.UtcNow;
                    startNeeded = true;
                }
                else if (_initialized)
                {
                    if (_requestPending)
                    {
                        _refreshAfterPending = true;
                    }
                    else
                    {
                        try
                        {
                            SendRateLimitRequestLocked();
                        }
                        catch
                        {
                            failedProcess = _process;
                        }
                    }
                }
            }

            if (failedProcess != null)
            {
                Disconnect(failedProcess, "Codex 连接已中断，正在重连…", true);
                lock (_sync)
                {
                    if (!_stopping)
                    {
                        _nextStartUtc = DateTime.UtcNow;
                    }
                }
                startNeeded = true;
            }

            RaiseStatus(startNeeded ? "正在连接 Codex…" : "正在刷新…", false);
            if (startNeeded)
            {
                Maintain(null);
            }
        }

        private void Maintain(object state)
        {
            try
            {
                MaintainCore();
            }
            catch
            {
                RaiseStatus("后台同步暂时失败，稍后重试", true);
            }
        }

        private void MaintainCore()
        {
            bool shouldStart = false;
            Process processToRestart = null;
            string restartReason = null;

            lock (_sync)
            {
                if (_stopping)
                {
                    return;
                }

                DateTime now = DateTime.UtcNow;
                bool missing = _process == null || SafeHasExited(_process);
                if (missing && !_starting && now >= _nextStartUtc)
                {
                    _starting = true;
                    shouldStart = true;
                }
                else if (!missing && !_initialized && now - _processStartedUtc > TimeSpan.FromSeconds(60))
                {
                    processToRestart = _process;
                    restartReason = "Codex 连接超时";
                }
                else if (!missing && _requestPending && now - _lastRequestUtc > TimeSpan.FromSeconds(60))
                {
                    processToRestart = _process;
                    restartReason = "额度读取超时";
                }
                else if (!missing && _initialized && !_requestPending && now - _lastSnapshotUtc > TimeSpan.FromSeconds(60))
                {
                    try
                    {
                        SendRateLimitRequestLocked();
                    }
                    catch
                    {
                        processToRestart = _process;
                        restartReason = "Codex 连接已中断";
                    }
                }
            }

            if (processToRestart != null)
            {
                Disconnect(processToRestart, restartReason, true);
            }

            if (shouldStart)
            {
                ThreadPool.QueueUserWorkItem(StartProcess);
            }
        }

        private void StartProcess(object state)
        {
            Process process = null;
            ProcessJob processJob = null;
            StreamWriter writer = null;
            try
            {
                lock (_sync)
                {
                    if (_stopping)
                    {
                        _starting = false;
                        return;
                    }
                }

                LaunchInfo launch = ResolveLaunchInfo();
                ProcessStartInfo startInfo = new ProcessStartInfo();
                startInfo.FileName = launch.FileName;
                startInfo.Arguments = launch.Arguments;
                startInfo.WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory;
                startInfo.UseShellExecute = false;
                startInfo.CreateNoWindow = true;
                startInfo.WindowStyle = ProcessWindowStyle.Hidden;
                startInfo.RedirectStandardInput = true;
                startInfo.RedirectStandardOutput = true;
                startInfo.RedirectStandardError = true;

                process = new Process();
                process.StartInfo = startInfo;
                process.EnableRaisingEvents = true;
                process.Exited += ProcessExited;

                RaiseStatus("正在连接 Codex…", false);
                lock (_sync)
                {
                    if (_stopping)
                    {
                        _starting = false;
                        return;
                    }
                }

                if (!process.Start())
                {
                    throw new InvalidOperationException("Codex app-server 未能启动");
                }

                processJob = ProcessJob.TryCreateAndAssign(process);

                writer = process.StandardInput;
                writer.AutoFlush = true;
                writer.NewLine = "\n";

                bool stopAfterStart;
                lock (_sync)
                {
                    stopAfterStart = _stopping;
                    if (stopAfterStart)
                    {
                        _starting = false;
                    }
                    else
                    {
                        _process = process;
                        _processJob = processJob;
                        processJob = null;
                        _writer = writer;
                        _starting = false;
                        _initialized = false;
                    _requestPending = false;
                    _refreshAfterPending = false;
                    _readFailureCount = 0;
                        _processStartedUtc = DateTime.UtcNow;
                    }
                }

                if (stopAfterStart)
                {
                    CleanupProcess(process, writer, processJob, true);
                    return;
                }

                Thread outputThread = new Thread(ReadOutput);
                outputThread.IsBackground = true;
                outputThread.Name = "Codex quota protocol reader";
                outputThread.Start(process);

                Thread errorThread = new Thread(DrainErrors);
                errorThread.IsBackground = true;
                errorThread.Name = "Codex quota stderr reader";
                errorThread.Start(process);

                Dictionary<string, object> clientInfo = new Dictionary<string, object>();
                clientInfo["name"] = "codex-quota-widget";
                clientInfo["title"] = "Codex Quota Widget";
                clientInfo["version"] = "1.0.0";

                Dictionary<string, object> capabilities = new Dictionary<string, object>();
                capabilities["experimentalApi"] = true;

                Dictionary<string, object> parameters = new Dictionary<string, object>();
                parameters["clientInfo"] = clientInfo;
                parameters["capabilities"] = capabilities;

                Dictionary<string, object> initialize = new Dictionary<string, object>();
                initialize["id"] = InitializeRequestId;
                initialize["method"] = "initialize";
                initialize["params"] = parameters;
                Send(process, initialize);
            }
            catch
            {
                ProcessJob cleanupJob = processJob;
                StreamWriter cleanupWriter = writer;
                bool reportFailure = false;

                lock (_sync)
                {
                    _starting = false;
                    if (_process == process)
                    {
                        cleanupJob = _processJob;
                        cleanupWriter = _writer;
                        _process = null;
                        _processJob = null;
                        _writer = null;
                    }

                    if (!_stopping)
                    {
                        ScheduleRestartLocked();
                        reportFailure = true;
                    }
                }

                CleanupProcess(process, cleanupWriter, cleanupJob, true);
                if (reportFailure)
                {
                    RaiseStatus("未找到可用的 Codex，请确认已安装并登录", true);
                }
            }
        }

        private void ReadOutput(object state)
        {
            Process process = (Process)state;
            try
            {
                string line;
                while (!_stopping && (line = process.StandardOutput.ReadLine()) != null)
                {
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    HandleMessage(process, line);
                }

                if (!_stopping)
                {
                    Disconnect(process, "Codex 连接已断开，正在重连…", true);
                }
            }
            catch
            {
                if (!_stopping)
                {
                    Disconnect(process, "Codex 连接已中断", true);
                }
            }
        }

        private void DrainErrors(object state)
        {
            Process process = (Process)state;
            try
            {
                while (!_stopping && process.StandardError.ReadLine() != null)
                {
                    // Deliberately discard stderr so authentication details can never reach the UI or a log.
                }
            }
            catch
            {
                // The output reader and process exit callback own reconnection.
            }
        }

        private void HandleMessage(Process process, string line)
        {
            IDictionary<string, object> message;
            try
            {
                message = JsonHelpers.AsObject(_json.DeserializeObject(line));
            }
            catch
            {
                return;
            }

            if (message == null)
            {
                return;
            }

            object idValue = JsonHelpers.GetValue(message, "id");
            int id = -1;
            if (idValue != null)
            {
                try
                {
                    id = Convert.ToInt32(idValue);
                }
                catch
                {
                    id = -1;
                }
            }

            if (id == InitializeRequestId)
            {
                if (JsonHelpers.GetObject(message, "error") != null)
                {
                    Disconnect(process, "Codex 初始化失败", true);
                    return;
                }

                lock (_sync)
                {
                    if (_process != process || _stopping)
                    {
                        return;
                    }

                    _initialized = true;
                    _restartDelaySeconds = 3;
                    SendLocked(JsonHelpers.Dictionary("method", "initialized"));
                    SendRateLimitRequestLocked();
                }

                return;
            }

            int expectedId;
            lock (_sync)
            {
                expectedId = _pendingRequestId;
            }

            if (id == expectedId && id >= 100)
            {
                bool refreshAgain;
                lock (_sync)
                {
                    if (_process != process)
                    {
                        return;
                    }

                    _requestPending = false;
                    refreshAgain = _refreshAfterPending;
                    _refreshAfterPending = false;
                }

                IDictionary<string, object> error = JsonHelpers.GetObject(message, "error");
                IDictionary<string, object> result = JsonHelpers.GetObject(message, "result");
                QuotaSnapshot snapshot;
                if (error != null || !TryParseSnapshot(result, out snapshot))
                {
                    lock (_sync)
                    {
                        _readFailureCount = Math.Min(8, _readFailureCount + 1);
                        int exponent = Math.Min(3, _readFailureCount - 1);
                        int retrySeconds = Math.Min(60, 10 * (1 << exponent));
                        _lastSnapshotUtc = DateTime.UtcNow.Subtract(TimeSpan.FromSeconds(60 - retrySeconds));
                    }
                    RaiseStatus("暂时无法读取额度，正在自动重试", true);
                }
                else
                {
                    lock (_sync)
                    {
                        _lastSnapshotUtc = DateTime.UtcNow;
                        _restartDelaySeconds = 3;
                        _readFailureCount = 0;
                    }

                    RaiseSnapshot(snapshot);
                    RaiseStatus("实时同步", false);
                }

                if (refreshAgain)
                {
                    ForceRefresh();
                }

                return;
            }

            string method = JsonHelpers.GetString(message, "method");
            if (string.Equals(method, "account/rateLimits/updated", StringComparison.Ordinal))
            {
                ForceRefresh();
            }
        }

        private bool TryParseSnapshot(IDictionary<string, object> result, out QuotaSnapshot snapshot)
        {
            snapshot = null;
            if (result == null)
            {
                return false;
            }

            IDictionary<string, object> rateLimit = null;
            IDictionary<string, object> byId = JsonHelpers.GetObject(result, "rateLimitsByLimitId");
            if (byId != null)
            {
                rateLimit = JsonHelpers.GetObject(byId, "codex");
                if (rateLimit == null)
                {
                    foreach (KeyValuePair<string, object> item in byId)
                    {
                        rateLimit = JsonHelpers.AsObject(item.Value);
                        if (rateLimit != null)
                        {
                            break;
                        }
                    }
                }
            }

            if (rateLimit == null)
            {
                rateLimit = JsonHelpers.GetObject(result, "rateLimits");
            }

            if (rateLimit == null)
            {
                return false;
            }

            QuotaSnapshot parsed = new QuotaSnapshot();
            parsed.LimitId = JsonHelpers.GetString(rateLimit, "limitId");
            parsed.LimitName = JsonHelpers.GetString(rateLimit, "limitName");
            parsed.PlanType = JsonHelpers.GetString(rateLimit, "planType");
            parsed.Primary = ParseWindow(JsonHelpers.GetObject(rateLimit, "primary"));
            parsed.Secondary = ParseWindow(JsonHelpers.GetObject(rateLimit, "secondary"));
            parsed.ReceivedAtLocal = DateTime.Now;

            IDictionary<string, object> credits = JsonHelpers.GetObject(rateLimit, "credits");
            parsed.HasCredits = JsonHelpers.GetBool(credits, "hasCredits", false);
            parsed.UnlimitedCredits = JsonHelpers.GetBool(credits, "unlimited", false);
            parsed.CreditBalance = JsonHelpers.GetString(credits, "balance");

            IDictionary<string, object> resetCredits = JsonHelpers.GetObject(result, "rateLimitResetCredits");
            parsed.ResetCredits = JsonHelpers.GetInt(resetCredits, "availableCount", 0);

            if (parsed.Primary == null && parsed.Secondary == null)
            {
                return false;
            }

            snapshot = parsed;
            return true;
        }

        private static RateLimitWindow ParseWindow(IDictionary<string, object> source)
        {
            if (source == null)
            {
                return null;
            }

            RateLimitWindow window = new RateLimitWindow();
            window.UsedPercent = Math.Max(0, Math.Min(100, JsonHelpers.GetInt(source, "usedPercent", 0)));
            window.ResetsAtUnix = JsonHelpers.GetNullableLong(source, "resetsAt");
            window.WindowDurationMinutes = JsonHelpers.GetNullableLong(source, "windowDurationMins");
            return window;
        }

        private void SendRateLimitRequestLocked()
        {
            if (_writer == null || !_initialized || _requestPending)
            {
                return;
            }

            int id = ++_nextRequestId;
            Dictionary<string, object> request = new Dictionary<string, object>();
            request["id"] = id;
            request["method"] = "account/rateLimits/read";
            request["params"] = null;
            _pendingRequestId = id;
            _requestPending = true;
            _lastRequestUtc = DateTime.UtcNow;
            try
            {
                SendLocked(request);
            }
            catch
            {
                _requestPending = false;
                throw;
            }
        }

        private void Send(Process process, IDictionary<string, object> message)
        {
            lock (_sync)
            {
                if (_process != process || _stopping)
                {
                    return;
                }

                SendLocked(message);
            }
        }

        private void SendLocked(IDictionary<string, object> message)
        {
            if (_writer == null)
            {
                throw new InvalidOperationException("Codex app-server is not connected.");
            }

            _writer.WriteLine(_json.Serialize(message));
            _writer.Flush();
        }

        private void ProcessExited(object sender, EventArgs eventArgs)
        {
            Process process = sender as Process;
            if (process != null && !_stopping)
            {
                Disconnect(process, "Codex 连接已断开，正在重连…", false);
            }
        }

        private void Disconnect(Process process, string message, bool kill)
        {
            bool changed = false;
            ProcessJob processJob = null;
            StreamWriter writer = null;
            lock (_sync)
            {
                if (_process != process)
                {
                    return;
                }

                _process = null;
                processJob = _processJob;
                _processJob = null;
                writer = _writer;
                _writer = null;
                _initialized = false;
                _requestPending = false;
                _refreshAfterPending = false;
                ScheduleRestartLocked();
                changed = true;
            }

            CleanupProcess(process, writer, processJob, kill);

            if (changed)
            {
                RaiseStatus(message, true);
            }
        }

        private void ScheduleRestartLocked()
        {
            _nextStartUtc = DateTime.UtcNow.AddSeconds(_restartDelaySeconds);
            _restartDelaySeconds = Math.Min(120, _restartDelaySeconds * 2);
        }

        private static bool SafeHasExited(Process process)
        {
            try
            {
                return process == null || process.HasExited;
            }
            catch
            {
                return true;
            }
        }

        private static void TryKill(Process process)
        {
            try
            {
                if (process != null && !process.HasExited)
                {
                    process.Kill();
                }
            }
            catch
            {
                // Best effort during reconnect/shutdown.
            }
        }

        private void CleanupProcess(Process process, StreamWriter writer, ProcessJob processJob, bool kill)
        {
            try
            {
                if (process != null)
                {
                    process.Exited -= ProcessExited;
                }
            }
            catch
            {
                // The process can disappear between cleanup steps.
            }

            try
            {
                if (writer != null)
                {
                    writer.Close();
                }
            }
            catch
            {
                // Closing stdin is best effort.
            }

            if (processJob != null)
            {
                processJob.Dispose();
            }

            if (kill)
            {
                TryKill(process);
            }

            try
            {
                if (process != null)
                {
                    process.WaitForExit(1000);
                }
            }
            catch
            {
                // The job handle already provides the hard cleanup path.
            }
            finally
            {
                try
                {
                    if (process != null)
                    {
                        process.Dispose();
                    }
                }
                catch
                {
                    // Process handles are released by the OS when this process exits.
                }
            }
        }

        private static LaunchInfo ResolveLaunchInfo()
        {
            string overridePath = Environment.GetEnvironmentVariable("CODEX_QUOTA_CODEX_PATH");
            LaunchInfo overrideLaunch = ResolveCandidate(overridePath);
            if (overrideLaunch != null)
            {
                return overrideLaunch;
            }

            string pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] pathEntries = pathValue.Split(new char[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawEntry in pathEntries)
            {
                string entry = rawEntry.Trim().Trim('"');
                if (entry.Length == 0)
                {
                    continue;
                }

                string commandPath = Path.Combine(entry, "codex.cmd");
                if (File.Exists(commandPath))
                {
                    string native = FindNpmNativeExecutable(entry);
                    if (native != null)
                    {
                        return new LaunchInfo(native, "app-server --stdio");
                    }

                    return CreateCommandLaunch(commandPath);
                }

                string executablePath = Path.Combine(entry, "codex.exe");
                if (File.Exists(executablePath))
                {
                    return new LaunchInfo(executablePath, "app-server --stdio");
                }
            }

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string npmRoot = string.IsNullOrEmpty(appData) ? null : Path.Combine(appData, "npm");
            string npmNative = FindNpmNativeExecutable(npmRoot);
            if (npmNative != null)
            {
                return new LaunchInfo(npmNative, "app-server --stdio");
            }

            string commandProcessor = Environment.GetEnvironmentVariable("COMSPEC");
            if (string.IsNullOrEmpty(commandProcessor))
            {
                commandProcessor = "cmd.exe";
            }

            return new LaunchInfo(commandProcessor, "/d /s /c \"codex app-server --stdio\"");
        }

        private static LaunchInfo ResolveCandidate(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return null;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(candidate.Trim().Trim('"')));
            }
            catch
            {
                return null;
            }

            if (!File.Exists(fullPath))
            {
                return null;
            }

            if (string.Equals(Path.GetExtension(fullPath), ".cmd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetExtension(fullPath), ".bat", StringComparison.OrdinalIgnoreCase))
            {
                string native = FindNpmNativeExecutable(Path.GetDirectoryName(fullPath));
                return native != null ? new LaunchInfo(native, "app-server --stdio") : CreateCommandLaunch(fullPath);
            }

            return new LaunchInfo(fullPath, "app-server --stdio");
        }

        private static LaunchInfo CreateCommandLaunch(string commandPath)
        {
            string commandProcessor = Environment.GetEnvironmentVariable("COMSPEC");
            if (string.IsNullOrEmpty(commandProcessor))
            {
                commandProcessor = "cmd.exe";
            }

            string escaped = commandPath.Replace("\"", "\"\"");
            return new LaunchInfo(commandProcessor, "/d /s /c \"\"" + escaped + "\" app-server --stdio\"");
        }

        private static string FindNpmNativeExecutable(string npmRoot)
        {
            if (string.IsNullOrEmpty(npmRoot))
            {
                return null;
            }

            string packageRoot = Path.Combine(npmRoot, "node_modules", "@openai", "codex", "node_modules", "@openai");
            string[][] variants = new string[][]
            {
                new string[] { "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "bin", "codex.exe" },
                new string[] { "codex-win32-arm64", "vendor", "aarch64-pc-windows-msvc", "bin", "codex.exe" }
            };

            foreach (string[] variant in variants)
            {
                string candidate = packageRoot;
                foreach (string segment in variant)
                {
                    candidate = Path.Combine(candidate, segment);
                }

                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        private void RaiseSnapshot(QuotaSnapshot snapshot)
        {
            EventHandler<QuotaSnapshotEventArgs> handler = SnapshotReceived;
            if (handler != null)
            {
                handler(this, new QuotaSnapshotEventArgs(snapshot));
            }
        }

        private void RaiseStatus(string message, bool isError)
        {
            EventHandler<ProviderStatusEventArgs> handler = StatusChanged;
            if (handler != null)
            {
                handler(this, new ProviderStatusEventArgs(message, isError));
            }
        }

        public void Dispose()
        {
            Process process;
            ProcessJob processJob;
            StreamWriter writer;
            lock (_sync)
            {
                if (_stopping)
                {
                    return;
                }

                _stopping = true;
                process = _process;
                processJob = _processJob;
                writer = _writer;
                _process = null;
                _processJob = null;
                _writer = null;
            }

            _maintenanceTimer.Dispose();
            CleanupProcess(process, writer, processJob, true);
        }

        private sealed class LaunchInfo
        {
            public LaunchInfo(string fileName, string arguments)
            {
                FileName = fileName;
                Arguments = arguments;
            }

            public string FileName { get; private set; }
            public string Arguments { get; private set; }
        }
    }
}
