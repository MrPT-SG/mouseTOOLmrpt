using System;
using System.Collections.Generic;
using System.IO;

namespace mouseTOOLmrpt
{
    // /main:mouseTOOLmrpt.ComparisonTests. Only the file created by this test is used.
    internal static class ComparisonTests
    {
        static readonly DateTime Now = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        const string Id = "vid_1532&pid_00e6&mi_03";
        const string Atk = "vid_373b&pid_1278&mi_01";
        const string Scyrox = "vid_395a&pid_0006&mi_02";
        static int checks;

        static string Row(string key, DateTime time, int level, int charging = 0, int dpi = 800, int rate = 2000)
        {
            return key + "\t\t" + time.Ticks + "\t" + level + "\t" + charging + "\t" + dpi + "\t" + rate;
        }

        static List<string> Curve(string key, int step, int first, int second)
        {
            var lines = new List<string>();
            for (int i = 0; i <= 36; i++)
            {
                int drop = Math.Min(i, 18) / first + Math.Max(i - 18, 0) / second;
                lines.Add(Row(key, Now.AddMinutes((i - 36) * 10), 95 - drop * step));
            }
            return lines;
        }

        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }

        static string Read(DeviceInfo device, string path, List<string> rows)
        {
            File.WriteAllLines(path, rows);
            var text = BatteryComparison.Describe(device, path, Now);
            Check(text.Length > 0 && text.Split('\n').Length <= 3, "Compact result");
            return text;
        }

        static void Run(string path)
        {
            var mouse = new DeviceInfo { Kind = "Razer", Id = Id + "#new", Rate = 2000, Dpi = 808 };
            string key = Id + "|2000|0";
            var lines = Curve(Id + "#old|2000|0", 1, 2, 1);
            lines.Add(lines[0]);
            lines.Add("bad line");
            lines.Add(Row(key, Now.AddDays(-31), 100));
            lines.Add(Row(key, Now.AddDays(1), 0));
            lines.Reverse();
            string text = Read(mouse, path, lines);
            Check(text.Contains("有效 6 小时") && text.Contains("3 → 6") && text.Contains("较快"), "Legacy key, time ordering and duplicates");
            Check(Read(mouse, path, Curve(key, 1, 1, 2)).Contains("较慢"), "Slower drain");
            Check(Read(mouse, path, Curve(key, 1, 2, 2)).Contains("差异不明显"), "Equal drain");

            // A mode or charging interval shorter than the gap cutoff must still split the series.
            lines = Curve(key, 1, 2, 1);
            lines.Add(Row(key, Now.AddMinutes(-295), 80, 1));
            lines.Add(Row(Id + "|4000|0", Now.AddMinutes(-235), 80, 0, 800, 4000));
            lines.Add(Row(Id + "|2000|1", Now.AddMinutes(-175), 80));
            lines.Add(Row(key, Now.AddMinutes(-115), 80, 0, 1600));
            text = Read(mouse, path, lines);
            Check(text.Contains("有效 5.3 小时"), "No interpolation through incompatible samples");

            lines = Curve(key, 1, 2, 1);
            lines.RemoveAt(8);
            lines[17] = Row(key, Now.AddMinutes(-180), 2);
            text = Read(mouse, path, lines);
            Check(text.Contains("有效 5.3 小时"), "Gap, outlier and subsequent rebound");
            Check(!Read(mouse, path, Curve(Id + "|1000|0", 1, 2, 1)).Contains("→"), "Reject another polling rate");
            Check(!Read(mouse, path, Curve("other|2000|0", 1, 2, 1)).Contains("→"), "Reject another hardware model");
            Read(mouse, path, Curve(key, 1, 2, 1));
            Check(!BatteryComparison.Describe(mouse, path, Now.AddDays(31)).Contains("→"), "Ignore stale samples");
            Check(!BatteryComparison.Describe(mouse, path, Now.AddDays(-1)).Contains("→"), "Ignore future samples");

            mouse.Kind = "ATK"; mouse.Id = Atk; mouse.SensorMode = 2; mouse.BatteryStep = 5;
            mouse.HwId = "atk:01361e";
            string atkKey = Atk + "~atk:01361e|2000|2";
            Check(Read(mouse, path, Curve(atkKey, 5, 12, 12)).Contains("每档 5%"), "Coarse steps need sufficient discharge");
            Check(Read(mouse, path, Curve(atkKey, 5, 4, 2)).Contains("较快"), "Coarse readings with enough evidence");
            Check(!Read(mouse, path, Curve(Atk + "|2000|2", 5, 4, 2)).Contains("→"), "No ATK fingerprint");
            mouse.HwId = "atk:013d17";
            Check(!Read(mouse, path, Curve(atkKey, 5, 4, 2)).Contains("→"), "Different ATK fingerprint");
            mouse.Kind = "Scyrox"; mouse.Id = Scyrox; mouse.SensorMode = 1; mouse.K20 = 1;
            Check(Read(mouse, path, Curve(Scyrox + "|2000|2", 5, 4, 2)).Contains("→"), "20K mode");
            mouse.K20 = 0;
            Check(!Read(mouse, path, Curve(Scyrox + "|2000|2", 5, 4, 2)).Contains("→"), "Do not merge ordinary and 20K modes");
            Check(!Read(mouse, path, new List<string>()).Contains("→"), "Empty file");
            mouse.Kind = "Darmo"; mouse.Id = "vid_1915&pid_072d&mi_03"; mouse.SensorMode = -1; mouse.BatteryStep = 1;
            Check(Read(mouse, path, Curve(mouse.Id + "|2000|0", 1, 2, 1)).Contains("未区分电竞模式"), "Missing historical mode");
        }

        public static int Main()
        {
            string path = Path.GetTempFileName();
            try
            {
                Run(path);
                Console.WriteLine("Comparison tests passed ({0} checks).", checks);
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
            finally { File.Delete(path); }
        }
    }
}
