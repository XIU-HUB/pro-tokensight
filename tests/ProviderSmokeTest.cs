using System;
using System.Threading;

namespace CodexQuotaWidget
{
    internal static class ProviderSmokeTest
    {
        private static int Main()
        {
            using (ManualResetEvent completed = new ManualResetEvent(false))
            using (CodexQuotaProvider provider = new CodexQuotaProvider())
            {
                bool success = false;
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
                    success = true;
                    completed.Set();
                };
                provider.StatusChanged += delegate(object sender, ProviderStatusEventArgs eventArgs)
                {
                    if (eventArgs.IsError)
                    {
                        Console.Error.WriteLine("STATUS " + eventArgs.Message);
                    }
                };

                provider.Start();
                if (!completed.WaitOne(TimeSpan.FromSeconds(65)))
                {
                    Console.Error.WriteLine("FAIL timed out waiting for a Codex quota snapshot");
                    return 2;
                }

                return success ? 0 : 1;
            }
        }
    }
}
