using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

[assembly: AssemblyTitle("Codex Quota Widget")]
[assembly: AssemblyDescription("A live desktop quota widget for Codex")]
[assembly: AssemblyCompany("Local")]
[assembly: AssemblyProduct("Codex Quota Widget")]
[assembly: AssemblyVersion("2.0.0.0")]
[assembly: AssemblyFileVersion("2.0.0.0")]
[assembly: AssemblyInformationalVersion("2.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.7.2", FrameworkDisplayName = ".NET Framework 4.7.2")]

namespace CodexQuotaWidget
{
    internal static class Program
    {
        private const string MutexName = "Local\\CodexQuotaWidget.SingleInstance.v1";
        private const string ActivationEventName = "Local\\CodexQuotaWidget.Activate.v1";

        [STAThread]
        private static void Main(string[] args)
        {
            if (ShouldLaunchCodex(args))
            {
                LaunchCodexDesktop();
            }

            bool createdNew;
            using (Mutex singleInstance = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    SignalExistingInstance();
                    return;
                }

                bool eventCreated;
                using (EventWaitHandle activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationEventName, out eventCreated))
                {
                    WidgetApplication application = new WidgetApplication(activationEvent);
                    application.Run();
                }

                try
                {
                    singleInstance.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // The OS also releases a named mutex when the process exits.
                }
            }
        }

        private static void SignalExistingInstance()
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    using (EventWaitHandle activation = EventWaitHandle.OpenExisting(ActivationEventName))
                    {
                        activation.Set();
                        return;
                    }
                }
                catch (WaitHandleCannotBeOpenedException)
                {
                    Thread.Sleep(120);
                }
            }
        }

        private static bool ShouldLaunchCodex(string[] args)
        {
            if (args == null)
            {
                return false;
            }

            foreach (string argument in args)
            {
                if (string.Equals(argument, "--launch-codex", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static void LaunchCodexDesktop()
        {
            try
            {
                ProcessStartInfo startInfo = new ProcessStartInfo();
                startInfo.FileName = "explorer.exe";
                startInfo.Arguments = "shell:AppsFolder\\OpenAI.Codex_2p2nqsd0c76g0!App";
                startInfo.UseShellExecute = true;
                Process.Start(startInfo);
            }
            catch
            {
                // The quota widget should still start even if Codex activation fails.
            }
        }

    }

    internal sealed class WidgetApplication : Application
    {
        private readonly EventWaitHandle _activationEvent;
        private WidgetWindow _window;
        private bool _ending;

        public WidgetApplication(EventWaitHandle activationEvent)
        {
            _activationEvent = activationEvent;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            DispatcherUnhandledException += UnhandledException;
            SessionEnding += ApplicationSessionEnding;
        }

        protected override void OnStartup(StartupEventArgs eventArgs)
        {
            base.OnStartup(eventArgs);
            WidgetSettings settings = WidgetSettingsStore.Load();
            CodexQuotaProvider provider = new CodexQuotaProvider();
            _window = new WidgetWindow(provider, settings);
            MainWindow = _window;
            _window.Show();

            Thread activationThread = new Thread(WaitForActivation);
            activationThread.IsBackground = true;
            activationThread.Name = "Codex quota activation listener";
            activationThread.Start();
        }

        private void WaitForActivation()
        {
            while (!_ending)
            {
                try
                {
                    _activationEvent.WaitOne();
                    if (_ending)
                    {
                        return;
                    }

                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (_window != null)
                        {
                            _window.ShowWidget();
                        }
                    }));
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }

        private void ApplicationSessionEnding(object sender, SessionEndingCancelEventArgs eventArgs)
        {
            ShutdownWidget();
        }

        protected override void OnExit(ExitEventArgs eventArgs)
        {
            ShutdownWidget();
            base.OnExit(eventArgs);
        }

        private void ShutdownWidget()
        {
            if (_ending)
            {
                return;
            }

            _ending = true;
            if (_window != null)
            {
                _window.Dispose();
                _window = null;
            }

            try
            {
                _activationEvent.Set();
            }
            catch (ObjectDisposedException)
            {
                // Application is already exiting.
            }
        }

        private void UnhandledException(object sender, DispatcherUnhandledExceptionEventArgs eventArgs)
        {
            eventArgs.Handled = true;
            try
            {
                MessageBox.Show(
                    "小工具遇到了意外错误，即将安全退出。请重新启动；如果问题持续，请重新构建最新版。",
                    "Codex 额度",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            finally
            {
                Shutdown(-1);
            }
        }
    }
}
