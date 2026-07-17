using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace CodexQuotaWidget
{
    internal static class OfflineProviderTests
    {
        private static int Main()
        {
            try
            {
                ParsesNamedCodexLimit();
                ParsesLegacyRateLimitShape();
                RejectsSnapshotsWithoutWindows();
                BoundsProtocolLines();
                RejectsUntrustedPathShapes();
                Console.WriteLine("All offline provider tests passed.");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static void ParsesNamedCodexLimit()
        {
            IDictionary<string, object> primary = JsonHelpers.Dictionary(
                "usedPercent", 42,
                "resetsAt", 1735689600L,
                "windowDurationMins", 300L);
            IDictionary<string, object> secondary = JsonHelpers.Dictionary(
                "usedPercent", 75,
                "windowDurationMins", 10080L);
            IDictionary<string, object> credits = JsonHelpers.Dictionary(
                "hasCredits", true,
                "unlimited", false,
                "balance", "12.50");
            IDictionary<string, object> codex = JsonHelpers.Dictionary(
                "limitId", "codex",
                "limitName", "Codex",
                "planType", "pro",
                "primary", primary,
                "secondary", secondary,
                "credits", credits);
            IDictionary<string, object> result = JsonHelpers.Dictionary(
                "rateLimitsByLimitId", JsonHelpers.Dictionary("codex", codex),
                "rateLimitResetCredits", JsonHelpers.Dictionary("availableCount", 3));

            QuotaSnapshot snapshot = Parse(result, true);
            AssertEqual("codex", snapshot.LimitId, "limit id");
            AssertEqual("pro", snapshot.PlanType, "plan type");
            AssertEqual(58, snapshot.Primary.RemainingPercent, "primary remaining percent");
            AssertEqual(25, snapshot.Secondary.RemainingPercent, "secondary remaining percent");
            AssertEqual(300L, snapshot.Primary.WindowDurationMinutes.Value, "primary window duration");
            AssertEqual(true, snapshot.HasCredits, "has credits");
            AssertEqual(false, snapshot.UnlimitedCredits, "unlimited credits");
            AssertEqual("12.50", snapshot.CreditBalance, "credit balance");
            AssertEqual(3, snapshot.ResetCredits, "reset credits");
        }

        private static void ParsesLegacyRateLimitShape()
        {
            IDictionary<string, object> result = JsonHelpers.Dictionary(
                "rateLimits", JsonHelpers.Dictionary(
                    "primary", JsonHelpers.Dictionary("usedPercent", -10),
                    "secondary", JsonHelpers.Dictionary("usedPercent", 150)));

            QuotaSnapshot snapshot = Parse(result, true);
            AssertEqual(100, snapshot.Primary.RemainingPercent, "negative usage clamp");
            AssertEqual(0, snapshot.Secondary.RemainingPercent, "excess usage clamp");
        }

        private static void RejectsSnapshotsWithoutWindows()
        {
            IDictionary<string, object> result = JsonHelpers.Dictionary(
                "rateLimits", JsonHelpers.Dictionary("planType", "pro"));

            Parse(result, false);
        }

        private static void BoundsProtocolLines()
        {
            MethodInfo readMethod = typeof(CodexQuotaProvider).GetMethod(
                "TryReadProtocolLine",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (readMethod == null)
            {
                throw new InvalidOperationException("TryReadProtocolLine was not found.");
            }

            using (MemoryStream stream = new MemoryStream(Encoding.UTF8.GetBytes("hello\r\n")))
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                object[] arguments = { reader, null, false };
                bool hasLine = (bool)readMethod.Invoke(null, arguments);
                AssertEqual(true, hasLine, "normal protocol line exists");
                AssertEqual("hello", arguments[1] as string, "normal protocol line value");
                AssertEqual(false, (bool)arguments[2], "normal protocol line length");
            }

            string oversized = new string('x', (1024 * 1024) + 1) + "\n";
            using (MemoryStream stream = new MemoryStream(Encoding.UTF8.GetBytes(oversized)))
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                object[] arguments = { reader, null, false };
                bool hasLine = (bool)readMethod.Invoke(null, arguments);
                AssertEqual(true, hasLine, "oversized protocol line detected");
                AssertEqual(true, (bool)arguments[2], "oversized protocol line rejected");
            }
        }

        private static void RejectsUntrustedPathShapes()
        {
            MethodInfo pathMethod = typeof(CodexQuotaProvider).GetMethod(
                "IsLocalAbsolutePath",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (pathMethod == null)
            {
                throw new InvalidOperationException("IsLocalAbsolutePath was not found.");
            }

            AssertEqual(false, (bool)pathMethod.Invoke(null, new object[] { "codex.exe" }), "relative path");
            AssertEqual(false, (bool)pathMethod.Invoke(null, new object[] { @"C:codex.exe" }), "drive-relative path");
            AssertEqual(false, (bool)pathMethod.Invoke(null, new object[] { @"\\server\share\codex.exe" }), "UNC path");
            AssertEqual(true, (bool)pathMethod.Invoke(null, new object[] { @"C:\Tools\codex.exe" }), "local absolute path");
        }

        private static QuotaSnapshot Parse(IDictionary<string, object> result, bool expectedSuccess)
        {
            MethodInfo parseMethod = typeof(CodexQuotaProvider).GetMethod(
                "TryParseSnapshot",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (parseMethod == null)
            {
                throw new InvalidOperationException("TryParseSnapshot was not found.");
            }

            using (CodexQuotaProvider provider = new CodexQuotaProvider())
            {
                object[] arguments = { result, null };
                bool success = (bool)parseMethod.Invoke(provider, arguments);
                AssertEqual(expectedSuccess, success, "parse result");

                QuotaSnapshot snapshot = arguments[1] as QuotaSnapshot;
                if (expectedSuccess && snapshot == null)
                {
                    throw new InvalidOperationException("A successful parse returned no snapshot.");
                }
                if (!expectedSuccess && snapshot != null)
                {
                    throw new InvalidOperationException("A failed parse returned a snapshot.");
                }

                return snapshot;
            }
        }

        private static void AssertEqual<T>(T expected, T actual, string name)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new InvalidOperationException(
                    string.Format("{0}: expected {1}, got {2}.", name, expected, actual));
            }
        }
    }
}
