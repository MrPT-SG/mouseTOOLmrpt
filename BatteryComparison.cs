using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace mouseTOOLmrpt
{
    // A read-only comparison of observed discharge rates. No elapsed time is
    // attributed to a gap, charging, or time spent at a different setting.
    internal static class BatteryComparison
    {
        const long Minute = TimeSpan.TicksPerMinute;
        const string NoData = "近 30 天暂无可比较的放电记录。";

        public static string Describe(DeviceInfo device)
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "battery-history.txt");
            return Describe(device, path, DateTime.UtcNow);
        }

        // Match the model identity used in BatteryTrend, including legacy USB instance suffixes.
        static string Model(string id)
        {
            int pos = id.IndexOf('#');
            return pos < 0 ? id : id.Substring(0, pos);
        }

        internal static string Describe(DeviceInfo device, string path, DateTime utcNow)
        {
            if (device == null || device.Unknown || string.IsNullOrEmpty(device.Id)) return NoData;
            if (device.Rate <= 0) return "请先刷新鼠标回报率，再比较历史耗电。";
            string model = Model(device.Id);
            if (device.Kind == "ATK")
            {
                string id = device.HwId;
                if (string.IsNullOrEmpty(id) || !id.StartsWith("atk:", StringComparison.OrdinalIgnoreCase)
                    || id.Length != 10 || !id.Substring(4).All(Uri.IsHexDigit))
                    return "尚未识别 ATK 型号，暂不合并历史记录。";
                model += "~" + id;
            }
            if ((device.Kind == "ATK" && device.SensorMode < 0)
                || (device.Kind == "Scyrox" && device.K20 != 1 && (device.SensorMode < 0 || (device.SensorMode == 1 && device.K20 < 0))))
                return "请先刷新传感器模式，再比较历史耗电。";
            int mode = device.Kind == "Scyrox" && device.K20 == 1 ? 2 : Math.Max(0, device.SensorMode);
            string rateKey = device.Rate.ToString(CultureInfo.InvariantCulture);
            string modeKey = mode.ToString(CultureInfo.InvariantCulture);
            var samples = new SortedDictionary<long, int>();
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file))
                {
                    long oldest = utcNow.AddDays(-30).Ticks;
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        string[] c = line.Split('\t');
                        if (c.Length < 7) continue;
                        string[] key = c[0].Split('|');
                        long t;
                        if (key.Length != 3 || !model.Equals(Model(key[0]), StringComparison.OrdinalIgnoreCase)
                            || !long.TryParse(c[2], out t) || t < oldest || t > utcNow.Ticks) continue;
                        // Keep incompatible rows as boundaries, even when the switch lasted only minutes.
                        int level, dpi, rate, old;
                        if (key[1] != rateKey || key[2] != modeKey || c[4] != "0"
                            || !int.TryParse(c[6], out rate) || rate != device.Rate
                            || !int.TryParse(c[5], out dpi) || dpi < 0 || (device.Dpi > 0 && dpi > 0
                                && Math.Abs(dpi - device.Dpi) > Math.Max(50, device.Dpi / 20))
                            || !int.TryParse(c[3], out level) || level < 0 || level > 100)
                            level = -1;
                        if (samples.TryGetValue(t, out old) && old != level) level = -1;
                        samples[t] = level;
                    }
                }
            }
            catch (FileNotFoundException) { return NoData; }
            catch (DirectoryNotFoundException) { return NoData; }
            catch (IOException) { return "暂时无法读取电量历史，请稍后再试。"; }
            catch (UnauthorizedAccessException) { return "无法读取电量历史，请检查文件权限。"; }
            return Compare(samples.ToArray(), device.Rate, Math.Max(1, device.BatteryStep), device.Kind == "Darmo" && device.SensorMode < 0);
        }

        struct Interval { public long Ticks; public int Drop; }

        static string Compare(KeyValuePair<long, int>[] points, int rate, int step, bool missingMode)
        {
            var intervals = new List<Interval>();
            int first = 0;
            for (int i = 1; i <= points.Length; i++)
            {
                var last = points[i - 1];
                if (i < points.Length && points[i].Key - last.Key <= 12 * Minute
                    && points[i].Value >= 0 && points[i].Value <= last.Value
                    && last.Value - points[i].Value <= step) continue;

                // Include flat stretches so that frequent sampling or rounding to 5% does not inflate consumption.
                long span = last.Key - points[first].Key;
                if (i - first >= 3 && span >= 20 * Minute && points[first].Value - last.Value <= 40 * (span / (double)TimeSpan.TicksPerHour))
                    for (int j = first + 1; j < i; j++)
                        intervals.Add(new Interval { Ticks = points[j].Key - points[j - 1].Key, Drop = points[j - 1].Value - points[j].Value });
                first = i;
            }
            if (intervals.Count == 0) return "近 30 天同档放电记录不足。\n需要连续 20 分钟以上的有效读数。";

            // Divide at the nearest observation to half the actual, rather than calendar, time.
            long total = intervals.Sum(x => x.Ticks), early = 0;
            int earlyDrop = 0, lateDrop = 0;
            bool later = false;
            foreach (var x in intervals)
            {
                if (!later && 2 * early + x.Ticks <= total) { early += x.Ticks; earlyDrop += x.Drop; }
                else { later = true; lateDrop += x.Drop; }
            }
            double a = early / (double)TimeSpan.TicksPerHour, b = (total - early) / (double)TimeSpan.TicksPerHour;
            string duration = a + b < 1 ? Math.Round(total / (double)Minute) + " 分钟"
                : (a + b).ToString("0.#", CultureInfo.InvariantCulture) + " 小时";
            string head = "近 30 天 · " + rate + " Hz · 有效 " + duration + "\n";
            if (missingMode || a < 1 || b < 1 || Math.Min(earlyDrop, lateDrop) < 2 * step)
            {
                string reason = missingMode ? "历史未区分电竞模式，暂不比较前后耗电。"
                    : step > 1 ? "每档 " + step + "%，暂不足以比较前后耗电。" : "有效放电记录还不足以比较前后耗电。";
                return head + "累计下降 " + (earlyDrop + lateDrop) + " 个百分点。\n" + reason;
            }

            double before = earlyDrop / a, after = lateDrop / b;
            double tolerance = Math.Max(before * 0.25, step / a + step / b);
            string left = Speed(before, step), right = Speed(after, step);
            string result = left == right || Math.Abs(after - before) <= tolerance ? "历史差异不明显" : after > before ? "后段耗电较快" : "后段耗电较慢";
            return head + "前后段每小时约降 " + left + " → " + right + " 个百分点\n"
                + result + "，使用强度也会影响耗电。";
        }

        static string Speed(double value, int step)
        {
            double unit = step > 1 ? 0.5 : 0.1;
            return value < unit ? "<" + unit.ToString(CultureInfo.InvariantCulture)
                : (Math.Round(value / unit) * unit).ToString("0.#", CultureInfo.InvariantCulture);
        }
    }
}
