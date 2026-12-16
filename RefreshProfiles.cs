using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace mouseTOOLmrpt
{
    // 0 沿用自动策略，-1 表示本次识别后不再自动查询。
    sealed class PollRule
    {
        public int Background, Panel;
        public PollRule(int background = 0, int panel = 0) { Background = background; Panel = panel; }
        public bool Automatic { get { return Background == 0 && Panel == 0; } }
    }

    sealed class RefreshProfiles
    {
        internal static readonly int[] Seconds = { 0, 30, 60, 120, 300, 600, 900, 1800, -1 };
        internal static readonly string FilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "refresh.ini");
        public bool FollowActive = true;
        readonly Dictionary<string, PollRule> rules = new Dictionary<string, PollRule>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static string Model(DeviceInfo d)
        {
            // 型号作为跨电脑回退键。本机同型号按实例区分，不在配置里保存设备路径。
            return string.IsNullOrEmpty(d.HwId) || d.HwId == "atk:unknown" ? "unknown" : d.HwId.ToLowerInvariant();
        }

        static string Exact(DeviceInfo d)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(d.Id.ToLowerInvariant()));
                return Model(d) + "/" + BitConverter.ToString(bytes, 0, 12).Replace("-", "");
            }
        }

        public void Bind(List<DeviceInfo> list)
        {
            keys.Clear();
            foreach (var group in list.Where(d => !d.Unknown && !string.IsNullOrEmpty(d.Id)).GroupBy(Model))
            {
                var choices = rules.Keys.Where(k => k.StartsWith(group.Key + "/", StringComparison.OrdinalIgnoreCase)).ToList();
                // 换电脑或接口后只在型号及规则均唯一时迁移，避免两只同型号互换设置。
                bool unique = group.Key != "unknown" && group.Count() == 1 && choices.Count == 1;
                foreach (var d in group)
                {
                    string exact = Exact(d);
                    keys[d.Id] = unique && !rules.ContainsKey(exact) ? choices[0] : exact;
                    // 两只同型号都出现过时，保留默认实例，避免拔掉一只后把它的频率给另一只。
                    if (group.Count() > 1 && !rules.ContainsKey(exact)) rules.Add(exact, new PollRule());
                }
            }
        }

        public PollRule Find(DeviceInfo d)
        {
            string key;
            PollRule rule;
            return keys.TryGetValue(d.Id, out key) && rules.TryGetValue(key, out rule) ? rule : null;
        }

        public void Set(DeviceInfo d, PollRule rule)
        {
            string key;
            if (!keys.TryGetValue(d.Id, out key)) return;
            if (rule.Automatic && rules.Keys.Count(k => k.StartsWith(Model(d) + "/", StringComparison.OrdinalIgnoreCase)) <= 1) rules.Remove(key);
            else rules[key] = new PollRule(rule.Background, rule.Panel);
        }

        public RefreshProfiles Copy()
        {
            var copy = new RefreshProfiles { FollowActive = FollowActive };
            foreach (var kv in rules) copy.rules.Add(kv.Key, new PollRule(kv.Value.Background, kv.Value.Panel));
            foreach (var kv in keys) copy.keys.Add(kv.Key, kv.Value);
            return copy;
        }

        public static RefreshProfiles Load(string path = null)
        {
            var result = new RefreshProfiles();
            path = path ?? FilePath;
            if (!File.Exists(path)) return result;
            foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
            {
                int eq = line.IndexOf('=');
                if (eq < 1) continue;
                string key = line.Substring(0, eq).Trim(), value = line.Substring(eq+1).Trim();
                if (key == "follow") { result.FollowActive = value != "0"; continue; }
                if (!key.Contains("/") || key.Length > 96 || key.StartsWith("#")) continue;
                int a, b;
                var fields = value.Split(',');
                if (fields.Length != 2 || !int.TryParse(fields[0], out a) || !int.TryParse(fields[1], out b)) continue;
                if (!Seconds.Contains(a) || !Seconds.Contains(b)) continue;
                result.rules[key] = new PollRule(a, b);
            }
            return result;
        }

        public void Save(string path = null)
        {
            path = path ?? FilePath;
            var sb = new StringBuilder("# mouseTOOLmrpt   background,panel (s)   0=auto   -1=manual\r\n");
            sb.AppendLine("follow=" + (FollowActive ? "1" : "0"));
            foreach (var kv in rules.OrderBy(p => p.Key))
                sb.AppendLine(kv.Key + "=" + kv.Value.Background + "," + kv.Value.Panel);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    // 全局时钟只负责发现新设备。已识别的每个实例有自己的查询时钟，互不推迟。
    sealed class DevicePolling
    {
        readonly RefreshSchedule discovery = new RefreshSchedule();
        readonly Dictionary<string, RefreshSchedule> clocks = new Dictionary<string, RefreshSchedule>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> models = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        sealed class Connecting
        {
            public int Remaining = 2;
            public long Earliest;
            public bool Rescan;
        }
        readonly Dictionary<string, Connecting> waiting = new Dictionary<string, Connecting>(StringComparer.OrdinalIgnoreCase);

        public RefreshPlan Next(long now, RefreshReason reason, bool game, bool panel, bool idle,
                                List<DeviceInfo> devices, RefreshProfiles prefs)
        {
            var plan = discovery.Next(now, reason, game, panel, false, idle);
            foreach (var device in devices)
            {
                RefreshSchedule clock;
                if (device.Unknown || !clocks.TryGetValue(device.Id, out clock)) continue;
                PollRule rule = prefs.Find(device);
                var one = clock.Next(now, reason, game, panel, device.Ok && device.Charge != 0, idle, rule);
                Connecting retry;
                if (device.Kind == "Scyrox" && waiting.TryGetValue(device.Id, out retry))
                {
                    if (game || (rule != null && !rule.Automatic))
                    {
                        waiting.Remove(device.Id);
                        device.Connecting = false;
                    }
                    else if (now >= retry.Earliest)
                    {
                        // 利用已有时钟，只对正在接入的实例补读。手动刷新仍然优先。
                        if (one.Other < ReadMode.Details) one.Other = ReadMode.Details;
                        if (retry.Rescan) plan.Rescan = true;
                    }
                }
                plan.SetMode(device, device.Kind == "Razer" ? one.Razer : one.Other);
            }
            return plan;
        }

        public void Commit(RefreshPlan plan, List<DeviceInfo> devices, RefreshProfiles prefs)
        {
            bool changed = false;
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (plan.Other >= ReadMode.Details) discovery.OtherDetailsRead(plan.AtSecond);
            var connected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in devices)
            {
                if (d.Unknown || string.IsNullOrEmpty(d.Id)) continue;
                connected.Add(d.Id);
                RefreshSchedule state;
                if (clocks.TryGetValue(d.Id, out state) && models[d.Id] == d.HwId) continue;
                state = new RefreshSchedule();
                state.Identified(plan.AtSecond);
                clocks[d.Id] = state;
                models[d.Id] = d.HwId;
                added.Add(d.Id);
                changed = true;
            }
            foreach (string id in clocks.Keys.Where(k => !connected.Contains(k)).ToList())
            {
                clocks.Remove(id);
                models.Remove(id);
                waiting.Remove(id);
                changed = true;
            }
            if (changed || plan.Rescan) prefs.Bind(devices);
            foreach (var d in devices)
            {
                if (d.Kind != "Scyrox" || string.IsNullOrEmpty(d.Id)) continue;
                bool deferred = plan.DeferredScyrox(d.Id);
                if (!deferred && !plan.TriedScyrox(d.Id)) continue;
                var rule = prefs.Find(d);
                Connecting retry;
                if ((!deferred && d.Ok) || plan.PauseRazer || (rule != null && !rule.Automatic))
                {
                    if (waiting.Remove(d.Id) && d.Ok) clocks[d.Id].OtherDetailsRead(plan.AtSecond);
                }
                else if (waiting.TryGetValue(d.Id, out retry))
                {
                    if (--retry.Remaining == 0) waiting.Remove(d.Id);
                    else { retry.Earliest = plan.AtSecond + 4; retry.Rescan = deferred; }
                }
                else if (added.Contains(d.Id) || plan.Resume || plan.For(d.Id) == ReadMode.Manual || deferred)
                {
                    waiting[d.Id] = new Connecting { Earliest = plan.AtSecond + 2, Rescan = deferred };
                }
                d.Connecting = !d.Ok && waiting.ContainsKey(d.Id);
            }
        }
    }
}
