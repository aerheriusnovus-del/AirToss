using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AirToss.Core;

namespace AirToss
{
    internal static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            using var guard = new Mutex(true, @"Local\" + Wire.Name, out var first);
            if (!first)
            {
                if (!args.Contains("--tray"))
                {
                    try
                    {
                        Wire.Send(new(args.Contains("--exit") ? "exit" : "open")).GetAwaiter().GetResult();
                    }
                    catch (Exception e)
                    {
                        MessageBox.Show(e.Message, "AirToss");
                    }
                }
                return 0;
            }
            if (args.Contains("--exit"))
            {
                return 0;
            }

            ApplicationConfiguration.Initialize();
            L.Initialize(null);
            if (!Wire.IsTestInstance)
            {
                LegacyMigration.MigrateFromWinPodIfNeeded(Wire.Profile);
            }
            try
            {
                using var host = new TrayHost(args.Contains("--tray"));
                Application.Run(host);
                return 0;
            }
            catch (NotSupportedException unsupported) when (unsupported.Message.Contains("schema_version=", StringComparison.Ordinal))
            {
                Environment.ExitCode = 2;
                ShowIncompatibleSchemaDialog(unsupported);
                return 2;
            }
            catch (Exception e)
            {
                MessageBox.Show(e.Message, "AirToss", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Environment.ExitCode = 1;
                return 1;
            }
        }

        static void ShowIncompatibleSchemaDialog(NotSupportedException error)
        {
            string configPath = Path.Combine(Wire.Profile, "config.json");
            try
            {
                if (File.Exists(configPath))
                {
                    var node = JsonNode.Parse(File.ReadAllText(configPath));
                    if (node?["ui_language"]?.GetValue<string>() is { } language)
                        L.SetLanguage(language);
                }
            }
            catch (Exception parseError) when (parseError is System.Text.Json.JsonException or IOException or InvalidOperationException)
            {
            }

            var found = Regex.Match(error.Message, @"schema_version=(\d+)");
            string foundVersion = found.Success ? found.Groups[1].Value : "?";
            string prompt = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                L.Z("检测到更高版本软件写入的配置（schema_version={0}），为保护配置未修改或覆盖原文件。请选择处理方式：\n\n是：打开下载页获取最新版本\n否：备份原配置后退出（原文件重命名为 .bak 保留，下次启动用默认配置）\n取消：保留原文件直接退出"),
                foundVersion);
            var choice = MessageBox.Show(prompt, "AirToss", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button3);
            if (choice == DialogResult.Yes)
            {
                try { Process.Start(new ProcessStartInfo("https://github.com/aerheriusnovus-del/AirToss/releases/latest") { UseShellExecute = true }); }
                catch (Exception launchError) { MessageBox.Show(launchError.Message, "AirToss"); }
            }
            else if (choice == DialogResult.No)
            {
                try
                {
                    string backup = SettingsStore.BackupIncompatibleFile(configPath);
                    MessageBox.Show(
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, L.Z("原配置已安全备份到：\n{0}\n下次启动将使用默认配置。"), backup),
                        "AirToss",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                catch (Exception backupError)
                {
                    MessageBox.Show(backupError.Message, "AirToss");
                }
            }
        }
    }
}


namespace AirToss.Services
{
    internal static class AppPaths
    {
        public static string DataDirectory => AirToss.Wire.Profile;
        public static Action<string>? Diagnostic;
        public static void Log(string message) => Diagnostic?.Invoke(message);
    }
}
