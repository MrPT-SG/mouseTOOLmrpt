using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace mouseTOOLmrpt
{
    // Compile with PortableConfig.cs and /main:mouseTOOLmrpt.PortableTests.
    internal static class PortableTests
    {
        static int checks;

        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
            checks++;
        }

        static void Reject(Action action, string message)
        {
            try { action(); }
            catch (IOException) { checks++; return; }
            throw new InvalidOperationException("Unexpected success: " + message);
        }

        static void Picture(string file, Color color)
        {
            using (var b = new Bitmap(8, 8))
            {
                b.SetPixel(1, 2, color);
                b.Save(file, ImageFormat.Png);
            }
        }

        static void Test(string root)
        {
            string src = Directory.CreateDirectory(Path.Combine(root, "src")).FullName;
            string dst = Directory.CreateDirectory(Path.Combine(root, "dst")).FullName;
            string zip = Path.Combine(root, "bundle.zip"), empty = Path.Combine(root, "empty.zip");
            string oldIni = Path.Combine(dst, "avatar.ini"), history = Path.Combine(dst, "battery-history.txt");
            string gain = Path.Combine(dst, "dpi-gain.ini");
            string cache = Path.Combine(dst, "atk-models.ini"), models = Path.Combine(dst, "models.ini");
            string photo = Path.Combine(root, "identical.png");
            PortableConfig.ExportFrom(dst, empty);
            Picture(photo, Color.Blue);
            Picture(Path.Combine(src, "identical.png"), Color.Red);
            Picture(Path.Combine(src, "excluded.png"), Color.Green);
            File.WriteAllText(Path.Combine(src, "avatar.ini"), "; " + root + "\nx1=identical.png\na9=" + photo +
                              "\ndefault=identical.png\nsize=42\nv12l=#123456\n");
            File.WriteAllText(Path.Combine(src, "models.ini"), "[atk:01361e]\nname=测试鼠标\n");
            File.WriteAllText(Path.Combine(src, "refresh.ini"), "period=120");
            File.WriteAllText(Path.Combine(src, "dpi-gain.ini"), "gain=8.88\n");
            File.WriteAllText(Path.Combine(src, "battery-history.txt"), "sample|1000|0\t\t639000000000000000\t82\t0\t800\t1000\n");
            File.WriteAllText(Path.Combine(src, "atk-models.ini"), "do not export");
            File.WriteAllText(Path.Combine(src, "mouseTOOLmrpt.exe"), "placeholder");
            PortableConfig.ExportFrom(src, zip);
            PortableConfig.ExportFrom(src, zip);
            Reject(() => PortableConfig.ExportFrom(src, Path.Combine(src, "mouseTOOLmrpt.exe")), "Overwrite executable");
            Reject(() => PortableConfig.ExportFrom(src, Path.Combine(src, "avatar.ini")), "Overwrite config");
            Reject(() => PortableConfig.ExportFrom(src, Path.Combine(src, "models.ini:stream.zip")), "Alternate stream");
            using (var file = File.OpenRead(zip))
            using (var z = new ZipArchive(file, ZipArchiveMode.Read))
            {
                Check(z.Entries.Count == 8, "Only selected files and two images");
                Check(z.Entries.Count(e => e.Name.EndsWith(".png")) == 2, "Images deduplicated");
                Check(z.GetEntry("mouseTOOLmrpt.exe") == null && z.GetEntry("atk-models.ini") == null, "No programs or cache");
                using (var r = new StreamReader(z.GetEntry("dpi-gain.ini").Open()))
                    Check(r.ReadToEnd().Trim() == "gain=8.88", "Y DPI gain exported");
                using (var r = new StreamReader(z.GetEntry("avatar.ini").Open()))
                    Check(!r.ReadToEnd().Contains(root), "No local avatar paths");
            }
            File.WriteAllText(cache, "keep");
            File.WriteAllText(models, "name=original");
            File.WriteAllText(oldIni, "default=#CEDDEE\n");
            File.WriteAllText(Path.Combine(dst, "dpi-stages.ini"), "[old]\nsplit=1");
            File.WriteAllText(gain, "gain=4.25\n");
            File.WriteAllText(history, "old history");
            using (File.Open(history, FileMode.Open, FileAccess.Read, FileShare.Read))
                Reject(() => PortableConfig.ImportInto(dst, zip), "Locked history");
            Check(File.ReadAllText(models) == "name=original" && File.Exists(Path.Combine(dst, "dpi-stages.ini")) &&
                File.ReadAllText(gain).Contains("4.25"), "Replaced and removed files restored");
            Check(!File.Exists(Path.Combine(dst, "refresh.ini")) && Directory.GetFiles(dst, "*.png").Length == 0, "New files rolled back");
            string backup = PortableConfig.ImportInto(dst, zip);
            Check(File.Exists(backup) && File.ReadAllText(history).StartsWith("sample|1000|0"), "History replaced and backed up");
            Check(File.ReadAllText(gain).Contains("8.88"), "Y DPI gain imported");
            Check(File.ReadAllText(cache) == "keep" && !File.Exists(Path.Combine(dst, "dpi-stages.ini")), "Optional file removed, cache retained");
            Check(File.ReadAllText(models).Contains("测试鼠标") && File.ReadAllText(Path.Combine(dst, "refresh.ini")) == "period=120", "Settings restored");
            string[] lines = File.ReadAllLines(oldIni);
            foreach (string key in new[] { "x1", "a9", "default" })
            {
                string name = lines.First(line => line.StartsWith(key + " = ")).Split('=')[1].Trim();
                using (var bitmap = new Bitmap(Path.Combine(dst, name)))
                    Check(bitmap.GetPixel(1, 2).ToArgb() == (key == "a9" ? Color.Blue : Color.Red).ToArgb(), "Portable image " + key);
            }
            PortableConfig.ImportInto(dst, zip);
            Check(Directory.GetFiles(dst, "*.png").Length == 2, "Reimport reuses existing images");
            string oldName = lines.First(line => line.StartsWith("a9 = ")).Split('=')[1].Trim();
            string sameName = Path.Combine(dst, oldName);
            Picture(sameName, Color.Green);
            PortableConfig.ImportInto(dst, zip);
            string renamed = File.ReadAllLines(oldIni).First(line => line.StartsWith("a9 = ")).Split('=')[1].Trim();
            using (var prior = new Bitmap(sameName))
            using (var fresh = new Bitmap(Path.Combine(dst, renamed)))
                Check(renamed != oldName && prior.GetPixel(1, 2).ToArgb() == Color.Green.ToArgb() &&
                      fresh.GetPixel(1, 2).ToArgb() == Color.Blue.ToArgb(), "Edited image retained, references remapped");
            PortableConfig.ImportInto(dst, backup);
            Check(File.ReadAllText(history) == "old history" && File.ReadAllText(oldIni).Contains("#CEDDEE") &&
                File.ReadAllText(gain).Contains("4.25"), "Backup can be imported");
            foreach (string entry in new[] { "../outside", "C:/other", "data/img.png", "mouseTOOLmrpt.exe", "atk-models.ini", "models.ini" })
            {
                string bad = Path.Combine(root, Guid.NewGuid().ToString("N") + ".zip");
                File.Copy(zip, bad);
                using (var s = File.Open(bad, FileMode.Open, FileAccess.ReadWrite))
                using (var z = new ZipArchive(s, ZipArchiveMode.Update)) z.CreateEntry(entry);
                Reject(() => PortableConfig.ImportInto(dst, bad), entry);
            }
            using (var s = File.Open(zip, FileMode.Open, FileAccess.ReadWrite))
            using (var z = new ZipArchive(s, ZipArchiveMode.Update)) z.GetEntry("battery-history.txt").Delete();
            Reject(() => PortableConfig.ImportInto(dst, zip), "Missing history with inconsistent manifest");
            Check(File.ReadAllText(history) == "old history" && !File.Exists(Path.Combine(root, "outside")), "Invalid archives never installed");
            byte[] previous = File.ReadAllBytes(zip);
            File.WriteAllText(Path.Combine(src, "avatar.ini"), "a9=missing.png");
            Reject(() => PortableConfig.ExportFrom(src, zip), "Missing image");
            File.WriteAllText(Path.Combine(src, "avatar.ini"), "a9=mouseTOOLmrpt.exe");
            Reject(() => PortableConfig.ExportFrom(src, zip), "Invalid image extension");
            File.WriteAllText(Path.Combine(src, "avatar.ini"), "a9=photo.png");
            File.WriteAllText(Path.Combine(src, "photo.png"), "not a PNG");
            Reject(() => PortableConfig.ExportFrom(src, zip), "Invalid image content");
            File.WriteAllText(Path.Combine(src, "models.ini"), new string('a', 1024 * 1024 + 1));
            Reject(() => PortableConfig.ExportFrom(src, zip), "Oversized settings");
            Check(previous.SequenceEqual(File.ReadAllBytes(zip)), "Failed export preserved prior archive");
            PortableConfig.ImportInto(dst, empty);
            Check(!File.Exists(history) && !File.Exists(oldIni) && File.ReadAllText(cache) == "keep", "Empty settings");
            Check(!Directory.GetFiles(dst).Any(f => f.EndsWith(".tmp") || f.EndsWith(".old")), "Clean staging area");
        }

        static void Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "mouseTOOLmrpt-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try { Test(root); Console.WriteLine("PortableConfig checks passed: " + checks); }
            finally
            {
                foreach (string dir in new[] { Path.Combine(root, "src"), Path.Combine(root, "dst"), root })
                    if (Directory.Exists(dir))
                    {
                        foreach (string file in Directory.GetFiles(dir)) File.Delete(file);
                        Directory.Delete(dir);
                    }
            }
        }
    }
}
