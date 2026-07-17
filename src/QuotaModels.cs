using System;

namespace CodexQuotaWidget
{
    internal sealed class RateLimitWindow
    {
        public int UsedPercent { get; set; }
        public long? ResetsAtUnix { get; set; }
        public long? WindowDurationMinutes { get; set; }

        public int RemainingPercent
        {
            get
            {
                int remaining = 100 - UsedPercent;
                return Math.Max(0, Math.Min(100, remaining));
            }
        }

        public DateTime? ResetTimeLocal
        {
            get
            {
                if (!ResetsAtUnix.HasValue)
                {
                    return null;
                }

                try
                {
                    return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                        .AddSeconds(ResetsAtUnix.Value)
                        .ToLocalTime();
                }
                catch (ArgumentOutOfRangeException)
                {
                    return null;
                }
            }
        }
    }

    internal sealed class QuotaSnapshot
    {
        public string LimitId { get; set; }
        public string LimitName { get; set; }
        public string PlanType { get; set; }
        public RateLimitWindow Primary { get; set; }
        public RateLimitWindow Secondary { get; set; }
        public bool HasCredits { get; set; }
        public bool UnlimitedCredits { get; set; }
        public string CreditBalance { get; set; }
        public int ResetCredits { get; set; }
        public DateTime ReceivedAtLocal { get; set; }
    }

    internal sealed class ProviderStatusEventArgs : EventArgs
    {
        public ProviderStatusEventArgs(string message, bool isError)
        {
            Message = message;
            IsError = isError;
        }

        public string Message { get; private set; }
        public bool IsError { get; private set; }
    }

    internal sealed class QuotaSnapshotEventArgs : EventArgs
    {
        public QuotaSnapshotEventArgs(QuotaSnapshot snapshot)
        {
            Snapshot = snapshot;
        }

        public QuotaSnapshot Snapshot { get; private set; }
    }
}
