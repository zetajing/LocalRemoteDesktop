using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using LocalRemoteDesktop.Capture;
using LocalRemoteDesktop.Models;

namespace LocalRemoteDesktop.Utils
{
    /// <summary>
    /// 用户配置，保存在程序目录 settings.ini（简单 key=value，方便现场查看和修改）。
    /// 画质模式与显示比例在控制端修改后立即持久化；旧版兼容 JPEG 质量供主窗口和旧控制端使用。
    /// </summary>
    internal sealed class AppSettings
    {
        internal ImageQualityMode QualityMode { get; set; } = ImageQualityMode.HighDefinition;
        internal int SmoothJpegQuality { get; set; } = 80;
        internal int HighJpegQuality { get; set; } = ScreenCapture.DefaultHighJpegQuality;
        internal int LegacyJpegQuality { get; set; } = ScreenCapture.DefaultJpegQuality;
        internal int StaticRefreshMilliseconds { get; set; } = ScreenCapture.DefaultStaticRefreshMilliseconds;
        // 清晰度优先：新安装默认 1:1 物理像素，避免高分屏上默认放大导致文字发虚。
        internal string DisplayScale { get; set; } = "1:1";

        private static readonly string StorePath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "settings.ini");

        internal int GetRequestedJpegQuality()
        {
            if (QualityMode == ImageQualityMode.Smooth)
                return SmoothJpegQuality;
            if (QualityMode == ImageQualityMode.HighDefinition)
                return HighJpegQuality;
            return 0;
        }

        internal static AppSettings Load()
        {
            var settings = new AppSettings();
            try
            {
                if (!File.Exists(StorePath))
                    return settings;
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in File.ReadAllLines(StorePath))
                {
                    int separator = line.IndexOf('=');
                    if (separator <= 0)
                        continue;
                    string key = line.Substring(0, separator).Trim();
                    string value = line.Substring(separator + 1).Trim();
                    if (key.Length > 0)
                        values[key] = value;
                }
                Apply(settings, values);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is ArgumentException || ex is FormatException)
            {
                FrameDiagnostics.RecordEvent("读取 settings.ini 失败，使用默认画质配置：" + ex.Message);
            }
            return settings;
        }

        private static void Apply(AppSettings settings, Dictionary<string, string> values)
        {
            string text;
            if (values.TryGetValue("QualityMode", out text))
            {
                if (string.Equals(text, "smooth", StringComparison.OrdinalIgnoreCase))
                    settings.QualityMode = ImageQualityMode.Smooth;
                else if (string.Equals(text, "lossless", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(text, "original", StringComparison.OrdinalIgnoreCase))
                    settings.QualityMode = ImageQualityMode.Lossless;
                else if (string.Equals(text, "hd", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(text, "high", StringComparison.OrdinalIgnoreCase))
                    settings.QualityMode = ImageQualityMode.HighDefinition;
            }
            settings.SmoothJpegQuality = ReadQuality(values, "SmoothJpegQuality", settings.SmoothJpegQuality);
            settings.HighJpegQuality = ReadQuality(values, "HighJpegQuality", settings.HighJpegQuality);
            settings.LegacyJpegQuality = ReadQuality(values, "LegacyJpegQuality", settings.LegacyJpegQuality);
            if (values.TryGetValue("StaticRefreshMilliseconds", out text) &&
                int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int wait))
                settings.StaticRefreshMilliseconds = Math.Max(0, Math.Min(5000, wait));
            if (values.TryGetValue("DisplayScale", out text))
            {
                string normalized = NormalizeDisplayScale(text);
                if (normalized != null)
                    settings.DisplayScale = normalized;
            }
            // 旧版本默认 fit 且没有配置版本号时迁移到 1:1；用户显式选择过的 fit 会在下次保存后带版本号保留。
            if (!values.ContainsKey("SettingsVersion") && settings.DisplayScale == "fit")
                settings.DisplayScale = "1:1";
        }

        private static int ReadQuality(Dictionary<string, string> values, string key, int fallback)
        {
            if (values.TryGetValue(key, out string text) &&
                int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int quality))
                return Math.Max(10, Math.Min(100, quality));
            return fallback;
        }

        internal static string NormalizeDisplayScale(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;
            string text = value.Trim().ToLowerInvariant();
            if (text == "1:1" || text == "one-to-one")
                return "1:1";
            if (text == "fit" || text == "hd" || text == "75" || text == "100" ||
                text == "125" || text == "150" || text == "200")
                return text;
            return null;
        }

        internal bool Save()
        {
            string temp_path = StorePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string mode = QualityMode == ImageQualityMode.Smooth ? "smooth" :
                    QualityMode == ImageQualityMode.Lossless ? "lossless" : "hd";
                var lines = new[]
                {
                    "SettingsVersion=2",
                    "QualityMode=" + mode,
                    "SmoothJpegQuality=" + SmoothJpegQuality.ToString(CultureInfo.InvariantCulture),
                    "HighJpegQuality=" + HighJpegQuality.ToString(CultureInfo.InvariantCulture),
                    "LegacyJpegQuality=" + LegacyJpegQuality.ToString(CultureInfo.InvariantCulture),
                    "StaticRefreshMilliseconds=" + StaticRefreshMilliseconds.ToString(CultureInfo.InvariantCulture),
                    "DisplayScale=" + DisplayScale,
                };
                // 先写同目录临时文件再原子替换，避免多个窗口并发保存时互相截断。
                File.WriteAllLines(temp_path, lines, new System.Text.UTF8Encoding(false));
                if (File.Exists(StorePath))
                    File.Replace(temp_path, StorePath, null);
                else
                    File.Move(temp_path, StorePath);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is PlatformNotSupportedException)
            {
                FrameDiagnostics.RecordEvent("保存 settings.ini 失败：" + ex.Message);
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(temp_path))
                        File.Delete(temp_path);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine("清理配置临时文件失败：" + ex.Message);
                }
            }
        }
    }
}
