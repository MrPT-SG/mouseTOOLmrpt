using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace mouseTOOLmrpt
{
    internal static class PortableConfig
    {
        // 仅替换这五个文件。头像以内容命名，先部署图片、最后提交映射。
        static readonly string[] Files = { "models.ini", "dpi-stages.ini", "dpi-gain.ini", "refresh.ini", "battery-history.txt", "avatar.ini" };
        // 保留旧版 ZIP 标识，确保已导出的配置仍可导入。
        const string Manifest = "MouseBattery-v1.txt";
        const int MB = 1024 * 1024, TotalLimit = 64 * MB, MaxImages = 64;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        static readonly Regex ImageName = new Regex(@"\Amb-avatar-[0-9a-f]{64}\.png\z");

        public static void Export(string zipPath)
        {
            ExportFrom(AppDomain.CurrentDomain.BaseDirectory, zipPath);
        }

        // 调用方须先确认覆盖历史、停止读写并刷新历史文件。
        public static string Import(string zipPath)
        {
            return ImportInto(AppDomain.CurrentDomain.BaseDirectory, zipPath);
        }

        static string ZipPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidDataException("请选择 .zip 配置包。");
            path = Path.GetFullPath(path);
            if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase) ||
                path.IndexOf(':', Path.GetPathRoot(path).Length) >= 0 || Directory.Exists(path) ||
                (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
                throw new InvalidDataException("请选择普通的 .zip 配置包文件。");
            return path;
        }

        static int Limit(string name)
        {
            if (name == Manifest) return 16384;
            if (name == "battery-history.txt") return 32 * MB;
            if (Files.Contains(name)) return MB;
            if (ImageName.IsMatch(name)) return 8 * MB;
            throw new InvalidDataException("配置包包含未允许的文件或路径。");
        }

        static byte[] Read(Stream input, long length, int limit)
        {
            if (length < 0 || length > limit) throw new InvalidDataException("配置文件、头像或配置包过大。");
            var bytes = new byte[(int)length];
            int pos = 0;
            while (pos < bytes.Length)
            {
                int n = input.Read(bytes, pos, bytes.Length - pos);
                if (n <= 0) throw new InvalidDataException("配置包中的文件不完整。");
                pos += n;
            }
            if (input.ReadByte() != -1) throw new InvalidDataException("配置包中的文件长度异常。");
            return bytes;
        }

        static string Text(byte[] bytes)
        {
            string text = Utf8.GetString(bytes);
            if (text.Any(c => char.IsControl(c) && c != '\t' && c != '\r' && c != '\n'))
                throw new InvalidDataException("配置文件包含非文本内容。");
            return text.TrimStart('\uFEFF');
        }

        static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        // 清单明确记录缺失的配置项，防止文件意外丢失被当成清空设置。
        static byte[] MakeManifest(Dictionary<string, byte[]> files)
        {
            var sb = new StringBuilder("MouseBattery portable v1\n");
            foreach (string name in Files.Concat(files.Keys.Where(n => ImageName.IsMatch(n)).OrderBy(n => n, StringComparer.Ordinal)))
                sb.Append(name).Append(' ').Append(files.ContainsKey(name) ? Hash(files[name]) : "-").Append('\n');
            return Utf8.GetBytes(sb.ToString());
        }

        static void CheckImage(Image img)
        {
            Guid type = img.RawFormat.Guid;
            if (type != ImageFormat.Png.Guid && type != ImageFormat.Jpeg.Guid &&
                type != ImageFormat.Bmp.Guid && type != ImageFormat.Gif.Guid)
                throw new InvalidDataException("头像仅支持 PNG、JPEG、BMP 或 GIF。");
            if (img.Width > 8192 || img.Height > 8192 || (long)img.Width * img.Height > 16777216)
                throw new InvalidDataException("头像尺寸过大，请先缩小图片。");
        }

        // 重新编码为无本机文件名和原始元数据的静态 PNG。
        static byte[] PackImage(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("找不到头像图片，请重新选择或清除该头像。");
            if (!Regex.IsMatch(Path.GetExtension(path), @"\A\.(png|jpe?g|bmp|gif)\z", RegexOptions.IgnoreCase))
                throw new InvalidDataException("头像文件扩展名无效。");
            using (var input = File.OpenRead(path))
            {
                if (input.Length > 16 * MB) throw new InvalidDataException("单张头像不能超过 16 MB。");
                using (var img = Image.FromStream(input, false, false))
                using (var ms = new MemoryStream())
                {
                    CheckImage(img);
                    using (var bitmap = new Bitmap(img)) bitmap.Save(ms, ImageFormat.Png);
                    if (ms.Length > 8 * MB) throw new InvalidDataException("头像转为 PNG 后超过 8 MB。");
                    return ms.ToArray();
                }
            }
        }

        // 导出时解析本地路径，导入时只允许已验证的包内图片。导入不解析任何外部路径。
        static byte[] Avatars(byte[] config, Dictionary<string, byte[]> files, string exportRoot)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var reader = new StringReader(Text(config)))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) throw new InvalidDataException("头像配置格式错误。");
                    string key = line.Substring(0, eq).Trim();
                    if (key.Length == 0 || key.Length > 128 || key.IndexOfAny(new[] { '/', '\\' }) >= 0)
                        throw new InvalidDataException("头像名称无效。");
                    values[key] = line.Substring(eq + 1).Trim();
                }
            }
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<string>();
            var output = new StringBuilder();
            long total = files.Values.Sum(b => (long)b.Length);
            foreach (var pair in values)
            {
                string v = pair.Value;
                if (v.Length == 0) continue;
                if (pair.Key.Equals("size", StringComparison.OrdinalIgnoreCase))
                {
                    int size;
                    if (!int.TryParse(v, out size) || size < 16 || size > 80)
                        throw new InvalidDataException("头像大小应为 16 到 80 像素。");
                }
                else if (v[0] == '#')
                {
                    if (!Regex.IsMatch(v, @"\A#([a-fA-F0-9]{3}|[a-fA-F0-9]{6})\z"))
                        throw new InvalidDataException("头像颜色无效。");
                }
                else
                {
                    if (exportRoot != null)
                    {
                        string path = Path.GetFullPath(Path.Combine(exportRoot, v));
                        if (!paths.TryGetValue(path, out v))
                        {
                            if (paths.Count >= MaxImages) throw new InvalidDataException("头像数量超过 64 张。");
                            byte[] png = PackImage(path);
                            v = "mb-avatar-" + Hash(png) + ".png";
                            paths.Add(path, v);
                            if (!files.ContainsKey(v)) { files.Add(v, png); total += png.Length; }
                            if (total > TotalLimit) throw new InvalidDataException("配置包内容超过 64 MB。");
                        }
                    }
                    if (!ImageName.IsMatch(v) || !files.ContainsKey(v))
                        throw new InvalidDataException("头像配置引用了包外路径或缺失的图片。");
                    used.Add(v);
                }
                output.Append(pair.Key).Append(" = ").Append(v).Append("\r\n");
            }
            if (used.Count > MaxImages) throw new InvalidDataException("头像数量超过 64 张。");
            if (files.Keys.Any(n => ImageName.IsMatch(n) && !used.Contains(n)))
                throw new InvalidDataException("配置包包含未引用的图片。");
            return Utf8.GetBytes(output.ToString());
        }

        internal static void ExportFrom(string root, string zipPath)
        {
            string tmp = null;
            try
            {
                zipPath = ZipPath(zipPath);
                var files = new Dictionary<string, byte[]>();
                foreach (string name in Files)
                {
                    string path = Path.Combine(root, name);
                    try
                    {
                        using (var input = File.OpenRead(path))
                        {
                            byte[] bytes = Read(input, input.Length, Limit(name));
                            Text(bytes);
                            files.Add(name, bytes);
                        }
                    }
                    catch (FileNotFoundException) { }
                }
                if (files.ContainsKey("avatar.ini"))
                    files["avatar.ini"] = Avatars(files["avatar.ini"], files, root);
                files.Add(Manifest, MakeManifest(files));
                if (files.Any(p => p.Value.Length > Limit(p.Key)) || files.Values.Sum(b => (long)b.Length) > TotalLimit)
                    throw new InvalidDataException("配置包内容超出允许大小。");

                tmp = Path.Combine(Path.GetDirectoryName(zipPath), Guid.NewGuid().ToString("N") + ".tmp");
                using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
                    foreach (var pair in files)
                        using (var s = zip.CreateEntry(pair.Key).Open()) s.Write(pair.Value, 0, pair.Value.Length);
                if (File.Exists(zipPath)) File.Replace(tmp, zipPath, null);
                else File.Move(tmp, zipPath);
            }
            catch (Exception ex) { throw new IOException("导出失败。" + ex.Message, ex); }
            finally { if (tmp != null) TryDelete(tmp); }
        }

        static Dictionary<string, byte[]> LoadPackage(string path)
        {
            var files = new Dictionary<string, byte[]>();
            using (var stream = File.OpenRead(path))
            {
                if (stream.Length > TotalLimit + MB) throw new InvalidDataException("配置包过大。");
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    int remaining = TotalLimit;
                    foreach (var entry in zip.Entries)
                    {
                        string name = entry.FullName;
                        int limit = Limit(name);
                        if (files.ContainsKey(name)) throw new InvalidDataException("配置包包含同名文件。");
                        if (files.Count >= MaxImages + Files.Length + 1) throw new InvalidDataException("配置包文件过多。");
                        using (var s = entry.Open())
                        {
                            var bytes = Read(s, entry.Length, Math.Min(remaining, limit));
                            remaining -= bytes.Length;
                            files.Add(name, bytes);
                        }
                    }
                }
            }
            if (!files.ContainsKey(Manifest) || !MakeManifest(files).SequenceEqual(files[Manifest]))
                throw new InvalidDataException("不是有效的 mouseTOOLmrpt 配置包，或文件已损坏。");
            files.Remove(Manifest);
            foreach (string name in Files)
                if (files.ContainsKey(name))
                {
                    string text = Text(files[name]);
                    if (name == "dpi-gain.ini")
                    {
                        decimal percent;
                        if (!DpiGainProfile.TryParse(text, out percent))
                            throw new InvalidDataException("配置包中的 Y 轴增益无效。");
                    }
                }
            byte[] cfg;
            bool hasAvatar = files.TryGetValue("avatar.ini", out cfg);
            byte[] clean = Avatars(cfg ?? new byte[0], files, null);
            if (hasAvatar) files["avatar.ini"] = clean;
            foreach (var p in files.Where(p => ImageName.IsMatch(p.Key)))
            {
                if (p.Key != "mb-avatar-" + Hash(p.Value) + ".png") throw new InvalidDataException("头像校验失败。");
                using (var ms = new MemoryStream(p.Value))
                using (var img = Image.FromStream(ms, false, false))
                {
                    CheckImage(img);
                    if (img.RawFormat.Guid != ImageFormat.Png.Guid) throw new InvalidDataException("头像不是 PNG。");
                    using (var decoded = new Bitmap(img)) { }
                }
            }
            return files;
        }

        internal static string ImportInto(string root, string zipPath)
        {
            string backup = null;
            try
            {
                root = Path.GetFullPath(root);
                var files = LoadPackage(ZipPath(zipPath));
                string path = Path.Combine(root, "mouseTOOLmrpt-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") +
                                          "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".zip");
                ExportFrom(root, path);
                backup = path;
                Install(root, files);
                return backup;
            }
            catch (Exception ex)
            {
                throw new IOException("导入失败。" + ex.Message +
                    (backup == null ? "" : Environment.NewLine + "原配置备份位于 " + backup), ex);
            }
        }

        static void Install(string root, Dictionary<string, byte[]> files)
        {
            string suffix = "." + Guid.NewGuid().ToString("N");
            var names = new List<string>();
            foreach (string name in files.Keys.Where(n => ImageName.IsMatch(n)).ToList())
            {
                // 头像按内容命名。若本机同名文件被改过，另存并只更新映射，不覆盖原图。
                string candidate = name;
                int index = 0;
                while (true)
                {
                    string path = Path.Combine(root, candidate);
                    if (!Directory.Exists(path) && !File.Exists(path)) { names.Add(candidate); break; }
                    if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                        using (var s = File.OpenRead(path))
                            if (s.Length == files[name].Length && Read(s, s.Length, 8 * MB).SequenceEqual(files[name])) break;
                    if (++index > 100) throw new IOException("同名头像过多，请检查头像目录。");
                    candidate = Path.GetFileNameWithoutExtension(name) + "-" + index + ".png";
                }
                if (candidate != name)
                {
                    files[candidate] = files[name];
                    files["avatar.ini"] = Utf8.GetBytes(Text(files["avatar.ini"]).Replace(" = " + name + "\r\n", " = " + candidate + "\r\n"));
                }
            }
            names.AddRange(Files);
            var applied = new List<string>();
            var created = new HashSet<string>();
            try
            {
                foreach (string name in names)
                {
                    string path = Path.Combine(root, name);
                    if (Directory.Exists(path) || (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
                        throw new IOException("目标文件与目录或链接冲突。" + name);
                    if (files.ContainsKey(name)) File.WriteAllBytes(path + suffix + ".tmp", files[name]);
                }
                foreach (string name in names)
                {
                    string path = Path.Combine(root, name);
                    string old = path + suffix + ".old", tmp = path + suffix + ".tmp";
                    if (!files.ContainsKey(name))
                    {
                        if (!File.Exists(path)) continue;
                        File.Move(path, old);
                    }
                    else if (!File.Exists(path)) { File.Move(tmp, path); created.Add(path); }
                    else if (!Files.Contains(name)) throw new IOException("头像文件在导入时发生变化，请重试。");
                    else File.Replace(tmp, path, old);
                    applied.Add(path);
                }
            }
            catch (Exception error)
            {
                bool retain = false;
                for (int i = applied.Count - 1; i >= 0; i--)
                {
                    string path = applied[i], old = path + suffix + ".old";
                    try
                    {
                        if (created.Contains(path)) File.Delete(path);
                        else if (File.Exists(path)) File.Replace(old, path, null);
                        else File.Move(old, path);
                    }
                    catch { retain = true; }
                }
                if (retain) throw new IOException("部分文件未能还原，请从备份恢复。", error);
                throw;
            }
            finally
            {
                foreach (string name in names) TryDelete(Path.Combine(root, name) + suffix + ".tmp");
            }
            foreach (string path in applied) TryDelete(path + suffix + ".old");
        }

        static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        }
    }
}
