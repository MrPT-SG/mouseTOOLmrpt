using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace mouseTOOLmrpt
{
    // Offline. Compile with mouseTOOLmrpt.cs and /main:mouseTOOLmrpt.TrendTests.
    internal static class TrendTests
    {
        const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        static int checks;

        static FieldInfo Field(string name)
        {
            return typeof(BatteryTrend).GetField(name, PrivateStatic);
        }

        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
            checks++;
        }

        static DeviceInfo Device(string id)
        {
            return new DeviceInfo { Id = id, Level = 50, Rate = 1000, Ok = true };
        }

        static void CacheTests(string path)
        {
            const string key = "sample|1000|0";
            var mouse = Device("sample");
            // Flat, old readings cannot produce a new estimate.
            using (var file = new StreamWriter(path))
                for (int i = 0; i < 6; i++)
                    file.WriteLine(key + "\t\t" + DateTime.UtcNow.AddMinutes(-90 + 5 * i).Ticks + "\t50\t0\t800\t1000");
            BatteryTrend.Preload();
            var cache = (IDictionary)Field("fcCache").GetValue(null);
            var seed = typeof(BatteryTrend).GetMethod("CacheFc", PrivateStatic);
            var estimate = new BatteryTrend.LifeForecast { Has = true, Min = 8, Max = 8 };
            long original = DateTime.UtcNow.AddMinutes(-19).Ticks;
            seed.Invoke(null, new object[] { key, 0L, mouse, estimate, original });
            mouse.Level = 49;
            Check(BatteryTrend.Forecast(mouse).Min == 8, "Reuse a recent estimate within one step");
            var entry = cache[key];
            var created = entry.GetType().GetField("Created");
            Check((long)created.GetValue(entry) == original, "Repaint must not renew the estimate");
            created.SetValue(entry, DateTime.UtcNow.AddMinutes(-21).Ticks);
            Check(!BatteryTrend.Forecast(mouse).Has, "Hard expiry overrides the 60-second cache");

            seed.Invoke(null, new object[] { key, 0L, mouse, estimate, original });
            seed.Invoke(null, new object[] { "second|1000|0", 0L, mouse, estimate, original });
            mouse.Charge = 1;
            mouse.Rate = 2000;
            mouse.Cached = true;
            BatteryTrend.Observe(new List<DeviceInfo> { mouse });
            Check(!cache.Contains(key) && cache.Contains("second|1000|0"), "Charging invalidates only this model across rates");
            mouse.Charge = 0;
            mouse.Rate = 1000;
            mouse.Cached = false;
            Check(!BatteryTrend.Forecast(mouse).Has, "No stale prediction after charging");
        }

        static void Append(string id)
        {
            BatteryTrend.Observe(new List<DeviceInfo> { Device(id) });
            BatteryTrend.Flush();
        }

        static void StorageTests(string path)
        {
            string padding = new string('x', 513 * 1024) + "\r\n";
            File.AppendAllText(path, padding);
            Append("first");
            Check(File.Exists(path + ".bak") && new FileInfo(path).Length < padding.Length, "Initial compaction");
            Check(File.ReadAllText(path).Contains("first|1000|0\t\t"), "Preserve appended samples");
            File.AppendAllText(path, padding);
            Append("second");
            Check(new FileInfo(path).Length > padding.Length, "Large file should not compact every flush");
            Check(File.ReadAllText(path).Contains("second|1000|0\t\t"), "Append during cooldown");

            // A directory in the backup slot makes replacement fail on purpose.
            File.Delete(path + ".bak");
            Directory.CreateDirectory(path + ".bak");
            File.WriteAllText(Path.Combine(path + ".bak", "keep"), "occupied");
            Field("nextCompact").SetValue(null, DateTime.MinValue);
            string before = File.ReadAllText(path);
            Append("third");
            string after = File.ReadAllText(path);
            Check(after.StartsWith(before, StringComparison.Ordinal) && after.Contains("third|1000|0\t\t"),
                "Failed replacement must preserve original history and latest append");
            Check((DateTime)Field("nextCompact").GetValue(null) > DateTime.UtcNow, "Throttle failed attempts");
            Check(Directory.GetFiles(Path.GetDirectoryName(path), "*.tmp").Length == 0, "Remove temporary files");
        }

        public static int Main()
        {
            string dir = Path.Combine(Path.GetTempPath(), "mouseTOOLmrpt-Trend-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "history.txt");
                // Redirect before any load, observation, or flush. Never use the installation directory.
                Field("FilePath").SetValue(null, path);
                Check((string)Field("FilePath").GetValue(null) == path, "Redirect history to private temporary directory");
                CacheTests(path);
                StorageTests(path);
                Console.WriteLine("Trend tests passed ({0} checks).", checks);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }
    }
}
