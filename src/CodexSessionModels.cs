using System;

namespace CodexQuotaWidget
{
    internal sealed class CodexSessionSnapshot
    {
        public string ThreadId { get; set; }
        public string TaskTitle { get; set; }
        public string ThreadStatus { get; set; }
        public string ThreadSource { get; set; }
        public int SubagentCount { get; set; }
        public int ActiveSubagentCount { get; set; }
        public bool SubagentCountAvailable { get; set; }
        public bool SubagentCountIsLowerBound { get; set; }
        public DateTime RefreshedAtLocal { get; set; }
        public string ErrorMessage { get; set; }
    }

    internal sealed class CodexSessionSnapshotEventArgs : EventArgs
    {
        public CodexSessionSnapshotEventArgs(CodexSessionSnapshot snapshot)
        {
            Snapshot = snapshot;
        }

        public CodexSessionSnapshot Snapshot { get; private set; }
    }
}
