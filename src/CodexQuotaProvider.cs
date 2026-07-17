using System;
using System.Collections;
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
        private const int MaxProtocolLineChars = 1024 * 1024;
        private const int RefreshIntervalSeconds = 5;
        private const int RequestTimeoutSeconds = 15;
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
        private bool _sessionRefreshAfterPending;
        private bool _stopping;
        private int _pendingRequestId;
        private PendingRequestKind _pendingRequestKind;
        private string[] _sessionWorkspacePaths = new string[0];
        private CodexSessionSnapshot _pendingSessionSnapshot;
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
        public event EventHandler<CodexSessionSnapshotEventArgs> SessionSnapshotReceived;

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

        public void RefreshSessionInfo(params string[] workspacePaths)
        {
            List<string> normalizedPaths = new List<string>();
            if (workspacePaths != null)
            {
                foreach (string workspacePath in workspacePaths)
                {
                    string normalized = NormalizeAbsoluteDirectory(workspacePath);
                    if (normalized == null)
                    {
                        continue;
                    }

                    bool duplicate = false;
                    foreach (string existing in normalizedPaths)
                    {
                        if (string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase))
                        {
                            duplicate = true;
                            break;
                        }
                    }

                    if (!duplicate)
                    {
                        normalizedPaths.Add(normalized);
                    }
                }
            }

            if (normalizedPaths.Count == 0)
            {
                RaiseSessionSnapshot(CreateUnavailableSessionSnapshot("未检测到可关联的 Codex 工作区"));
                return;
            }

            Process failedProcess = null;
            lock (_sync)
            {
                if (_stopping)
                {
                    return;
                }

                _sessionWorkspacePaths = normalizedPaths.ToArray();
                if (_process == null || SafeHasExited(_process) || !_initialized || _requestPending)
                {
                    _sessionRefreshAfterPending = true;
                    return;
                }

                try
                {
                    SendSessionRootRequestLocked();
                }
                catch
                {
                    failedProcess = _process;
                }
            }

            if (failedProcess != null)
            {
                Disconnect(failedProcess, "Codex 连接已中断，正在重连…", true);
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
                else if (!missing && _requestPending && now - _lastRequestUtc > TimeSpan.FromSeconds(RequestTimeoutSeconds))
                {
                    processToRestart = _process;
                    restartReason = _pendingRequestKind == PendingRequestKind.SessionRoot ||
                        _pendingRequestKind == PendingRequestKind.SessionChildren
                        ? "Codex 任务信息读取超时"
                        : "额度读取超时";
                }
                else if (!missing && _initialized && !_requestPending && now - _lastSnapshotUtc > TimeSpan.FromSeconds(RefreshIntervalSeconds))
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
                        _pendingRequestKind = PendingRequestKind.None;
                        _pendingSessionSnapshot = null;
                        _refreshAfterPending = false;
                        _sessionRefreshAfterPending = _sessionWorkspacePaths.Length > 0;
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
                clientInfo["version"] = "2.0.0";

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
                while (!_stopping)
                {
                    string line;
                    bool lineTooLong;
                    if (!TryReadProtocolLine(process.StandardOutput, out line, out lineTooLong))
                    {
                        break;
                    }

                    if (lineTooLong)
                    {
                        Disconnect(process, "Codex 协议消息过大，正在重新连接…", true);
                        return;
                    }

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

        private static bool TryReadProtocolLine(StreamReader reader, out string line, out bool lineTooLong)
        {
            line = null;
            lineTooLong = false;
            StringBuilder builder = new StringBuilder(Math.Min(4096, MaxProtocolLineChars));

            while (true)
            {
                int value = reader.Read();
                if (value < 0)
                {
                    if (builder.Length == 0)
                    {
                        return false;
                    }

                    line = builder.ToString();
                    return true;
                }

                char character = (char)value;
                if (character == '\n')
                {
                    if (builder.Length > 0 && builder[builder.Length - 1] == '\r')
                    {
                        builder.Length--;
                    }

                    line = builder.ToString();
                    return true;
                }

                if (builder.Length >= MaxProtocolLineChars)
                {
                    lineTooLong = true;
                    return true;
                }

                builder.Append(character);
            }
        }

        private void DrainErrors(object state)
        {
            Process process = (Process)state;
            try
            {
                while (!_stopping)
                {
                    string ignoredLine;
                    bool lineTooLong;
                    if (!TryReadProtocolLine(process.StandardError, out ignoredLine, out lineTooLong))
                    {
                        break;
                    }

                    if (lineTooLong)
                    {
                        Disconnect(process, "Codex 错误输出消息过大，正在重新连接…", true);
                        return;
                    }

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
            PendingRequestKind expectedKind;
            lock (_sync)
            {
                expectedId = _pendingRequestId;
                expectedKind = _pendingRequestKind;
            }

            if (id == expectedId && id >= 100)
            {
                lock (_sync)
                {
                    if (_process != process)
                    {
                        return;
                    }

                    _requestPending = false;
                    _pendingRequestKind = PendingRequestKind.None;
                }

                IDictionary<string, object> error = JsonHelpers.GetObject(message, "error");
                IDictionary<string, object> result = JsonHelpers.GetObject(message, "result");
                if (expectedKind == PendingRequestKind.RateLimits)
                {
                    QuotaSnapshot snapshot;
                    if (error != null || !TryParseSnapshot(result, out snapshot))
                    {
                        lock (_sync)
                        {
                            _readFailureCount = Math.Min(8, _readFailureCount + 1);
                            int exponent = Math.Min(3, _readFailureCount - 1);
                            int retrySeconds = Math.Min(60, 10 * (1 << exponent));
                            _lastSnapshotUtc = DateTime.UtcNow.Subtract(
                                TimeSpan.FromSeconds(RefreshIntervalSeconds - retrySeconds));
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
                }
                else if (expectedKind == PendingRequestKind.SessionRoot)
                {
                    CodexSessionSnapshot sessionSnapshot;
                    if (error != null || !TryParseSessionSnapshot(result, out sessionSnapshot))
                    {
                        sessionSnapshot = CreateUnavailableSessionSnapshot("Codex 任务信息暂不可用");
                    }

                    if (string.IsNullOrWhiteSpace(sessionSnapshot.ErrorMessage) &&
                        !string.IsNullOrWhiteSpace(sessionSnapshot.ThreadId))
                    {
                        lock (_sync)
                        {
                            if (_process != process || _stopping)
                            {
                                return;
                            }

                            _pendingSessionSnapshot = sessionSnapshot;
                            SendSessionChildrenRequestLocked(sessionSnapshot.ThreadId);
                        }

                        return;
                    }

                    RaiseSessionSnapshot(sessionSnapshot);
                }
                else if (expectedKind == PendingRequestKind.SessionChildren)
                {
                    CodexSessionSnapshot sessionSnapshot;
                    lock (_sync)
                    {
                        sessionSnapshot = _pendingSessionSnapshot;
                        _pendingSessionSnapshot = null;
                    }

                    if (sessionSnapshot == null)
                    {
                        sessionSnapshot = CreateUnavailableSessionSnapshot("Codex 子任务信息暂不可用");
                    }
                    else if (error != null || !TryParseSubagentSnapshot(result, sessionSnapshot))
                    {
                        sessionSnapshot.SubagentCountAvailable = false;
                    }

                    RaiseSessionSnapshot(sessionSnapshot);
                }

                SendNextPendingRequest(process);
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

        private static bool TryParseSessionSnapshot(
            IDictionary<string, object> result,
            out CodexSessionSnapshot snapshot)
        {
            snapshot = null;
            if (result == null)
            {
                return false;
            }

            IEnumerable data = JsonHelpers.GetValue(result, "data") as IEnumerable;
            if (data == null || data is string)
            {
                return false;
            }

            List<IDictionary<string, object>> threads = new List<IDictionary<string, object>>();
            foreach (object item in data)
            {
                IDictionary<string, object> thread = JsonHelpers.AsObject(item);
                if (thread != null)
                {
                    threads.Add(thread);
                }
            }

            IDictionary<string, object> rootThread = null;
            foreach (IDictionary<string, object> thread in threads)
            {
                if (!IsSubagentThread(thread))
                {
                    rootThread = thread;
                    break;
                }
            }

            if (rootThread == null)
            {
                snapshot = CreateUnavailableSessionSnapshot("该工作区暂无 Codex 任务");
                return true;
            }

            string rootId = JsonHelpers.GetString(rootThread, "id");
            string sessionId = JsonHelpers.GetString(rootThread, "sessionId");
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                sessionId = rootId;
            }

            int subagentCount = 0;
            int activeSubagentCount = 0;
            foreach (IDictionary<string, object> thread in threads)
            {
                if (!IsSubagentThread(thread))
                {
                    continue;
                }

                string childSessionId = JsonHelpers.GetString(thread, "sessionId");
                string parentThreadId = JsonHelpers.GetString(thread, "parentThreadId");
                bool belongsToRoot =
                    (!string.IsNullOrWhiteSpace(sessionId) &&
                     string.Equals(childSessionId, sessionId, StringComparison.Ordinal)) ||
                    (!string.IsNullOrWhiteSpace(rootId) &&
                     string.Equals(parentThreadId, rootId, StringComparison.Ordinal));
                if (!belongsToRoot)
                {
                    continue;
                }

                subagentCount = Math.Min(int.MaxValue, subagentCount + 1);
                if (string.Equals(GetThreadStatus(thread), "active", StringComparison.OrdinalIgnoreCase))
                {
                    activeSubagentCount = Math.Min(int.MaxValue, activeSubagentCount + 1);
                }
            }

            string title = JsonHelpers.GetString(rootThread, "name");
            if (string.IsNullOrWhiteSpace(title))
            {
                title = JsonHelpers.GetString(rootThread, "preview");
            }

            snapshot = new CodexSessionSnapshot
            {
                ThreadId = rootId,
                TaskTitle = SanitizeUiText(title, 120),
                ThreadStatus = GetThreadStatus(rootThread),
                ThreadSource = GetThreadSource(rootThread),
                SubagentCount = subagentCount,
                ActiveSubagentCount = activeSubagentCount,
                SubagentCountAvailable = threads.Count > 1,
                SubagentCountIsLowerBound = JsonHelpers.GetValue(result, "nextCursor") != null,
                RefreshedAtLocal = DateTime.Now
            };
            return true;
        }

        private static bool TryParseSubagentSnapshot(
            IDictionary<string, object> result,
            CodexSessionSnapshot snapshot)
        {
            if (result == null || snapshot == null)
            {
                return false;
            }

            IEnumerable data = JsonHelpers.GetValue(result, "data") as IEnumerable;
            if (data == null || data is string)
            {
                return false;
            }

            int count = 0;
            int activeCount = 0;
            foreach (object item in data)
            {
                IDictionary<string, object> thread = JsonHelpers.AsObject(item);
                if (thread == null || !IsSubagentThread(thread))
                {
                    continue;
                }

                count++;
                if (string.Equals(GetThreadStatus(thread), "active", StringComparison.OrdinalIgnoreCase))
                {
                    activeCount++;
                }
            }

            snapshot.SubagentCount = count;
            snapshot.ActiveSubagentCount = activeCount;
            snapshot.SubagentCountAvailable = true;
            snapshot.SubagentCountIsLowerBound = JsonHelpers.GetValue(result, "nextCursor") != null;
            snapshot.RefreshedAtLocal = DateTime.Now;
            return true;
        }

        private static bool IsSubagentThread(IDictionary<string, object> thread)
        {
            string source = GetThreadSource(thread);
            return (!string.IsNullOrWhiteSpace(source) &&
                    source.IndexOf("subAgent", StringComparison.OrdinalIgnoreCase) >= 0) ||
                   !string.IsNullOrWhiteSpace(JsonHelpers.GetString(thread, "parentThreadId"));
        }

        private static string GetThreadStatus(IDictionary<string, object> thread)
        {
            IDictionary<string, object> status = JsonHelpers.GetObject(thread, "status");
            return SanitizeUiText(JsonHelpers.GetString(status, "type"), 40);
        }

        private static string GetThreadSource(IDictionary<string, object> thread)
        {
            object raw = JsonHelpers.GetValue(thread, "source");
            string source = raw as string;
            IDictionary<string, object> sourceObject = JsonHelpers.AsObject(raw);
            if (string.IsNullOrWhiteSpace(source) && sourceObject != null)
            {
                source = JsonHelpers.GetString(sourceObject, "type");
                if (string.IsNullOrWhiteSpace(source))
                {
                    foreach (KeyValuePair<string, object> item in sourceObject)
                    {
                        source = item.Key;
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(source))
            {
                raw = JsonHelpers.GetValue(thread, "threadSource");
                source = raw as string;
                sourceObject = JsonHelpers.AsObject(raw);
                if (string.IsNullOrWhiteSpace(source) && sourceObject != null)
                {
                    source = JsonHelpers.GetString(sourceObject, "type");
                }
            }

            return SanitizeUiText(source, 48);
        }

        private static string SanitizeUiText(string value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            StringBuilder safe = new StringBuilder(Math.Min(value.Length, maxLength));
            foreach (char character in value.Trim())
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

        private static CodexSessionSnapshot CreateUnavailableSessionSnapshot(string message)
        {
            return new CodexSessionSnapshot
            {
                RefreshedAtLocal = DateTime.Now,
                ErrorMessage = message
            };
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
            _pendingRequestKind = PendingRequestKind.RateLimits;
            _requestPending = true;
            _lastRequestUtc = DateTime.UtcNow;
            try
            {
                SendLocked(request);
            }
            catch
            {
                _requestPending = false;
                _pendingRequestKind = PendingRequestKind.None;
                _pendingSessionSnapshot = null;
                throw;
            }
        }

        private void SendSessionRootRequestLocked()
        {
            if (_writer == null || !_initialized || _requestPending || _sessionWorkspacePaths.Length == 0)
            {
                return;
            }

            Dictionary<string, object> parameters = new Dictionary<string, object>();
            parameters["limit"] = 1;
            parameters["sortKey"] = "recency_at";
            parameters["sortDirection"] = "desc";
            parameters["archived"] = false;
            parameters["useStateDbOnly"] = true;
            parameters["cwd"] = _sessionWorkspacePaths;
            parameters["sourceKinds"] = new string[]
            {
                "cli",
                "vscode",
                "exec",
                "appServer",
                "unknown"
            };

            int id = ++_nextRequestId;
            Dictionary<string, object> request = new Dictionary<string, object>();
            request["id"] = id;
            request["method"] = "thread/list";
            request["params"] = parameters;
            _pendingRequestId = id;
            _pendingRequestKind = PendingRequestKind.SessionRoot;
            _requestPending = true;
            _lastRequestUtc = DateTime.UtcNow;
            try
            {
                SendLocked(request);
            }
            catch
            {
                _requestPending = false;
                _pendingRequestKind = PendingRequestKind.None;
                throw;
            }
        }

        private void SendSessionChildrenRequestLocked(string parentThreadId)
        {
            if (_writer == null || !_initialized || _requestPending || string.IsNullOrWhiteSpace(parentThreadId))
            {
                return;
            }

            Dictionary<string, object> parameters = new Dictionary<string, object>();
            parameters["limit"] = 100;
            parameters["sortKey"] = "recency_at";
            parameters["sortDirection"] = "desc";
            parameters["archived"] = false;
            parameters["useStateDbOnly"] = true;
            parameters["parentThreadId"] = parentThreadId;
            parameters["sourceKinds"] = new string[]
            {
                "subAgent",
                "subAgentReview",
                "subAgentCompact",
                "subAgentThreadSpawn",
                "subAgentOther"
            };

            int id = ++_nextRequestId;
            Dictionary<string, object> request = new Dictionary<string, object>();
            request["id"] = id;
            request["method"] = "thread/list";
            request["params"] = parameters;
            _pendingRequestId = id;
            _pendingRequestKind = PendingRequestKind.SessionChildren;
            _requestPending = true;
            _lastRequestUtc = DateTime.UtcNow;
            try
            {
                SendLocked(request);
            }
            catch
            {
                _requestPending = false;
                _pendingRequestKind = PendingRequestKind.None;
                throw;
            }
        }

        private void SendNextPendingRequest(Process process)
        {
            lock (_sync)
            {
                if (_process != process || _stopping || !_initialized || _requestPending)
                {
                    return;
                }

                if (_sessionRefreshAfterPending && _sessionWorkspacePaths.Length > 0)
                {
                    _sessionRefreshAfterPending = false;
                    SendSessionRootRequestLocked();
                    return;
                }

                if (_refreshAfterPending)
                {
                    _refreshAfterPending = false;
                    SendRateLimitRequestLocked();
                }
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
                _pendingRequestKind = PendingRequestKind.None;
                _pendingSessionSnapshot = null;
                _refreshAfterPending = false;
                _sessionRefreshAfterPending = _sessionWorkspacePaths.Length > 0;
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
            if (!string.IsNullOrWhiteSpace(overridePath))
            {
                LaunchInfo overrideLaunch = ResolveCandidate(overridePath);
                if (overrideLaunch == null)
                {
                    throw new InvalidOperationException(
                        "CODEX_QUOTA_CODEX_PATH must reference an existing local absolute .exe, .cmd, or .bat file.");
                }

                return overrideLaunch;
            }

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string npmRoot = NormalizeAbsoluteDirectory(
                string.IsNullOrEmpty(appData) ? null : Path.Combine(appData, "npm"));
            string npmNative = FindNpmNativeExecutable(npmRoot);
            if (npmNative != null)
            {
                return new LaunchInfo(npmNative, "app-server --stdio");
            }

            string pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] pathEntries = pathValue.Split(new char[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);
            List<string> absolutePathEntries = new List<string>();
            foreach (string rawEntry in pathEntries)
            {
                string entry = NormalizeAbsoluteDirectory(rawEntry);
                if (entry != null)
                {
                    absolutePathEntries.Add(entry);
                }
            }

            foreach (string entry in absolutePathEntries)
            {
                string commandPath = Path.Combine(entry, "codex.cmd");
                if (!File.Exists(commandPath))
                {
                    continue;
                }

                string native = FindNpmNativeExecutable(entry);
                if (native != null)
                {
                    return new LaunchInfo(native, "app-server --stdio");
                }
            }

            foreach (string entry in absolutePathEntries)
            {
                LaunchInfo executableLaunch = ResolveCandidate(Path.Combine(entry, "codex.exe"));
                if (executableLaunch != null)
                {
                    return executableLaunch;
                }
            }

            foreach (string entry in absolutePathEntries)
            {
                LaunchInfo commandLaunch = ResolveCandidate(Path.Combine(entry, "codex.cmd"));
                if (commandLaunch != null)
                {
                    return commandLaunch;
                }
            }

            throw new FileNotFoundException("A trusted Codex executable could not be resolved.");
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
                string expanded = Environment.ExpandEnvironmentVariables(candidate.Trim().Trim('"'));
                if (!IsLocalAbsolutePath(expanded))
                {
                    return null;
                }

                fullPath = Path.GetFullPath(expanded);
            }
            catch
            {
                return null;
            }

            if (!IsLocalAbsolutePath(fullPath) || !File.Exists(fullPath))
            {
                return null;
            }

            string extension = Path.GetExtension(fullPath);
            if (string.Equals(extension, ".cmd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".bat", StringComparison.OrdinalIgnoreCase))
            {
                string native = FindNpmNativeExecutable(Path.GetDirectoryName(fullPath));
                return native != null ? new LaunchInfo(native, "app-server --stdio") : CreateCommandLaunch(fullPath);
            }

            return string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase)
                ? new LaunchInfo(fullPath, "app-server --stdio")
                : null;
        }

        private static LaunchInfo CreateCommandLaunch(string commandPath)
        {
            string systemDirectory = NormalizeAbsoluteDirectory(
                Environment.GetFolderPath(Environment.SpecialFolder.System));
            if (systemDirectory == null)
            {
                return null;
            }

            string commandProcessor = Path.Combine(systemDirectory, "cmd.exe");
            if (!File.Exists(commandProcessor))
            {
                return null;
            }

            string escaped = commandPath.Replace("\"", "\"\"");
            return new LaunchInfo(commandProcessor, "/d /s /c \"\"" + escaped + "\" app-server --stdio\"");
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
                return IsLocalAbsolutePath(fullPath) && Directory.Exists(fullPath) ? fullPath : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsLocalAbsolutePath(string path)
        {
            return !string.IsNullOrEmpty(path) &&
                path.Length >= 3 &&
                char.IsLetter(path[0]) &&
                path[1] == Path.VolumeSeparatorChar &&
                (path[2] == Path.DirectorySeparatorChar || path[2] == Path.AltDirectorySeparatorChar);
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

        private void RaiseSessionSnapshot(CodexSessionSnapshot snapshot)
        {
            EventHandler<CodexSessionSnapshotEventArgs> handler = SessionSnapshotReceived;
            if (handler != null)
            {
                handler(this, new CodexSessionSnapshotEventArgs(snapshot));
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

        private enum PendingRequestKind
        {
            None,
            RateLimits,
            SessionRoot,
            SessionChildren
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
