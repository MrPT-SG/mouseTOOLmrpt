using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace mouseTOOLmrpt
{
    // UI 线程。沿用任务栏每秒已有的检查，每次最多等待 120 ms，第一条鼠标输入即结束。
    // 仅读取 RAWINPUTHEADER 的设备句柄，不读取坐标、按键和滚轮数据。
    sealed class ActiveMouse
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Header { public uint Type, Size; public IntPtr Device, WParam; }
        [DllImport("user32.dll")]
        static extern uint GetRawInputData(IntPtr raw, uint command, out Header data, ref uint size, uint headerSize);
        const uint RID_HEADER = 0x10000005;
        static readonly uint headerSize = (uint)Marshal.SizeOf(typeof(Header));
        static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;
        [StructLayout(LayoutKind.Sequential)]
        struct PropertyKey { public Guid Group; public uint Id; }
        [DllImport("cfgmgr32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        static extern uint CM_Locate_DevNodeW(out uint node, string instance, uint flags);
        [DllImport("cfgmgr32.dll", ExactSpelling=true)]
        static extern uint CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint type, out Guid value, ref uint size, uint flags);

        // 从已枚举的接口名查询 Windows 设备容器，不打开 HID 通道。
        internal static Guid Container(string path)
        {
            if (string.IsNullOrEmpty(path)) return Guid.Empty;
            var parts = path.Split('#');
            if (parts.Length < 3 || !parts[0].EndsWith("hid", StringComparison.OrdinalIgnoreCase)) return Guid.Empty;
            var key = new PropertyKey { Group = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), Id = 2 };
            uint node, type, size = 16;
            Guid value;
            try
            {
                string instance = "HID\\" + parts[1] + "\\" + parts[2];
                if (CM_Locate_DevNodeW(out node, instance, 0) == 0 &&
                    CM_Get_DevNode_PropertyW(node,ref key,out type,out value,ref size,0) == 0 &&
                    type == 13 && size == 16) return value;
            }
            catch (EntryPointNotFoundException) { }
            return Guid.Empty;
        }

        readonly Timer timeout = new Timer { Interval = 120 };
        readonly Probe probe = new Probe(RawMice.SetSink);
        List<DeviceInfo> devices;
        List<RawMice.MouseRef> mice;
        string source;
        bool stopped;
        IntPtr lastHandle;
        readonly Dictionary<string,Guid> containers = new Dictionary<string,Guid>(Same);

        public string PreferredId { get; private set; }
        public event Action Changed;

        public ActiveMouse(IntPtr host)
        {
            RawMice.Register(host);
            timeout.Tick += (s, e) => EndProbe();
        }

        static bool Usable(DeviceInfo d)
        {
            return d != null && d.Ok && !d.Unknown && !string.IsNullOrEmpty(d.Id)
                && d.Level >= 0 && d.Level <= 100 && !Reader.IsNoBattery(d);
        }

        internal static bool HasChoice(List<DeviceInfo> list)
        {
            string first = null;
            if (list != null)
                foreach (var d in list)
                    if (Usable(d))
                    {
                        if (first == null) first = d.Id;
                        else if (!Same.Equals(first, d.Id)) return true;
                    }
            return false;
        }

        // DPI 测量允许无电量、未适配的参考设备。任务栏仍仅可选择有有效电量的在线鼠标。
        static string MatchedId(DeviceInfo d, bool forDpi)
        {
            return d != null && (forDpi || Usable(d)) ? d.Id : null;
        }

        // 命令接口和 Raw Input 接口的 MI 可能不同。只有两边的 VID:PID 都唯一时才允许兜底。
        // ATK 的 HwId 是型号指纹，USB 标识要从物理实例中取。未响应的同款也要纳入歧义判断。
        internal static string Match(string id, List<DeviceInfo> list, List<RawMice.MouseRef> raw,
                                     Func<string, Guid> lookup = null, bool forDpi = false)
        {
            if (list == null || string.IsNullOrEmpty(id) || id.IndexOf('#') <= 0) return null;
            string key = RawMice.VidPid(id);
            if (key.Length == 0) return null;
            DeviceInfo exact = null, candidate = null;
            int matches = 0;
            foreach (var d in list)
            {
                if (d == null) continue;
                if (Same.Equals(id, d.Id))
                {
                    if (exact != null) return null;
                    exact = d;
                }
                if (Same.Equals(key, RawMice.VidPid(d.Id))) { matches++; candidate = d; }
            }
            if (exact != null) return MatchedId(exact, forDpi);
            if (matches == 0 || raw == null) return null;
            // 同一物理鼠标可能暴露多个 Raw Input 接口，先用 ContainerId 匹配，无法确定再考虑唯一型号。
            if (lookup != null)
            {
                Guid group = Guid.Empty;
                foreach (var mouse in raw)
                    if (mouse != null && Same.Equals(id,mouse.Id)) { group = lookup(mouse.Path); break; }
                if (group != Guid.Empty)
                {
                    DeviceInfo paired = null;
                    foreach (var d in list)
                    {
                        if (d == null || !Same.Equals(key,RawMice.VidPid(d.Id)) || lookup(d.Path) != group) continue;
                        if (paired != null) return null;
                        paired = d;
                    }
                    return MatchedId(paired, forDpi);
                }
            }
            if (matches != 1 || MatchedId(candidate, forDpi) == null) return null;
            bool present = false;
            foreach (var mouse in raw)
            {
                if (mouse == null || !Same.Equals(key, mouse.HwId)) continue;
                if (!Same.Equals(id, mouse.Id)) return null;
                present = true;
            }
            return present ? candidate.Id : null;
        }

        Guid GetContainer(string path)
        {
            if (string.IsNullOrEmpty(path)) return Guid.Empty;
            Guid value;
            if (!containers.TryGetValue(path, out value)) containers[path] = value = Container(path);
            return value;
        }

        public void Update(List<DeviceInfo> list, bool paused)
        {
            if (stopped) return;
            bool multiple = HasChoice(list);
            if (!multiple) source = null;
            var current = Reader.MouseRefs;
            if (!multiple || devices != list || mice != current)
            {
                if (mice != current) containers.Clear();
                lastHandle = IntPtr.Zero;
                devices = list;
                mice = current;
                PreferredId = Match(source, devices, mice, GetContainer);
                if (PreferredId == null) source = null;
            }
            if (paused || !multiple || RawMice.Measuring) { EndProbe(); return; }
            if (probe.Open(Environment.TickCount)) timeout.Start();
        }

        void EndProbe()
        {
            timeout.Stop();
            bool removed = probe.Close(RawMice.Measuring);
            // 解除注册临时失败时，禁止继续处理事件。即使已暂停，也要重试释放。
            timeout.Interval = removed ? 120 : 1000;
            if (!removed && !stopped) timeout.Start();
        }

        public void OnInput(IntPtr raw)
        {
            if (!probe.Active || raw == IntPtr.Zero || RawMice.Measuring) return;
            Header header;
            uint size = headerSize;
            if (GetRawInputData(raw, RID_HEADER, out header, ref size, headerSize) != headerSize || header.Type != 0) return;
            EndProbe();
            if (header.Device != IntPtr.Zero && header.Device == lastHandle && PreferredId != null) return;
            lastHandle = header.Device;
            source = header.Device == IntPtr.Zero ? null : Hid.PhysicalId(RawMice.NameOf(header.Device));
            string id = Match(source, devices, mice, GetContainer);
            if (id == null) source = null;
            if (Same.Equals(PreferredId, id)) return;
            PreferredId = id;
            var notify = Changed;
            if (notify != null) notify();
        }

        public void Stop()
        {
            if (stopped) return;
            stopped = true;
            EndProbe();
            timeout.Dispose();
            Changed = null;
            source = PreferredId = null;
            devices = null;
            mice = null;
        }

        // 一秒定时器以外，设备和窗口状态变化也可调用 Update，不能重复打开采样窗口。
        internal sealed class Probe
        {
            readonly Func<bool, bool> setSink;
            int last;
            bool attempted, ownsSink;
            internal bool Active { get; private set; }
            internal Probe(Func<bool, bool> register) { setSink = register; }
            internal bool Open(int now)
            {
                if (ownsSink || (attempted && unchecked((uint)(now - last)) < 900)) return false;
                attempted = true;
                last = now;
                Active = ownsSink = setSink(true);
                return Active;
            }
            internal bool Close(bool measuring)
            {
                Active = false;
                // 测量与采样共用同一个消息窗口。测量已接管时，交由 RawMice.End 解除注册。
                if (ownsSink && (measuring || setSink(false))) ownsSink = false;
                return !ownsSink;
            }
        }
    }
}
