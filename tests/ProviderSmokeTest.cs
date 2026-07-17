using System;
using System.Threading;

namespace CodexQuotaWidget
{
    internal static class ProviderSmokeTest
    {
        private static int Main()
        {
            using (ManualResetEvent quotaCompleted = new ManualResetEvent(false))
            using (ManualResetEvent sessionCompleted = new ManualResetEvent(false))
            using (CodexQuotaProvider provider = new CodexQuotaProvider())
            {
                bool quotaSuccess = false;
                bool sessionSuccess = false;
                provider.SnapshotReceived += delegate(object sender, QuotaSnapshotEventArgs eventArgs)
                {
                    QuotaSnapshot snapshot = eventArgs.Snapshot;
                    int primaryRemaining = snapshot.Primary == null ? -1 : snapshot.Primary.RemainingPercent;
                    int secondaryRemaining = snapshot.Secondary == null ? -1 : snapshot.Secondary.RemainingPercent;
                    Console.WriteLine(
                        "OK plan={0} primaryRemaining={1} secondaryRemaining={2} received={3:O}",
                        snapshot.PlanType ?? "unknown",
                        primaryRemaining,
                        secondaryRemaining,
                        snapshot.ReceivedAtLocal);
                    quotaSuccess = true;
                    quotaCompleted.Set();
                };
                provider.SessionSnapshotReceived += delegate(object sender, CodexSessionSnapshotEventArgs eventArgs)
                {
                    CodexSessionSnapshot snapshot = eventArgs.Snapshot;
                    sessionSuccess = string.IsNullOrWhiteSpace(snapshot.ErrorMessage);
                    Console.WriteLine(
                        "SESSION available={0} subagents={1} active={2}",
                        sessionSuccess,
                        snapshot.SubagentCount,
                        snapshot.ActiveSubagentCount);
                    if (!sessionSuccess)
                    {
                        Console.Error.WriteLine("SESSION STATUS " + snapshot.ErrorMessage);
                    }

                    sessionCompleted.Set();
                };
                provider.StatusChanged += delegate(object sender, ProviderStatusEventArgs eventArgs)
                {
                    if (eventArgs.IsError)
                    {
                        Console.Error.WriteLine("STATUS " + eventArgs.Message);
                    }
                };
                provider.RefreshSessionInfo(Environment.CurrentDirectory);
                provider.Start();
                if (!quotaCompleted.WaitOne(TimeSpan.FromSeconds(65)))
                {
                    Console.Error.WriteLine("FAIL timed out waiting for a Codex quota snapshot");
                    return 2;
                }

                if (!sessionCompleted.WaitOne(TimeSpan.FromSeconds(20)))
                {
                    Console.Error.WriteLine("FAIL timed out waiting for Codex task metadata");
                    return 3;
                }

                return quotaSuccess && sessionSuccess ? 0 : 1;
            }
        }
    }
}
