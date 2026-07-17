using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace CodexQuotaWidget
{
    internal sealed class WidgetSettings
    {
        public bool HasPosition { get; set; }
        public double Left { get; set; }
        public double Top { get; set; }
        public bool AlwaysOnTop { get; set; }
    }

    internal static class WidgetSettingsStore
    {
        private const string StartupValueName = "CodexQuotaWidget";

        public static WidgetSettings Load()
        {
            try
            {
                string path = GetSettingsPath();
                if (!File.Exists(path))
                {
                    return NewDefaults();
                }

                JavaScriptSerializer json = new JavaScriptSerializer();
                WidgetSettings settings = json.Deserialize<WidgetSettings>(File.ReadAllText(path, Encoding.UTF8));
                return settings ?? NewDefaults();
            }
            catch
            {
                return NewDefaults();
            }
        }

        public static void Save(WidgetSettings settings)
        {
            if (settings == null)
            {
                return;
            }

            try
            {
                string path = GetSettingsPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                JavaScriptSerializer json = new JavaScriptSerializer();
                File.WriteAllText(path, json.Serialize(settings), new UTF8Encoding(false));
            }
            catch
            {
                // Position persistence should never prevent the widget from working.
            }
        }

        public static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Run", false))
                {
                    return key != null && key.GetValue(StartupValueName) != null;
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool SetStartupEnabled(bool enabled)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Run", true))
                {
                    if (key == null)
                    {
                        return false;
                    }

                    if (enabled)
                    {
                        string executable = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                        key.SetValue(StartupValueName, "\"" + executable + "\"");
                    }
                    else
                    {
                        key.DeleteValue(StartupValueName, false);
                    }

                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static WidgetSettings NewDefaults()
        {
            WidgetSettings settings = new WidgetSettings();
            settings.AlwaysOnTop = true;
            return settings;
        }

        private static string GetSettingsPath()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "CodexQuotaWidget", "settings.json");
        }
    }
}
