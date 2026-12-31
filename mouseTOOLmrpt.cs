using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

namespace mouseTOOLmrpt
{
    // ===== HID 底层互操作（hid.dll / setupapi.dll / kernel32.dll）=====
    static class Hid
    {
        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID; public ushort ProductID; public ushort VersionNumber; }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort Usage; public ushort UsagePage;
            public ushort InputReportByteLength; public ushort OutputReportByteLength; public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps; public ushort NumberInputValueCaps; public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps; public ushort NumberOutputValueCaps; public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps; public ushort NumberFeatureValueCaps; public ushort NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct OVERLAPPED { public IntPtr Internal; public IntPtr InternalHigh; public int Offset; public int OffsetHigh; public IntPtr hEvent; }

        [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("hid.dll")] static extern bool HidD_GetAttributes(IntPtr h, ref HIDD_ATTRIBUTES a);
        [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr pp);
        [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr pp);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr pp, ref HIDP_CAPS c);
        [DllImport("hid.dll", CharSet = CharSet.Unicode)] static extern bool HidD_GetProductString(IntPtr h, StringBuilder b, int len);
        [DllImport("hid.dll")] static extern bool HidD_SetFeature(IntPtr h, byte[] buf, int len);
        [DllImport("hid.dll")] static extern bool HidD_GetFeature(IntPtr h, byte[] buf, int len);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr h, int f);
        [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr h, IntPtr di, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA d);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr h, ref SP_DEVICE_INTERFACE_DATA d, IntPtr detail, int size, ref int req, IntPtr di);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr h);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr templ);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteFile(SafeFileHandle h, IntPtr buf, int n, out int written, ref OVERLAPPED ov);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(SafeFileHandle h, IntPtr buf, int n, out int read, ref OVERLAPPED ov);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateEvent(IntPtr sec, bool manual, bool initial, IntPtr name);
        [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetOverlappedResult(SafeFileHandle h, ref OVERLAPPED ov, out int transferred, bool wait);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CancelIoEx(SafeFileHandle h, ref OVERLAPPED ov);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);

        const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, FILE_SHARE_RW = 3, OPEN_EXISTING = 3;
        const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        const int ERROR_IO_PENDING = 997;
        const int DIGCF_PRESENT = 0x02, DIGCF_DEVICEINTERFACE = 0x10;

        public const ushort ATK_VID = 0x373B;    // ATK / VXE
        public const ushort RAZER_VID = 0x1532;  // Razer
        public const ushort DARMO_VID = 0x1915;  // 达摩鲨（M3 PRO 等）
        public const ushort SCYROX_VID = 0x395A; // Scyrox（V12L 接收器）
        public const ushort SCYROX_VID2 = 0x2FE3; // Scyrox（另一批次）

        public class Dev { public string Path; public ushort Vid, Pid, UsagePage, Usage, InLen, OutLen, FeatLen; public string Product; }

        // 从设备接口路径解析 VID（形如 \\?\hid#vid_1532&pid_00e6&mi_01...）
        static int VidFromPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return -1;
            int k = path.IndexOf("vid_", StringComparison.OrdinalIgnoreCase);
            if (k < 0 || k + 8 > path.Length) return -1;
            try { return Convert.ToInt32(path.Substring(k + 4, 4), 16); } catch { return -1; }
        }

        // 物理设备指纹：硬件 ID + 实例路径，去掉集合索引与接口 GUID。
        // 同一只鼠标的不同 HID 集合得到相同指纹；同型号的两只鼠标也各有不同实例路径。
        // 部分接收器（ATK 8K dongle）把集合序号放在实例段末尾（#7&xxxx&0&0004），
        // 不去掉的话同一接收器的鼠标集合与命令集合会得到不同指纹。
        public static string PhysicalId(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string[] seg = path.Split('#');
            if (seg.Length < 3) return path;
            string hw = seg[1];
            int c = hw.IndexOf("&col", StringComparison.OrdinalIgnoreCase);
            if (c > 0) hw = hw.Substring(0, c);
            string inst = seg[2];
            int tail = inst.LastIndexOf("&0&", StringComparison.OrdinalIgnoreCase);
            if (tail > 0 && inst.Length - tail == 7) inst = inst.Substring(0, tail);
            return (hw + "#" + inst).ToLowerInvariant();
        }

        // 只处理 Razer / ATK / 达摩鲨 / Scyrox 设备
        static bool IsTargetPath(string path)
        {
            int vid = VidFromPath(path);
            return vid == ATK_VID || vid == RAZER_VID || vid == DARMO_VID || vid == SCYROX_VID || vid == SCYROX_VID2;
        }

        internal static bool CanReuseDescriptor(Dev d)
        {
            if (d.Vid == 0 || d.UsagePage == 0) return false;
            if ((d.Vid == SCYROX_VID || d.Vid == SCYROX_VID2) && d.UsagePage == 0xFF00)
                return d.InLen >= 64 && d.OutLen >= 64;
            return true;
        }

        public static List<Dev> Enumerate(List<Dev> previous, bool pauseRazer)
        {
            var list = new List<Dev>();
            var known = new Dictionary<string, Dev>(StringComparer.OrdinalIgnoreCase);
            if (previous != null)
                foreach (var d in previous) if (CanReuseDescriptor(d)) known[d.Path] = d;
            Guid hidGuid; HidD_GetHidGuid(out hidGuid);
            IntPtr hs = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (hs == IntPtr.Zero || hs == new IntPtr(-1)) return list;
            try
            {
                var did = new SP_DEVICE_INTERFACE_DATA();
                did.cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
                int i = 0;
                while (SetupDiEnumDeviceInterfaces(hs, IntPtr.Zero, ref hidGuid, i, ref did))
                {
                    i++;
                    int req = 0;
                    SetupDiGetDeviceInterfaceDetail(hs, ref did, IntPtr.Zero, 0, ref req, IntPtr.Zero);
                    if (req <= 0) continue;
                    IntPtr buf = Marshal.AllocHGlobal(req);
                    try
                    {
                        Marshal.WriteInt32(buf, 0, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(hs, ref did, buf, req, ref req, IntPtr.Zero)) continue;
                        string path = Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4));
                        if (!IsTargetPath(path)) continue;
                        // 路径仍在时复用成功读取的描述符，不为轮询重复打开同一个接口。
                        Dev prior;
                        if (known.TryGetValue(path, out prior)) { list.Add(prior); continue; }
                        if (pauseRazer && VidFromPath(path) == RAZER_VID) continue;
                        // 枚举阶段用「零权限」句柄，仅查询描述符（VID/PID/Usage/长度/产品名），不做任何读写
                        using (var h = CreateFile(path, 0, FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                        {
                            if (h.IsInvalid) continue;
                            IntPtr raw = h.DangerousGetHandle();
                            var dev = new Dev { Path = path };
                            var attr = new HIDD_ATTRIBUTES(); attr.Size = Marshal.SizeOf(typeof(HIDD_ATTRIBUTES));
                            if (HidD_GetAttributes(raw, ref attr)) { dev.Vid = attr.VendorID; dev.Pid = attr.ProductID; }
                            IntPtr pp;
                            if (HidD_GetPreparsedData(raw, out pp))
                            {
                                var caps = new HIDP_CAPS();
                                if (HidP_GetCaps(pp, ref caps) >= 0) { dev.UsagePage = caps.UsagePage; dev.Usage = caps.Usage; dev.InLen = caps.InputReportByteLength; dev.OutLen = caps.OutputReportByteLength; dev.FeatLen = caps.FeatureReportByteLength; }
                                HidD_FreePreparsedData(pp);
                            }
                            var sb = new StringBuilder(260);
                            if (HidD_GetProductString(raw, sb, sb.Capacity * 2)) dev.Product = sb.ToString();
                            list.Add(dev);
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(hs); }
            return list;
        }

        // 重叠 I/O + 超时：HID 的 ReadFile 不理会 SetCommTimeouts，对端无响应时会永久阻塞
        static int Io(SafeFileHandle h, byte[] buf, int count, bool write, int timeoutMs)
        {
            IntPtr ev = CreateEvent(IntPtr.Zero, true, false, IntPtr.Zero);
            if (ev == IntPtr.Zero) return -1;
            var gch = GCHandle.Alloc(buf, GCHandleType.Pinned);
            try
            {
                var ov = new OVERLAPPED();
                ov.hEvent = ev;
                IntPtr p = gch.AddrOfPinnedObject();
                int n;
                bool ok = write ? WriteFile(h, p, count, out n, ref ov) : ReadFile(h, p, count, out n, ref ov);
                if (!ok)
                {
                    if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return -1;
                    if (WaitForSingleObject(ev, (uint)timeoutMs) != 0)
                    {
                        CancelIoEx(h, ref ov);
                        GetOverlappedResult(h, ref ov, out n, true);
                        return -1;
                    }
                    if (!GetOverlappedResult(h, ref ov, out n, false)) return -1;
                }
                return n;
            }
            finally { gch.Free(); CloseHandle(ev); }
        }

        // 一次刷新内复用同一个设备句柄：避免每条命令都 CreateFile/CloseHandle
        public sealed class Chan : IDisposable
        {
            SafeFileHandle h;
            public readonly ushort FeatLen;

            // ATK 中断通道（重叠 I/O + 超时）
            public Chan(string path)
            {
                h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); h = null; }
            }

            // 雷蛇 feature 通道（同步句柄），featLen 用于报文长度
            public Chan(string path, ushort featLen)
            {
                FeatLen = featLen;
                h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); h = null; }
            }

            public bool Ok { get { return h != null; } }

            public byte[] Atk(byte[] command, int timeoutMs)
            {
                if (h == null) return null;
                if (Io(h, command, command.Length, true, timeoutMs) < 0) return null;
                var buf = new byte[64];
                int rd = Io(h, buf, buf.Length, false, timeoutMs);
                if (rd <= 0) return null;
                var res = new byte[rd];
                Array.Copy(buf, res, rd);
                return res;
            }

            // 写一次并等待同命令应答
            public byte[] Scyrox(byte[] command, byte cmd, int timeoutMs)
            {
                if (h == null) return null;
                if (Io(h, command, command.Length, true, timeoutMs) < 0) return null;
                var buf = new byte[64];
                // 读状态时可能先到达其他通知。只发送一次，在同一超时窗口内过滤无关帧。
                var watch = cmd == 0x2E ? System.Diagnostics.Stopwatch.StartNew() : null;
                for (int k = 0; k < (watch == null ? 4 : 16); k++)
                {
                    int wait = watch == null ? timeoutMs : timeoutMs - (int)watch.ElapsedMilliseconds;
                    if (wait <= 0) return null;
                    int rd = Io(h, buf, buf.Length, false, wait);
                    if (rd <= 0) return null;
                    if (rd < 64 || buf[0] != 8 || buf[1] != cmd) continue;
                    int sum = 0;
                    for (int i = 0; i < 63; i++) sum = (sum + buf[i]) & 255;
                    if (buf[63] != (byte)sum) continue;
                    var res = new byte[64];
                    Array.Copy(buf, res, 64);
                    return res;
                }
                return null;
            }

            // 读取 0x01 配置流，遇 cmd=1、len=0 结束
            public List<byte[]> ScyroxStream(byte[] command, int timeoutMs, int maxPackets)
            {
                var res = new List<byte[]>();
                if (h == null) return res;
                if (Io(h, command, command.Length, true, timeoutMs) < 0) return res;
                var buf = new byte[64];
                for (int k = 0; k < maxPackets; k++)
                {
                    int rd = Io(h, buf, buf.Length, false, timeoutMs);
                    if (rd <= 0) break;
                    if (rd < 64 || buf[0] != 8) continue;
                    int sum = 0;
                    for (int i = 0; i < 63; i++) sum = (sum + buf[i]) & 255;
                    if (buf[63] != (byte)sum) continue;
                    var pkt = new byte[64];
                    Array.Copy(buf, pkt, 64);
                    res.Add(pkt);
                    if (pkt[1] == 1 && pkt[3] == 0) break;
                }
                return res;
            }

            // SetFeature 后立刻 GetFeature，用命令回显（字节 6/7）判断是否为本次应答，避免读到上一条的残留
            public byte[] Feature(byte[] send)
            {
                if (h == null) return null;
                IntPtr raw = h.DangerousGetHandle();
                if (!HidD_SetFeature(raw, send, send.Length)) return null;
                var resp = new byte[send.Length];
                for (int i = 0; i < 3; i++)
                {
                    Thread.Sleep(10);
                    resp[0] = send[0];
                    if (!HidD_GetFeature(raw, resp, resp.Length)) continue;
                    if (resp[6] == send[6] && resp[7] == send[7]) return resp;
                }
                return resp;
            }

            public void Dispose() { if (h != null) { h.Dispose(); h = null; } }
        }


        // 达摩鲨基础信息（命令 0x04 / 寄存器 0x01）：返回当前挡位、挡位数量与各挡 DPI。
        // 帧格式与状态读取相同（报告 ID 0x00 + 64 字节、末字节 0xA1 校验），只是命令字不同。
        public static byte[] DarmoBaseInfo(string path)
        {
            using (var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                var frame = new byte[64];
                frame[0] = 0x04; frame[2] = 0x81; frame[3] = 0x01;
                int sum = 0;
                for (int i = 0; i < 63; i++) sum += frame[i];
                frame[63] = (byte)((0xA1 - sum) & 0xFF);
                var ob = new byte[65];
                Array.Copy(frame, 0, ob, 1, 64);
                if (Io(h, ob, 65, true, 400) <= 0) return null;
                for (int k = 0; k < 5; k++)
                {
                    var rb = new byte[65];
                    if (Io(h, rb, 65, false, 250) <= 0) break;
                    if ((rb[1] == 0x04 || rb[1] == 0x44) && rb[4] == 0x01) return rb;
                }
                return null;
            }
        }

        // 达摩鲨（M3 PRO 等）：65 字节 Report（ID 0x00 + 64 字节帧），中断 OUT/IN。
        // 有线时一次就回状态；走 2.4G 接收器中继时，接收器可能先回 ACK、数据在后几包，故多读几次。
        public static byte[] DarmoTransfer(string path, byte[] frame64)
        {
            using (var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                var ob = new byte[65];
                Array.Copy(frame64, 0, ob, 1, Math.Min(frame64.Length, 64));
                if (Io(h, ob, 65, true, 400) <= 0) return null;
                for (int k = 0; k < 4; k++)
                {
                    var rb = new byte[65];
                    if (Io(h, rb, 65, false, 250) <= 0) break;
                    if (rb[3] == 0x8E) return rb;   // 状态响应（命令回显 0x8E）
                }
                return null;
            }
        }

        // 达摩鲨写配置：写入一帧后清掉 ACK/状态回包；是否生效由调用方回读校验
        public static bool DarmoSend(string path, byte[] frame64)
        {
            using (var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                var ob = new byte[65];
                Array.Copy(frame64, 0, ob, 1, Math.Min(frame64.Length, 64));
                if (Io(h, ob, 65, true, 400) <= 0) return false;
                for (int k = 0; k < 3; k++)
                {
                    var rb = new byte[65];
                    if (Io(h, rb, 65, false, 100) <= 0) break;
                }
                return true;
            }
        }

    }

    // ===== 单个设备的电量信息 =====
    class DeviceInfo
    {
        public string Kind = "";
        public string Name = "";
        public string Link = "";                              // 有线 / 无线
        public bool Ok;
        public bool ScyroxDisconnected, Connecting;
        public string OfflineLabel
        {
            get { return Unknown ? "未适配" : Connecting ? "连接中" : ScyroxDisconnected ? "未连接" : "无响应"; }
        }
        public bool Cached;             // 仅供显示，不能当成新的电量样本
        public DateTime ReadAtUtc;      // 上次确认电量的时间
        public DeviceInfo Copy() { return (DeviceInfo)MemberwiseClone(); }
        public int Dpi;                 // 当前 X 轴 DPI（0=未知）
        public int DpiY;                // 当前 Y 轴 DPI（0=未知；与 Dpi 不同表示非等比挡位）
        public int ScyroxNormalDpi;     // 0x0B 当前档的普通 DPI，可能与独立 X 不同
        public int DpiIndependent = -1; // Scyrox 当前挡位 X/Y 独立开关（-1=未读到）
        public int Slot;                // 当前挡位号（从 1 起，0=未确认）
        public int Level;
        public int BatteryStep = 1;     // 电量显示步进（1 或 5%）
        public int Charge;
        public int Rate;                                      // 回报率 Hz（0=未知）
        public int SensorMode = -1;                           // ATK 传感器/竞技固件模式（EEPROM 0xB9，-1=未知）；Scyrox 赛场模式 0/1
        public int K20 = -1;                                  // Scyrox 20K 模式开关（-1=未知，0=关，1=开）
        public int MotionSync = -1;                           // ATK / Scyrox / 达摩鲨运动同步（-1=未知，0=关，1=开）
        public bool AtkMotionInterface;                        // 已确认是 17 字节的 ATK 鼠标命令接口
        public int ESports = -1;                              // 达摩鲨电竞模式开关（-1=未知，0=关，1=开）
        public int Boost = -1;                                // 达摩鲨超频电竞（高性能传感器位，-1=未知，0=关，1=开）
        public int SleepSec = -1;                             // ATK/Scyrox 一级休眠时间秒（-1=未知）
        public int DpiOffset = -999;                          // ATK 传感器虚拟偏移 -20~+20（EEPROM 0x1B4A，-999=未知）
        public string Firmware = "";                          // 雷蛇固件版本（00/81），空=未知
        public string Path = "";                              // HID 设备路径（用于写入设置）
        public string Id = "";                                // 物理设备指纹（Hid.PhysicalId）
        public string HwId = "";                              // 型号表键（如 1532:00e6 / atk:01361e）
        public string DefaultName, DefaultKey, DefaultCaps;
        public Color DefaultSwatch;
        public string WriteCaps = "";                         // 型号表声明的可写能力（空=按内置默认）
        public ushort FeatLen;                                // Razer 用
        public Color Swatch = Color.FromArgb(150, 150, 150);  // 界面圆点颜色
        public string Key = "";                               // 头像配置键（razer / x1 / a9）
        public Image Avatar;                                  // 自定义头像（avatar.ini），null=用纯色
        public Color AvatarColor;                             // 仅覆盖显示，不改型号的默认颜色
        public bool Unknown;                                  // true=陌生型号占位（未适配，只读）
    }

    // ===== 头像配置：exe 同目录的 avatar.ini =====
    // 每行 "机型 = 值"；值以 # 开头 = 纯色(#RRGGBB)，否则 = 图片路径（相对 exe 目录或绝对路径）
    // 机型键：razer / x1 / a9 / default（兜底）。文件不存在则全部用内置默认色。
    static class Avatars
    {
        public static void Invalidate() { iniStamp = DateTime.MaxValue; }
        public static int CircleSize = 34;   // 圆点直径（avatar.ini 的 size 项可调）

        static readonly Dictionary<string, Bitmap> Cache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, DateTime> Stamps = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        static Dictionary<string, string> iniMap;                                 // avatar.ini 缓存
        static DateTime iniStamp = DateTime.MinValue;

        static string Dir
        {
            get { return Path.GetDirectoryName(Application.ExecutablePath); }
        }

        public static void Apply(List<DeviceInfo> list)
        {
            var previous = iniMap;
            var map = Load();
            if (previous != iniMap)
            {
                foreach (var image in Cache.Values) image.Dispose();
                Cache.Clear(); Stamps.Clear();
                CircleSize = 34;
            }
            string sz;
            if (map.TryGetValue("size", out sz))
            {
                int n;
                if (int.TryParse(sz, out n) && n >= 16 && n <= 80) CircleSize = n;
            }
            string def;
            map.TryGetValue("default", out def);
            foreach (var d in list)
            {
                d.Avatar = null;
                d.AvatarColor = Color.Empty;
                string v = null;
                if (!string.IsNullOrEmpty(d.Key)) map.TryGetValue(d.Key, out v);
                if (string.IsNullOrEmpty(v)) v = def;
                if (!string.IsNullOrEmpty(v)) ApplyOne(d, v);
            }
        }

        static void ApplyOne(DeviceInfo d, string v)
        {
            if (v[0] == '#')
            {
                try { d.AvatarColor = ColorTranslator.FromHtml(v); } catch { }
                return;
            }
            try
            {
                string p = Path.IsPathRooted(v) ? v : Path.Combine(Dir, v);
                DateTime st = File.GetLastWriteTimeUtc(p);
                Bitmap bmp;
                DateTime old;
                if (Cache.TryGetValue(p, out bmp) && Stamps.TryGetValue(p, out old) && old == st)
                {
                    d.Avatar = bmp;   // 文件未改动，直接用缓存
                    return;
                }
                if (!File.Exists(p)) return;
                Bitmap loaded;
                using (var img = Image.FromFile(p)) loaded = new Bitmap(img);
                if (bmp != null) bmp.Dispose();
                Cache[p] = bmp = loaded;
                Stamps[p] = st;       // 记录时间戳：改了图片会自动重新加载
                d.Avatar = bmp;
            }
            catch { }
        }

        static Dictionary<string, string> Load()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string p = Path.Combine(Dir, "avatar.ini");
                if (!File.Exists(p)) { iniMap = null; iniStamp = DateTime.MinValue; return map; }
                DateTime stamp = File.GetLastWriteTimeUtc(p);
                if (iniMap != null && stamp == iniStamp) return iniMap;   // 文件未改动：直接复用缓存
                foreach (var raw in File.ReadAllLines(p))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    if (k.Length > 0 && val.Length > 0) map[k] = val;
                }
                iniMap = map; iniStamp = stamp;
            }
            catch { }
            return map;
        }
    }

    // Windows 指针速度（原始值 1-20，与控制面板/注册表 MouseSensitivity 一致）：读取/设置
    static class PointerSpeed
    {
        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        static extern bool SPI_Get(uint action, uint param, out int value, uint winIni);
        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        static extern bool SPI_Set(uint action, uint param, IntPtr value, uint winIni);

        const uint GET_MOUSE_SPEED = 0x0070, SET_MOUSE_SPEED = 0x0071;

        public static int Get()
        {
            int v;
            try { if (!SPI_Get(GET_MOUSE_SPEED, 0, out v, 0)) return 10; } catch { return 10; }
            if (v < 1) v = 1;
            if (v > 20) v = 20;
            return v;
        }

        public static void Set(int v)
        {
            if (v < 1) v = 1;
            if (v > 20) v = 20;
            try { SPI_Set(SET_MOUSE_SPEED, 0, new IntPtr(v), 3); } catch { }   // 3 = 更新INI + 广播
        }
    }

    // DPI → Windows 速度自动匹配：≈400 → 8，≈800 → 6，≈1600 → 4
    static class AutoSpeed
    {
        static int lastBucket = -1;   // 上次自动设过的值，避免每次刷新都写

        // 只有落在 400 / 800 / 1600 附近才返回目标速度，其它返回 0（保持现状）
        static int ForDpi(int dpi)
        {
            if (dpi >= 350 && dpi <= 450) return 8;
            if (dpi >= 700 && dpi <= 900) return 6;
            if (dpi >= 1400 && dpi <= 1800) return 4;
            return 0;
        }

        // 按第一只读到 DPI 的鼠标匹配；DPI 换档导致目标变化时才写入
        public static int NextSpeed(List<DeviceInfo> list)
        {
            int target = 0;
            foreach (var d in list)
            {
                if (!d.Ok || d.Dpi <= 0) continue;
                target = ForDpi(d.Dpi);
                if (target != 0) break;
            }
            if (target == 0 || target == lastBucket) return 0;
            lastBucket = target;
            return target;
        }
    }

    // ===== 本地 DPI 挡位配置（exe 同目录 dpi-stages.ini）=====
    // 每个鼠标一段：
    //   split = 标记为 X/Y 独立的挡位号（如 1,3；这些挡位不参与拉伸匹配）
    static class DpiProfile
    {
        public class Entry { public string Split = ""; }

        // 挡位是否被标记为“X/Y 独立”（手动设置的独立挡位，不参与拉伸匹配识别）
        public static bool IsSplit(Entry e, int slot)
        {
            if (e == null || slot < 1 || slot > 5 || string.IsNullOrEmpty(e.Split)) return false;
            foreach (string s in e.Split.Split(','))
                if (s.Trim() == slot.ToString()) return true;
            return false;
        }

        static readonly Dictionary<string, Entry> map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        static readonly object Lock = new object();
        static DateTime stamp = DateTime.MinValue;
        public static void Invalidate() { lock (Lock) stamp = DateTime.MaxValue; }

        public static string FilePath
        {
            get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "dpi-stages.ini"); }
        }

        public static Entry Get(string name)
        {
            Load();
            lock (Lock)
            {
                Entry e;
                if (!string.IsNullOrEmpty(name) && map.TryGetValue(name, out e)) return e;
                return null;
            }
        }

        static void Load()
        {
            string f = FilePath;
            DateTime st;
            try { st = File.Exists(f) ? File.GetLastWriteTimeUtc(f) : DateTime.MinValue; } catch { st = DateTime.MinValue; }
            lock (Lock)
            {
                if (st == stamp) return;
                stamp = st;
                map.Clear();
                if (st == DateTime.MinValue) return;
                string[] lines;
                try { lines = File.ReadAllLines(f); } catch { return; }
                string cur = null;
                foreach (string raw in lines)
                {
                    string s = raw.Trim();
                    if (s.Length == 0 || s[0] == '#' || s[0] == ';') continue;
                    if (s[0] == '[' && s[s.Length - 1] == ']')
                    {
                        cur = s.Substring(1, s.Length - 2).Trim();
                        if (cur.Length > 0 && !map.ContainsKey(cur)) map[cur] = new Entry();
                        continue;
                    }
                    if (cur == null) continue;
                    int eq = s.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = s.Substring(0, eq).Trim(), v = s.Substring(eq + 1).Trim();
                    Entry e;
                    if (!map.TryGetValue(cur, out e)) { e = new Entry(); map[cur] = e; }
                    if (k.Equals("split", StringComparison.OrdinalIgnoreCase)) e.Split = v;
                }
            }
        }
    }

    // 全局 Y 轴增益，保存在 exe 同目录，随配置包迁移。
    static class DpiGainProfile
    {
        public const decimal DefaultPercent = 8.91m;
        public const decimal MinimumPercent = 0m;
        public const decimal MaximumPercent = 100m;
        static readonly object Lock = new object();
        static decimal value = DefaultPercent;
        static DateTime stamp = DateTime.MinValue;

        public static string FilePath
        {
            get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "dpi-gain.ini"); }
        }

        public static decimal Percent
        {
            get
            {
                string path = FilePath;
                DateTime current;
                try { current = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
                catch { current = DateTime.MinValue; }
                lock (Lock)
                {
                    if (current != stamp)
                    {
                        stamp = current;
                        value = LoadFrom(path);
                    }
                    return value;
                }
            }
        }

        public static void Invalidate()
        {
            lock (Lock) stamp = DateTime.MaxValue;
        }

        internal static bool TryParse(string text, out decimal percent)
        {
            percent = DefaultPercent;
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0 || !line.Substring(0, eq).Trim().Equals("gain", StringComparison.OrdinalIgnoreCase)) continue;
                decimal parsed;
                if (!decimal.TryParse(line.Substring(eq + 1).Trim(), NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out parsed) || !IsValid(parsed)) return false;
                percent = parsed;
                return true;
            }
            return false;
        }

        static bool IsValid(decimal percent)
        {
            return percent >= MinimumPercent && percent <= MaximumPercent && decimal.Round(percent, 2) == percent;
        }

        internal static decimal LoadFrom(string path)
        {
            try
            {
                decimal parsed;
                return File.Exists(path) && TryParse(File.ReadAllText(path), out parsed) ? parsed : DefaultPercent;
            }
            catch { return DefaultPercent; }
        }

        internal static void SaveTo(string path, decimal percent)
        {
            if (string.IsNullOrWhiteSpace(path) || !IsValid(percent))
                throw new ArgumentOutOfRangeException("percent", "Y 轴增益必须为 0.00% 到 100.00%，并精确到小数点后两位。");
            string full = Path.GetFullPath(path), dir = Path.GetDirectoryName(Path.GetFullPath(path));
            Directory.CreateDirectory(dir);
            string temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, "gain=" + percent.ToString("0.00", CultureInfo.InvariantCulture) + "\r\n",
                    new UTF8Encoding(false));
                if (File.Exists(full)) File.Replace(temp, full, null);
                else File.Move(temp, full);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        public static void Save(decimal percent)
        {
            string path = FilePath;
            SaveTo(path, percent);
            lock (Lock)
            {
                value = percent;
                try { stamp = File.GetLastWriteTimeUtc(path); } catch { stamp = DateTime.MinValue; }
            }
        }
    }

    // 以 16:9 屏幕为基准，菜单预览、写入和回读识别使用同一套 DPI 换算。
    static class DpiModes
    {
        public const int Normal = 0;
        public const int Stretch43 = 1;
        public const int Stretch1610 = 2;
        public const int SuperLowY = 3;
        public const int ConfigureGain = 99;

        public static bool IsValid(int mode)
        {
            return mode == Normal || mode == Stretch43 || mode == Stretch1610 || mode == SuperLowY;
        }

        // 两种拉伸都先以正整数除法向下取整，奇数再减一。正常模式保留 X 原值。
        static int FloorEven(long y) { return (int)(y & ~1L); }
        public static int CsY(int x) { return FloorEven(x * 13333L / 10000); }
        public static int WideY(int x) { return FloorEven(x * 10L / 9); }

        // 仅超低敏 Y 补偿采用六舍七入，允许奇数 DPI。
        public static int CompensatedY(int x, decimal gainPercent)
        {
            if (x <= 0 || gainPercent < DpiGainProfile.MinimumPercent || gainPercent > DpiGainProfile.MaximumPercent ||
                decimal.Round(gainPercent, 2) != gainPercent) return 0;
            decimal y = x * (100m + gainPercent) / 100m;
            decimal whole = decimal.Floor(y);
            if (y - whole >= 0.7m) whole++;
            return whole <= int.MaxValue ? (int)whole : 0;
        }

        public static int YForMode(int x, int mode)
        {
            return YForMode(x, mode, DpiGainProfile.Percent);
        }

        internal static int YForMode(int x, int mode, decimal gainPercent)
        {
            if (mode == Normal) return x;
            if (mode == Stretch43) return CsY(x);
            if (mode == Stretch1610) return WideY(x);
            if (mode == SuperLowY) return CompensatedY(x, gainPercent);
            return 0;
        }

        public static byte IndependentForMode(int mode) { return (byte)(mode == Normal ? 0 : 1); }

        public static int XForMode(DeviceInfo d, int mode)
        {
            return d.Kind == "Scyrox" && mode == Normal ? d.ScyroxNormalDpi : d.Dpi;
        }

        public static void ApplyConfirmed(DeviceInfo d, int mode)
        {
            d.Dpi = XForMode(d, mode);
            d.DpiY = YForMode(d.Dpi, mode);
            if (d.Kind == "Scyrox") d.DpiIndependent = IndependentForMode(mode);
        }

        public static string Label(int mode)
        {
            if (mode == Stretch43) return "4:3 拉伸";
            if (mode == Stretch1610) return "16:10 拉伸";
            if (mode == SuperLowY) return "超低敏 Y 补偿";
            return "正常 DPI";
        }

        // 按实际 X/Y 识别拉伸或超低敏补偿，独立挡位不参与识别。
        public static int RatioMode(DeviceInfo d)
        {
            if (d == null || d.Dpi <= 0 || d.DpiY <= 0 || d.DpiY == d.Dpi) return 0;
            if (d.Slot >= 1 && DpiProfile.IsSplit(DpiProfile.Get(d.Name), d.Slot)) return 0;
            int compensated = CompensatedY(d.Dpi, DpiGainProfile.Percent);
            if (compensated > d.Dpi && d.DpiY == compensated) return SuperLowY;
            if (d.DpiY == CsY(d.Dpi)) return Stretch43;
            if (d.DpiY == WideY(d.Dpi)) return Stretch1610;
            return 0;
        }
    }

    // 高 DPI：声明 DPI 感知，避免 Windows 位图拉伸导致整体发虚；界面按 DPI 比例整体缩放
    static class Ui
    {
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int value);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr hdc, int index);

        public static float Scale = 1f;

        public static void Init()
        {
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }   // Win10 1703+：Per-Monitor V2
            catch { try { SetProcessDpiAwareness(2); } catch { try { SetProcessDPIAware(); } catch { } } }
            try
            {
                IntPtr dc = GetDC(IntPtr.Zero);
                if (dc != IntPtr.Zero)
                {
                    int dpi = GetDeviceCaps(dc, 88);   // LOGPIXELSX
                    ReleaseDC(IntPtr.Zero, dc);
                    if (dpi >= 96 && dpi <= 480) Scale = dpi / 96f;
                }
            }
            catch { }
        }
    }

    // ===== Raw Input：采集每只鼠标的原始位移轨迹（灵敏度复制用）=====
    static class RawMice
    {
        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICE { public ushort UsagePage; public ushort Usage; public uint Flags; public IntPtr Target; }
        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICELIST { public IntPtr Device; public uint Type; }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devs, uint num, uint size);
        [DllImport("user32.dll")]
        static extern uint GetRawInputData(IntPtr hRawInput, uint cmd, IntPtr data, ref uint size, uint headerSize);
        [DllImport("user32.dll")]
        static extern uint GetRawInputDeviceList(IntPtr devices, ref uint num, uint size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint cmd, IntPtr data, ref uint size);

        const uint RIDEV_INPUTSINK = 0x00000100, RIDEV_REMOVE = 0x00000001, RID_INPUT = 0x10000003, RIDI_DEVICENAME = 0x20000007;
        const int RIM_TYPEMOUSE = 0;

        public class Point { public double T, X, Y; }
        public class Track { public string Id = ""; public double X, Y; public int Packets; public List<Point> Points = new List<Point>(); }
        public class MouseRef { public string Id = ""; public string Path = ""; public string HwId = ""; }

        static readonly Dictionary<string, Track> tracks = new Dictionary<string, Track>(StringComparer.Ordinal);
        static readonly Dictionary<IntPtr, string> ids = new Dictionary<IntPtr, string>();
        static readonly object Lock = new object();
        static readonly System.Diagnostics.Stopwatch clock = new System.Diagnostics.Stopwatch();
        public static bool Measuring;

        public static double Now { get { return clock.Elapsed.TotalMilliseconds; } }

        // 后台窗口句柄：只在测量期间注册原始输入。
        // 常驻时若一直注册，鼠标每移动一次（高回报率可达 8000 次/秒）都会给隐藏窗口投递一条
        // WM_INPUT，白白唤醒消息循环，和游戏抢线程与输入处理资源。
        static IntPtr sink;

        public static void Register(IntPtr hwnd) { sink = hwnd; }

        internal static bool SetSink(bool on)
        {
            if (sink == IntPtr.Zero) return false;
            var d = new RAWINPUTDEVICE();
            d.UsagePage = 1; d.Usage = 2;
            d.Flags = on ? RIDEV_INPUTSINK : RIDEV_REMOVE;
            d.Target = on ? sink : IntPtr.Zero;   // RIDEV_REMOVE 要求 Target 为 NULL
            return RegisterRawInputDevices(new RAWINPUTDEVICE[] { d }, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)));
        }

        public static bool Begin()
        {
            // 插拔后输入句柄可能被 Windows 复用。每轮都重新绑定，不继承上轮轨迹。
            lock (Lock) { tracks.Clear(); ids.Clear(); }
            if (!SetSink(true)) return false;
            clock.Restart();
            Measuring = true;
            return true;
        }

        public static void End()
        {
            if (!Measuring) return;
            Measuring = false;
            SetSink(false);
            clock.Stop();
            lock (Lock) { tracks.Clear(); ids.Clear(); }
        }

        // 以系统实际枚举的输入接口为准。一个输入源只能分给一个选择项。
        // ATK 的 HwId 是型号指纹，不能拿它和 USB 的 VID:PID 比。
        internal static List<string> Sources(DeviceInfo selected, List<DeviceInfo> devices, List<MouseRef> raw,
                                             Func<string, Guid> lookup)
        {
            var keys = new List<string>();
            if (selected == null || string.IsNullOrEmpty(selected.Id) || raw == null) return keys;
            foreach (var m in raw)
            {
                if (m == null || string.IsNullOrEmpty(m.Id)) continue;
                var key = ActiveMouse.Match(m.Id, devices, raw, lookup, true);
                if (string.Equals(key, selected.Id, StringComparison.OrdinalIgnoreCase) && !keys.Contains(m.Id))
                    keys.Add(m.Id);
            }
            return keys;
        }

        // 同一物理设备可有多个输入接口。选择本轮位移最多的一条，绝不叠加镜像计数。
        internal static Track SelectTrack(IEnumerable<string> sources, IDictionary<string, Track> data, int axis, double from)
        {
            Track best = null;
            double longest = -1;
            foreach (string id in sources)
            {
                Track t;
                if (!data.TryGetValue(id, out t) || t.Points.Count == 0) continue;
                double length = SensMatch.AxisPath(t.Points, from, axis);
                if (length > longest) { best = t; longest = length; }
            }
            return best;
        }

        public static Track SnapshotFor(List<string> sources, int axis, double from)
        {
            lock (Lock)
            {
                Track t = SelectTrack(sources, tracks, axis, from);
                if (t == null) return null;
                var copy = new Track { Id = t.Id, Packets = t.Packets };
                copy.Points.AddRange(t.Points);
                return copy;
            }
        }

        // WM_INPUT：解析鼠标原始位移，按物理设备累积轨迹（1ms 同桶只保留最后一个点）
        public static void OnInput(IntPtr lParam)
        {
            if (!Measuring || lParam == IntPtr.Zero) return;
            double t = Now;
            if (t < SensMatch.PrepMs) return;   // 准备期不累计位移、采样数或时长
            uint hdr = (uint)(IntPtr.Size == 8 ? 24 : 16);
            uint size = 0;
            if (GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, hdr) != 0) return;
            if (size < hdr + 20 || size > 2048) return;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                uint sz = size;
                if (GetRawInputData(lParam, RID_INPUT, buf, ref sz, hdr) != size) return;
                if (Marshal.ReadInt32(buf, 0) != RIM_TYPEMOUSE) return;
                IntPtr dev = Marshal.ReadIntPtr(buf, 8);
                int dx = Marshal.ReadInt32(buf, (int)hdr + 12);
                int dy = Marshal.ReadInt32(buf, (int)hdr + 16);
                if (dx == 0 && dy == 0) return;
                string id = IdOf(dev);
                if (id.Length == 0) return;
                lock (Lock)
                {
                    Track tr;
                    if (!tracks.TryGetValue(id, out tr)) { tr = new Track(); tr.Id = id; tracks[id] = tr; }
                    tr.Packets++;
                    tr.X += dx; tr.Y += dy;
                    int n = tr.Points.Count;
                    if (n > 0 && (int)t == (int)tr.Points[n - 1].T)
                    {
                        tr.Points[n - 1].X = tr.X;
                        tr.Points[n - 1].Y = tr.Y;
                    }
                    else if (n < 20000)
                    {
                        var p = new Point(); p.T = t; p.X = tr.X; p.Y = tr.Y;
                        tr.Points.Add(p);
                    }
                }
            }
            catch { }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // 设备键 = 物理实例指纹（同一只鼠标的各 HID 集合相同，同型号两只不同）
        static string IdOf(IntPtr dev)
        {
            lock (Lock) { string s; if (ids.TryGetValue(dev, out s)) return s; }
            string path = NameOf(dev);
            string id = Hid.PhysicalId(path);
            if (string.IsNullOrEmpty(id) || id == path) id = VidPid(path);   // 路径异常时退回 VID:PID
            if (id.Length > 0) lock (Lock) ids[dev] = id;
            return id;
        }

        // 从 Raw Input 设备句柄取接口名（只查询，不打开设备）
        internal static string NameOf(IntPtr dev)
        {
            uint size = 0;
            GetRawInputDeviceInfo(dev, RIDI_DEVICENAME, IntPtr.Zero, ref size);
            if (size == 0 || size > 2048) return "";
            IntPtr buf = Marshal.AllocHGlobal((int)size * 2);
            try
            {
                uint sz = size;
                uint count = GetRawInputDeviceInfo(dev, RIDI_DEVICENAME, buf, ref sz);
                if (count == 0 || count == uint.MaxValue || count > size) return "";
                return Marshal.PtrToStringUni(buf) ?? "";
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // 列出当前所有鼠标：Raw Input 只枚举，不发任何 HID 命令，用于陌生型号占位显示
        public static List<MouseRef> ListMice()
        {
            var result = new List<MouseRef>();
            uint count = 0;
            uint size = (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICELIST));
            if (GetRawInputDeviceList(IntPtr.Zero, ref count, size) == uint.MaxValue || count == 0) return result;
            IntPtr buf = Marshal.AllocHGlobal((int)(count * size));
            try
            {
                uint n = count;
                if (GetRawInputDeviceList(buf, ref n, size) == uint.MaxValue) return result;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (uint i = 0; i < n; i++)
                {
                    IntPtr p = new IntPtr(buf.ToInt64() + (long)i * size);
                    if ((uint)Marshal.ReadInt32(p, IntPtr.Size) != RIM_TYPEMOUSE) continue;
                    string path = NameOf(Marshal.ReadIntPtr(p));
                    if (path.Length == 0) continue;
                    string key = VidPid(path);
                    if (key.Length == 0) continue;
                    var mr = new MouseRef();
                    mr.Path = path;
                    mr.HwId = key;
                    mr.Id = Hid.PhysicalId(path);
                    if (mr.Id.Length == 0 || !seen.Add(mr.Id)) continue;
                    result.Add(mr);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return result;
        }

        // 从设备接口名提取 "vid:pid"（如 1532:00e6）
        public static string VidPid(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            int v = path.IndexOf("vid_", StringComparison.OrdinalIgnoreCase);
            int p = path.IndexOf("pid_", StringComparison.OrdinalIgnoreCase);
            if (v < 0 || p < 0 || v + 8 > path.Length || p + 8 > path.Length) return "";
            return path.Substring(v + 4, 4).ToLowerInvariant() + ":" + path.Substring(p + 4, 4).ToLowerInvariant();
        }
    }

    // ===== 灵敏度匹配：移植 ClickSyncMouseTester（MIT）的等时间分箱 + 时滞搜索 + 稳健拟合 =====
    // 两只鼠标同时平移时，原始计数比 ≈ DPI 比；推荐目标 DPI = 目标当前 DPI × scale
    static class SensMatch
    {
        public const double PrepMs = 500, TimeoutMs = 8000, DrainMs = 48, GoalCm = 10;
        const int MaxLag = 24, MaxBins = 128, MinBins = 8;
        const double Eps = 1e-12, MaxResidual = 0.12, MaxSpread = 0.02;

        public enum Fail { None, Timeout, TooFast, InsufficientPackets, Unsynchronized, DirectionMismatch, PathShapeMismatch, UnstableScale, InvalidInput }

        public class Result
        {
            public double Scale, RotationDeg, Residual, Spread, Lag, Overlap;
            public int Dpi, PacketsRef, PacketsTgt;
            public bool Sequential;
            public double ReferencePath, TargetPath;
        }

        struct Pair { public double AX, AY, BX, BY; }
        struct Fit { public bool Ok; public double Scale, Rotation, Residual; }

        // 沿指定轴累计移动量（axis：0=双轴路径长度，1=水平，2=垂直）
        public static double AxisPath(List<RawMice.Point> pts, double fromT, int axis)
        {
            double sum = 0, lx = 0, ly = 0;
            bool has = false;
            for (int i = 0; i < pts.Count; i++)
            {
                if (pts[i].T < fromT) continue;
                if (has)
                {
                    double dx = pts[i].X - lx, dy = pts[i].Y - ly;
                    if (axis == 1) sum += Math.Abs(dx);
                    else if (axis == 2) sum += Math.Abs(dy);
                    else sum += Math.Sqrt(dx * dx + dy * dy);
                }
                lx = pts[i].X; ly = pts[i].Y; has = true;
            }
            return sum;
        }

        // 单手先后测量时，检查路径是否大致沿同一方向，减少来回修正带来的误差。
        public static double DirectionConsistency(List<RawMice.Point> pts, double fromT, int axis)
        {
            if (pts == null) return 0;
            double path = 0, firstX = 0, firstY = 0, lastX = 0, lastY = 0, lx = 0, ly = 0;
            bool has = false;
            for (int i = 0; i < pts.Count; i++)
            {
                RawMice.Point p = pts[i];
                if (p.T < fromT) continue;
                if (has)
                {
                    double dx = p.X - lx, dy = p.Y - ly;
                    if (axis == 1) path += Math.Abs(dx);
                    else if (axis == 2) path += Math.Abs(dy);
                    else path += Math.Sqrt(dx * dx + dy * dy);
                }
                else { has = true; firstX = p.X; firstY = p.Y; }
                lastX = p.X; lastY = p.Y;
                lx = p.X; ly = p.Y;
            }
            if (path <= Eps || !has) return 0;
            double dxNet = lastX - firstX, dyNet = lastY - firstY;
            double net = axis == 1 ? Math.Abs(dxNet)
                      : axis == 2 ? Math.Abs(dyNet)
                                  : Math.Sqrt(dxNet * dxNet + dyNet * dyNet);
            return Math.Min(1.0, net / path);
        }

        // 先后滑动依赖两次经过相同物理距离，计算方式与同步模式使用相同的 DPI 比例方向。
        public static Fail AnalyzeSequential(double referencePath, double targetPath, int targetDpi, out Result result)
        {
            result = null;
            if (double.IsNaN(referencePath) || double.IsInfinity(referencePath) ||
                double.IsNaN(targetPath) || double.IsInfinity(targetPath) ||
                referencePath <= 0 || targetPath <= 0 || targetDpi < 50 || targetDpi > 42000)
                return Fail.InvalidInput;
            if (referencePath < 400 || targetPath < 400) return Fail.InsufficientPackets;

            double scale = referencePath / targetPath;
            double exact = targetDpi * scale;
            if (double.IsNaN(exact) || double.IsInfinity(exact) || exact < 50 || exact > 42000)
                return Fail.InvalidInput;
            var r = new Result();
            r.Scale = scale;
            r.Dpi = (int)Math.Round(exact, MidpointRounding.AwayFromZero);
            r.Sequential = true;
            r.ReferencePath = referencePath;
            r.TargetPath = targetPath;
            result = r;
            return Fail.None;
        }

        static void Pos(List<RawMice.Point> pts, double t, out double x, out double y)
        {
            int lo = 0, hi = pts.Count;
            while (lo < hi) { int mid = (lo + hi) / 2; if (pts[mid].T < t) lo = mid + 1; else hi = mid; }
            if (lo == 0) { x = pts[0].X; y = pts[0].Y; return; }
            if (lo >= pts.Count) { x = pts[pts.Count - 1].X; y = pts[pts.Count - 1].Y; return; }
            RawMice.Point a = pts[lo - 1], b = pts[lo];
            double dt = b.T - a.T;
            double k = dt > 0 ? (t - a.T) / dt : 0;
            x = a.X + k * (b.X - a.X);
            y = a.Y + k * (b.Y - a.Y);
        }

        static void Displacements(List<RawMice.Point> pts, double w0, double w1, double lag, int count, out double[] xs, out double[] ys)
        {
            xs = new double[count]; ys = new double[count];
            double px, py;
            Pos(pts, w0 + lag, out px, out py);
            for (int i = 0; i < count; i++)
            {
                double t = w0 + (w1 - w0) * (i + 1) / count;
                double nx, ny;
                Pos(pts, t + lag, out nx, out ny);
                xs[i] = nx - px; ys[i] = ny - py;
                px = nx; py = ny;
            }
        }

        // axis：0=双轴综合，1=只比水平分量，2=只比垂直分量（X/Y 独立 DPI 时用单轴）
        static Pair[] MakePairs(double[] ax, double[] ay, double[] bx, double[] by, int n, int axis)
        {
            var ps = new Pair[n];
            for (int i = 0; i < n; i++)
            {
                double axv = ax[i], ayv = ay[i], bxv = bx[i], byv = by[i];
                if (axis == 1) { ayv = 0; byv = 0; }
                else if (axis == 2) { axv = 0; bxv = 0; }
                ps[i].AX = axv; ps[i].AY = ayv;
                ps[i].BX = bxv; ps[i].BY = byv;
            }
            return ps;
        }

        static double AxisLen(double x, double y, int axis)
        {
            if (axis == 1) return Math.Abs(x);
            if (axis == 2) return Math.Abs(y);
            return Math.Sqrt(x * x + y * y);
        }

        // 对称几何均值拟合：交换两只鼠标得到互为倒数的 scale
        static Fit FitPairs(Pair[] ps, double[] weights)
        {
            double aa = 0, bb = 0, ab = 0, cross = 0;
            for (int i = 0; i < ps.Length; i++)
            {
                double w = weights == null ? 1.0 : weights[i];
                double a2 = ps[i].AX * ps[i].AX + ps[i].AY * ps[i].AY;
                double b2 = ps[i].BX * ps[i].BX + ps[i].BY * ps[i].BY;
                aa += w * a2; bb += w * b2;
                ab += w * (ps[i].AX * ps[i].BX + ps[i].AY * ps[i].BY);
                cross += w * (ps[i].BX * ps[i].AY - ps[i].BY * ps[i].AX);
            }
            var f = new Fit();
            if (aa <= Eps || bb <= Eps) return f;
            f.Ok = true;
            f.Scale = Math.Sqrt(aa / bb);
            f.Rotation = Math.Atan2(cross, ab);
            double denom = aa * bb;
            double v = denom > 0 ? Math.Sqrt(ab * ab + cross * cross) / Math.Sqrt(denom) : 0;
            if (v > 1) v = 1;
            f.Residual = Math.Sqrt(Math.Max(0, 2 - 2 * v));
            return f;
        }

        static double[] Errors(Pair[] ps, Fit fit)
        {
            var err = new double[ps.Length];
            double sin = Math.Sin(fit.Rotation), cos = Math.Cos(fit.Rotation);
            for (int i = 0; i < ps.Length; i++)
            {
                double px = fit.Scale * (cos * ps[i].BX - sin * ps[i].BY);
                double py = fit.Scale * (sin * ps[i].BX + cos * ps[i].BY);
                double diff = Math.Sqrt((ps[i].AX - px) * (ps[i].AX - px) + (ps[i].AY - py) * (ps[i].AY - py));
                double la = Math.Sqrt(ps[i].AX * ps[i].AX + ps[i].AY * ps[i].AY);
                double lb = fit.Scale * Math.Sqrt(ps[i].BX * ps[i].BX + ps[i].BY * ps[i].BY);
                err[i] = diff / Math.Max(1.0, (la + lb) * 0.5);
            }
            return err;
        }

        // 迭代加权，压低个别打滑/碰撞的采样；大面积偏离则判为轨迹形状不一致
        static Fail Robust(Pair[] ps, out Fit fit, out double[] weights)
        {
            weights = new double[ps.Length];
            for (int i = 0; i < weights.Length; i++) weights[i] = 1.0;
            fit = FitPairs(ps, weights);
            if (!fit.Ok) return Fail.Unsynchronized;
            for (int it = 0; it < 4; it++)
            {
                double[] err = Errors(ps, fit);
                double[] sorted = (double[])err.Clone();
                Array.Sort(sorted);
                double cutoff = sorted[sorted.Length / 2] * 2.5;
                if (cutoff < 0.015) cutoff = 0.015;
                if (cutoff > 0.08) cutoff = 0.08;
                for (int i = 0; i < err.Length; i++)
                {
                    double w = cutoff / Math.Max(err[i], Eps);
                    if (w > 1) w = 1;
                    weights[i] = w * w;
                }
                fit = FitPairs(ps, weights);
                if (!fit.Ok) return Fail.Unsynchronized;
            }
            int rejected = 0;
            for (int i = 0; i < weights.Length; i++) if (weights[i] < 0.25) rejected++;
            if (rejected * 5 > ps.Length || fit.Residual > MaxResidual) return Fail.PathShapeMismatch;
            return Fail.None;
        }

        // requested = 滑动起止时间（绝对毫秒）；axis：0=双轴、1=水平、2=垂直
        // 失败返回原因，成功返回 Fail.None 并给出结果
        public static Fail Analyze(List<RawMice.Point> a, List<RawMice.Point> b, double t0, double t1, int targetDpi, int axis, out Result result)
        {
            result = null;
            if (a == null || b == null || a.Count < 2 || b.Count < 2) return Fail.InsufficientPackets;
            if (!(t1 > t0)) return Fail.InvalidInput;

            double firstA = a[0].T, firstB = b[0].T;
            double lastA = a[a.Count - 1].T, lastB = b[b.Count - 1].T;
            double w0 = Math.Max(t0, Math.Max(firstB, firstA + MaxLag));
            double w1 = Math.Min(t1, Math.Min(lastB, lastA - MaxLag));
            if (!(w1 > w0)) return Fail.Unsynchronized;
            double overlap = (w1 - w0) / (t1 - t0);
            if (overlap < 0.75) return Fail.Unsynchronized;
            double trim = (w1 - w0) * 0.05;
            w0 += trim; w1 -= trim;
            if (!(w1 > w0)) return Fail.Unsynchronized;

            int count = (int)((w1 - w0) / 24.0);
            if (count < MinBins) count = MinBins;
            if (count > MaxBins) count = MaxBins;

            double[] tx, ty, ax0, ay0;
            Displacements(b, w0, w1, 0, count, out tx, out ty);
            Displacements(a, w0, w1, 0, count, out ax0, out ay0);
            double travelA = 0, travelB = 0;
            for (int i = 0; i < count; i++)
            {
                travelA += AxisLen(ax0[i], ay0[i], axis);
                travelB += AxisLen(tx[i], ty[i], axis);
            }
            int limit = (int)(Math.Min(travelA, travelB) * MaxResidual);
            if (limit < MinBins) limit = MinBins;
            if (limit < count)
            {
                count = limit;
                Displacements(b, w0, w1, 0, count, out tx, out ty);
            }

            // 时滞搜索：两只鼠标报告时序可能不同，±24ms 内取残差最小的偏移
            double bestLag = 0, bestRes = double.PositiveInfinity;
            double[] cand = new double[MaxLag * 2 + 1];
            for (int i = 0; i < cand.Length; i++) cand[i] = double.PositiveInfinity;
            for (int lag = -MaxLag; lag <= MaxLag; lag++)
            {
                double[] sx, sy;
                Displacements(a, w0, w1, lag, count, out sx, out sy);
                Fit fc = FitPairs(MakePairs(sx, sy, tx, ty, count, axis), null);
                if (!fc.Ok) continue;
                cand[lag + MaxLag] = fc.Residual;
                if (fc.Residual < bestRes - 1e-6 || (Math.Abs(fc.Residual - bestRes) <= 1e-6 && Math.Abs(lag) < Math.Abs(bestLag)))
                {
                    bestRes = fc.Residual; bestLag = lag;
                }
            }
            if (double.IsInfinity(bestRes) || bestRes > 0.35) return Fail.Unsynchronized;
            if (Math.Abs(bestLag) == MaxLag)
            {
                int nb = (int)(bestLag - Math.Sign(bestLag) + MaxLag);
                if (cand[nb] > bestRes + 0.001) return Fail.Unsynchronized;
            }

            double[] px, py;
            Displacements(a, w0, w1, bestLag, count, out px, out py);
            Pair[] pairs = MakePairs(px, py, tx, ty, count, axis);
            int moving = 0;
            for (int i = 0; i < count; i++)
                if (AxisLen(px[i], py[i], axis) >= 4 && AxisLen(tx[i], ty[i], axis) >= 4) moving++;
            if (moving < MinBins) return Fail.InsufficientPackets;

            Fit est;
            double[] weights;
            Fail rf = Robust(pairs, out est, out weights);
            if (rf != Fail.None) return rf;
            if (Math.Abs(est.Rotation * 180.0 / Math.PI) > 35) return Fail.DirectionMismatch;

            // 分段比例一致性：6 段各自的 scale 偏差（扣掉计数分辨率）不能超过 2%
            double spread = 0;
            for (int seg = 0; seg < 6; seg++)
            {
                int from = seg * count / 6, to = (seg + 1) * count / 6;
                int n = to - from;
                if (n < 2) continue;
                var sub = new Pair[n];
                var sw = new double[n];
                Array.Copy(pairs, from, sub, 0, n);
                Array.Copy(weights, from, sw, 0, n);
                Fit local = FitPairs(sub, sw);
                if (!local.Ok) return Fail.Unsynchronized;
                double sax = 0, say = 0, sbx = 0, sby = 0;
                for (int i = from; i < to; i++)
                {
                    sax += pairs[i].AX; say += pairs[i].AY;
                    sbx += pairs[i].BX; sby += pairs[i].BY;
                }
                double lena = Math.Sqrt(sax * sax + say * say);
                double lenb = Math.Sqrt(sbx * sbx + sby * sby);
                if (lena <= 1 || lenb <= 1) return Fail.InsufficientPackets;
                double res = Math.Sqrt(2.0) * (1.0 / Math.Max(1.0, lena) + 1.0 / Math.Max(1.0, lenb));
                double localScale = lena / lenb;
                double s = Math.Abs(Math.Log(localScale / est.Scale)) - res;
                if (s < 0) s = 0;
                if (s > spread) spread = s;
                if (Math.Abs(local.Rotation - est.Rotation) * 180.0 / Math.PI > 8) return Fail.PathShapeMismatch;
            }

            // 二次时间尺度复核
            int coarseCount = Math.Max(count / 2, MinBins);
            double[] ctx, cty, cax, cay;
            Displacements(b, w0, w1, 0, coarseCount, out ctx, out cty);
            Displacements(a, w0, w1, bestLag, coarseCount, out cax, out cay);
            Fit coarse;
            double[] cw;
            rf = Robust(MakePairs(cax, cay, ctx, cty, coarseCount, axis), out coarse, out cw);
            if (rf != Fail.None) return rf;
            double cs = Math.Abs(Math.Log(coarse.Scale / est.Scale));
            if (cs > spread) spread = cs;
            if (spread > MaxSpread) return Fail.UnstableScale;

            var r = new Result();
            r.Scale = est.Scale;
            r.RotationDeg = est.Rotation * 180.0 / Math.PI;
            r.Residual = est.Residual;
            r.Spread = spread;
            r.Lag = bestLag;
            r.Overlap = overlap;
            r.Dpi = (int)Math.Round(targetDpi * est.Scale, MidpointRounding.AwayFromZero);
            if (r.Dpi < 1 || r.Dpi > 42000) return Fail.InvalidInput;
            r.PacketsRef = a.Count; r.PacketsTgt = b.Count;
            result = r;
            return Fail.None;
        }
    }

    // ===== 型号表：exe 同目录的 models.ini，新增型号不用重新编译 =====
    // 段落名 = 型号键：[1532:00e6]（厂商:产品）或 [atk:01361e]（协议指纹），写 [*] 表示所有型号
    //   name   = 显示名称
    //   avatar = avatar.ini 里的键（razer / x1 / a9 …）
    //   color  = 纯色圆点 #RRGGBB
    //   write  = 允许的写入项，逗号分隔（rate / sensor / sleep / motion / esports / dpi / none）
    static class Models
    {
        public class Entry { public string Name, Avatar, Color, Write; }

        static Dictionary<string, Entry> map;
        static DateTime stamp = DateTime.MinValue;
        public static void Invalidate() { lock (Lock) stamp = DateTime.MaxValue; }
        static readonly object Lock = new object();

        static string FilePath
        {
            get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "models.ini"); }
        }

        public static Entry Find(string kind, string hwId)
        {
            Load();
            lock (Lock)
            {
                if (map == null || map.Count == 0) return null;
                Entry e;
                if (!string.IsNullOrEmpty(hwId) && map.TryGetValue(kind + ":" + hwId, out e)) return e;
                if (!string.IsNullOrEmpty(hwId) && map.TryGetValue(hwId, out e)) return e;   // 只写 VID:PID 时对全厂商生效
                if (map.TryGetValue("*", out e)) return e;
                return null;
            }
        }

        static void Load()
        {
            string f = FilePath;
            DateTime st;
            try { st = File.Exists(f) ? File.GetLastWriteTimeUtc(f) : DateTime.MinValue; } catch { st = DateTime.MinValue; }
            lock (Lock)
            {
                if (map != null && st == stamp) return;
                stamp = st;
                map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
                if (st == DateTime.MinValue) return;
                string[] lines;
                try { lines = File.ReadAllLines(f); } catch { return; }

                string cur = null;
                foreach (string raw in lines)
                {
                    string s = raw.Trim();
                    if (s.Length == 0 || s[0] == '#' || s[0] == ';') continue;
                    if (s[0] == '[' && s[s.Length - 1] == ']')
                    {
                        cur = s.Substring(1, s.Length - 2).Trim();
                        if (cur.Length > 0 && !map.ContainsKey(cur)) map[cur] = new Entry();
                        continue;
                    }
                    if (cur == null) continue;
                    int eq = s.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = s.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = s.Substring(eq + 1).Trim();
                    Entry e = map[cur];
                    if (k == "name") e.Name = v;
                    else if (k == "avatar") e.Avatar = v;
                    else if (k == "color") e.Color = v;
                    else if (k == "write") e.Write = v;
                }
            }
        }

        // 用型号表覆盖读取到的名称/头像/颜色，并记录可写能力
        public static void Apply(DeviceInfo d)
        {
            if (d.DefaultName == null)
            {
                d.DefaultName = d.Name; d.DefaultKey = d.Key;
                d.DefaultCaps = d.WriteCaps; d.DefaultSwatch = d.Swatch;
            }
            else
            {
                d.Name = d.DefaultName; d.Key = d.DefaultKey;
                d.WriteCaps = d.DefaultCaps; d.Swatch = d.DefaultSwatch;
            }
            var e = Find(d.Kind, d.HwId);
            if (e == null) return;
            if (!string.IsNullOrEmpty(e.Name)) d.Name = e.Name;
            if (!string.IsNullOrEmpty(e.Avatar)) d.Key = e.Avatar;
            if (!string.IsNullOrEmpty(e.Color))
            {
                try { d.Swatch = ColorTranslator.FromHtml(e.Color); } catch { }
            }
            if (!string.IsNullOrEmpty(e.Write)) d.WriteCaps = e.Write;
        }

        // 型号是否在表里有条目；ATK 写操作只允许已知型号或型号表显式授权的能力。
        public static bool Known(string kind, string hwId)
        {
            return Find(kind, hwId) != null;
        }
    }

    // ===== 读取逻辑 =====
    [Flags]
    enum RefreshReason { Tick = 0, Open = 1, Devices = 2, Manual = 4, Resume = 8 }
    enum ReadMode { None, Battery, Details, Manual }

    sealed class RefreshPlan
    {
        public ReadMode Razer, Other;
        public bool Rescan, PauseRazer, Resume;
        public long AtSecond;
        // 记录真正访问过的 Scyrox 接口，不能把计划到期等同于已经读取。
        HashSet<string> scyroxProbed, scyroxDeferred;
        public void MarkScyrox(string id, bool attempted)
        {
            if (attempted)
            {
                if (scyroxProbed == null) scyroxProbed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                scyroxProbed.Add(id);
            }
            else
            {
                if (scyroxDeferred == null) scyroxDeferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                scyroxDeferred.Add(id);
            }
        }
        public bool TriedScyrox(string id) { return scyroxProbed != null && scyroxProbed.Contains(id); }
        public bool DeferredScyrox(string id) { return scyroxDeferred != null && scyroxDeferred.Contains(id); }
        public bool AlreadyListed(string id) { return individual != null && individual.ContainsKey(id); }
        HashSet<string> probed;
        public HashSet<string> RazerProbed
        {
            get { return probed ?? (probed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)); }
        }
        Dictionary<string, ReadMode> individual;
        public bool DeviceRazerDue, DeviceOtherDue;
        public void SetMode(DeviceInfo d, ReadMode mode)
        {
            if (individual == null) individual = new Dictionary<string, ReadMode>(StringComparer.OrdinalIgnoreCase);
            individual[d.Id] = mode;
            if (mode == ReadMode.None) return;
            if (d.Kind == "Razer") DeviceRazerDue = true;
            else DeviceOtherDue = true;
        }
        public ReadMode For(string id, bool razer = false)
        {
            ReadMode mode;
            if (individual != null && id != null && individual.TryGetValue(id, out mode)) return mode;
            return razer ? Razer : Other;
        }
        public bool Empty { get { return !Rescan && !DeviceRazerDue && !DeviceOtherDue && Razer == ReadMode.None && Other == ReadMode.None; } }
    }

    // 在 UI 线程用单调时钟独立计算两组的到期时间。检查时间不会打开设备。
    sealed class RefreshSchedule
    {
        public const int RazerPanelSeconds = 60, RazerBackgroundSeconds = 300;
        long razer = -1, other = -1, otherDetails = -1, razerDetails = -1;
        bool paused;

        public void OtherDetailsRead(long now) { other = otherDetails = now; }
        public void Identified(long now) { razer = razerDetails = other = otherDetails = now; }

        public RefreshPlan Next(long now, RefreshReason reason, bool game, bool panel, bool charging, bool idle, PollRule rule = null)
        {
            bool manual = (reason & RefreshReason.Manual) != 0;
            bool open = (reason & RefreshReason.Open) != 0;
            bool devices = (reason & RefreshReason.Devices) != 0;
            bool resume = (reason & RefreshReason.Resume) != 0;
            var plan = new RefreshPlan { AtSecond = now, Resume = resume, Rescan = devices || resume || manual || (paused && !game), PauseRazer = game && !manual };
            paused = game;
            if (manual)
            {
                plan.Razer = plan.Other = ReadMode.Manual;
            }
            else
            {
                int custom = rule == null ? 0 : panel || open ? rule.Panel : rule.Background;
                int rzPeriod = custom == 0 ? (panel || open ? RazerPanelSeconds : RazerBackgroundSeconds)
                    : Math.Max(RazerPanelSeconds, custom);
                if (custom >= 0 && !game && (razer < 0 || now - razer >= rzPeriod))
                    plan.Razer = razer < 0 || open || (panel && now - razerDetails >= RazerBackgroundSeconds)
                        ? ReadMode.Details : ReadMode.Battery;

                int period = custom > 0 ? custom : panel ? 30 : charging ? 60 : idle ? 600 : 120;
                if (game) period = Math.Max(600, period);
                if (custom >= 0 && (other < 0 || (custom == 0 && (resume || (open && now - otherDetails >= 8)))))
                    plan.Other = ReadMode.Details;
                else if (custom >= 0 && now - other >= period)
                    plan.Other = open || resume ? ReadMode.Details : ReadMode.Battery;
            }
            if (plan.Razer != ReadMode.None) razer = now;
            if (plan.Other != ReadMode.None) other = now;
            if (plan.Razer >= ReadMode.Details) razerDetails = now;
            if (plan.Other >= ReadMode.Details) otherDetails = now;
            return plan;
        }
    }

    // 正常一挡、充电开关立即更新。大幅跳变先保留旧值，下一次真实读数可确认连续变化。
    sealed class ReadingFilter
    {
        class State { public int Level, Pending = -1; public DateTime ReadAt; }
        readonly Dictionary<string, State> stable = new Dictionary<string, State>(StringComparer.OrdinalIgnoreCase);

        public void Confirm(List<DeviceInfo> list)
        {
            var alive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in list)
            {
                if (!d.Ok) continue;
                string id = d.Id.Length > 0 ? d.Id : d.Path;
                if (id.Length == 0) continue;
                alive.Add(id);
                if (d.Cached) continue;
                State st;
                if (!stable.TryGetValue(id, out st)) stable[id] = st = new State { Level = d.Level };
                int step = Math.Max(1, d.BatteryStep);
                int delta = d.Level - st.Level;
                bool follows = st.Pending >= 0 && Math.Sign(delta) == Math.Sign(st.Pending - st.Level)
                            && Math.Abs(d.Level - st.Pending) <= Math.Max(5, step);
                // 慢轮询下，快充可能连续上涨超过一挡。单次极端值仍保留确认。
                bool chargingUp = d.Charge != 0 && st.Pending > st.Level && d.Level > st.Pending && d.Level < 100;
                if (Math.Abs(delta) <= step || follows || chargingUp)
                {
                    st.Level = d.Level;
                    st.Pending = -1;
                    st.ReadAt = d.ReadAtUtc = DateTime.UtcNow;
                }
                else
                {
                    st.Pending = d.Level;
                    d.Level = st.Level;
                    d.ReadAtUtc = st.ReadAt;
                    d.Cached = true;
                }
            }
            foreach (string id in stable.Keys.Where(k => !alive.Contains(k)).ToList()) stable.Remove(id);
        }
    }

    static class Reader
    {
        // 一次刷新的总时间预算（超过后不再继续读剩余设备，避免某只半睡时拖慢整次刷新）
        static DateTime deadline = DateTime.MaxValue;
        static bool TimeUp { get { return DateTime.Now > deadline; } }

        // 上一次刷新的分项耗时（--log 诊断用）
        public static long MsEnum, MsRazer, MsAtk, MsDarmo, MsScyrox;

        // 设备枚举结果复用：SetupAPI 枚举是整次刷新里最贵的一步，
        // 插拔、唤醒和手动刷新触发重新枚举，其余时候一分钟内复用。
        static List<Hid.Dev> cachedDevs;
        static volatile List<RawMice.MouseRef> cachedMice;
        internal static List<RawMice.MouseRef> MouseRefs { get { return cachedMice; } }
        static DateTime cachedAt = DateTime.MinValue;

        // 设备是否仍在枚举结果里：接收器插着、鼠标休眠时应答失败，但设备本身还在。
        // 用来区分「真休眠」和「已拔掉」，避免读不到就把整行抹掉。
        public static bool Present(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            var devs = cachedDevs;
            if (devs == null) return false;
            foreach (var d in devs)
                if (string.Equals(Hid.PhysicalId(d.Path), id, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // 仅新增的非雷蛇鼠标接口需要提前刷新。移除靠枚举判断，无需询问其余鼠标。
        internal static bool HasNewMouseInterface(List<Hid.Dev> previous, List<Hid.Dev> current)
        {
            if (previous == null) return false;
            foreach (var d in current)
            {
                bool mouse = IsAtkCommand(d) ||
                    (d.Vid == Hid.DARMO_VID && d.UsagePage == 0xFF0A && (d.OutLen >= 64 || d.FeatLen >= 64)) ||
                    IsScyroxInterface(d);
                if (mouse && !previous.Any(p => p.Vid == d.Vid && p.UsagePage == d.UsagePage &&
                    p.Usage == d.Usage && p.InLen == d.InLen && p.OutLen == d.OutLen && p.FeatLen == d.FeatLen &&
                    string.Equals(p.Path, d.Path, StringComparison.OrdinalIgnoreCase))) return true;
            }
            return false;
        }

        static List<DeviceInfo> ReadGroup(Func<List<DeviceInfo>> read, out long elapsed)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try { return read(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); return new List<DeviceInfo>(); }
            finally { elapsed = watch.ElapsedMilliseconds; }
        }

        public static List<DeviceInfo> ReadAll(RefreshPlan plan = null, int budgetMs = 1500)
        {
            // 命令行诊断是显式读取，托盘的所有入口都有独立刷新计划。
            if (plan == null) plan = new RefreshPlan { Razer = ReadMode.Manual, Other = ReadMode.Manual, Rescan = true };
            var sw = System.Diagnostics.Stopwatch.StartNew();

            var list = new List<DeviceInfo>();
            List<Hid.Dev> all = cachedDevs;
            if (all == null || plan.Rescan || (DateTime.UtcNow - cachedAt).TotalSeconds >= 60)
            {
                var prior = cachedDevs;
                if (plan.Razer == ReadMode.Manual) prior = null;
                else if (plan.Resume && prior != null) prior = prior.Where(d => d.Vid == Hid.RAZER_VID).ToList();
                all = Hid.Enumerate(prior, plan.PauseRazer);
                if (plan.Other < ReadMode.Details && HasNewMouseInterface(cachedDevs, all))
                    plan.Other = ReadMode.Details;
                try { cachedMice = RawMice.ListMice(); }
                catch { cachedMice = null; }
                cachedDevs = all;
                cachedAt = DateTime.UtcNow;
                singleByteDpi.RemoveWhere(p => !all.Any(d => string.Equals(d.Path, p, StringComparison.OrdinalIgnoreCase)));
                foreach (string id in lastRazerTry.Keys.Where(k => !Present(k)).ToList())
                {
                    lastRazerTry.Remove(id);
                    razerPath.Remove(id);
                    chargeVal.Remove(id);
                    metaCache.Remove(id);
                }
            }
            if (plan.Other == ReadMode.Manual || plan.Resume)
            {
                atkCid.Clear(); atkCidAt.Clear(); atkMeta.Clear(); scyroxMeta.Clear(); singleByteDpi.Clear();
            }
            MsEnum = sw.ElapsedMilliseconds;
            deadline = DateTime.Now.AddMilliseconds(budgetMs); // 首次 USB 枚举不占用设备通信的时间预算。

            // 已处于后台工作线程。只有多个厂商同时到期才再并发，未到期的组不创建任务。
            MsRazer = MsAtk = MsDarmo = MsScyrox = 0;
            var groups = new List<Func<List<DeviceInfo>>>(4);
            if (!plan.PauseRazer && all.Any(d => d.Vid == Hid.RAZER_VID && d.FeatLen >= 90 &&
                (plan.DeviceRazerDue || plan.Razer != ReadMode.None || !lastRazerTry.ContainsKey(Hid.PhysicalId(d.Path)))))
                groups.Add(() => ReadGroup(() => ReadRazer(all, plan), out MsRazer));
            if (plan.Other != ReadMode.None || plan.DeviceOtherDue)
            {
                if (all.Any(d => d.Vid == Hid.ATK_VID))
                    groups.Add(() => ReadGroup(() => ReadAtk(all, plan), out MsAtk));
                if (all.Any(d => d.Vid == Hid.DARMO_VID))
                    groups.Add(() => ReadGroup(() => ReadDarmo(all, plan), out MsDarmo));
                if (all.Any(d => d.Vid == Hid.SCYROX_VID || d.Vid == Hid.SCYROX_VID2))
                    groups.Add(() => ReadGroup(() => ReadScyrox(all, plan), out MsScyrox));
            }
            if (groups.Count > 0)
            {
                var others = new List<Task<List<DeviceInfo>>>();
                for (int i = 1; i < groups.Count; i++) others.Add(Task.Run(groups[i]));
                list.AddRange(groups[0]());
                foreach (var job in others) list.AddRange(job.Result);
            }
            if (cachedMice != null) list.AddRange(ReadUnknownMice(list, all, cachedMice));
            foreach (var d in list) { try { Models.Apply(d); } catch { } }   // 型号表覆盖名称/头像/可写能力
            return list;
        }

        // 型号表声明优先；未声明时仅 Razer / ATK 可写
        public static bool CanWriteRate(DeviceInfo d)
        {
            if (d == null) return false;
            if (d.Kind == "Scyrox") return !string.IsNullOrEmpty(d.WriteCaps) && HasWriteCap(d.WriteCaps, "rate");
            if (d.Kind != "ATK" && d.Kind != "Razer") return false;
            if (!string.IsNullOrEmpty(d.WriteCaps))
                return HasWriteCap(d.WriteCaps, "rate");
            return d.Kind == "Razer" || Models.Known(d.Kind, d.HwId);
        }

        // 雷蛇 04/86 挡位表、Scyrox 0x23/0x25、ATK PAW3955 六字节挡位均具备已核对的当前挡位写入路径。
        public static bool CanWriteDpiMode(DeviceInfo d)
        {
            if (d == null || !d.Ok || d.Dpi < 50 || d.DpiY < 50 || d.Slot < 1) return false;
            if (d.Kind == "Razer")
                return d.Slot <= 5 && d.FeatLen >= 90 && (string.IsNullOrEmpty(d.WriteCaps) || HasWriteCap(d.WriteCaps, "dpi"));
            if (d.Kind == "Scyrox")
                return d.Slot <= 6 && d.ScyroxNormalDpi >= 100 && d.ScyroxNormalDpi <= 50000 &&
                    (d.DpiIndependent == 0 || d.DpiIndependent == 1) &&
                    !string.IsNullOrEmpty(d.WriteCaps) && HasWriteCap(d.WriteCaps, "dpi");
            return d.Kind == "ATK" && d.Slot <= 8 && d.AtkMotionInterface && SupportsAtkMotion(d.HwId) &&
                !string.IsNullOrEmpty(d.WriteCaps) && HasWriteCap(d.WriteCaps, "dpi");
        }

        // 设置当前 DPI 挡位的 X/Y 模式，保留其余挡位和配置。
        public static bool SetDpiMode(DeviceInfo info, int mode)
        {
            if (!CanWriteDpiMode(info) || !DpiModes.IsValid(mode) || string.IsNullOrEmpty(info.Path)) return false;
            if (info.Kind == "Scyrox") return SetScyroxDpiMode(info, mode);
            if (info.Kind == "ATK") return SetAtkDpiMode(info, mode);
            using (var c = new Hid.Chan(info.Path, info.FeatLen))
            {
                if (!c.Ok) return false;
                byte[] response = null;
                try { response = ReadRazerStages(c); } catch { }
                byte[] original, updated;
                int targetY;
                if (!TryPrepareRazerDpiStage(response, info.Slot, info.Dpi, info.DpiY, mode,
                    out original, out updated, out targetY)) return false;
                if (targetY == info.DpiY) return true;

                // 即使写入 ACK 丢失，也先回读确认设备实际状态。
                WriteRazerDpiStages(c, updated);
                byte[] actual = null;
                for (int i = 0; i < 5; i++)
                {
                    Thread.Sleep(100);
                    try { actual = ReadRazerStages(c); } catch { actual = null; }
                    if (RazerDpiStagesEqual(actual, updated)) return true;
                    if (RazerDpiStagesEqual(actual, original)) return false;
                }

                // 校验不符时恢复完整原表。恢复是否成功仍以再次读回为准。
                WriteRazerDpiStages(c, original);
                bool restored = false;
                for (int i = 0; i < 5; i++)
                {
                    Thread.Sleep(100);
                    try { actual = ReadRazerStages(c); } catch { actual = null; }
                    if (RazerDpiStagesEqual(actual, original)) { restored = true; break; }
                }
                if (!restored) System.Diagnostics.Debug.WriteLine("Razer DPI mode rollback was not verified for " + info.Name);
                return false;
            }
        }

        static bool HasWriteCap(string caps, string capability)
        {
            return caps.Split(',').Any(x => string.Equals(x.Trim(), capability, StringComparison.OrdinalIgnoreCase));
        }

        public static bool CanWriteSensorMode(DeviceInfo d)
        {
            if (d == null) return false;
            if (d.Kind != "ATK" && d.Kind != "Scyrox") return false;
            if (!string.IsNullOrEmpty(d.WriteCaps)) return HasWriteCap(d.WriteCaps, "sensor");
            return d.Kind == "ATK" && Models.Known(d.Kind, d.HwId);
        }

        public static bool CanWriteSleep(DeviceInfo d)
        {
            if (d == null) return false;
            if (d.Kind == "Darmo")
                return string.IsNullOrEmpty(d.WriteCaps) || HasWriteCap(d.WriteCaps, "sleep");
            if (d.Kind != "ATK" && d.Kind != "Scyrox") return false;
            if (!string.IsNullOrEmpty(d.WriteCaps)) return HasWriteCap(d.WriteCaps, "sleep");
            return d.Kind == "ATK" && Models.Known(d.Kind, d.HwId);
        }

        // 同名鼠标存在多套协议。这里只支持已确认的 COMpx 型号指纹。
        static bool SupportsAtkMotion(string hwId)
        {
            return hwId == "atk:01361e" || hwId == "atk:013d17" || hwId == "atk:014014";
        }

        public static bool CanWriteAtkMotion(DeviceInfo d)
        {
            return d != null && d.Ok && d.Kind == "ATK" && d.AtkMotionInterface
                && SupportsAtkMotion(d.HwId) && (d.MotionSync == 0 || d.MotionSync == 1)
                && !string.IsNullOrEmpty(d.WriteCaps) && HasWriteCap(d.WriteCaps, "motion");
        }

        // 达摩鲨：运动同步 / 电竞模式（含超频挡位）；型号表 write=none 可整体关闭
        public static bool CanWriteDarmoMotion(DeviceInfo d) { return CanWriteDarmoCap(d, "motion"); }
        public static bool CanWriteDarmoMode(DeviceInfo d)
        {
            if (d == null || d.Kind != "Darmo") return false;
            if (string.IsNullOrEmpty(d.WriteCaps)) return true;
            return HasWriteCap(d.WriteCaps, "esports") || HasWriteCap(d.WriteCaps, "sensor");
        }

        static bool CanWriteDarmoCap(DeviceInfo d, string capability)
        {
            if (d == null || d.Kind != "Darmo") return false;
            return string.IsNullOrEmpty(d.WriteCaps) || HasWriteCap(d.WriteCaps, capability);
        }

        // 无线鼠标改有线直供、电池已拆掉：设备会报“充电中 + 1%”或偶尔 0%，不该再当低电量。
        // 有线且电量 ≤2% 视为无电池直供，界面只显示连接方式。
        public static bool IsNoBattery(DeviceInfo d)
        {
            return d != null && d.Ok && d.Link == "有线" && d.Level <= 2
                && (d.Charge != 0 || d.Kind == "Darmo");
        }

        // 型号表的 VID:PID 键（小写四位）
        static string HwKey(ushort vid, ushort pid)
        {
            return vid.ToString("x4") + ":" + pid.ToString("x4");
        }

        // ---------- 达摩鲨（M3 PRO 等，VID 0x1915）----------
        // 厂商接口 UsagePage 0xFF0A，65 字节报文，帧格式 [组件][00][命令][寄存器][数据…][校验]，
        // 校验 = (0xA1 - Σ(前63字节)) & 0xFF。读状态：组件 0x0A / 命令 0x81 / 寄存器 0x01，
        // 响应 [组件]00[8E][01] … 第6字节=充电标志，第7字节=电量%。
        static byte[] BuildDarmoStatus(byte comp)
        {
            var f = new byte[64];
            f[0] = comp; f[2] = 0x81; f[3] = 0x01;
            int s = 0; for (int i = 0; i < 63; i++) s += f[i];
            f[63] = (byte)((0xA1 - s) & 0xFF);
            return f;
        }

        // 达摩鲨 M3 回报率挡位（1=250、2=500、3=1000；0=未设置）
        static readonly int[] DarmoRates = { 0, 250, 500, 1000 };

        // 达摩鲨电竞模式挡位：0=关闭、1=电竞模式、2=超频电竞
        public static int DarmoMode(DeviceInfo d)
        {
            if (d == null || d.Kind != "Darmo") return -1;
            if (d.Boost == 1) return 2;
            if (d.ESports == 1) return 1;
            if (d.Boost == 0 && d.ESports == 0) return 0;
            return -1;
        }

        static List<DeviceInfo> ReadDarmo(List<Hid.Dev> devs, RefreshPlan plan)
        {
            var result = new List<DeviceInfo>();
            var seen = new HashSet<string>();
            foreach (var d in devs)
            {
                if (d.Vid != 0x1915 || d.UsagePage != 0xFF0A) continue;
                // 门禁：报文长度必须对得上 64 字节厂商帧，否则一条命令都不发
                if (d.OutLen < 64 && d.FeatLen < 64) continue;
                ReadMode mode = plan.For(Hid.PhysicalId(d.Path));
                if (mode == ReadMode.None) continue;
                bool full = mode >= ReadMode.Details;

                // 有线直连用组件 0x0A；走 2.4G 接收器中继时用 0x0A|0x40 = 0x4A。先试无线、再试有线。
                byte[] r = null;
                bool wireless = false;
                foreach (byte comp in new byte[] { 0x4A, 0x0A })
                {
                    try { r = Hid.DarmoTransfer(d.Path, BuildDarmoStatus(comp)); } catch { r = null; }
                    if (r != null && r[3] == 0x8E) { wireless = (comp == 0x4A); break; }
                }
                bool statusOk = r != null && r.Length >= 8 && r[3] == 0x8E;

                // 状态命令失败时回退到配置读取：拆电池/有线直供时仍能显示 DPI、开关与休眠
                byte[] b = null;
                if (!statusOk || full)
                {
                    try { b = Hid.DarmoBaseInfo(d.Path); } catch { b = null; }
                }
                if (!statusOk && (b == null || b.Length < 65)) continue;

                var info = new DeviceInfo { Kind = "Darmo", Ok = true };
                if (statusOk)
                {
                    int lv = r[7];
                    if (lv < 0) lv = 0;
                    if (lv > 100) lv = 100;
                    info.Level = lv;
                    info.Charge = r[6];
                    // 回报率：状态响应 payload[8]（= r[9]），M3 为 1=250、2=500、3=1000
                    switch (r[9])
                    {
                        case 1: info.Rate = 250; break;
                        case 2: info.Rate = 500; break;
                        case 3: info.Rate = 1000; break;
                    }
                }

                // 基础信息：命令 0x04 返回当前挡位、各挡 DPI 与开关位（只读）
                if (full && b != null && b.Length >= 65)
                {
                    int mask = b[7];   // f[6]：挡位启用位图
                    int levels = 0;
                    while (mask != 0) { levels += mask & 1; mask >>= 1; }
                    int cur = b[8];    // f[7]：当前挡位
                    int i = (cur >= 1 && cur <= Math.Max(1, levels)) ? cur - 1 : 0;
                    if (i > 4) i = 0;
                    // 每挡 4 字节：X 高、X 低、Y 高、Y 低
                    int x = (b[10 + 4 * i] << 8) | b[9 + 4 * i];
                    int y = (b[12 + 4 * i] << 8) | b[11 + 4 * i];
                    if (x >= 50 && x <= 42000) info.Dpi = x;
                    if (y >= 50 && y <= 42000) info.DpiY = y;
                    int ri = b[6];   // f[5]：回报率挡位（1=250、2=500、3=1000）
                    if (ri > 0 && ri < DarmoRates.Length) info.Rate = DarmoRates[ri];
                    int sys = b[5];   // f[4]：开关位图
                    info.MotionSync = (sys >> 5) & 1;   // bit5：运动同步
                    info.ESports = (sys >> 6) & 1;      // bit6：电竞模式
                    info.Boost = (sys >> 1) & 1;        // bit1：超频电竞（高性能传感器位）
                    int sleep = b[53] | (b[54] << 8);   // f[52..53]：休眠秒（低/高）
                    if (sleep > 0) info.SleepSec = sleep;
                }

                string prod = d.Product;
                bool generic = string.IsNullOrEmpty(prod)
                    || prod.IndexOf("receiver", StringComparison.OrdinalIgnoreCase) >= 0
                    || prod.IndexOf("NRF", StringComparison.OrdinalIgnoreCase) >= 0;
                info.Name = generic ? "达摩鲨 M3 PRO" : prod;
                bool linkWireless = statusOk ? wireless : (b != null && b.Length > 1 && b[1] == 0x44);
                info.Link = linkWireless ? "无线" : "有线";
                info.Path = d.Path;
                info.Id = Hid.PhysicalId(d.Path);
                info.HwId = HwKey(d.Vid, d.Pid);
                info.Key = "m3pro";
                info.Swatch = Color.FromArgb(126, 96, 214);   // 紫
                if (info.Id.Length > 0 && !seen.Add(info.Id)) continue;   // 同一物理设备的不同集合只保留一条
                result.Add(info);
            }
            return result;
        }

        // 通用型产品名（ATK 接收器只报 "Wireless mouse 8k dongle-L"，不含型号）
        static bool IsGenericProduct(string p)
        {
            if (string.IsNullOrEmpty(p)) return true;
            return p.IndexOf("dongle", StringComparison.OrdinalIgnoreCase) >= 0
                || p.IndexOf("wireless mouse", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Razer：毒蝰 V4 Pro（白色）
        static void ResolveRazer(DeviceInfo info, string product)
        {
            bool generic = IsGenericProduct(product);
            info.Name = generic ? "Razer 鼠标" : product;
            info.Swatch = Color.White;
            info.Key = "razer";
        }

        // ATK：接收器是通用配件（X1 Air 与 A9 Air 共用，VID/PID/名称都一样），
        // 只能靠协议里的型号指纹识别。GetMouseCIDMID(0x10) 返回 3 字节：
        // 实测 X1 Air+ = 01 3D 17，A9 Air+ = 01 36 1E
        static void ResolveAtk(DeviceInfo info, string product, byte[] cid)
        {
            bool generic = IsGenericProduct(product);
            info.Link = generic ? "无线" : "有线";   // 走接收器=无线，走线=有线
            // 休眠时接收器不返回 CID：用上次缓存兜底，仍能显示 A9 / X1
            if (cid == null)
            {
                var v = AtkIdOf(info.Id);
                if (v != null && v.Cid != null && v.Cid.Length >= 6)
                {
                    try
                    {
                        cid = new byte[]
                        {
                            Convert.ToByte(v.Cid.Substring(0, 2), 16),
                            Convert.ToByte(v.Cid.Substring(2, 2), 16),
                            Convert.ToByte(v.Cid.Substring(4, 2), 16)
                        };
                    }
                    catch { cid = null; }
                }
            }
            // 接收器共用 VID/PID，型号表只能靠协议指纹区分
            info.HwId = cid == null ? "atk:unknown"
                : "atk:" + cid[0].ToString("x2") + cid[1].ToString("x2") + cid[2].ToString("x2");

            if (cid != null && cid[0] == 0x01 && cid[1] == 0x3D && cid[2] == 0x17)
            {
                info.Name = generic ? "ATK X1 Air+" : product;
                info.Swatch = Color.FromArgb(255, 122, 24);      // 幻影橙
                info.Key = "x1";
                return;
            }
            if (cid != null && cid[0] == 0x01 && cid[1] == 0x36 && cid[2] == 0x1E)
            {
                info.Name = generic ? "ATK A9 Air+" : product;
                info.Swatch = Color.FromArgb(84, 154, 240);      // 蓝色（略偏白）
                info.Key = "a9";
                return;
            }

            info.Name = generic ? "ATK 鼠标" : product;
            info.Swatch = Color.FromArgb(150, 150, 150);
        }

        // 读取 ATK 型号指纹（GetMouseCIDMID 0x10）
        static byte[] ReadAtkCid(Hid.Chan c)
        {
            var b = new byte[17];
            b[0] = 0x08; b[1] = 0x10;
            int sum = (0x08 + 0x10) & 0xFF;
            b[16] = (byte)((0x55 - sum) & 0xFF);
            byte[] r;
            try { r = c.Atk(b, 600); } catch { return null; }
            if (r == null || r.Length < 9 || r[1] != 0x10) return null;
            return new byte[] { r[6], r[7], r[8] };
        }

        // 电量 -> 颜色（绿 / 橙 / 红）
        public static Color LevelColor(int pct)
        {
            if (pct > 50) return Color.FromArgb(48, 196, 118);
            if (pct > 20) return Color.FromArgb(242, 168, 44);
            return Color.FromArgb(238, 86, 86);
        }

        // ATK 传感器/竞技固件模式标签（EEPROM 0xB9；实测 0=普通，1=竞技普通，2=竞技MAX）
        public static string SensorLabel(int mode)
        {
            switch (mode)
            {
                case 0: return "普通";
                case 1: return "竞技普通";
                case 2: return "竞技MAX";
                default: return mode < 0 ? "" : "模式" + mode;
            }
        }

        // Scyrox 赛场模式标签（0=常规，1=赛场模式）
        public static string SensorLabelFor(DeviceInfo d)
        {
            if (d == null) return "";
            if (d.Kind == "Scyrox")
            {
                switch (d.SensorMode)
                {
                    case 0: return "常规";
                    case 1: return "赛场模式";
                    default: return d.SensorMode < 0 ? "" : "模式" + d.SensorMode;
                }
            }
            return SensorLabel(d.SensorMode);
        }

        // 展开档位列表时的详细说明
        public static string SensorOptionLabel(int mode)
        {
            switch (mode)
            {
                case 0: return "普通（动态帧率）";
                case 1: return "竞技普通（动态 / 13k+ fps）";
                case 2: return "竞技 MAX（20k+ fps）";
                default: return SensorLabel(mode);
            }
        }

        // ATK 一级休眠时间标签（EEPROM 0xBB，单位秒）
        public static string SleepLabel(int sec) { return sec < 0 ? "" : sec + "s"; }
        // 达摩鲨休眠按秒存储，整分钟时显示为分钟，避免出现 1800s
        public static string DarmoSleepLabel(int sec)
        {
            if (sec <= 0) return "";
            return sec % 60 == 0 ? (sec / 60) + "分" : sec + "s";
        }

        // ---------- Razer ----------
        // 带 BUSY 重试：状态 0x01=BUSY（游戏中/高负载常见）时短暂等待后重发
        static byte[] RazerRetry(Hid.Chan c, byte cls, byte cmd, byte dataSize, int attempts)
        {
            byte[] r = null;
            for (int i = 0; i < attempts; i++)
            {
                try { r = RazerCommand(c, cls, cmd, dataSize); } catch { r = null; }
                if (r != null && r.Length > 1 && r[1] != 0x01) return r;
                if (i + 1 < attempts) System.Threading.Thread.Sleep(25);
            }
            return r;
        }

        static byte[] RazerRetry(Hid.Chan c, byte cls, byte cmd, byte[] args, int attempts)
        {
            byte[] r = null;
            for (int i = 0; i < attempts; i++)
            {
                try { r = RazerCommand(c, cls, cmd, args, 0x00); } catch { r = null; }
                if (r != null && r.Length > 1 && r[1] != 0x01) return r;
                if (i + 1 < attempts) System.Threading.Thread.Sleep(25);
            }
            return r;
        }

        static byte[] RazerCommand(Hid.Chan c, byte cls, byte cmd, byte dataSize)
        {
            return RazerCommand(c, cls, cmd, dataSize == 0 ? null : new byte[dataSize], 0x00);
        }

        // 带参数版本：args 直接写进 report[8..]，事务 ID 可指定（HyperPolling 接收器要求 0x00/0x01 各发一次）
        static byte[] RazerCommand(Hid.Chan c, byte cls, byte cmd, byte[] args, byte tid)
        {
            var report = new byte[90];
            report[1] = tid;    // 事务 ID
            report[5] = (byte)(args == null ? 0 : args.Length);
            report[6] = cls;
            report[7] = cmd;
            if (args != null)
                for (int i = 0; i < args.Length && 8 + i < 88; i++) report[8 + i] = args[i];
            byte crc = 0;
            for (int i = 1; i <= 86; i++) crc ^= report[i];
            report[88] = crc;

            var send = new byte[c.FeatLen];
            for (int i = 0; i < 90 && (i + 1) < c.FeatLen; i++) send[i + 1] = report[i];
            return c.Feature(send);
        }

        // 有线/无线：00/92 返回「接收器」序列号，直连（有线）时为空
        static string ReadRazerLink(Hid.Chan c)
        {
            byte[] r;
            try { r = RazerRetry(c, 0x00, 0x92, 0x02, 2); } catch { return ""; }
            if (r == null || r.Length <= 9 || r[1] != 0x02) return "";
            for (int i = 9; i < r.Length && i < 31; i++)
                if (r[i] >= 0x20 && r[i] < 0x7F) return "无线";
            return "有线";
        }

        // 回报率：优先 00/C0（HyperPolling，Hz = 8000/编码），否则 00/85（Hz = 1000/编码）
        static int ReadRazerRate(Hid.Chan c)
        {
            byte[] r = null;
            try { r = RazerRetry(c, 0x00, 0xC0, 0x02, 2); } catch { }
            if (r != null && r.Length > 10 && r[1] == 0x02)
            {
                int code = (r[9] << 8) | r[10];
                if (code > 0 && 8000 / code >= 125) return 8000 / code;
            }
            try { r = RazerRetry(c, 0x00, 0x85, 0x01, 2); } catch { return 0; }
            if (r != null && r.Length > 9 && r[1] == 0x02)
            {
                int code = r[9];
                if (code > 0) return 1000 / code;
            }
            return 0;
        }

        // Razer DPI 挡位表（04/86 读、04/06 写）：38 字节参数
        // [0]=保留 [1]=当前挡位(1-5) [2]=挡位数量，之后 5 组 × 7 字节
        // [挡位号][X 高][X 低][Y 高][Y 低][0][0]
        const int RazerStageLen = 0x26;

        static byte[] ReadRazerStages(Hid.Chan c)
        {
            var r = RazerCommand(c, 0x04, 0x86, new byte[RazerStageLen], 0x00);
            if (r == null || r.Length < 9 + RazerStageLen || r[1] != 0x02) return null;
            return r;
        }

        // 切换 DPI 模式时仅修改当前挡位的 Y 字段。
        internal static bool TryPrepareRazerDpiStage(byte[] response, int slot, int expectedX, int expectedY,
            int mode, out byte[] original, out byte[] updated, out int targetY)
        {
            original = updated = null;
            targetY = 0;
            if (response == null || response.Length < 9 + RazerStageLen || response[1] != 0x02 ||
                slot < 1 || slot > 5 || !DpiModes.IsValid(mode) || expectedX < 50 || expectedX > 65535 ||
                expectedY < 50 || expectedY > 65535)
                return false;

            int count = response[11];
            if (count < 1 || count > 5 || slot > count || response[10] != slot) return false;
            var before = new byte[RazerStageLen];
            Array.Copy(response, 9, before, 0, before.Length);
            int offset = 3 + (slot - 1) * 7;
            if (before[offset] != slot) return false;
            int x = (before[offset + 1] << 8) | before[offset + 2];
            int y = (before[offset + 3] << 8) | before[offset + 4];
            if (x != expectedX || y != expectedY) return false;

            int newY = DpiModes.YForMode(x, mode);
            if (newY < 50 || newY > 65535) return false;
            var after = (byte[])before.Clone();
            after[offset + 3] = (byte)(newY >> 8);
            after[offset + 4] = (byte)newY;
            original = before;
            updated = after;
            targetY = newY;
            return true;
        }

        static bool RazerDpiStagesEqual(byte[] response, byte[] expected)
        {
            if (response == null || response.Length < 9 + RazerStageLen || response[1] != 0x02 || expected == null ||
                expected.Length != RazerStageLen) return false;
            for (int i = 0; i < expected.Length; i++)
                if (response[9 + i] != expected[i]) return false;
            return true;
        }

        static bool WriteRazerDpiStages(Hid.Chan c, byte[] data)
        {
            if (data == null || data.Length != RazerStageLen) return false;
            byte[] r = null;
            try { r = RazerRetry(c, 0x04, 0x06, data, 2); } catch { }
            if (r != null && r.Length > 1 && r[1] == 0x02) return true;
            try { r = RazerCommand(c, 0x04, 0x06, data, 0x01); } catch { r = null; }
            return r != null && r.Length > 1 && r[1] == 0x02;
        }

        // 每个物理接口记录上次尝试，插入其他 USB 设备不应触发对已知雷蛇的查询。
        static readonly Dictionary<string, string> razerPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, long> lastRazerTry = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, int> chargeVal = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        class RzMeta { public string Link, Fw; public int Rate, Slot; public long At; }
        static readonly Dictionary<string, RzMeta> metaCache = new Dictionary<string, RzMeta>(StringComparer.OrdinalIgnoreCase);

        // ---------- 陌生型号：只占位，不读取 ----------
        // Raw Input 能列出所有鼠标且无需打开设备；不在三厂商 VID 白名单里的，显示成「我的鼠标」，
        // 方便用户确认新鼠标已被系统识别。真正的电量/DPI 读取需要按 ADAPTING.md 单独适配。
        static bool SupportedVid(string key)
        {
            return key.StartsWith("1532:", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("373b:", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("1915:", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("395a:", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("2fe3:", StringComparison.OrdinalIgnoreCase);
        }

        static List<DeviceInfo> ReadUnknownMice(List<DeviceInfo> known, List<Hid.Dev> all, List<RawMice.MouseRef> preMice)
        {
            var result = new List<DeviceInfo>();
            var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (known != null)
                foreach (var d in known)
                    if (!string.IsNullOrEmpty(d.Id)) have.Add(d.Id);

            // 同一接口下有键盘用途的鼠标集合不显示
            var kbdIfaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (all != null)
                foreach (var d in all)
                    if (d.UsagePage == 1 && d.Usage == 6) kbdIfaces.Add(InterfaceKey(d.Path));

            foreach (var m in preMice)
            {
                if (m.Id.Length == 0 || have.Contains(m.Id)) continue;
                if (SupportedVid(m.HwId)) continue;   // 已适配厂商由各自的读取函数负责
                if (kbdIfaces.Contains(InterfaceKey(m.Path))) continue;   // 键盘/复合设备
                var info = new DeviceInfo();
                info.Kind = "Mouse";
                info.Name = "我的鼠标";
                info.Link = "未识别";
                info.Ok = false;
                info.Level = -1;
                info.Unknown = true;
                info.Path = m.Path;
                info.Id = m.Id;
                info.HwId = m.HwId;
                info.Swatch = Color.FromArgb(150, 150, 150);
                result.Add(info);
                have.Add(m.Id);
            }
            return result;
        }

        // HID 接口键：去掉 &colNN 和 # 之后
        static string InterfaceKey(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string p = path.ToLowerInvariant();
            int hash = p.IndexOf('#');
            if (hash > 0) p = p.Substring(0, hash);
            int col = p.IndexOf("&col", StringComparison.Ordinal);
            if (col > 0) p = p.Substring(0, col);
            return p;
        }

        // Scyrox / V12L（395A / 2FE3）：64 字节报告，[0]=8、[1]=命令、[3]=长度、[62]=状态、[63]=校验和
        // 0x2E 卡片：电量[4]、供电[5]、连接[6]、版本 u16[7]/[9]；0x0B DPI：数量[5]、当前[4]、值 u16(6+2i)
        static byte[] ScyroxFrame(byte cmd, byte[] data)
        {
            return ScyroxFrame(cmd, data == null ? 0 : data.Length, data);
        }

        // 0x23/0x25 的 [3] 是挡位数量，不是字节数
        static byte[] ScyroxFrame(byte cmd, int len, byte[] data)
        {
            var b = new byte[64];
            b[0] = 8; b[1] = cmd; b[3] = (byte)len;
            if (data != null && data.Length > 0)
                Array.Copy(data, 0, b, 4, Math.Min(data.Length, 58));
            int sum = 0;
            for (int i = 0; i < 63; i++) sum = (sum + b[i]) & 255;
            b[63] = (byte)sum;
            return b;
        }

        static byte[] ScyroxFrame(byte cmd) { return ScyroxFrame(cmd, null); }

        static readonly int[] ScyroxRates = { 125, 250, 500, 1000, 2000, 4000, 8000 };

        // 0x27 的开关状态在 0x01 配置流里单独回传：[1]==0x27 且 [3]>0，值在 [4]
        static int ScyroxK20Of(List<byte[]> pkts)
        {
            foreach (var b in pkts)
            {
                if (b[1] != 0x27 || b[3] == 0) continue;
                return b[4] != 0 ? 1 : 0;
            }
            return -1;
        }

        // 0x01 配置流一次解析：赛场[24]、20K(0x27 包[4])、休眠毫秒 u32[27]、回报率索引[18]、移动同步[31]
        static void ReadScyroxConfig(Hid.Chan c, out int tournament, out int k20, out int sleepMs, out int rateIdx, out int motion)
        {
            tournament = -1; k20 = -1; sleepMs = -1; rateIdx = -1; motion = -1;
            var pkts = c.ScyroxStream(ScyroxFrame(0x01), 250, 30);
            byte[] b = null;
            foreach (var p in pkts)
                if (p[1] == 1 && p[3] > 0) { b = p; break; }
            if (b == null) return;
            tournament = b[24] != 0 ? 1 : 0;
            k20 = ScyroxK20Of(pkts);
            motion = b[31] != 0 ? 1 : 0;
            int ms = b[27] | (b[28] << 8) | (b[29] << 16) | (b[30] << 24);
            if (ms > 0 && ms <= 3600000) sleepMs = ms;
            rateIdx = b[18];
        }

        // 0x01 配置流缓存 5 分钟：打开面板不必每次都读
        class ScyroxMeta { public int Rate = -1, Sleep = -1, Mode = -1, K20 = -1, Motion = -1; public long At; }
        static readonly Dictionary<string, ScyroxMeta> scyroxMeta = new Dictionary<string, ScyroxMeta>(StringComparer.OrdinalIgnoreCase);

        static void FillScyroxExtra(Hid.Chan c, DeviceInfo info)
        {
            string key = string.IsNullOrEmpty(info.Path) ? "" : info.Path;
            long now = DateTime.UtcNow.Ticks;
            ScyroxMeta m;
            if (!scyroxMeta.TryGetValue(key, out m) || now - m.At > TimeSpan.FromMinutes(5).Ticks)
            {
                m = new ScyroxMeta();
                int mode, k20, sleepMs, rateIdx, motion;
                ReadScyroxConfig(c, out mode, out k20, out sleepMs, out rateIdx, out motion);
                if (rateIdx >= 0 && rateIdx < ScyroxRates.Length) m.Rate = ScyroxRates[rateIdx];
                if (sleepMs > 0) m.Sleep = sleepMs / 1000;
                m.Mode = mode;
                m.K20 = k20;
                m.Motion = motion;
                m.At = now;
                scyroxMeta[key] = m;
            }
            if (m.Rate > 0) info.Rate = m.Rate;
            if (m.Sleep > 0) info.SleepSec = m.Sleep;
            if (m.Mode >= 0) info.SensorMode = m.Mode;
            if (m.K20 >= 0) info.K20 = m.K20;
            if (m.Motion >= 0) info.MotionSync = m.Motion;
        }

        // 0x0B 的普通 DPI 和 0x23 的独立 X/Y 分开保存。0x25 决定当前档使用哪一组。
        static void ReadScyroxDpi(Hid.Chan c, DeviceInfo info)
        {
            var dpi = c.Scyrox(ScyroxFrame(0x0B), 0x0B, 800);
            if (!ValidScyroxReply(dpi, 0x0B) || dpi[5] < 1 || dpi[5] > 6 || dpi[4] >= dpi[5]) return;
            int idx = dpi[4];
            int normal = dpi[6 + idx * 2] | (dpi[7 + idx * 2] << 8);
            if (normal < 100 || normal > 50000) return;
            // 配置流不完整时只保留普通值供显示，不能用旧的独立开关写入。
            info.ScyroxNormalDpi = info.Dpi = info.DpiY = normal;
            info.DpiIndependent = -1;
            info.Slot = idx + 1;
            ScyroxDpiState state = ReadScyroxDpiState(c, dpi);
            if (state != null) state.ApplyTo(info);
        }

        internal sealed class ScyroxDpiState
        {
            public int Slots, ActiveCount, Slot; // Slots 是配置容量（5/6）；Slot 使用设备协议的 0 起始索引
            public int[] Normal, X, Y;
            public byte[] Independent;

            public int CurrentX { get { return Independent[Slot] == 1 ? X[Slot] : Normal[Slot]; } }
            public int CurrentY { get { return Independent[Slot] == 1 ? Y[Slot] : Normal[Slot]; } }

            public void ApplyTo(DeviceInfo info)
            {
                info.Slot = Slot + 1;
                info.ScyroxNormalDpi = Normal[Slot];
                info.DpiIndependent = Independent[Slot];
                info.Dpi = CurrentX;
                info.DpiY = CurrentY;
            }
        }

        static bool ValidScyroxReply(byte[] reply, byte cmd)
        {
            if (reply == null || reply.Length != 64 || reply[0] != 8 || reply[1] != cmd || reply[62] != 0) return false;
            int sum = 0;
            for (int i = 0; i < 63; i++) sum = (sum + reply[i]) & 255;
            return reply[63] == (byte)sum;
        }

        // 设备只在 0x01 配置流里主动返回 0x23（X/Y 表）和 0x25（独立开关表）；直接查询 0x23/0x25 会返回状态 1 的空包。
        static bool ReadScyroxDpiTables(Hid.Chan c, out byte[] xy, out byte[] independent)
        {
            xy = independent = null;
            var pkts = c.ScyroxStream(ScyroxFrame(0x01), 300, 40);
            foreach (var p in pkts)
            {
                if (p[1] == 0x23 && ValidScyroxReply(p, 0x23) && xy == null) xy = p;
                else if (p[1] == 0x25 && ValidScyroxReply(p, 0x25) && independent == null) independent = p;
            }
            return xy != null && independent != null;
        }

        internal static bool TryDecodeScyroxDpiState(byte[] dpi, byte[] xy, byte[] independent, out ScyroxDpiState state)
        {
            state = null;
            if (!ValidScyroxReply(dpi, 0x0B) || !ValidScyroxReply(xy, 0x23) ||
                !ValidScyroxReply(independent, 0x25)) return false;
            int activeCount = dpi[5], slot = dpi[4];
            if (activeCount < 1 || activeCount > 6 || slot >= activeCount) return false;
            // 0x0B 的 [5] 是当前启用挡位数；配置容量固定为 5，只有出现第 6 档时才扩到 6。
            int slots = (activeCount == 6 || xy[3] == 6) ? 6 : 5;
            int xyCount = xy[3];
            // 所有启用档位的 X/Y 都必须来自本次应答，独立开关表仍需覆盖完整容量。
            if (xyCount < activeCount || xyCount > slots || xy[4] != slot || independent[3] != slots) return false;
            // V12 M 25.25 允许未启用档保留独立开关。缺少该档 X/Y 时只回写设备
            // 实际返回的轴表，避免用普通 DPI 覆盖未知值。其余配置沿用原有整表格式。
            int pairs = slots;
            for (int i = xyCount; i < slots; i++)
                if (independent[4 + i] == 1) { pairs = xyCount; break; }
            var result = new ScyroxDpiState { Slots = slots, ActiveCount = activeCount, Slot = slot,
                Normal = new int[slots], X = new int[pairs], Y = new int[pairs], Independent = new byte[slots] };
            for (int i = 0; i < slots; i++)
            {
                int dpiValue = dpi[6 + i * 2] | (dpi[7 + i * 2] << 8);
                if (dpiValue < 100 || dpiValue > 50000 || independent[4 + i] > 1) return false;
                result.Normal[i] = dpiValue;
                result.Independent[i] = independent[4 + i];
                if (i >= pairs) continue;
                int x = dpiValue, y = dpiValue;
                if (i < xyCount)
                {
                    x = xy[5 + i * 4] | (xy[6 + i * 4] << 8);
                    y = xy[7 + i * 4] | (xy[8 + i * 4] << 8);
                    if (x < 100 || x > 50000 || y < 100 || y > 50000) return false;
                }
                result.X[i] = x; result.Y[i] = y;
            }
            state = result;
            return true;
        }

        static ScyroxDpiState ReadScyroxDpiState(Hid.Chan c)
        {
            var dpi = c.Scyrox(ScyroxFrame(0x0B), 0x0B, 800);
            return ReadScyroxDpiState(c, dpi);
        }

        static ScyroxDpiState ReadScyroxDpiState(Hid.Chan c, byte[] dpi)
        {
            if (!ValidScyroxReply(dpi, 0x0B) || dpi[5] < 1 || dpi[5] > 6 || dpi[4] >= dpi[5]) return null;
            byte[] xy, independent;
            if (!ReadScyroxDpiTables(c, out xy, out independent)) return null;
            ScyroxDpiState state;
            return TryDecodeScyroxDpiState(dpi, xy, independent, out state) ? state : null;
        }

        internal static bool TryPrepareScyroxDpiMode(ScyroxDpiState original, int expectedSlot, int expectedX,
            int expectedY, int expectedIndependent, int mode, out ScyroxDpiState updated)
        {
            updated = null;
            if (original == null || original.Slots < 1 || original.Slots > 6 || original.ActiveCount < 1 ||
                original.X.Length < original.ActiveCount || original.X.Length > original.Slots ||
                original.Y.Length != original.X.Length || original.Slot != expectedSlot ||
                expectedSlot < 0 || expectedSlot >= original.ActiveCount || expectedX < 100 || expectedX > 50000 ||
                expectedY < 100 || expectedY > 50000 || expectedIndependent < 0 || expectedIndependent > 1 ||
                !DpiModes.IsValid(mode))
                return false;
            if (original.CurrentX != expectedX || original.CurrentY != expectedY ||
                original.Independent[expectedSlot] != expectedIndependent) return false;
            int targetY = mode == DpiModes.Normal ? original.Normal[expectedSlot] : DpiModes.YForMode(expectedX, mode);
            if (targetY < 100 || targetY > 50000) return false;
            updated = new ScyroxDpiState { Slots = original.Slots, ActiveCount = original.ActiveCount, Slot = original.Slot,
                Normal = original.Normal, X = (int[])original.X.Clone(), Y = (int[])original.Y.Clone(),
                Independent = (byte[])original.Independent.Clone() };
            // 关闭独立时只切换开关，保留设备已存的 X/Y。开启时以切换前实际生效的 X 为基准。
            if (mode != DpiModes.Normal)
            {
                updated.X[expectedSlot] = expectedX;
                updated.Y[expectedSlot] = targetY;
            }
            updated.Independent[expectedSlot] = DpiModes.IndependentForMode(mode);
            return true;
        }

        internal static byte[] ScyroxDpiXYFrame(ScyroxDpiState state)
        {
            int pairs = state.X.Length;
            var data = new byte[1 + pairs * 4];
            data[0] = (byte)state.Slot;
            for (int i = 0; i < pairs; i++)
            {
                int at = 1 + i * 4;
                data[at] = (byte)state.X[i]; data[at + 1] = (byte)(state.X[i] >> 8);
                data[at + 2] = (byte)state.Y[i]; data[at + 3] = (byte)(state.Y[i] >> 8);
            }
            return ScyroxFrame(0x23, pairs, data);
        }

        internal static byte[] ScyroxDpiIndependentFrame(ScyroxDpiState state)
        {
            var data = new byte[state.Slots];
            for (int i = 0; i < state.Slots; i++) data[i] = state.Independent[i];
            return ScyroxFrame(0x25, state.Slots, data);
        }

        static bool ScyroxDpiXYEqual(ScyroxDpiState a, ScyroxDpiState b)
        {
            return a != null && b != null && a.Slots == b.Slots && a.ActiveCount == b.ActiveCount &&
                a.Slot == b.Slot && a.Normal.SequenceEqual(b.Normal) && a.X.SequenceEqual(b.X) && a.Y.SequenceEqual(b.Y);
        }

        internal static bool ScyroxDpiStateEqual(ScyroxDpiState a, ScyroxDpiState b)
        {
            if (!ScyroxDpiXYEqual(a, b)) return false;
            for (int i = 0; i < a.Slots; i++) if (a.Independent[i] != b.Independent[i]) return false;
            return true;
        }

        // 只在仍读到写前状态或没收到完整回复时重试读取。遇到其他变化立即停止。
        static ScyroxDpiState SendScyroxDpiFrame(byte[] frame, ScyroxDpiState before,
            Action<byte[]> send, Func<ScyroxDpiState> readBack)
        {
            send(frame);
            ScyroxDpiState actual = null;
            for (int i = 0; i < 5; i++)
            {
                actual = readBack();
                if (actual != null && !ScyroxDpiStateEqual(actual, before)) break;
            }
            return actual;
        }

        internal static bool WriteScyroxDpiMode(DeviceInfo info, int mode, ScyroxDpiState original,
            Action<byte[]> send, Func<ScyroxDpiState> readBack)
        {
            ScyroxDpiState updated;
            if (!CanWriteDpiMode(info) || info.Kind != "Scyrox" ||
                !TryPrepareScyroxDpiMode(original, info.Slot - 1, info.Dpi, info.DpiY, info.DpiIndependent, mode, out updated) ||
                original.Normal[original.Slot] != info.ScyroxNormalDpi) return false;

            var staged = original;
            bool changeXY = !ScyroxDpiXYEqual(original, updated);
            if (changeXY)
            {
                staged = SendScyroxDpiFrame(ScyroxDpiXYFrame(updated), original, send, readBack);
                if (!ScyroxDpiXYEqual(staged, updated) || !staged.Independent.SequenceEqual(original.Independent)) return false;
            }
            if (ScyroxDpiStateEqual(staged, updated)) return true;

            var actual = SendScyroxDpiFrame(ScyroxDpiIndependentFrame(updated), staged, send, readBack);
            if (ScyroxDpiStateEqual(actual, updated)) return true;
            // 只有确认停留在本次写入的中间状态，才撤回第一步。失联、换档或其他值变化时禁止盲写。
            if (changeXY && ScyroxDpiStateEqual(actual, staged))
            {
                var restored = SendScyroxDpiFrame(ScyroxDpiXYFrame(original), staged, send, readBack);
                if (!ScyroxDpiStateEqual(restored, original))
                    System.Diagnostics.Debug.WriteLine("Scyrox DPI values rollback was not verified for " + info.Name);
            }
            return false;
        }

        static bool SetScyroxDpiMode(DeviceInfo info, int mode)
        {
            using (var c = new Hid.Chan(info.Path))
            {
                if (!c.Ok) return false;
                return WriteScyroxDpiMode(info, mode, ReadScyroxDpiState(c),
                    frame => { try { c.Scyrox(frame, frame[1], 1500); } catch { } },
                    () => { Thread.Sleep(100); return ReadScyroxDpiState(c); });
            }
        }

        static int ReadScyroxRateIndex(Hid.Chan c)
        {
            var pkts = c.ScyroxStream(ScyroxFrame(0x01), 250, 20);
            foreach (var b in pkts)
                if (b[1] == 1 && b[3] > 0) return b[18];
            return -1;
        }

        static int ReadScyroxSleepMs(Hid.Chan c)
        {
            int mode, k20, ms, rate, motion;
            ReadScyroxConfig(c, out mode, out k20, out ms, out rate, out motion);
            return ms;
        }

        // 0x15 写休眠：4 字节小端毫秒；写后回读，失败还原
        static bool SetScyroxSleep(DeviceInfo info, int sec)
        {
            if (sec < 30 || sec > 500) return false;
            int ms = sec * 1000;
            var data = new byte[4];
            data[0] = (byte)ms; data[1] = (byte)(ms >> 8); data[2] = (byte)(ms >> 16); data[3] = (byte)(ms >> 24);
            using (var c = new Hid.Chan(info.Path))
            {
                if (!c.Ok) return false;
                int old = ReadScyroxSleepMs(c);
                var w = c.Scyrox(ScyroxFrame(0x15, 4, data), 0x15, 1500);
                if (w == null || w[62] != 0) return false;
                Thread.Sleep(150);
                if (ReadScyroxSleepMs(c) == ms) { scyroxMeta.Remove(info.Path); return true; }
                if (old > 0)
                {
                    var o = new byte[4];
                    o[0] = (byte)old; o[1] = (byte)(old >> 8); o[2] = (byte)(old >> 16); o[3] = (byte)(old >> 24);
                    try { c.Scyrox(ScyroxFrame(0x15, 4, o), 0x15, 1500); } catch { }
                }
                return false;
            }
        }

        // 0x12 写赛场模式；关闭赛场时一并关闭 20K（20K 依赖赛场）
        static bool SetScyroxTournament(DeviceInfo info, int on)
        {
            using (var c = new Hid.Chan(info.Path))
            {
                if (!c.Ok) return false;
                int oldT, oldK, sleep, rate, motion;
                ReadScyroxConfig(c, out oldT, out oldK, out sleep, out rate, out motion);
                var w = c.Scyrox(ScyroxFrame(0x12, 1, new byte[] { (byte)(on != 0 ? 1 : 0) }), 0x12, 1500);
                if (w == null || w[62] != 0) return false;
                bool ok = true;
                if (on == 0 && oldK == 1)
                {
                    var w2 = c.Scyrox(ScyroxFrame(0x27, 0, new byte[] { 0 }), 0x27, 1500);
                    ok = w2 != null && w2[62] == 0;
                }
                Thread.Sleep(150);
                int t2, k2, s2, r2, m2;
                ReadScyroxConfig(c, out t2, out k2, out s2, out r2, out m2);
                if (ok && t2 == (on != 0 ? 1 : 0) && (on != 0 || k2 != 1))
                {
                    scyroxMeta.Remove(info.Path);
                    return true;
                }
                if (oldT >= 0)
                {
                    try { c.Scyrox(ScyroxFrame(0x12, 1, new byte[] { (byte)(oldT == 1 ? 1 : 0) }), 0x12, 1500); } catch { }
                    try { c.Scyrox(ScyroxFrame(0x27, 0, new byte[] { (byte)(oldK == 1 ? 1 : 0) }), 0x27, 1500); } catch { }
                }
                return false;
            }
        }

        // 0x27 写 20K 模式；开启前先确保赛场已开
        static bool SetScyroxK20(DeviceInfo info, int on)
        {
            using (var c = new Hid.Chan(info.Path))
            {
                if (!c.Ok) return false;
                int t, k, sleep, rate, motion;
                ReadScyroxConfig(c, out t, out k, out sleep, out rate, out motion);
                if (on != 0 && t != 1)
                {
                    var wt = c.Scyrox(ScyroxFrame(0x12, 1, new byte[] { 1 }), 0x12, 1500);
                    if (wt == null || wt[62] != 0) return false;
                }
                var w = c.Scyrox(ScyroxFrame(0x27, 0, new byte[] { (byte)(on != 0 ? 1 : 0) }), 0x27, 1500);
                if (w == null || w[62] != 0) return false;
                Thread.Sleep(150);
                int t2, k2, s2, r2, m2;
                ReadScyroxConfig(c, out t2, out k2, out s2, out r2, out m2);
                if (k2 == (on != 0 ? 1 : 0) && (on == 0 || t2 == 1))
                {
                    scyroxMeta.Remove(info.Path);
                    return true;
                }
                if (t >= 0)
                {
                    try { c.Scyrox(ScyroxFrame(0x12, 1, new byte[] { (byte)(t == 1 ? 1 : 0) }), 0x12, 1500); } catch { }
                    try { c.Scyrox(ScyroxFrame(0x27, 0, new byte[] { (byte)(k == 1 ? 1 : 0) }), 0x27, 1500); } catch { }
                }
                return false;
            }
        }

        // 0x16 写移动同步；写后从 0x01 配置流 [31] 回读
        static bool SetScyroxMotion(DeviceInfo info, int on)
        {
            using (var c = new Hid.Chan(info.Path))
            {
                if (!c.Ok) return false;
                int t, k, sleep, rate, oldMotion;
                ReadScyroxConfig(c, out t, out k, out sleep, out rate, out oldMotion);
                var w = c.Scyrox(ScyroxFrame(0x16, 1, new byte[] { (byte)(on != 0 ? 1 : 0) }), 0x16, 1500);
                if (w == null || w[62] != 0) return false;
                Thread.Sleep(150);
                int t2, k2, s2, r2, m2;
                ReadScyroxConfig(c, out t2, out k2, out s2, out r2, out m2);
                if (m2 == (on != 0 ? 1 : 0)) { scyroxMeta.Remove(info.Path); return true; }
                if (oldMotion >= 0)
                    try { c.Scyrox(ScyroxFrame(0x16, 1, new byte[] { (byte)oldMotion }), 0x16, 1500); } catch { }
                return false;
            }
        }

        static bool SetScyroxRate(DeviceInfo info, int hz)
        {
            int idx = Array.IndexOf(ScyroxRates, hz);
            if (idx < 0) return false;
            using (var c = new Hid.Chan(info.Path))
            {
                if (!c.Ok) return false;
                int old = ReadScyroxRateIndex(c);
                var w = c.Scyrox(ScyroxFrame(0x0C, new byte[] { (byte)idx }), 0x0C, 2500);
                if (w == null || w[62] != 0) return false;
                if (ReadScyroxRateIndex(c) == idx) { scyroxMeta.Remove(info.Path); return true; }
                if (old >= 0) { try { c.Scyrox(ScyroxFrame(0x0C, new byte[] { (byte)old }), 0x0C, 2500); } catch { } }
                return false;
            }
        }

        internal static bool IsScyroxInterface(Hid.Dev d)
        {
            if (d.Vid != Hid.SCYROX_VID && d.Vid != Hid.SCYROX_VID2) return false;
            if (d.UsagePage == 0xFF00) return d.OutLen >= 64 || d.Usage == 2;
            // Windows 刚创建 V12 的接口时，描述符可能还没有就绪。仅标记待枚举，不能直接发命令。
            return d.UsagePage == 0 && d.Vid == Hid.SCYROX_VID && d.Pid >= 3 && d.Pid <= 6 && !string.IsNullOrEmpty(d.Path) &&
                d.Path.IndexOf("&mi_02&col03", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static DeviceInfo ScyroxStatus(Hid.Dev d, byte[] card)
        {
            bool direct = d.Pid == 3 || d.Pid == 5;
            bool namedV12m = !string.IsNullOrEmpty(d.Product) && d.Product.Replace(" ", "").IndexOf("V12M", StringComparison.OrdinalIgnoreCase) >= 0;
            bool v12m = (d.Vid == Hid.SCYROX_VID && (d.Pid == 5 || d.Pid == 6)) || namedV12m;
            var info = new DeviceInfo
            {
                Kind = "Scyrox", Id = Hid.PhysicalId(d.Path), Path = d.Path,
                Name = v12m ? "Scyrox V12 M" : string.IsNullOrEmpty(d.Product) ? "Scyrox 鼠标" : d.Product,
                HwId = HwKey(d.Vid,d.Pid), Key = v12m ? "v12m" : "v12l",
                Swatch = v12m ? Color.FromArgb(142,36,170) : Color.FromArgb(240,120,24),
                WriteCaps = namedV12m ? "rate,sensor,sleep" : "",
                BatteryStep = 5, Level = -1, Link = direct ? "有线" : "无线"
            };
            if (card == null || card.Length != 64 || card[0] != 8 || card[1] != 0x2E || card[62] != 0)
                return info;
            // 回包由 Chan.Scyrox 完成校验。接收器有应答不代表鼠标已经建立无线连接。
            info.ScyroxDisconnected = !direct && card[6] != 1;
            info.Ok = card[6] == 1 && card[4] <= 100;
            if (!info.Ok) return info;
            info.Charge = card[5] == 1 ? 1 : 0;
            info.Level = card[4];
            int major = card[7] | (card[8] << 8), minor = card[9] | (card[10] << 8);
            if (major > 0) info.Firmware = "v" + major + "." + minor.ToString("00");
            return info;
        }

        static List<DeviceInfo> ReadScyrox(List<Hid.Dev> devs, RefreshPlan plan)
        {
            var result = new List<DeviceInfo>();
            // 同一鼠标如有多个 HID 集合，先尝试已确认的双向通道。不能因另一只有线鼠标而跳过接收器。
            foreach (var group in devs.Where(IsScyroxInterface).GroupBy(d => Hid.PhysicalId(d.Path), StringComparer.OrdinalIgnoreCase))
            {
                string id = group.Key;
                ReadMode mode = plan.For(id);
                if (id.Length == 0 || mode == ReadMode.None) continue;
                DeviceInfo info = null;
                foreach (var d in group.OrderByDescending(x => x.Usage == 2))
                {
                    if (TimeUp) break;
                    if (d.UsagePage != 0xFF00 || d.InLen < 64 || d.OutLen < 64) continue;
                    plan.MarkScyrox(id, true);
                    try
                    {
                        using (var c = new Hid.Chan(d.Path))
                        {
                            if (!c.Ok) continue;
                            var card = c.Scyrox(ScyroxFrame(0x2E), 0x2E, 800);
                            var current = ScyroxStatus(d,card);
                            if (!current.Ok)
                            {
                                if (current.ScyroxDisconnected) info = current;
                                continue;
                            }
                            info = current;
                            if (mode >= ReadMode.Details)
                            {
                                try { FillScyroxExtra(c, info); } catch { }
                                try { ReadScyroxDpi(c, info); } catch { }
                            }
                            break;
                        }
                    }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
                }

                if (!plan.TriedScyrox(id))
                {
                    plan.MarkScyrox(id, false);
                    if (plan.AlreadyListed(id)) continue;  // CarryOver 保留上次确认值
                }
                if (info == null)
                {
                    var first = group.First();
                    if (first.Vid != Hid.SCYROX_VID || first.Pid < 3 || first.Pid > 6) continue;
                    info = ScyroxStatus(first,null);
                }
                if (!info.Ok) scyroxMeta.Remove(info.Path);
                result.Add(info);
            }
            return result;
        }

        static List<DeviceInfo> ReadRazer(List<Hid.Dev> devs, RefreshPlan plan)
        {
            var result = new List<DeviceInfo>();
            if (plan.PauseRazer) return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in devs)
            {
                if (TimeUp) break;
                if (d.Vid != Hid.RAZER_VID || d.FeatLen < 90) continue;
                string pid = Hid.PhysicalId(d.Path);
                if (pid.Length == 0 || seen.Contains(pid)) continue;
                ReadMode mode = plan.For(pid, true);
                bool manual = mode == ReadMode.Manual;
                string preferred;
                bool known = razerPath.TryGetValue(pid, out preferred);
                // 已经识别过的鼠标休眠时，不沿着其余集合逐个重试。手动刷新允许重新选接口。
                if (!manual && known && !string.Equals(preferred, d.Path, StringComparison.OrdinalIgnoreCase)
                    && devs.Any(x => string.Equals(x.Path, preferred, StringComparison.OrdinalIgnoreCase))) continue;
                if (!plan.RazerProbed.Contains(pid))
                {
                    long last;
                    if (lastRazerTry.TryGetValue(pid, out last) && !manual &&
                        (mode == ReadMode.None || plan.AtSecond - last < RefreshSchedule.RazerPanelSeconds)) continue;
                    plan.RazerProbed.Add(pid);
                    lastRazerTry[pid] = plan.AtSecond;
                }
                bool full = mode >= ReadMode.Details || !known;
                // 自动查询不连续重发电量命令。首次识别可尝试备用集合。
                using (var ch = new Hid.Chan(d.Path, d.FeatLen))
                {
                    if (!ch.Ok) continue;

                    byte[] resp = RazerRetry(ch, 0x07, 0x80, 0x02, manual ? 2 : 1);
                    if (resp == null || resp.Length < 12 || resp[1] != 0x02) continue;

                    // DPI 只在完整读取或首次看到该设备时查：轻量轮询省掉这条命令
                    // （每条 GET_DPI 都是往鼠标主控写一包 90 字节 feature report）
                    // 只轮询鼠标：DPI 查询明确「不支持」(0x05) 时才判定为非鼠标；0x01=BUSY 保留设备
                    int dpiVal = 0, dpiYVal = 0;
                    if (full)
                    {
                        byte[] dpi = RazerRetry(ch, 0x04, 0x85, 0x07, manual ? 2 : 1);
                        if (dpi != null && dpi[1] == 0x05) continue;
                        // GET_DPI（04/85）：r[10..11] = X DPI（两字节大端），r[12..13] = Y DPI
                        dpiVal = (dpi != null && dpi.Length > 11 && dpi[1] == 0x02) ? ((dpi[10] << 8) | dpi[11]) : 0;
                        dpiYVal = (dpi != null && dpi.Length > 13 && dpi[1] == 0x02) ? ((dpi[12] << 8) | dpi[13]) : 0;
                        if (dpiVal > 0 && dpiYVal == 0) dpiYVal = dpiVal;   // Y=0 视为未单独设置，与 X 联动
                        if (dpiVal > 0) razerPath[pid] = d.Path;
                    }

                    seen.Add(pid);
                    var info = new DeviceInfo { Kind = "Razer", Ok = true };
                    ResolveRazer(info, d.Product);
                    int raw = resp[10];
                    info.Level = (int)Math.Round(raw / 255.0 * 100);
                    if (info.Level < 0) info.Level = 0; if (info.Level > 100) info.Level = 100;
                    info.Dpi = dpiVal;
                    info.DpiY = dpiYVal;
                    info.Path = d.Path;
                    info.Id = pid;
                    info.HwId = HwKey(d.Vid, d.Pid);
                    info.FeatLen = d.FeatLen;

                    // 只有本次确实查询电量才查充电位。查询失败沿用上次成功值。
                    int chgVal;
                    chargeVal.TryGetValue(pid, out chgVal);
                    var chg = RazerRetry(ch, 0x07, 0x84, 0x02, manual ? 2 : 1);
                    if (chg != null && chg.Length > 10 && chg[1] == 0x02) chargeVal[pid] = chgVal = chg[10];
                    info.Charge = chgVal;

                    // 同一接口的连接方式和固件读取成功后，仅手动刷新时重查。
                    if (full)
                    {
                        RzMeta m;
                        bool first = !metaCache.TryGetValue(pid, out m);
                        if (first) m = new RzMeta();
                        if (manual || first || plan.AtSecond - m.At >= RefreshSchedule.RazerBackgroundSeconds)
                        {
                            if (manual || first || string.IsNullOrEmpty(m.Link)) m.Link = ReadRazerLink(ch);
                            m.Rate = ReadRazerRate(ch);
                            if (manual || first || string.IsNullOrEmpty(m.Fw))
                            {
                                var fw = RazerRetry(ch, 0x00, 0x81, 0x02, manual ? 2 : 1);
                                if (fw != null && fw.Length > 10 && fw[1] == 0x02)
                                    m.Fw = "v" + fw[9] + "." + fw[10].ToString("00");
                            }
                            // 当前挡位号（04/86）
                            byte[] stg = null;
                            try { stg = ReadRazerStages(ch); } catch { }
                            if (stg != null && stg.Length > 11 && stg[10] >= 1 && stg[10] <= 5) m.Slot = stg[10];
                            m.At = plan.AtSecond;
                            metaCache[pid] = m;
                        }
                        info.Link = m.Link;
                        info.Rate = m.Rate;
                        info.Firmware = m.Fw;
                        info.Slot = m.Slot;
                    }

                    result.Add(info);
                }
            }
            return result;
        }

        // ---------- ATK（支持多只）----------
        public static byte[] BuildAtkBatteryCommand()
        {
            var b = new byte[17];
            b[0] = 0x08;
            b[1] = 0x04;
            int sum = (0x08 + 0x04) & 0xFF;
            b[16] = (byte)((0x55 - sum) & 0xFF);
            return b;
        }

        // 读 ATK 一个 EEPROM 字节（GetEEPROM 0x08）。失败返回 -1。
        static int ReadAtkByte(Hid.Chan c, ushort addr)
        {
            var b = new byte[17];
            b[0] = 0x08; b[1] = 0x08; b[2] = 0x00; b[3] = (byte)(addr >> 8); b[4] = (byte)(addr & 0xFF); b[5] = 0x01;
            int sum = 0x08 + 0x08 + 0x00 + b[3] + b[4] + 0x01;
            b[16] = (byte)((0x55 - (sum & 0xFF)) & 0xFF);

            byte[] r;
            try { r = c.Atk(b, 600); } catch { return -1; }
            if (r == null || r.Length < 7 || r[1] != 0x08 || r[2] != 0x00) return -1;
            return r[6];
        }

        // 读当前 DPI：当前档位索引在 EEPROM 0x0004，档位表在 0x1B00
        // 每档 6 字节：[X 低][X 高][Y 低][Y 高][0x00][校验]，数值 = 16 位小端 + 1
        static readonly HashSet<string> singleByteDpi = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static bool DecodeAtkDpi(byte[] r, ushort address, out int x, out int y)
        {
            x = y = 0;
            if (!ValidAtkReply(r, 8) || r[3] != (byte)(address >> 8) || r[4] != (byte)address || r[5] != 4)
                return false;
            int value = (r[6] | r[7] << 8) + 1;
            if (value > 42000) return false;
            x = value;
            int vertical = (r[8] | r[9] << 8) + 1;
            if (vertical <= 42000) y = vertical;
            return true;
        }

        // PAW3955 挡位 6 字节：[X 基值低][X 基值高][Y 基值低][Y 基值高][倍率位][校验]
        // X = (基值 + 1) × (flags bit0 ? 2 : 1)，Y = (基值 + 1) × (flags bit4 ? 2 : 1)
        // 校验 = (0x55 - 前五字节之和) & 0xFF
        internal static bool TryDecodeAtkDpiStage(byte[] raw, out int x, out int y)
        {
            x = y = 0;
            if (raw == null || raw.Length != 6) return false;
            int sum = 0;
            for (int i = 0; i < 5; i++) sum += raw[i];
            if (raw[5] != (byte)((0x55 - (sum & 0xFF)) & 0xFF)) return false;
            int xBase = raw[0] | (raw[1] << 8);
            int yBase = raw[2] | (raw[3] << 8);
            x = (xBase + 1) * ((raw[4] & 0x01) != 0 ? 2 : 1);
            y = (yBase + 1) * ((raw[4] & 0x10) != 0 ? 2 : 1);
            return x >= 50 && x <= 42000 && y >= 50 && y <= 42000;
        }

        // 按官方 HUB 的 kr() 规则编码单个 DPI 值；编码后必须能无损还原为目标值。
        static bool EncodeAtkDpiValue(int dpi, out ushort baseValue, out bool mult)
        {
            baseValue = 0; mult = false;
            if (dpi < 50 || dpi > 42000) return false;
            if (dpi < 40000)
            {
                baseValue = (ushort)(dpi - 1);
                return true;
            }
            int half = (dpi % 2 == 0 ? dpi : dpi - 1) / 2;
            if (half < 1 || half - 1 > 65535) return false;
            baseValue = (ushort)(half - 1);
            mult = true;
            return (baseValue + 1) * 2 == dpi;
        }

        // 切换 DPI 模式时仅修改当前挡位 Y 与对应倍率位。
        internal static bool TryPrepareAtkDpiStage(byte[] original, int expectedX, int expectedY, int mode,
            out byte[] updated, out int targetY)
        {
            updated = null;
            targetY = 0;
            if (original == null || original.Length != 6 || !DpiModes.IsValid(mode) ||
                expectedX < 50 || expectedX > 42000 || expectedY < 50 || expectedY > 42000)
                return false;
            int x, y;
            if (!TryDecodeAtkDpiStage(original, out x, out y) || x != expectedX || y != expectedY) return false;
            int newY = DpiModes.YForMode(x, mode);
            if (newY < 50 || newY > 42000) return false;
            ushort yBase;
            bool yMult;
            if (!EncodeAtkDpiValue(newY, out yBase, out yMult)) return false;
            var after = (byte[])original.Clone();
            after[2] = (byte)(yBase & 0xFF);
            after[3] = (byte)(yBase >> 8);
            after[4] = (byte)((original[4] & ~0x10) | (yMult ? 0x10 : 0));
            int sum = 0;
            for (int i = 0; i < 5; i++) sum += after[i];
            after[5] = (byte)((0x55 - (sum & 0xFF)) & 0xFF);
            updated = after;
            targetY = newY;
            return true;
        }

        static byte[] ReadAtkStageRaw(Hid.Chan c, ushort address)
        {
            byte[] r = null;
            try { r = c.Atk(AtkFrame(0x08, address, 6, null), 600); } catch { }
            if (!ValidAtkReply(r, 0x08) || ((r[3] << 8) | r[4]) != address || r[5] != 6) return null;
            var raw = new byte[6];
            Array.Copy(r, 6, raw, 0, raw.Length);
            return raw;
        }

        static bool WriteAtkStageRaw(Hid.Chan c, ushort address, byte[] raw)
        {
            if (c == null || raw == null || raw.Length != 6) return false;
            byte[] r = null;
            try { r = c.Atk(AtkFrame(0x07, address, 6, raw), 800); } catch { }
            return ValidAtkReply(r, 0x07);
        }

        internal static int DecodeAtkStageIndex(byte[] reply)
        {
            if (!ValidAtkReply(reply, 0x08) || reply[3] != 0 || reply[4] != 4 ||
                reply[5] != 1 || reply[6] > 7) return -1;
            return reply[6];
        }

        static bool SetAtkDpiMode(DeviceInfo info, int mode)
        {
            using (var c = new Hid.Chan(info.Path))
            {
                if (!c.Ok || !MatchesAtkDevice(info.HwId, c.Atk(AtkFrame(0x10, 0, 0, null), 600))) return false;
                int idx = DecodeAtkStageIndex(c.Atk(AtkFrame(0x08, 0x0004, 1, null), 600));
                if (idx < 0 || idx > 7 || idx != info.Slot - 1) return false;
                ushort address = (ushort)(0x1B00 + idx * 6);
                byte[] original = ReadAtkStageRaw(c, address);
                byte[] updated;
                int targetY;
                if (!TryPrepareAtkDpiStage(original, info.Dpi, info.DpiY, mode, out updated, out targetY)) return false;
                if (targetY == info.DpiY) return true;

                // 写入 ACK 可能丢失，以回读到的六字节挡位为准。
                WriteAtkStageRaw(c, address, updated);
                byte[] actual = null;
                for (int i = 0; i < 5; i++)
                {
                    Thread.Sleep(100);
                    actual = ReadAtkStageRaw(c, address);
                    if (actual != null && actual.SequenceEqual(updated)) return true;
                    if (actual != null && actual.SequenceEqual(original)) return false;
                }

                // 接收器断开或更换了鼠标时不能把旧挡位写给新设备。
                if (!MatchesAtkDevice(info.HwId, c.Atk(AtkFrame(0x10, 0, 0, null), 600))) return false;
                WriteAtkStageRaw(c, address, original);
                bool restored = false;
                for (int i = 0; i < 5; i++)
                {
                    Thread.Sleep(100);
                    actual = ReadAtkStageRaw(c, address);
                    if (actual != null && actual.SequenceEqual(original)) { restored = true; break; }
                }
                if (!restored) System.Diagnostics.Debug.WriteLine("ATK DPI mode rollback was not verified for " + info.Name);
                return false;
            }
        }

        static int ReadAtkDpi(Hid.Chan c, DeviceInfo device, out int y)
        {
            y = 0;
            bool supported = device.AtkMotionInterface && SupportsAtkMotion(device.HwId);
            int idx = supported ? DecodeAtkStageIndex(c.Atk(AtkFrame(0x08, 0x0004, 1, null), 600))
                                : ReadAtkByte(c, 0x0004);
            if (idx < 0 || idx > 7) return 0;
            // 已确认支持块读取的 COMpx 型号一次读取当前挡位的完整六字节（含倍率与校验）。
            // 响应不符合协议时按路径退回旧算法，避免每次展开都重试。
            if (supported && !singleByteDpi.Contains(device.Path))
            {
                ushort address = (ushort)(0x1B00 + idx * 6);
                byte[] raw = ReadAtkStageRaw(c, address);
                int x;
                if (TryDecodeAtkDpiStage(raw, out x, out y))
                {
                    device.Slot = idx + 1;
                    return x;
                }
                // 逐字节兜底只显示读数。手动刷新、唤醒或重新接入后重试完整挡位。
                y = 0;
                singleByteDpi.Add(device.Path);
            }
            int xLo = ReadAtkByte(c, (ushort)(0x1B00 + idx * 6));
            int xHi = ReadAtkByte(c, (ushort)(0x1B00 + idx * 6 + 1));
            if (xLo < 0 || xHi < 0) return 0;
            int v = ((xHi << 8) | xLo) + 1;
            if (v <= 0 || v > 42000) return 0;
            int yLo = ReadAtkByte(c, (ushort)(0x1B00 + idx * 6 + 2));
            int yHi = ReadAtkByte(c, (ushort)(0x1B00 + idx * 6 + 3));
            if (yLo >= 0 && yHi >= 0)
            {
                int vy = ((yHi << 8) | yLo) + 1;
                if (vy > 0 && vy <= 42000) y = vy;
            }
            return v;
        }

        // 读传感器虚拟偏移（EEPROM 0x1B4A，范围 -20~+20）。
        // 实测 A9：0~+20 直接存 0~20；负数存 101~120（-1→101，-5→105）
        static int ReadAtkDpiOffset(Hid.Chan c)
        {
            int v = ReadAtkByte(c, 0x1B4A);
            if (v >= 0 && v <= 20) return v;
            if (v >= 101 && v <= 120) return 100 - v;
            return -999;
        }

        // 读 ATK 回报率编码表（EEPROM 0x0000，实测 A9 Air+，X1/A9 共用接收器同协议）：
        // 低档 = 1000/rate，高档 = rate/125。
        // 125→0x08, 250→0x04, 500→0x02, 1000→0x01, 2000→0x10, 4000→0x20, 8000→0x40
        static readonly int[] AtkRateHz = { 125, 250, 500, 1000, 2000, 4000, 8000 };
        static readonly byte[] AtkRateCode = { 0x08, 0x04, 0x02, 0x01, 0x10, 0x20, 0x40 };

        // 读回报率（EEPROM 0x0000，按编码表换算）
        static int ReadAtkRate(Hid.Chan c)
        {
            int v = ReadAtkByte(c, 0x0000);
            if (v < 0) return 0;
            for (int i = 0; i < AtkRateCode.Length; i++) if (AtkRateCode[i] == (byte)v) return AtkRateHz[i];
            return 0;   // 未在表内的编码：视为未知
        }

        // 写 ATK EEPROM 一个字节（值 + 互补校验，写入设备本体）
        static bool WriteAtkByte(string path, ushort addr, byte val)
        {
            using (var ch = new Hid.Chan(path))
            {
                if (!ch.Ok) return false;
                var r1 = ch.Atk(AtkFrame(0x07, addr, 1, new byte[] { val }), 600);
                var r2 = ch.Atk(AtkFrame(0x07, (ushort)(addr + 1), 1, new byte[] { (byte)(0x55 - val) }), 600);
                return r1 != null && r1.Length > 2 && r1[2] == 0x00 && r2 != null && r2.Length > 2 && r2[2] == 0x00;
            }
        }

        // 按路径读 ATK EEPROM 一个字节（写后回读校验用）
        static int ReadAtkByteAt(string path, ushort addr)
        {
            using (var ch = new Hid.Chan(path))
            {
                if (!ch.Ok) return -1;
                return ReadAtkByte(ch, addr);
            }
        }

        // 构造任意 ATK 帧：[0x08][命令][状态][地址HI][地址LO][长度][数据×10][校验]
        static byte[] AtkFrame(byte id, ushort addr, byte len, byte[] data)
        {
            var b = new byte[17];
            b[0] = 0x08; b[1] = id; b[2] = 0x00;
            b[3] = (byte)(addr >> 8); b[4] = (byte)(addr & 0xFF); b[5] = len;
            if (data != null) for (int i = 0; i < data.Length && i < 10; i++) b[6 + i] = data[i];
            int s = 0; for (int i = 0; i <= 15; i++) s += b[i];
            b[16] = (byte)((0x55 - (s & 0xFF)) & 0xFF);
            return b;
        }

        // 切换传感器/竞技模式：Scyrox 走赛场开关，ATK 写 0xB9 + 0xBA 互补校验
        public static bool SetSensorMode(DeviceInfo info, int mode)
        {
            if (!CanWriteSensorMode(info) || string.IsNullOrEmpty(info.Path)) return false;
            if (info.Kind == "Scyrox") return SetScyroxTournament(info, mode);
            if (mode < 0 || mode > 0xFF) return false;
            bool ok = WriteAtkByte(info.Path, 0xB9, (byte)mode);
            if (ok) atkMeta.Remove(info.Path);
            return ok && ReadAtkByteAt(info.Path, 0xB9) == mode;
        }

        // Scyrox 20K 模式（0x27）
        public static bool SetK20(DeviceInfo info, int on)
        {
            if (info == null || info.Kind != "Scyrox" || !CanWriteSensorMode(info) || string.IsNullOrEmpty(info.Path)) return false;
            return SetScyroxK20(info, on);
        }

        // ATK HUB 3.2.35 COMpx 的鼠标功能块。0xA9 起共 5 组「值、互补校验」。
        // 0xAB/AC 是运动同步。其余参数只拷贝设备实读的原字节，不从面板或默认值重建。
        const ushort AtkFunctions = 0x00A9;
        const byte AtkFunctionSize = 10;

        static bool ValidAtkReply(byte[] r, byte cmd)
        {
            if (r == null || r.Length != 17 || r[0] != 8 || r[1] != cmd || r[2] != 0) return false;
            int sum = 0;
            for (int i = 0; i < 17; i++) sum += r[i];
            return (sum & 255) == 0x55;
        }

        internal static byte[] ReadAtkFunctions(Func<byte[], byte[]> transfer)
        {
            byte[] r = transfer(AtkFrame(0x08, AtkFunctions, AtkFunctionSize, null));
            if (!ValidAtkReply(r, 0x08) || ((r[3] << 8) | r[4]) != AtkFunctions || r[5] != AtkFunctionSize)
                return null;
            for (int i = 6; i < 16; i += 2)
                if (((r[i] + r[i + 1]) & 255) != 0x55) return null;
            if (r[8] > 1) return null;
            var data = new byte[AtkFunctionSize];
            Array.Copy(r, 6, data, 0, data.Length);
            return data;
        }

        // 接收器可能已重配。写之前重读指纹，禁止用磁盘或十分钟缓存代替。
        internal static bool MatchesAtkDevice(string hwId, byte[] cid)
        {
            return SupportsAtkMotion(hwId) && ValidAtkReply(cid, 0x10) && cid[5] == 3 &&
                hwId == "atk:" + cid[6].ToString("x2") + cid[7].ToString("x2") + cid[8].ToString("x2");
        }

        internal static bool TrySetAtkMotion(string hwId, int on, Func<byte[], byte[]> transfer)
        {
            if (!SupportsAtkMotion(hwId) || (on != 0 && on != 1)) return false;
            if (!MatchesAtkDevice(hwId, transfer(AtkFrame(0x10, 0, 0, null)))) return false;

            byte[] data = ReadAtkFunctions(transfer);
            if (data == null) return false;
            if (data[2] == on) return true;
            data[2] = (byte)on;
            data[3] = (byte)(0x55 - on);
            byte[] ack = transfer(AtkFrame(0x07, AtkFunctions, AtkFunctionSize, data));
            // 不盲目补写。回读必须整块一致，包括所有未改动字段。
            byte[] actual = ReadAtkFunctions(transfer);
            return ValidAtkReply(ack, 0x07) && actual != null && data.SequenceEqual(actual);
        }

        // ATK 功能块、Scyrox 0x16、达摩鲨 sys bit5 使用不同的读写方法。
        public static bool SetMotionSync(DeviceInfo info, int on)
        {
            if (info == null) return false;
            if (info.Kind == "ATK")
            {
                if (!CanWriteAtkMotion(info) || string.IsNullOrEmpty(info.Path)) return false;
                var model = Models.Find(info.Kind, info.HwId);
                if (model == null || string.IsNullOrEmpty(model.Write) || !HasWriteCap(model.Write, "motion")) return false;
                atkMeta.Remove(info.Path);
                using (var ch = new Hid.Chan(info.Path))
                    return ch.Ok && TrySetAtkMotion(info.HwId, on, packet => ch.Atk(packet, 600));
            }
            if (info.Kind == "Darmo")
                return CanWriteDarmoMotion(info) && !string.IsNullOrEmpty(info.Path) && SetDarmoField(info, 7, on != 0 ? 1 : 0);
            if (info.Kind != "Scyrox" || !CanWriteSensorMode(info) || string.IsNullOrEmpty(info.Path)) return false;
            return SetScyroxMotion(info, on);
        }

        // 达摩鲨电竞模式挡位：关闭 / 电竞模式 / 超频电竞
        public static bool SetDarmoMode(DeviceInfo info, int mode)
        {
            if (!CanWriteDarmoMode(info) || string.IsNullOrEmpty(info.Path)) return false;
            if (mode < 0 || mode > 2) return false;
            return SetDarmoField(info, 8, mode);
        }

        // 设置一级休眠时间：Scyrox 走 0x15，ATK 写 0xBB + 0xBC 互补校验，达摩鲨写配置 f[52..53]
        public static bool SetSleep(DeviceInfo info, int sec)
        {
            if (!CanWriteSleep(info) || string.IsNullOrEmpty(info.Path)) return false;
            if (info.Kind == "Darmo") return SetDarmoField(info, 3, sec);
            if (info.Kind == "Scyrox") return SetScyroxSleep(info, sec);
            if (sec < 1 || sec > 0xFF) return false;
            bool ok = WriteAtkByte(info.Path, 0xBB, (byte)sec);
            if (ok) atkMeta.Remove(info.Path);
            return ok && ReadAtkByteAt(info.Path, 0xBB) == sec;
        }

        // 达摩鲨配置写入：读完整 64 字节配置，只改目标字段，写回后回读校验；失败用原配置回写。
        // kind：3=休眠(秒)、7=运动同步(bit5)、8=电竞模式挡位(0/1/2)
        static bool SetDarmoField(DeviceInfo info, int kind, int value)
        {
            if (info == null || string.IsNullOrEmpty(info.Path)) return false;
            byte[] orig = null;
            for (int i = 0; i < 2; i++)
            {
                try { orig = Hid.DarmoBaseInfo(info.Path); } catch { orig = null; }
                if (orig != null && orig.Length >= 65) break;
                orig = null;
                Thread.Sleep(80);
            }
            if (orig == null) return false;
            if (DarmoFieldValue(orig, kind) == value) return true;

            var pf = new byte[64];
            Array.Copy(orig, 1, pf, 0, 64);
            // 回应必须是配置读取（0xB4/0x01）的回显，避免把错误响应当配置写回去
            if ((pf[0] != 0x04 && pf[0] != 0x44) || pf[2] != 0xB4 || pf[3] != 0x01) return false;

            switch (kind)
            {
                case 8:
                    // 两个位互斥表示挡位：bit6=电竞模式、bit1=超频电竞
                    pf[4] = (byte)(pf[4] & ~0x42);
                    if (value == 1) pf[4] |= 0x40;
                    else if (value == 2) pf[4] |= 0x02;
                    break;
                case 7: pf[4] = (byte)(value != 0 ? (pf[4] | 0x20) : (pf[4] & ~0x20)); break;
                case 3:
                    // 部分固件把休眠同时放在 50..51 与 52..53；两处原值一致时一起改
                    if (orig[51] == orig[53] && orig[52] == orig[54])
                    {
                        pf[50] = (byte)(value & 0xFF); pf[51] = (byte)((value >> 8) & 0xFF);
                    }
                    pf[52] = (byte)(value & 0xFF); pf[53] = (byte)((value >> 8) & 0xFF);
                    break;
                default: return false;
            }

            if (!DarmoSendFrame(info.Path, pf)) return false;
            for (int i = 0; i < 3; i++)
            {
                Thread.Sleep(220);
                byte[] chk = null;
                try { chk = Hid.DarmoBaseInfo(info.Path); } catch { }
                if (chk != null && DarmoFieldValue(chk, kind) == value) return true;
            }

            // 校验失败：用原配置回写，保持设备设置不变
            var back = new byte[64];
            Array.Copy(orig, 1, back, 0, 64);
            DarmoSendFrame(info.Path, back);
            return false;
        }

        static int DarmoFieldValue(byte[] raw, int kind)
        {
            if (raw == null || raw.Length < 65) return -1;
            int sys = raw[5];
            if (kind == 7) return (sys >> 5) & 1;
            if (kind == 8)
            {
                if (((sys >> 1) & 1) == 1) return 2;
                if (((sys >> 6) & 1) == 1) return 1;
                return 0;
            }
            if (kind == 3) return raw[53] | (raw[54] << 8);
            return -1;
        }

        static bool DarmoSendFrame(string path, byte[] payload)
        {
            if (payload == null || payload.Length < 64) return false;
            var pf = new byte[64];
            Array.Copy(payload, pf, 64);
            pf[0] = 0x04; pf[1] = 0x00; pf[2] = 0xB5; pf[3] = 0x02;
            int sum = 0;
            for (int i = 0; i < 63; i++) sum += pf[i];
            pf[63] = (byte)((0xA1 - sum) & 0xFF);
            return Hid.DarmoSend(path, pf);
        }

        // 写雷蛇回报率：
        //   HyperPolling 设备只有 00/40（V2）能真正降档，标准 00/05 会被忽略 —— 所以一律先试 V2；
        //   V2 编码 = 8000/Hz（8K=1、4K=2、2K=4、1K=8、500=16、125=64），与 00/C0 读回格式对称。
        //   V2 不被接受时，≤1000 Hz 再兜底走 00/05 单字节编码（0x01=1000、0x02=500、0x04=250、0x08=125）。
        static bool SetRazerRate(DeviceInfo info, int hz)
        {
            bool ok = SetRazerRateRaw(info, hz);
            RzMeta m;
            string id = Hid.PhysicalId(info.Path);
            if (ok && metaCache.TryGetValue(id, out m)) m.Rate = hz;
            if (!ok) metaCache.Remove(id);
            return ok;
        }

        static bool SetRazerRateRaw(DeviceInfo info, int hz)
        {
            using (var c = new Hid.Chan(info.Path, info.FeatLen))
            {
                if (!c.Ok) return false;

                if (hz > 0 && 8000 % hz == 0 && 8000 / hz <= 0xFF)
                {
                    byte[] args = new byte[] { 0x00, (byte)(8000 / hz) };
                    if (RazerWrite(c, 0x40, args) && VerifyRazerRate(c, hz)) return true;
                }

                if (hz <= 1000)
                {
                    byte code = hz == 1000 ? (byte)0x01 : hz == 500 ? (byte)0x02 : hz == 250 ? (byte)0x04 : hz == 125 ? (byte)0x08 : (byte)0;
                    if (code != 0 && RazerWrite(c, 0x05, new byte[] { code }) && VerifyRazerRate(c, hz)) return true;
                }
                return false;
            }
        }

        // 写命令：先用事务 ID 0x00，设备不认再用 0x01（HyperPolling 接收器要求两个 ID 各发一次）
        static bool RazerWrite(Hid.Chan c, byte cmd, byte[] args)
        {
            byte[] r = RazerRetry(c, 0x00, cmd, args, 2);
            if (r != null && r.Length > 1 && r[1] == 0x02) return true;
            try { r = RazerCommand(c, 0x00, cmd, args, 0x01); } catch { r = null; }
            return r != null && r.Length > 1 && r[1] == 0x02;
        }

        // 回读校验：切档需要一点时间生效
        static bool VerifyRazerRate(Hid.Chan c, int hz)
        {
            for (int i = 0; i < 5; i++)
            {
                System.Threading.Thread.Sleep(90);
                if (ReadRazerRate(c) == hz) return true;
            }
            return false;
        }

        // 切换回报率（写入设备本体）
        public static bool SetRate(DeviceInfo info, int hz)
        {
            if (!CanWriteRate(info) || string.IsNullOrEmpty(info.Path) || hz <= 0) return false;
            if (info.Kind == "Razer") return SetRazerRate(info, hz);
            if (info.Kind == "Scyrox") return SetScyroxRate(info, hz);
            if (info.Kind != "ATK") return false;

            for (int i = 0; i < AtkRateHz.Length; i++)
                if (AtkRateHz[i] == hz)
                {
                    bool ok = WriteAtkByte(info.Path, 0x0000, AtkRateCode[i]);
                    if (ok) atkMeta.Remove(info.Path);
                    // 写后回读确认，不确认就当失败（新型号尤其需要）
                    return ok && ReadAtkByteAt(info.Path, 0x0000) == AtkRateCode[i];
                }
            return false;
        }

        // ATK 型号指纹 10 分钟内复用，回报率、竞技模式、运动同步和休眠 5 分钟内复用。
        // 写操作会主动失效，所以显示值仍然可信。
        static readonly Dictionary<string, byte[]> atkCid = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, long> atkCidAt = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        class AtkMeta { public string HwId; public int Rate = -1, Sensor = -1, Sleep = -1, Motion = -1; public long At; }

        // ATK 型号靠接收器上的 CID 指纹识别；鼠标休眠时 CID 读不到。
        // 按接收器实例（PhysicalId）缓存上次识别结果与读数，重启后仍能区分 A9 / X1。
        class AtkIdentity { public string Cid = ""; public int Dpi = -1, DpiY = -1, Rate = -1, Sensor = -1, Sleep = -1; }
        static readonly Dictionary<string, AtkIdentity> atkIds = new Dictionary<string, AtkIdentity>(StringComparer.OrdinalIgnoreCase);
        static bool atkIdsLoaded;

        static string AtkIdsFile
        {
            get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "atk-models.ini"); }
        }

        static void LoadAtkIds()
        {
            if (atkIdsLoaded) return;
            atkIdsLoaded = true;
            try
            {
                if (!File.Exists(AtkIdsFile)) return;
                string cur = null;
                foreach (var raw in File.ReadAllLines(AtkIdsFile, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    if (line.StartsWith("[") && line.EndsWith("]")) { cur = line.Substring(1, line.Length - 2); continue; }
                    if (cur == null) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    AtkIdentity it;
                    if (!atkIds.TryGetValue(cur, out it)) { it = new AtkIdentity(); atkIds[cur] = it; }
                    int n;
                    if (k == "cid") it.Cid = v;
                    else if (k == "dpi" && int.TryParse(v, out n)) it.Dpi = n;
                    else if (k == "dpiy" && int.TryParse(v, out n)) it.DpiY = n;
                    else if (k == "rate" && int.TryParse(v, out n)) it.Rate = n;
                    else if (k == "sensor" && int.TryParse(v, out n)) it.Sensor = n;
                    else if (k == "sleep" && int.TryParse(v, out n)) it.Sleep = n;
                }
            }
            catch { }
        }

        static void SaveAtkIds()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# mouseTOOLmrpt：ATK 接收器 → 型号指纹与上次读数（自动生成，删除后重新识别）");
                foreach (var kv in atkIds)
                {
                    sb.AppendLine("[" + kv.Key + "]");
                    if (!string.IsNullOrEmpty(kv.Value.Cid)) sb.AppendLine("cid=" + kv.Value.Cid);
                    if (kv.Value.Dpi > 0) sb.AppendLine("dpi=" + kv.Value.Dpi);
                    if (kv.Value.DpiY > 0) sb.AppendLine("dpiy=" + kv.Value.DpiY);
                    if (kv.Value.Rate > 0) sb.AppendLine("rate=" + kv.Value.Rate);
                    if (kv.Value.Sensor >= 0) sb.AppendLine("sensor=" + kv.Value.Sensor);
                    if (kv.Value.Sleep > 0) sb.AppendLine("sleep=" + kv.Value.Sleep);
                }
                File.WriteAllText(AtkIdsFile, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        static AtkIdentity AtkIdOf(string id)
        {
            LoadAtkIds();
            AtkIdentity v;
            return !string.IsNullOrEmpty(id) && atkIds.TryGetValue(id, out v) ? v : null;
        }

        // 记录已知信息；只写变化，避免每次轮询都落盘
        static void RememberAtk(DeviceInfo info)
        {
            if (info == null || info.Kind != "ATK" || string.IsNullOrEmpty(info.Id)) return;
            LoadAtkIds();
            AtkIdentity v;
            if (!atkIds.TryGetValue(info.Id, out v)) { v = new AtkIdentity(); atkIds[info.Id] = v; }
            bool changed = false;
            string cid = info.HwId != null && info.HwId.StartsWith("atk:") ? info.HwId.Substring(4) : "";
            if (cid.Length > 0 && cid != "unknown" && v.Cid != cid) { v.Cid = cid; changed = true; }
            if (info.Dpi > 0 && v.Dpi != info.Dpi) { v.Dpi = info.Dpi; changed = true; }
            if (info.DpiY > 0 && v.DpiY != info.DpiY) { v.DpiY = info.DpiY; changed = true; }
            if (info.Rate > 0 && v.Rate != info.Rate) { v.Rate = info.Rate; changed = true; }
            if (info.SensorMode >= 0 && v.Sensor != info.SensorMode) { v.Sensor = info.SensorMode; changed = true; }
            if (info.SleepSec > 0 && v.Sleep != info.SleepSec) { v.Sleep = info.SleepSec; changed = true; }
            if (changed) SaveAtkIds();
        }
        static readonly Dictionary<string, AtkMeta> atkMeta = new Dictionary<string, AtkMeta>(StringComparer.OrdinalIgnoreCase);

        static byte[] CidOf(Hid.Chan ch, string path)
        {
            long at;
            byte[] cid;
            if (atkCid.TryGetValue(path, out cid) && atkCidAt.TryGetValue(path, out at)
                && DateTime.UtcNow.Ticks - at < TimeSpan.FromMinutes(10).Ticks) return cid;
            cid = ReadAtkCid(ch);
            if (cid != null) { atkCid[path] = cid; atkCidAt[path] = DateTime.UtcNow.Ticks; }
            return cid;
        }

        static bool IsAtkCommand(Hid.Dev d)
        {
            // A9 Air+ 的 1278 接收器使用 FF02，部分直连型号在网驱中登记为 FF04。
            return d.Vid == Hid.ATK_VID && (d.UsagePage == 0xFF02 || d.UsagePage == 0xFF04)
                && d.Usage == 2 && d.InLen == 17 && d.OutLen == 17;
        }

        // 只在完整读取时查 ATK 附加项，后台电量轮询不访问运动同步配置。
        static void FillAtkExtra(Hid.Chan ch, DeviceInfo info)
        {
            string ck = info.Path != null ? info.Path : "";
            long now = DateTime.UtcNow.Ticks;
            AtkMeta m;
            if (!atkMeta.TryGetValue(ck, out m) || m.HwId != info.HwId || now - m.At > TimeSpan.FromMinutes(5).Ticks)
            {
                m = new AtkMeta { HwId = info.HwId };
                m.Rate = ReadAtkRate(ch);
                m.Sensor = ReadAtkByte(ch, 0xB9);
                m.Sleep = ReadAtkByte(ch, 0xBB);
                if (info.AtkMotionInterface && SupportsAtkMotion(info.HwId))
                {
                    var data = ReadAtkFunctions(packet => ch.Atk(packet, 600));
                    if (data != null) m.Motion = data[2];
                }
                m.At = now;
                atkMeta[ck] = m;
            }
            info.Rate = m.Rate;
            info.SensorMode = m.Sensor;
            info.SleepSec = m.Sleep;
            info.MotionSync = m.Motion;
        }

        static List<DeviceInfo> ReadAtk(List<Hid.Dev> devs, RefreshPlan plan)
        {
            var result = new List<DeviceInfo>();

            var all = new List<Hid.Dev>();
            foreach (var d in devs) if (d.Vid == Hid.ATK_VID) all.Add(d);

            // 优先用匹配的命令接口，跳过没有输入/输出报告的同名集合。
            var targets = new List<Hid.Dev>();
            foreach (var d in all) if (IsAtkCommand(d)) targets.Add(d);
            if (targets.Count == 0)   // 有线等场景的兜底
                foreach (var d in all) if (d.UsagePage >= 0xFF00) targets.Add(d);

            var cmd = BuildAtkBatteryCommand();
            if (targets.Count > 0)
            {
                foreach (var d in targets)
                {
                    if (TimeUp) break;
                    ReadMode mode = plan.For(Hid.PhysicalId(d.Path));
                    if (mode == ReadMode.None) continue;
                    bool full = mode >= ReadMode.Details;
                    byte[] resp = null;
                    using (var ch = new Hid.Chan(d.Path))
                    {
                        if (ch.Ok) { try { resp = ch.Atk(cmd, 600); } catch { } }

                        if (resp != null && resp.Length >= 8 && resp[1] == 0x04)   // 命令 ID 回显
                        {
                            var info = new DeviceInfo { Kind = "ATK", Ok = true, AtkMotionInterface = IsAtkCommand(d) };
                            info.Path = d.Path;
                            info.Id = Hid.PhysicalId(d.Path);
                            ResolveAtk(info, d.Product, CidOf(ch, d.Path));
                            info.Level = resp[6];
                            if (info.Level < 0) info.Level = 0; if (info.Level > 100) info.Level = 100;
                            info.Charge = resp[7];
                            info.BatteryStep = 5;
                            // 轻量轮询不读 DPI/虚拟偏移（要 6 条 EEPROM 命令），由上一轮数据合并补全
                            if (full)
                            {
                                info.Dpi = ReadAtkDpi(ch, info, out info.DpiY);
                                info.DpiOffset = ReadAtkDpiOffset(ch);
                                FillAtkExtra(ch, info);
                            }
                            RememberAtk(info);
                            result.Add(info);
                        }
                        else
                        {
                            // 接收器在，但鼠标休眠不应答：保留接收器身份，用上次缓存显示型号/读数
                            var info = new DeviceInfo { Kind = "ATK", Ok = false, Name = "ATK 鼠标", Link = "无线", BatteryStep = 5 };
                            info.Path = d.Path;
                            info.Id = Hid.PhysicalId(d.Path);
                            info.HwId = "atk:unknown";
                            ResolveAtk(info, d.Product, null);
                            if (info.HwId == "atk:unknown" && info.Id.Length > 5)
                                info.Name = "ATK 鼠标 · " + info.Id.Substring(info.Id.Length - 4);   // 未识别时至少能区分两个接收器
                            var v = AtkIdOf(info.Id);
                            if (v != null)
                            {
                                if (v.Dpi > 0) info.Dpi = v.Dpi;
                                if (v.DpiY > 0) info.DpiY = v.DpiY;
                                if (v.Rate > 0) info.Rate = v.Rate;
                                if (v.Sensor >= 0) info.SensorMode = v.Sensor;
                                if (v.Sleep > 0) info.SleepSec = v.Sleep;
                            }
                            result.Add(info);
                        }
                    }
                }
                return result;
            }

            return result;
        }

    }

    // ===== 续航预测：记录电量随时间的下降曲线，按近期放电速度推算还能用多久 =====
    // 只在「未充电 + 连续放电 + 回报率/DPI 未变」的区间内估算，证据不足就不给数字。
    static class BatteryTrend
    {
        class Pt { public long Ticks; public int Level; public bool Charging; public int Dpi; public int Rate; }

        const int MaxPerDevice = 8000;          // 每条曲线最多保留的采样点（近期 2 分钟级 + 远期 10 分钟级）
        const int RetentionDays = 30;           // 曲线保存 30 天：足以覆盖“游戏/日常/待机”三种形态
        const int ThinAfterHours = 48;          // 48 小时以前的数据降采样
        const int ThinBucketMin = 10;           // 降采样粒度（分钟）
        static readonly Dictionary<string, List<Pt>> data = new Dictionary<string, List<Pt>>(StringComparer.OrdinalIgnoreCase);
        static bool loaded, dirty, loadFailed;
        static DateTime lastFlush = DateTime.MinValue;

        static string FilePath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "battery-history.txt");

        // 曲线按「设备 + 回报率 + 竞技/传感器模式」分开存：
        // 不同功耗档位（1K/2K/4K、竞技固件开关）的放电速度本来就不同，混在一起会让估算来回跳。
        // 但轻量轮询不读回报率（Rate=0），若照实进键，同一只鼠标会被拆成「有档位」和「无档位」两条曲线，
        // 学习数据被摊薄、永远凑不够样本。这里记住每只设备最后一次已知的回报率，未知时沿用。
        static readonly Dictionary<string, int> lastRate = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        static string IdOf(DeviceInfo d)
        {
            return !string.IsNullOrEmpty(d.Id) ? d.Id
                 : !string.IsNullOrEmpty(d.Path) ? d.Path
                 : d.Kind + ":" + d.Name;
        }

        static string ModelId(DeviceInfo d)
        {
            string id = CurveId(IdOf(d));
            // A9 / X1 共用接收器 VID/PID，靠 CID 区分型号；续航曲线也要分开，否则两只的放电数据会混在一起
            if (d.Kind == "ATK" && !string.IsNullOrEmpty(d.HwId) && d.HwId.StartsWith("atk:") && d.HwId != "atk:unknown")
                id += "~" + d.HwId;
            return id;
        }

        static string Key(DeviceInfo d)
        {
            string id = ModelId(d);
            int rate;
            if (d.Rate > 0) { rate = d.Rate; lastRate[id] = rate; }
            else if (!lastRate.TryGetValue(id, out rate)) rate = 0;
            int mode = d.SensorMode >= 0 ? d.SensorMode : 0;
            if (d.Kind == "Scyrox" && d.K20 == 1) mode = 2;   // 20K 单独统计，避免与普通赛场耗电混在一起
            return id + "|" + rate + "|" + mode;
        }

        static void Load()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                long oldest = DateTime.UtcNow.AddDays(-RetentionDays).Ticks;
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    if (line.Length == 0) continue;
                    var c = line.Split('\t');
                    if (c.Length < 7) continue;
                    var kp = c[0].Split('|');
                    if (kp.Length != 3) continue;   // 旧版不带档位的历史曲线：丢弃，避免混档
                    long t;
                    int lv, ch, dpi, rate;
                    if (!long.TryParse(c[2], out t) || t < oldest) continue;
                    if (!int.TryParse(c[3], out lv) || lv < 0 || lv > 100) continue;
                    if (!int.TryParse(c[4], out ch)) continue;
                    if (!int.TryParse(c[5], out dpi)) continue;
                    if (!int.TryParse(c[6], out rate)) continue;
                    // 旧行的键里带实例路径，统一归并到「型号」曲线，历史不用重学
                    string ck = CurveId(kp[0]) + "|" + kp[1] + "|" + kp[2];
                    if (rate > 0) lastRate[CurveId(kp[0])] = rate;   // 文件按时间追加，最后一次已知档位自然胜出
                    List<Pt> s;
                    if (!data.TryGetValue(ck, out s)) { s = new List<Pt>(); data[ck] = s; }
                    if (s.Count > 0 && s[s.Count - 1].Ticks >= t) continue;   // 乱序/重复行直接丢
                    s.Add(new Pt { Ticks = t, Level = lv, Charging = ch != 0, Dpi = dpi, Rate = rate });
                }
                foreach (var s in data.Values) { Trim(s); Thin(s); }
            }
            catch (FileNotFoundException) { }
            catch { data.Clear(); loadFailed = true; }   // 未能读取原文件时只允许追加，避免拿不完整的数据覆盖历史。
        }

        // 保留期 / 点数上限。曲线按时间升序，只有最老的点超期才需要整表扫描；
        // 正常每分钟追加采样时 s[0] 在保留期内，这里几乎是 O(1)。
        static void Trim(List<Pt> s)
        {
            long cut = DateTime.UtcNow.AddDays(-RetentionDays).Ticks;
            if (s.Count > 0 && s[0].Ticks < cut) s.RemoveAll(p => p.Ticks < cut);
            if (s.Count > MaxPerDevice) s.RemoveRange(0, s.Count - MaxPerDevice);
        }

        // 远期数据降到 10 分钟一个点：保留长期形态，又不让文件无限涨。
        // 整表重建，开销 O(n)，由调用方限频（启动加载一次 + 运行中最多每 30 分钟一次）。
        static void Thin(List<Pt> s)
        {
            long thinCut = DateTime.UtcNow.AddHours(-ThinAfterHours).Ticks;
            if (s.Count == 0 || s[0].Ticks >= thinCut) return;
            var kept = new List<Pt>(s.Count);
            long bucket = long.MinValue;
            foreach (var p in s)
            {
                if (p.Ticks >= thinCut) { kept.Add(p); continue; }
                long b = p.Ticks / TimeSpan.TicksPerMinute / ThinBucketMin;
                if (b != bucket) { kept.Add(p); bucket = b; }
            }
            s.Clear();
            s.AddRange(kept);
        }

        // 同一只鼠标的 DPI 读数会有 1% 左右抖动（815 / 808），不能当成换挡把曲线切断
        static bool DpiChanged(int a, int b)
        {
            if (a <= 0 || b <= 0) return false;
            return Math.Abs(a - b) > Math.Max(50, b / 20);
        }

        // 曲线按「设备型号」归并：PhysicalId 尾部的实例路径（#7&xxxx&0&0000）会随换 USB 口、
        // 重新配对而变化，若带进曲线键，同一只鼠标换个口就被当成新设备、学习从零开始。
        static string CurveId(string id)
        {
            int k = id.IndexOf('#');
            return k > 0 ? id.Substring(0, k) : id;
        }

        static readonly long ThinInterval = TimeSpan.FromMinutes(30).Ticks;
        static long lastThinTicks;
        static readonly Dictionary<string, double[]> regimeCache = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, long> regimeVer = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        // 面板重绘（展开动画期间约 60 次/秒）会反复问同一个设备的续航；
        // 用「曲线版本 + 电量 + 充电」+ 60 秒有效期缓存结果，避免每次都回溯拟合整段曲线。
        class FcEntry
        {
            public long Ver, Created, Checked;
            public int Level, CheckedLevel;
            public LifeForecast F;

            public void MarkChecked(long ver, int level, long now)
            {
                Ver = ver; CheckedLevel = level; Checked = now;
            }
        }
        static readonly Dictionary<string, FcEntry> fcCache = new Dictionary<string, FcEntry>(StringComparer.OrdinalIgnoreCase);
        static readonly long FcTtl = TimeSpan.FromSeconds(60).Ticks;
        static readonly long StickyTtl = TimeSpan.FromMinutes(20).Ticks;   // 断档时旧预测的沿用上限

        // 启动时（窗口还没出现）预加载历史，把读文件 ≥30ms 的一次性开销从第一次刷新挪走
        public static void Preload() { Load(); }

        public static void FlushForTransfer()
        {
            Flush();
            if (dirty || pending.Length != 0) throw new IOException("电量记录尚未写入，请检查目录权限。");
        }

        public static void ReloadImported()
        {
            data.Clear(); lastRate.Clear(); regimeCache.Clear(); regimeVer.Clear(); fcCache.Clear();
            loaded = dirty = loadFailed = false;
            lastFlush = nextCompact = DateTime.MinValue;
            lastThinTicks = 0;
            pending.Length = 0;
            Load();
        }

        // 每次刷新后调用（传入已通过双读确认的列表）
        public static void Observe(List<DeviceInfo> devices)
        {
            if (devices == null) return;
            Load();
            long now = DateTime.UtcNow.Ticks;
            foreach (var d in devices)
            {
                if (d == null || !d.Ok) continue;
                // 充电可能比采样间隔更短，或中途换挡。先清掉同一型号各挡的放电预测。
                if (d.Charge != 0 && fcCache.Count > 0)
                {
                    string prefix = ModelId(d) + "|";
                    foreach (string k in fcCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                        fcCache.Remove(k);
                }
                if (d.Cached || d.Level < 0 || d.Level > 100 || Reader.IsNoBattery(d)) continue;
                string key = Key(d);
                List<Pt> s;
                if (!data.TryGetValue(key, out s))
                {
                    if (data.Count >= 64)   // 只保留最近的 64 条曲线（一只设备可能有多档位）
                    {
                        string drop = null; long oldest = long.MaxValue;
                        foreach (var kv in data)
                        {
                            long t = kv.Value.Count == 0 ? 0 : kv.Value[kv.Value.Count - 1].Ticks;
                            if (t < oldest) { oldest = t; drop = kv.Key; }
                        }
                        if (drop != null) data.Remove(drop);
                    }
                    s = new List<Pt>(); data[key] = s;
                }
                var last = s.Count > 0 ? s[s.Count - 1] : null;
                if (last != null && now <= last.Ticks) continue;
                // 两分钟一条足够：1% 量化下更密只会重复同一读数，还白占文件
                // 采样节流放在轮询间隔略下方（轮询 120s，节流 100s），避免抖动导致隔轮丢一条采样
                if (last != null && now - last.Ticks < TimeSpan.FromSeconds(100).Ticks) continue;
                s.Add(new Pt { Ticks = now, Level = d.Level, Charging = d.Charge != 0, Dpi = d.Dpi, Rate = d.Rate });
                pending.Append(key).Append('\t').Append('\t')
                       .Append(now).Append('\t').Append(d.Level).Append('\t')
                       .Append(d.Charge != 0 ? 1 : 0).Append('\t').Append(d.Dpi).Append('\t')
                       .Append(d.Rate).Append("\r\n");
                Trim(s);
                dirty = true;
            }
            // 远期降采样是整表重建，最多每 30 分钟对所有曲线做一次
            if (now - lastThinTicks >= ThinInterval)
            {
                lastThinTicks = now;
                foreach (var v in data.Values) Thin(v);
            }
            if (dirty && (DateTime.UtcNow - lastFlush).TotalSeconds >= 60) Flush();
        }

        public struct LifeForecast { public bool Has; public double Min; public double Max; }

        static int Step(DeviceInfo d) { return d != null && d.BatteryStep > 1 ? d.BatteryStep : 1; }

        // 预估剩余可用时长。近期曲线够长时给出「区间」：
        //   下限 = 当前电量 ÷ 高功耗放电速度（游戏形态），上限 = ÷ 正常功耗速度；
        //   再按「不可能全程满载，也不会全程待机」把下限抬高、上限压低。
        public static LifeForecast Forecast(DeviceInfo d)
        {
            LifeForecast f = new LifeForecast();
            if (d == null || !d.Ok || d.Charge != 0 || Reader.IsNoBattery(d)) return f;
            Load();
            string key = Key(d);
            string curveKey = key;
            List<Pt> s;
            if (!data.TryGetValue(key, out s) || s.Count < 6)
            {
                s = BestCurve(d, key, out curveKey);
                if (s == null || s.Count < 6) return f;
            }

            long now = DateTime.UtcNow.Ticks;
            long ver = s[s.Count - 1].Ticks * 1000 + s.Count;
            FcEntry e;
            // 重绘只更新短缓存的校验时间，20 分钟上限始终从实际估算时刻算起。
            bool have = fcCache.TryGetValue(key, out e) && now >= e.Created && now - e.Created < StickyTtl;
            if (have && e.Ver == ver && e.CheckedLevel == d.Level
                && now >= e.Checked && now - e.Checked < FcTtl)
                return e.F;

            double cur;
            double? nowH = CurrentSegmentHours(d, s, out cur);
            if (!nowH.HasValue)
            {
                // 短暂断档（休眠唤醒、插拔、漏一条采样）不该让已经算出来的预测突然消失：
                // 20 分钟内、电量没跳变就沿用旧结果。
                if (have && e.F.Has && Math.Abs(e.Level - d.Level) <= Step(d))
                {
                    e.MarkChecked(ver, d.Level, now);
                    return e.F;
                }
                // 刚开机 / 刚换挡 / 刚充完电：没有「当前连续段」，但历史里已经学过这只鼠标的耗电速度，
                // 直接用电量 × 历史速率外推，不必再等 40 分钟重新学一遍。
                if (d.Level > 0)
                {
                    double[] hist = RegimeRates(curveKey, s, Step(d));
                    // 70% 高功耗 + 20% 正常功耗 + 10% 待机（按 0 计）
                    double r = hist != null ? (0.7 * hist[0] + 0.2 * hist[1]) : RecentRate(s, Step(d));
                    if (r <= 0) r = LooseRate(s, Step(d));
                    if (r > 0)
                    {
                        double h = d.Level / r;
                        if (h > 240) h = 240;
                        f.Has = true; f.Min = h; f.Max = h;
                        return CacheFc(key, ver, d, f, now);
                    }
                }
                return CacheFc(key, ver, d, f, now);
            }

            double[] regime = RegimeRates(curveKey, s, Step(d));
            if (regime != null)
            {
                // 按使用习惯加权：70% 高功耗（游戏）、20% 正常功耗（日常）、10% 待机（近似不耗电）
                double rate = 0.7 * regime[0] + 0.2 * regime[1];
                double h = cur / rate;
                if (h > 240) h = 240;
                f.Has = true; f.Min = h; f.Max = h;
                return CacheFc(key, ver, d, f, now);
            }
            f.Has = true; f.Min = nowH.Value; f.Max = nowH.Value;
            return CacheFc(key, ver, d, f, now);
        }

        static LifeForecast CacheFc(string key, long ver, DeviceInfo d, LifeForecast f, long now)
        {
            FcEntry e;
            if (!fcCache.TryGetValue(key, out e)) { e = new FcEntry(); fcCache[key] = e; }
            e.Created = now; e.Level = d.Level; e.F = f;
            e.MarkChecked(ver, d.Level, now);
            return f;
        }

        // 最近一段连续放电的即时估算（原算法），同时给出平滑后的当前电量
        static double? CurrentSegmentHours(DeviceInfo d, List<Pt> s, out double cur)
        {
            cur = d.Level;
            var last = s[s.Count - 1];
            long now = DateTime.UtcNow.Ticks;
            if (last.Charging) return null;
            if (now - last.Ticks > TimeSpan.FromMinutes(15).Ticks) return null;   // 太久没新读数，先不外推

            // 从最近往回找一段连续放电：遇充电、电量回升、间隔 >5 分钟、
            // 回报率/DPI 改动或超过 24 小时即截断
            int start = s.Count - 1;
            while (start > 0)
            {
                var a = s[start - 1];
                var b = s[start];
                if (a.Charging || b.Charging) break;
                // 间隔放宽到 12 分钟：正常 2 分钟一条，短暂睡眠/程序重启留下的空档不该切断整段
                if (b.Ticks - a.Ticks > TimeSpan.FromMinutes(12).Ticks) break;
                if (b.Level > a.Level + Step(d)) break;   // 允许一个步进的抖动
                if (DpiChanged(a.Dpi, last.Dpi)) break;
                if (a.Rate > 0 && last.Rate > 0 && a.Rate != last.Rate) break;
                if (last.Ticks - a.Ticks > TimeSpan.FromHours(24).Ticks) break;
                start--;
            }
            int count = s.Count - start;
            if (count < 6) return null;

            double spanMin = TimeSpan.FromTicks(last.Ticks - s[start].Ticks).TotalMinutes;
            if (spanMin < 40) return null;            // 证据太短，回归没有意义

            // 加权最小二乘：x = 距最后一点多少分钟（≤0），越近的点权重越高（半衰期约 2.8 小时）
            double k, a0, resid;
            if (!Fit(s, start, s.Count - 1, last.Ticks, out k, out a0, out resid)) return null;

            // 单点异常（误读、突变）会把直线拉歪：残差大的点剔掉再拟合一次
            var keep = new List<Pt>();
            for (int i = start; i < s.Count; i++)
            {
                double x = -(last.Ticks - s[i].Ticks) / (double)TimeSpan.TicksPerMinute;
                if (Math.Abs(s[i].Level - (a0 + k * x)) <= 3.0 + Step(d) / 2.0) keep.Add(s[i]);
            }
            if (keep.Count >= 6 && keep.Count < count)
            {
                double k2, a2, r2;
                if (!Fit(keep, 0, keep.Count - 1, last.Ticks, out k2, out a2, out r2)) return null;
                k = k2; a0 = a2; resid = r2;
                count = keep.Count;
            }

            if (k >= 0) return null;                       // 拟合出来不是放电
            double ratePerHour = -k * 60;
            if (ratePerHour < 0.05 || ratePerHour > 40) return null;   // 太慢不可信 / 太快是误读
            if (resid > 1.5 + Step(d) * 0.3) return null;  // 曲线不像直线（行为突变），不给数字
            // 整段降幅门槛：1% 步进要降 2%（长窗可放宽到 1%），5% 步进至少要降 5%
            double drop = -k * spanMin;
            double minDrop = Step(d);
            if (drop < minDrop && !(Step(d) == 1 && drop >= 1 && spanMin >= 60)) return null;

            // 当前电量：以拟合值为准（更平滑），但拉回真实读数附近，避免拟合滞后
            double c = a0;
            if (c > d.Level + Step(d)) c = d.Level + Step(d);
            if (c < d.Level - Step(d)) c = d.Level - Step(d);
            if (c < 0) c = 0;
            cur = c;
            double remain = c / ratePerHour;
            return remain <= 240 ? (double?)remain : null;
        }

        // 最近 24 小时内最后一段拟合合格的放电速率（%/小时）；找不到返回 0。
        // 用于开机后还没有「当前连续段」时，直接拿历史学到的速度外推，避免每天重新学 40 分钟。
        static double RecentRate(List<Pt> s, int step)
        {
            long lastTicks = s[s.Count - 1].Ticks;
            int end = s.Count - 1;
            for (int guard = 0; end > 0 && guard < 64; guard++)
            {
                int start = end;
                while (start > 0)
                {
                    Pt a = s[start - 1], b = s[start];
                    if (a.Charging || b.Charging) break;
                    if (b.Ticks - a.Ticks > TimeSpan.FromMinutes(12).Ticks) break;
                    if (b.Level > a.Level + step) break;
                    if (DpiChanged(a.Dpi, b.Dpi)) break;
                    if (a.Rate > 0 && b.Rate > 0 && a.Rate != b.Rate) break;
                    if (s[end].Ticks - a.Ticks > TimeSpan.FromHours(24).Ticks) break;
                    start--;
                }
                int n = end - start + 1;
                double span = TimeSpan.FromTicks(s[end].Ticks - s[start].Ticks).TotalMinutes;
                if (n >= 6 && span >= 40 && lastTicks - s[end].Ticks <= TimeSpan.FromHours(24).Ticks)
                {
                    double k, a0, resid;
                    if (Fit(s, start, end, s[end].Ticks, out k, out a0, out resid))
                    {
                        double rate = -k * 60;
                        if (rate >= 0.05 && rate <= 40 && -k * span >= Math.Max(1, step * 0.6)) return rate;
                    }
                }
                end = start - 1;
            }
            return 0;
        }

        // 当前曲线样本不足时，借用同型号其它回报率曲线的历史
        static List<Pt> BestCurve(DeviceInfo d, string currentKey, out string curveKey)
        {
            curveKey = null;
            string id = CurveId(IdOf(d));
            string suffix = "|" + (d.SensorMode >= 0 ? d.SensorMode : 0);
            List<Pt> best = null;
            foreach (var kv in data)
            {
                if (kv.Key == currentKey) continue;
                if (!kv.Key.StartsWith(id + "|", StringComparison.OrdinalIgnoreCase)) continue;
                if (!kv.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                if (kv.Value.Count < 6) continue;
                if (best == null || kv.Value.Count > best.Count) { best = kv.Value; curveKey = kv.Key; }
            }
            return best;
        }

        // 证据不足时的兜底：整条曲线里只要有合格放电段，就按持续时间加权平均
        static double LooseRate(List<Pt> s, int step)
        {
            double sum = 0, weight = 0;
            int i = 0;
            while (i < s.Count)
            {
                int j = i;
                while (j + 1 < s.Count)
                {
                    var a = s[j]; var b = s[j + 1];
                    if (a.Charging || b.Charging) break;
                    if (b.Ticks - a.Ticks > TimeSpan.FromMinutes(12).Ticks) break;
                    if (b.Level > a.Level + step) break;
                    if (DpiChanged(a.Dpi, b.Dpi)) break;
                    j++;
                }
                int n = j - i + 1;
                if (n >= 6)
                {
                    double span = TimeSpan.FromTicks(s[j].Ticks - s[i].Ticks).TotalMinutes;
                    double k, a0, resid;
                    if (span >= 20 && Fit(s, i, j, s[j].Ticks, out k, out a0, out resid))
                    {
                        double rate = -k * 60;
                        if (rate >= 0.05 && rate <= 40 && resid <= 1.5 + step * 0.3 && rate * span / 60 >= Math.Max(1, step * 0.6))
                        {
                            sum += rate * span; weight += span;
                        }
                    }
                }
                i = j + 1;
            }
            return weight > 0 ? sum / weight : 0;
        }

        // 从整条曲线（最多 30 天）里找出多个「放电形态」，返回 { 高功耗速度, 正常功耗速度 }（%/小时）
        // 游戏段斜率陡、日常段平缓、待机段接近直线；用加权分位数取上界与中位，避免个别异常段带偏。
        static double[] RegimeRates(string key, List<Pt> s, int step)
        {
            long ver = s.Count == 0 ? 0 : s[s.Count - 1].Ticks * 1000 + s.Count;
            double[] cached;
            long v;
            if (regimeVer.TryGetValue(key, out v) && v == ver && regimeCache.TryGetValue(key, out cached)) return cached;

            var rates = new List<double>();
            var spans = new List<double>();
            int i = 0;
            while (i < s.Count)
            {
                int j = i;
                while (j + 1 < s.Count)
                {
                    var a = s[j];
                    var b = s[j + 1];
                    if (a.Charging || b.Charging) break;
                    if (b.Ticks - a.Ticks > TimeSpan.FromMinutes(12).Ticks) break;   // 兼容远期 10 分钟采样
                    if (b.Level > a.Level + step) break;
                    if (DpiChanged(a.Dpi, b.Dpi)) break;
                    j++;
                }
                int n = j - i + 1;
                if (n >= 6)
                {
                    double span = TimeSpan.FromTicks(s[j].Ticks - s[i].Ticks).TotalMinutes;
                    double k, a0, resid;
                    if (span >= 30 && Fit(s, i, j, s[j].Ticks, out k, out a0, out resid))
                    {
                        double rate = -k * 60;
                        if (rate >= 0.05 && rate <= 40 && resid <= 1.5 + step * 0.3 && rate * span / 60 >= Math.Max(2, step))
                        {
                            rates.Add(rate);
                            spans.Add(span);
                        }
                    }
                }
                i = j + 1;
            }

            double[] result = null;
            if (rates.Count >= 3)
            {
                var idx = new List<int>();
                for (int q = 0; q < rates.Count; q++) idx.Add(q);
                idx.Sort((p, q) => rates[p].CompareTo(rates[q]));
                double total = 0;
                foreach (var w in spans) total += w;
                double med = Pct(rates, spans, idx, total, 0.5);
                double high = Pct(rates, spans, idx, total, 0.9);
                if (high >= med * 1.25 && high - med >= 0.3) result = new[] { high, med };
            }
            regimeVer[key] = ver;
            regimeCache[key] = result;
            return result;
        }

        // 按持续时间加权的分位数
        static double Pct(List<double> rates, List<double> spans, List<int> sorted, double total, double p)
        {
            double acc = 0;
            for (int i = 0; i < sorted.Count; i++)
            {
                acc += spans[sorted[i]];
                if (acc >= total * p) return rates[sorted[i]];
            }
            return rates[sorted[sorted.Count - 1]];
        }

        // 加权直线拟合 y = a + k*x（x 为分钟，0 = 最后一点）；resid = 平均绝对残差
        static bool Fit(List<Pt> s, int start, int end, long lastTicks, out double k, out double a, out double resid)
        {
            k = 0; a = 0; resid = 0;
            double sw = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
            for (int i = start; i <= end; i++)
            {
                double x = -(lastTicks - s[i].Ticks) / (double)TimeSpan.TicksPerMinute;
                double y = s[i].Level;
                double w = Math.Exp(-Math.Abs(x) / 240.0);   // 半衰期约 166 分钟
                sw += w; sx += w * x; sy += w * y; sxx += w * x * x; sxy += w * x * y;
            }
            double den = sw * sxx - sx * sx;
            if (den <= 1e-6 || sw <= 0) return false;
            k = (sw * sxy - sx * sy) / den;
            a = (sy - k * sx) / sw;
            double sum = 0; int n = 0;
            for (int i = start; i <= end; i++)
            {
                double x = -(lastTicks - s[i].Ticks) / (double)TimeSpan.TicksPerMinute;
                sum += Math.Abs(s[i].Level - (a + k * x)); n++;
            }
            resid = n > 0 ? sum / n : 99;
            return true;
        }

        // 增量追加：每次只把新采样写进文件，避免每分钟全量重写（越用越大的文件会放大写入量）。
        // 文件超过阈值时再压缩重写一次。
        static readonly StringBuilder pending = new StringBuilder();
        const long CompactBytes = 512 * 1024;
        static DateTime nextCompact = DateTime.MinValue;

        public static void Flush()
        {
            if (!dirty) return;
            try
            {
                if (pending.Length > 0)
                {
                    File.AppendAllText(FilePath, pending.ToString());
                    pending.Length = 0;
                }
                dirty = false;
                lastFlush = DateTime.UtcNow;
                // 多设备的有效历史也可能超过阈值，成功后每天最多整理一次，失败后半小时再试。
                if (!loadFailed && lastFlush >= nextCompact && new FileInfo(FilePath).Length > CompactBytes)
                {
                    nextCompact = lastFlush.AddMinutes(30);
                    Compact();
                    nextCompact = lastFlush.AddDays(1);
                }
            }
            catch { }
        }

        // 全量重写：合并重复、丢弃超期数据，把文件压回精简体积
        static void Compact()
        {
            var sb = new StringBuilder();
            foreach (var kv in data)
            {
                Trim(kv.Value);
                foreach (var p in kv.Value)
                    sb.Append(kv.Key).Append('\t').Append('\t')
                      .Append(p.Ticks).Append('\t').Append(p.Level).Append('\t')
                      .Append(p.Charging ? 1 : 0).Append('\t').Append(p.Dpi).Append('\t')
                      .Append(p.Rate).Append("\r\n");
            }
            // 同目录原子替换。文件被占用或文件系统不支持替换时，保留已追加的原文件。
            string tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, sb.ToString());
                File.Replace(tmp, FilePath, FilePath + ".bak");
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }

    // 仅存于内存，关闭再打开面板仍能看到尚未核对的结果。时钟可替换以便离线测试。
    sealed class SettingFeedback
    {
        internal enum State { Pending, Confirmed, Unconfirmed }
        internal sealed class Entry
        {
            internal State Status;
            internal long Expires;
            internal string Text
            {
                get { return Status == State.Pending ? "设置中…" : Status == State.Confirmed ? "已更改" : "未确认"; }
            }
        }
        readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        readonly Func<long> now;
        internal SettingFeedback() : this(() => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 /
            System.Diagnostics.Stopwatch.Frequency)) { }
        internal SettingFeedback(Func<long> time) { now = time; }
        static string Key(DeviceInfo d) { return string.IsNullOrEmpty(d.Id) ? d.Path ?? "" : d.Id; }
        internal void Begin(DeviceInfo d) { entries[Key(d)] = new Entry { Status = State.Pending }; }
        internal void Complete(DeviceInfo d, bool confirmed)
        {
            entries[Key(d)] = new Entry { Status = confirmed ? State.Confirmed : State.Unconfirmed,
                Expires = confirmed ? now() + 800 : 0 };
        }
        internal Entry Get(DeviceInfo d)
        {
            Entry entry;
            string key = Key(d);
            if (!entries.TryGetValue(key, out entry)) return null;
            if (entry.Expires > 0 && entry.Expires <= now()) { entries.Remove(key); return null; }
            return entry;
        }
        internal int NextExpiry
        {
            get
            {
                long soonest = long.MaxValue, time = now();
                foreach (var key in entries.Where(pair => pair.Value.Expires > 0 && pair.Value.Expires <= time)
                    .Select(pair => pair.Key).ToArray()) entries.Remove(key);
                foreach (var entry in entries.Values)
                    if (entry.Expires > 0) soonest = Math.Min(soonest, Math.Max(1, entry.Expires - time));
                return soonest == long.MaxValue ? 0 : (int)Math.Min(int.MaxValue, soonest);
            }
        }
    }

    // ===== 自绘弹窗：圆点 + 名称 + 电量 =====
    class PopupForm : Form
    {
        public List<DeviceInfo> Devices = new List<DeviceInfo>();
        public Action RefreshAction, SettingsAction;
        string activity = "";
        public void SetActivity(string value)
        {
            activity = value ?? "";
            if (IoBusy) Collapse();
            ClearHover();
            Invalidate();
        }
        bool IoBusy { get { return activity.Length != 0; } }
        SettingFeedback feedback;
        readonly System.Windows.Forms.Timer feedbackTimer = new System.Windows.Forms.Timer();
        public void SetFeedback(SettingFeedback value)
        {
            feedback = value;
            RefreshFeedback();
        }
        void RefreshFeedback()
        {
            feedbackTimer.Stop();
            if (feedback != null)
            {
                foreach (var d in Devices) feedback.Get(d);
                int delay = feedback.NextExpiry;
                if (delay > 0) { feedbackTimer.Interval = delay; feedbackTimer.Start(); }
            }
            Invalidate();
        }
        public Action ExitAction;
        public Action SetupAction;                             // 打开头像设置小工具

        const int Pad = 12, FooterH = 26, BtnH = 26, W = 520;
        const string ConvertLabel = "DPI 换算", TesterLabel = "鼠标测试", AvatarLabel = "头像";
        readonly ToolTip hoverTip = new ToolTip { InitialDelay = 450, ReshowDelay = 150 };
        readonly float z = Ui.Scale;                 // DPI 缩放比例（逻辑像素 → 物理像素）
        int logicalH;                                 // 当前逻辑高度（用于动画与绘制）
        int CircleD { get { return Avatars.CircleSize; } }
        int RowH { get { return Math.Max(60, CircleD + 18); } }
        int RowHeight(DeviceInfo d) { return RowH + (HasViperOpenConfig(d) ? Gfx.Meta.Height + 4 : 0); }
        int DeviceRowsHeight
        {
            get
            {
                if (Devices.Count == 0) return RowH;
                int total = 0;
                foreach (var d in Devices) total += RowHeight(d);
                return total;
            }
        }
        Rectangle refreshRect = new Rectangle(-1, -1, 1, 1);
        Rectangle exitRect = new Rectangle(-1, -1, 1, 1);
        Rectangle setupRect = new Rectangle(-1, -1, 1, 1);
        Rectangle settingsRect = Rectangle.Empty;
        Rectangle advRect = new Rectangle(-1, -1, 1, 1);
        Rectangle syncRect = new Rectangle(-1, -1, 1, 1);
        Rectangle speedRect = new Rectangle(-1, -1, 1, 1);
        readonly List<Rectangle> speedRects = new List<Rectangle>();   // 右键展开的指针速度选项
        readonly List<int> speedVals = new List<int>();
        bool everActivated;

        public Action<DeviceInfo, int> RatePickAction;     // 回报率（Hz）
        public Action<DeviceInfo, int> DpiModePickAction;  // 当前挡位 DPI 模式
        public Action DpiGainAction;                       // 调整全局 Y 轴增益
        internal Action<System.Diagnostics.ProcessStartInfo> ToolAction;
        const int MetaViperOpenConfig = 11;
        const string ViperOpenConfigName = "ViperConfig 4";
        const string ViperOpenConfigExe = @"ViperConfig4\ViperConfig4.exe";
        // ViperConfig 4 由 Qiye-Theideamaker 开发，个人自编译工具单独放置。
        const string ViperOpenConfigUrl = "https://github.com/Qiye-Theideamaker/ViperV4Pro-OpenConfig";
        public Action<DeviceInfo, int> SensorPickAction;   // 竞技固件（0/1/2）/ 赛场模式（0/1）
        public Action<DeviceInfo, int> SleepPickAction;    // 一级休眠（秒）
        public Action<DeviceInfo, int> K20PickAction;      // Scyrox 20K 模式（0/1）
        public Action<DeviceInfo, int> MotionPickAction;   // 运动同步（0/1）
        public Action<DeviceInfo, int> DarmoModePickAction; // 达摩鲨电竞模式挡位（0/1/2）
        public Action SyncAction;                          // 打开灵敏度换算窗口
        static readonly int[] RateOptions = { 125, 500, 1000, 2000, 4000, 8000 };
        static readonly int[] DpiModeOptions = { DpiModes.Normal, DpiModes.Stretch43, DpiModes.Stretch1610,
            DpiModes.SuperLowY, DpiModes.ConfigureGain };
        static readonly int[] SensorOptions = { 0, 1, 2 };
        static readonly int[] SwitchOptions = { 0, 1 };
        static readonly int[] SleepOptions = { 10, 15, 20 };
        // Scyrox 休眠实测 30–500 秒/10 秒步进，面板取常用档位
        static readonly int[] ScyroxSleepOptions = { 30, 60, 90, 120, 150, 180, 300, 500 };
        // 达摩鲨休眠按秒存储（实测 1800s=30 分钟），面板取常用档位
        static readonly int[] DarmoSleepOptions = { 60, 300, 600, 900, 1800, 3600, 7200 };
        // 达摩鲨电竞模式挡位：关闭 / 电竞模式 / 超频电竞
        static readonly int[] DarmoModeOptions = { 0, 1, 2 };
        const int OptH = 26;
        int pickKind;          // 展开的列表：0=无, 1=回报率, 2=模式, 3=休眠, 5=20K, 7=移动同步, 8=DPI 模式
        string pickPath;
        float pickX;           // 展开参数所在段的起始 x（展开列表对齐到这里）
        Point anchor;          // 展开前的位置，收起时还原
        bool hasAnchor;
        readonly List<Rectangle> optRects = new List<Rectangle>();
        readonly List<int> optVals = new List<int>();
        readonly List<Rectangle> metaRects = new List<Rectangle>();    // 可点信息段的命中区
        readonly List<DeviceInfo> metaDevs = new List<DeviceInfo>();
        readonly List<int> metaKinds = new List<int>();
        readonly List<Rectangle> circleRects = new List<Rectangle>();  // 头像圆圈命中区（双击跳官网）
        readonly List<DeviceInfo> circleDevs = new List<DeviceInfo>();

        // 展开/收起同步改变位置和尺寸，使用单调时钟，避免系统时间调整影响动画。
        readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer fade = new System.Windows.Forms.Timer();
        readonly System.Diagnostics.Stopwatch motionClock = System.Diagnostics.Stopwatch.StartNew();
        readonly bool animationsEnabled;
        sealed class AvatarRenderCacheEntry
        {
            internal Image Source;
            internal int PixelSize;
            internal Bitmap Bitmap;
        }
        readonly List<AvatarRenderCacheEntry> avatarRenderCache = new List<AvatarRenderCacheEntry>();
        Rectangle animFromBounds, animToBounds;
        int animTo;
        long animStart, fadeStart;
        const int AnimMs = 220, FadeMs = 130;

        // 互动反馈：hover 高亮 + 按下态（签名：1/2/3=刷新/设置/退出，100+i=信息段，200+i=圆圈，300+i=档位项）
        Point hoverPt = new Point(-9999, -9999);
        int hovSig, pressSig = -1;
        static readonly StringFormat NameSf = new StringFormat(StringFormatFlags.NoWrap)
            { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
        static readonly StringFormat MetaSf = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center };

        static int[] OptionsFor(int kind, DeviceInfo d)
        {
            if (kind == 1) return RateOptions;
            if (kind == 8) return DpiModeOptions;
            if (kind == 2) return d != null && d.Kind == "Scyrox" ? SwitchOptions
                               : d != null && d.Kind == "Darmo" ? DarmoModeOptions : SensorOptions;
            if (kind == 3) return d != null && d.Kind == "Darmo" ? DarmoSleepOptions : d != null && d.Kind == "Scyrox" ? ScyroxSleepOptions : SleepOptions;
            if (kind == 5 || kind == 7) return SwitchOptions;
            return RateOptions;
        }
        static string OptionLabel(int kind, int v, DeviceInfo d)
        {
            if (kind == 1) return v + " Hz";
            if (kind == 8)
            {
                if (v == DpiModes.ConfigureGain)
                    return "调整 Y 增益…（当前 " + DpiGainProfile.Percent.ToString("0.00", CultureInfo.InvariantCulture) + "%）";
                string suffix = v == DpiModes.SuperLowY
                    ? "（+" + DpiGainProfile.Percent.ToString("0.00", CultureInfo.InvariantCulture) + "%，"
                    : "（";
                int x = DpiModes.XForMode(d, v);
                return DpiModes.Label(v) + suffix + x + " × " + DpiModes.YForMode(x, v) + " DPI）";
            }
            if (kind == 2)
            {
                if (d != null && d.Kind == "Scyrox") return v == 1 ? "开启" : "关闭";
                if (d != null && d.Kind == "Darmo") return v == 2 ? "超频电竞" : v == 1 ? "电竞模式" : "关闭";
                return Reader.SensorOptionLabel(v);
            }
            if (kind == 5) return v == 1 ? "开启" : "关闭";
            if (kind == 7) return v == 1 ? "开启" : "关闭";
            if (kind == 3) return d != null && d.Kind == "Darmo" ? Reader.DarmoSleepLabel(v) : Reader.SleepLabel(v);
            return null;
        }
        static bool OptionCurrent(int kind, DeviceInfo d, int v)
        {
            if (kind == 1) return v == d.Rate;
            if (kind == 8)
            {
                if (v == DpiModes.ConfigureGain) return false;
                int x = DpiModes.XForMode(d, v);
                int targetY = DpiModes.YForMode(x, v);
                if (targetY <= 0 || d.Dpi != x || d.DpiY != targetY) return false;
                return d.Kind != "Scyrox" || d.DpiIndependent == DpiModes.IndependentForMode(v);
            }
            if (kind == 2) return d.Kind == "Darmo" ? v == Reader.DarmoMode(d) : v == d.SensorMode;
            if (kind == 5) return v == d.K20;
            if (kind == 7) return v == d.MotionSync;
            if (kind == 3) return v == d.SleepSec;
            return false;
        }
        int OptCount
        {
            get
            {
                DeviceInfo cur = null;
                foreach (var x in Devices) if (x.Path == pickPath) { cur = x; break; }
                return OptionsFor(pickKind, cur).Length;
            }
        }
        bool Expanded(DeviceInfo d) { return pickKind != 0 && d.Path == pickPath; }

        static bool HasViperOpenConfig(DeviceInfo d)
        {
            return d != null && d.Kind == "Razer" &&
                (string.Equals(d.HwId, "1532:00e5", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(d.HwId, "1532:00e6", StringComparison.OrdinalIgnoreCase));
        }

        // 面板动效独立于 Windows 菜单动画，避免系统关闭菜单特效时整个展开过程直接跳变。
        public PopupForm() : this(true) { }
        internal PopupForm(bool enableAnimations)
        {
            animationsEnabled = enableAnimations;
            ToolAction = LaunchTool;
            AutoScaleMode = AutoScaleMode.None;   // 布局全部由代码按 DPI 缩放，禁用 WinForms 自动缩放
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, true);
            BackColor = Color.FromArgb(36, 36, 36);
            Font = new Font("Microsoft YaHei UI", 9F);

            Opacity = 0;   // 淡入起点（OnShown 里开始动效）
            anim.Interval = 16; anim.Tick += (s, e) => AnimTick();
            fade.Interval = 16; fade.Tick += (s, e) => FadeTick();
            feedbackTimer.Tick += (s, e) => RefreshFeedback();
            Relayout();    // 先按空列表定一次尺寸，避免首次绘制时高度为 0
        }

        public void Relayout()
        {
            int h = Pad + DeviceRowsHeight;
            if (pickKind == 1 || pickKind == 2 || pickKind == 3 || pickKind == 5 || pickKind == 7 || pickKind == 8)
                foreach (var d in Devices)
                    if (d.Path == pickPath) { h += OptCount * OptH; break; }
            h += 8 + (pickKind == 6 ? FooterH + 52 : FooterH) + Pad;   // pickKind=6：指针速度选项展开

            Point target = LocationFor(h, hasAnchor ? anchor : Location);
            var bounds = new Rectangle(target, new Size((int)Math.Round(W * z), (int)Math.Round(h * z)));
            if (anim.Enabled && animTo == h && animToBounds == bounds) return;
            if (!anim.Enabled && h == logicalH && (!Visible || Bounds == bounds)) return;
            if (Visible && animationsEnabled && Bounds != bounds)
            {
                StartMotion(bounds, h);
            }
            else
            {
                anim.Stop();
                ApplyGeometry(Visible ? bounds : new Rectangle(Location, bounds.Size), h);
                if (pickKind == 0) hasAnchor = false;
            }
        }

        void StartMotion(Rectangle bounds, int h)
        {
            animFromBounds = Bounds; animToBounds = bounds;
            animTo = h; animStart = motionClock.ElapsedMilliseconds;
            anim.Stop(); anim.Start();
        }

        // 单次更新 Bounds，避免先移动后缩放。替换 Region 时释放上一帧的 GDI 资源。
        void ApplyGeometry(Rectangle bounds, int h)
        {
            logicalH = Math.Max(1, h);
            bool resized = Size != bounds.Size || Region == null;
            Bounds = bounds;
            if (resized)
                using (var gp = Rounded(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), (int)Math.Round(12 * z)))
                {
                    var previous = Region;
                    Region = new Region(gp);
                    if (previous != null) previous.Dispose();
                }
        }

        void PruneAvatarRenderCache(int pixels)
        {
            for (int i = avatarRenderCache.Count - 1; i >= 0; i--)
            {
                var entry = avatarRenderCache[i];
                bool used = false;
                if (entry.PixelSize == pixels)
                    for (int j = 0; j < Devices.Count; j++)
                        if (Object.ReferenceEquals(Devices[j].Avatar, entry.Source)) { used = true; break; }
                if (used)
                    continue;
                entry.Bitmap.Dispose();
                avatarRenderCache.RemoveAt(i);
            }
        }

        Bitmap AvatarForDisplay(Image source)
        {
            int pixels = Math.Max(1, (int)Math.Round(CircleD * z));
            foreach (var entry in avatarRenderCache)
                if (entry.PixelSize == pixels && Object.ReferenceEquals(entry.Source, source)) return entry.Bitmap;

            var bitmap = new Bitmap(pixels, pixels, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                DrawCover(g, source, new Rectangle(0, 0, pixels, pixels));
            }
            avatarRenderCache.Add(new AvatarRenderCacheEntry { Source = source, PixelSize = pixels, Bitmap = bitmap });
            return bitmap;
        }

        internal static Rectangle MotionBounds(Rectangle from, Rectangle to, double progress)
        {
            double t = Math.Max(0, Math.Min(1, progress));
            double eased = 1 - Math.Pow(1 - t, 3);
            // 分别插值四条边，保证贴底时的上沿和下沿不会因独立取整而错开。
            return Rectangle.FromLTRB(
                (int)Math.Round(from.Left + (to.Left - from.Left) * eased),
                (int)Math.Round(from.Top + (to.Top - from.Top) * eased),
                (int)Math.Round(from.Right + (to.Right - from.Right) * eased),
                (int)Math.Round(from.Bottom + (to.Bottom - from.Bottom) * eased));
        }

        void AnimTick()
        {
            double t = (motionClock.ElapsedMilliseconds - animStart) / (double)AnimMs;
            if (t >= 1) { t = 1; anim.Stop(); }
            var bounds = MotionBounds(animFromBounds, animToBounds, t);
            ApplyGeometry(bounds, t >= 1 ? animTo : (int)Math.Round(bounds.Height / z));
            if (t >= 1 && pickKind == 0) hasAnchor = false;
        }

        // 打开时淡入
        void FadeTick()
        {
            double t = (motionClock.ElapsedMilliseconds - fadeStart) / (double)FadeMs;
            if (t >= 1) { t = 1; fade.Stop(); }
            Opacity = t;
        }

        // 给定高度下「贴回屏幕工作区」的目标位置（logicH 为逻辑高度）
        Point LocationFor(int logicH, Point reference)
        {
            int pw = (int)Math.Round(W * z), ph = (int)Math.Round(logicH * z);
            var wa = Screen.FromPoint(reference).WorkingArea;
            int x = reference.X, y = reference.Y;
            if (x + pw > wa.Right) x = wa.Right - pw;
            if (y + ph > wa.Bottom) y = wa.Bottom - ph;
            if (x < wa.Left) x = wa.Left;
            if (y < wa.Top) y = wa.Top;
            return new Point(x, y);
        }

        public void Collapse()
        {
            if (pickKind != 0)
            {
                pickKind = 0; pickPath = null;
                optRects.Clear(); optVals.Clear(); speedRects.Clear(); speedVals.Clear();
                ClearHover();
                Relayout();
                Invalidate();
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
            if (animationsEnabled) { fadeStart = motionClock.ElapsedMilliseconds; fade.Stop(); fade.Start(); }
            else Opacity = 1;
        }
        protected override void OnActivated(EventArgs e) { base.OnActivated(e); everActivated = true; }
        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (everActivated) Close(); }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                anim.Dispose(); fade.Dispose(); feedbackTimer.Dispose();
                hoverTip.Dispose();
                foreach (var entry in avatarRenderCache) entry.Bitmap.Dispose();
                avatarRenderCache.Clear();
            }
            base.Dispose(disposing);
        }
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            if (z != 1f) g.ScaleTransform(z, z);   // 逻辑坐标 → 物理像素（高 DPI 下按比例放大，避免位图拉伸发虚）
            PruneAvatarRenderCache(Math.Max(1, (int)Math.Round(CircleD * z)));

            using (var gp = Rounded(new Rectangle(1, 1, W - 3, logicalH - 3), 12))
                g.DrawPath(Gfx.Border, gp);

            if (Devices.Count == 0)
                g.DrawString("未检测到鼠标", Gfx.Empty, Gfx.EmptyFg, Pad + 4, Pad + 12);

            optRects.Clear(); optVals.Clear(); metaRects.Clear(); metaDevs.Clear(); metaKinds.Clear();
            circleRects.Clear(); circleDevs.Clear();

            int top = Devices.Count == 0 ? Pad + RowH : Pad;
            for (int i = 0; i < Devices.Count; i++)
            {
                var d = Devices[i];
                var circle = new Rectangle(16, top + (RowH - CircleD) / 2, CircleD, CircleD);
                circleRects.Add(circle); circleDevs.Add(d);   // 记录命中区：双击圆圈跳官网

                Color swatch = d.AvatarColor.IsEmpty ? d.Swatch : d.AvatarColor;
                using (var b = new SolidBrush(swatch))
                    g.FillEllipse(b, circle);

                if (d.Avatar != null)   // 自定义头像：圆形裁切、按比例填满
                {
                    var state = g.Save();
                    using (var gp = new GraphicsPath())
                    {
                        gp.AddEllipse(circle);
                        g.SetClip(gp, CombineMode.Replace);
                        g.DrawImage(AvatarForDisplay(d.Avatar), circle);
                    }
                    g.Restore(state);
                }

                bool light = d.Avatar != null || (swatch.R + swatch.G + swatch.B) > 690;   // 接近白色需描边
                bool chov = HasDriver(d) && (circle.Contains(hoverPt) || pressSig == (200 + circleRects.Count - 1));   // 圆圈可双击
                g.DrawEllipse(chov ? Gfx.RingHover : (light ? Gfx.RingLight : Gfx.RingDark), circle);

                int nameY = top + (RowH - 40) / 2;
                float detailsEnd;
                {
                    float nx = 16 + CircleD + 12;
                    var notice = feedback == null ? null : feedback.Get(d);
                    float noticeWidth = notice == null ? 0 : g.MeasureString(notice.Text, Gfx.Meta).Width + 10;
                    string rate = d.Rate > 0 ? d.Rate + " Hz" : "";
                    float rateWidth = rate.Length == 0 ? 0 : g.MeasureString(rate, Gfx.Name).Width + 10;
                    float nameWidth = Math.Max(1, Math.Min(g.MeasureString(d.Name, Gfx.Name).Width + 2,
                        W - Pad - 138 - nx - rateWidth - noticeWidth));
                    g.DrawString(d.Name, Gfx.Name, (d.Ok || d.Unknown) ? Gfx.NameFg : Gfx.NameDim,
                        new RectangleF(nx, nameY, nameWidth, Gfx.Name.Height), NameSf);
                    if (d.Rate > 0)
                    {
                        float rx = nx + nameWidth + 8;
                        bool clickable = d.Ok && Reader.CanWriteRate(d);
                        bool act = clickable && pickKind == 1 && pickPath == d.Path;
                        if (act) pickX = rx;
                        DrawMeta(g, Gfx.Name, rate, rx, nameY, clickable, act, d, 1, Gfx.RateFg, Gfx.MetaHi);
                    }
                    if (notice != null)
                    {
                        var ink = notice.Status == SettingFeedback.State.Pending ? Gfx.MetaHi :
                            notice.Status == SettingFeedback.State.Confirmed ? Gfx.SuccessFg : Gfx.WarningFg;
                        g.DrawString(notice.Text, Gfx.Meta, ink,
                            new RectangleF(W - Pad - 138 - noticeWidth + 6, nameY, noticeWidth, Gfx.Name.Height), MetaSf);
                    }

                    float mx = nx, my = nameY + 22;
                    {
                        Font f2 = Gfx.Meta;
                        SolidBrush dim = Gfx.Dim, hi = Gfx.MetaHi;
                        bool prev = false;

                        if (d.Unknown)
                        {
                            mx += DrawMeta(g, f2, d.HwId + " · 只读", mx, my, false, false, d, 0, dim, hi);
                            prev = true;
                        }

                        // 有线/无线已改为电量旁图标、回报率已移到名称后，信息行从 DPI 开始
                        if (d.Dpi > 0)   // 支持切换模式的 DPI 与可调的回报率使用相同亮度
                        {
                            bool splitNow = d.Slot >= 1 && DpiProfile.IsSplit(DpiProfile.Get(d.Name), d.Slot);
                            int ratio = DpiModes.RatioMode(d);
                            bool dual = d.DpiY > 0 && d.DpiY != d.Dpi;
                            bool canDpiMode = Reader.CanWriteDpiMode(d);
                            bool actDpiMode = canDpiMode && pickKind == 8 && pickPath == d.Path;
                            if (prev) mx += DrawMeta(g, f2, " · ", mx, my, false, false, d, 0, dim, hi);
                            if (actDpiMode) pickX = mx;
                            mx += DrawMeta(g, f2, d.Dpi + (dual ? "×" + d.DpiY : "") + " DPI", mx, my,
                                canDpiMode, actDpiMode, d, 8, canDpiMode ? Gfx.RateFg : dim, hi);
                            if (splitNow)
                            {
                                mx += 6;
                                mx += DrawStretchBadge(g, mx, my, "X/Y 独立", Color.FromArgb(170, 170, 170));
                            }
                            else if (ratio > 0)
                            {
                                mx += 6;
                                string label = DpiModes.Label(ratio);
                                if (ratio == DpiModes.SuperLowY)
                                    label += " +" + DpiGainProfile.Percent.ToString("0.00", CultureInfo.InvariantCulture) + "%";
                                mx += DrawStretchBadge(g, mx, my, label,
                                    ratio == DpiModes.Stretch1610 ? Color.FromArgb(112, 178, 240) : Color.FromArgb(246, 178, 64));
                            }
                            if (d.DpiOffset != 0 && d.DpiOffset >= -20 && d.DpiOffset <= 20)
                            {
                                string p = " (偏移 " + (d.DpiOffset >= 0 ? "+" + d.DpiOffset : d.DpiOffset.ToString()) + ")";
                                mx += DrawMeta(g, Gfx.MetaReg, p, mx, my, false, false, d, 0, dim, hi);
                            }
                            prev = true;
                        }
                        if (d.Kind == "Razer" && !string.IsNullOrEmpty(d.Firmware))
                        {
                            if (prev) mx += DrawMeta(g, f2, " · ", mx, my, false, false, d, 0, dim, hi);
                            mx += DrawMeta(g, f2, "固件 " + d.Firmware, mx, my, false, false, d, 0, Gfx.RateFg, hi);
                            prev = true;
                        }
                        if (d.Kind == "Scyrox" && d.SensorMode >= 0)
                        {
                            // 赛场与 20K 分开显示、分开切换（20K 依赖赛场，由写入逻辑保证）
                            // 文案固定；开启时用亮色、关闭时用暗色区分状态
                            bool can = Reader.CanWriteSensorMode(d);
                            bool actSensor = can && pickKind == 2 && pickPath == d.Path;
                            if (prev) mx += DrawMeta(g, f2, " · ", mx, my, false, false, d, 0, dim, hi);
                            if (actSensor) pickX = mx;
                            mx += DrawMeta(g, f2, "赛场", mx, my, can, actSensor, d, 2,
                                d.SensorMode == 1 ? Gfx.RateFg : dim, hi);
                            prev = true;
                            if (d.K20 >= 0)
                            {
                                bool actK20 = can && pickKind == 5 && pickPath == d.Path;
                                if (prev) mx += DrawMeta(g, f2, " · ", mx, my, false, false, d, 0, dim, hi);
                                if (actK20) pickX = mx;
                                mx += DrawMeta(g, f2, "20K+", mx, my, can, actK20, d, 5,
                                    d.K20 == 1 ? Gfx.RateFg : dim, hi);
                                prev = true;
                            }
                            if (d.MotionSync >= 0)
                            {
                                bool actMotion = can && pickKind == 7 && pickPath == d.Path;
                                if (prev) mx += DrawMeta(g, f2, " · ", mx, my, false, false, d, 0, dim, hi);
                                if (actMotion) pickX = mx;
                                mx += DrawMeta(g, f2, "运动同步", mx, my, can, actMotion, d, 7,
                                    d.MotionSync == 1 ? Gfx.RateFg : dim, hi);
                                prev = true;
                            }
                        }
                        if (d.Kind == "Darmo")
                        {
                            if (d.MotionSync >= 0)
                            {
                                bool can = Reader.CanWriteDarmoMotion(d);
                                bool act = can && pickKind == 7 && pickPath == d.Path;
                                if (prev) mx += DrawMeta(g, f2, " · ", mx, my, false, false, d, 0, dim, hi);
                                if (act) pickX = mx;
                                mx += DrawMeta(g, f2, "运动同步", mx, my, can, act, d, 7,
                                    d.MotionSync == 1 ? Gfx.RateFg : dim, hi);
                                prev = true;
                            }
                            int dm = Reader.DarmoMode(d);
                            if (dm >= 0)
                            {
                                bool can = Reader.CanWriteDarmoMode(d);
                                bool act = can && pickKind == 2 && pickPath == d.Path;
                                if (prev) mx += DrawMeta(g, f2, " · ", mx, my, false, false, d, 0, dim, hi);
                                if (act) pickX = mx;
                                // 超频电竞是电竞模式的一个挡位：当前挡位直接作为文字显示
                                mx += DrawMeta(g, f2, dm == 2 ? "超频电竞" : "电竞模式", mx, my, can, act, d, 2,
                                    dm > 0 ? Gfx.RateFg : dim, hi);
                                prev = true;
                            }
                        }
                        if (d.Kind == "ATK" && d.SensorMode >= 0)
                        {
                            string s = Reader.SensorLabel(d.SensorMode);
                            if (!string.IsNullOrEmpty(s))
                            {
                                if (prev) mx += DrawMeta(g, f2, " · ", mx, my, false, false, d, 0, dim, hi);
                                bool clickable = Reader.CanWriteSensorMode(d);
                                bool act = clickable && pickKind == 2 && pickPath == d.Path;
                                if (act) pickX = mx;
                                mx += DrawMeta(g, f2, s, mx, my, clickable, act, d, 2, dim, hi);
                                prev = true;
                            }
                        }
                        if (d.Kind == "ATK" && d.Ok && d.MotionSync >= 0)
                        {
                            bool can = Reader.CanWriteAtkMotion(d);
                            bool act = can && pickKind == 7 && pickPath == d.Path;
                            if (prev) mx += DrawMeta(g, f2, " · ", mx, my, false, false, d, 0, dim, hi);
                            if (act) pickX = mx;
                            mx += DrawMeta(g, f2, d.MotionSync == 1 ? "运动同步 开" : "运动同步 关",
                                mx, my, can, act, d, 7, d.MotionSync == 1 ? Gfx.RateFg : dim, hi);
                            prev = true;
                        }
                        if ((d.Kind == "ATK" || d.Kind == "Scyrox" || d.Kind == "Darmo") && d.SleepSec >= 0)
                        {
                            if (prev) mx += DrawMeta(g, f2, " · ", mx, my, false, false, d, 0, dim, hi);
                            bool clickable = Reader.CanWriteSleep(d);
                            bool act = clickable && pickKind == 3 && pickPath == d.Path;
                            if (act) pickX = mx;
                            string sl = d.Kind == "Darmo" ? Reader.DarmoSleepLabel(d.SleepSec) : Reader.SleepLabel(d.SleepSec);
                            mx += DrawMeta(g, f2, "休眠 " + sl, mx, my, clickable, act, d, 3, dim, hi);
                        }
                    }
                    detailsEnd = mx;
                }

                if (HasViperOpenConfig(d))
                    DrawMeta(g, Gfx.Meta, ViperOpenConfigName, 16 + CircleD + 12, nameY + 22 + Gfx.Meta.Height + 4,
                        true, false, d, MetaViperOpenConfig, Gfx.RateFg, Gfx.MetaHi);

                // 时间和续航靠右，空间不足时优先显示预计续航。
                if (!d.Unknown && d.ReadAtUtc != DateTime.MinValue && !Reader.IsNoBattery(d))
                {
                    var local = d.ReadAtUtc.ToLocalTime();
                    string stamp = local.ToString(local.Date == DateTime.Today ? "HH:mm" : "M/d HH:mm");
                    string label = d.Ok ? stamp + " 更新" : "上次 " + stamp;
                    if (d.Ok && d.Charge == 0)
                    {
                        var fc = BatteryTrend.Forecast(d);
                        if (fc.Has)
                        {
                            string life = "约 " + fc.Min.ToString("0.#") + " 小时";
                            string both = life + "  ·  " + label;
                            label = detailsEnd + 12 + g.MeasureString(both, Gfx.MetaReg).Width <= W - Pad ? both : life;
                        }
                    }
                    float sx = W - Pad - g.MeasureString(label, Gfx.MetaReg).Width;
                    if (sx >= detailsEnd + 8)
                        g.DrawString(label, Gfx.MetaReg, Gfx.TimeFg, sx, nameY + 22);
                }

                {
                    // 电量和图标与名称同行，给第二行的休眠、传感器等选项留足宽度。
                    int batteryY = nameY + 10;
                    bool noBat = Reader.IsNoBattery(d);
                    if (noBat)
                    {
                        var wired = g.MeasureString("有线", Gfx.Pct);
                        g.DrawString("有线", Gfx.Pct, Gfx.PctDim, W - Pad - wired.Width, batteryY - wired.Height / 2f);
                    }
                    else if (!d.Ok)
                    {
                        string state = d.OfflineLabel;
                        var size = g.MeasureString(state, Gfx.Name);
                        g.DrawString(state, Gfx.Name, Gfx.NameDim, W - Pad - size.Width, batteryY - size.Height / 2f);
                    }
                    else
                    {
                        string pt = d.Level + "%";
                        Color lc = Reader.LevelColor(d.Level);
                        var sz = g.MeasureString(pt, Gfx.Pct);

                        int ringD = 20, gap = 10;
                        bool wireless = d.Link == "无线";
                        int right = W - Pad;
                        int boltX = -1, wifiX = -1;
                        if (d.Charge != 0) { right -= 15; boltX = right; }
                        if (wireless) { right -= 20 + (boltX >= 0 ? 8 : 0); wifiX = right; }
                        // 圆环与连接标识之间留出间距，避免挤在一起
                        right -= gap;
                        var ring = new Rectangle(right - ringD, batteryY - ringD / 2, ringD, ringD);

                        // 数字在左，右对齐到圆环
                        float tx = ring.Left - 6 - sz.Width;
                        float ty = batteryY - sz.Height / 2f;
                        using (var b = new SolidBrush(lc))
                            g.DrawString(pt, Gfx.Pct, b, tx, ty);

                        // 小号电量圆环
                        var arc = new RectangleF(ring.X + 1.1f, ring.Y + 1.1f, ring.Width - 2.2f, ring.Height - 2.2f);
                        using (var bg = new Pen(Color.FromArgb(52, 255, 255, 255), 2.2f))
                            g.DrawEllipse(bg, arc);
                        using (var fg = new Pen(lc, 2.2f))
                        {
                            fg.StartCap = LineCap.Round;
                            fg.EndCap = LineCap.Round;
                            g.DrawArc(fg, arc, -90f, d.Level <= 0 ? 0.5f : 3.6f * d.Level);
                        }

                        if (wireless && wifiX >= 0) DrawLinkIcon(g, wifiX, batteryY - 10);
                        if (d.Charge != 0 && boltX >= 0) DrawBolt(g, boltX, batteryY - 7.5f);
                    }
                }

                top += RowHeight(d);

                if (Expanded(d))   // 展开的档位列表（对齐到对应参数所在位置）
                {
                    int ox = (int)pickX; if (ox < 58) ox = 58;
                    foreach (int v in OptionsFor(pickKind, d))
                    {
                        var rr = new Rectangle(ox, top, W - ox - Pad, OptH);
                        bool cur = OptionCurrent(pickKind, d, v);
                        bool pressed = pressSig == (300 + optRects.Count);
                        bool hover = pressed || rr.Contains(hoverPt);
                        if (hover)   // 档位项 hover / 按下高亮底色
                        {
                            using (var gp = Rounded(new Rectangle(rr.X - 2, rr.Y + 1, rr.Width + 4, rr.Height - 2), 6))
                                g.FillPath(pressed ? Gfx.OptPressBg : Gfx.OptHoverBg, gp);
                        }
                        Font f3 = cur ? Gfx.OptCur : Gfx.Opt;
                        SolidBrush b3 = cur ? Gfx.MetaHi : pressed ? Gfx.White : hover ? Gfx.OptHover : Gfx.OptFg;
                        g.DrawString(OptionLabel(pickKind, v, d), f3, b3, new RectangleF(ox + 4, rr.Y, rr.Width - 4, OptH), MetaSf);
                        optRects.Add(rr); optVals.Add(v);
                        top += OptH;
                    }
                }
            }

            int fy = top + 4;
            g.DrawLine(Gfx.SepLine, Pad, fy, W - Pad, fy);

            {
                Font f = Gfx.Footer;

                // 右键展开的指针速度选项：4-15，两行横排（在“指针速度”下方展开）
                speedRects.Clear(); speedVals.Clear();
                int speedY = fy + 7;
                if (pickKind == 6)
                {
                    int cols = 6, cellW = (W - Pad * 2 - (cols - 1) * 4) / cols, chipH = 22;
                    int cur = PointerSpeed.Get();
                    float cy = fy + 30;
                    for (int v = 4; v <= 15; v++)
                    {
                        int idx = v - 4, col = idx % cols, row = idx / cols;
                        var rr = new Rectangle(Pad + col * (cellW + 4), (int)cy + row * (chipH + 4), cellW, chipH);
                        bool pressed = pressSig == 400 + idx;
                        bool hover = pressed || rr.Contains(hoverPt);
                        if (hover)   // hover / 按下底色
                        {
                            using (var gp = Rounded(rr, 6))
                                g.FillPath(pressed ? Gfx.OptPressBg : Gfx.OptHoverBg, gp);
                        }
                        Font f4 = v == cur ? Gfx.OptCur : Gfx.Opt;
                        SolidBrush b4 = v == cur ? Gfx.MetaHi : pressed ? Gfx.White : hover ? Gfx.OptHover : Gfx.OptFg;
                        g.DrawString(v.ToString(), f4, b4, new RectangleF(rr.X, rr.Y, rr.Width, rr.Height), MetaSf);
                        speedRects.Add(rr); speedVals.Add(v);
                    }
                }

                // 指针速度（左键在 4/6 间切换；右键展开更多数值）
                string wt = "指针速度 " + PointerSpeed.Get();
                var szW = g.MeasureString(wt, f);
                float wy = speedY;
                speedRect = new Rectangle(Pad - 4, (int)wy - 4, (int)szW.Width + 8, 22);
                bool wpress = pressSig == 4, whover = wpress || speedRect.Contains(hoverPt);
                g.DrawString(wt, f, wpress ? Gfx.White : whover ? Gfx.FooterHover : Gfx.FooterFg, Pad, wy);

                var szQ = g.MeasureString("退出", f);
                float xQ = W - Pad - szQ.Width;
                exitRect = new Rectangle((int)xQ - 7, fy + 1, (int)szQ.Width + 14, BtnH);

                string refreshLabel = activity.Length == 0 ? "刷新" : activity;
                var szR = g.MeasureString("刷新中", f);
                float xR = xQ - 14 - szR.Width;
                refreshRect = new Rectangle((int)xR - 7, fy + 1, (int)szR.Width + 14, BtnH);

                var szP = g.MeasureString("设置", f);
                float xP = xR - 14 - szP.Width;
                settingsRect = new Rectangle((int)xP - 7, fy + 1, (int)szP.Width + 14, BtnH);
                var szS = g.MeasureString(AvatarLabel, f);
                float xS = xP - 14 - szS.Width;
                setupRect = new Rectangle((int)xS - 7, fy + 1, (int)szS.Width + 14, BtnH);

                var szA = g.MeasureString(TesterLabel, f);
                float xA = xS - 14 - szA.Width;
                advRect = new Rectangle((int)xA - 7, fy + 1, (int)szA.Width + 14, BtnH);

                var szY = g.MeasureString(ConvertLabel, f);
                float xY = xA - 14 - szY.Width;
                syncRect = new Rectangle((int)xY - 7, fy + 1, (int)szY.Width + 14, BtnH);

                DrawFooter(g, f, "退出", xQ, fy, exitRect, 3);
                DrawFooter(g, f, refreshLabel, xR + (szR.Width - g.MeasureString(refreshLabel, f).Width) / 2f, fy, refreshRect, 1);
                DrawFooter(g, f, "设置", xP, fy, settingsRect, 7);
                DrawFooter(g, f, AvatarLabel, xS, fy, setupRect, 2);
                DrawFooter(g, f, TesterLabel, xA, fy, advRect, 5);
                DrawFooter(g, f, ConvertLabel, xY, fy, syncRect, 6);
            }
        }

        // 页脚按钮：hover / 按下时提亮
        void DrawFooter(Graphics g, Font f, string s, float x, float fy, Rectangle rect, int sig)
        {
            bool pressed = pressSig == sig;
            bool hover = pressed || rect.Contains(hoverPt);
            g.DrawString(s, f, pressed ? Gfx.White : hover ? Gfx.FooterHover : Gfx.FooterFg, x, fy + 9);
        }

        // ===== 复用的 GDI 资源：动效/悬停会高频重绘，避免每次都新建 Font/Brush/Pen =====
        static class Gfx
        {
            const string Fam = "Microsoft YaHei UI";
            // 统一用像素单位：绘制时按 DPI 比例 ScaleTransform，若用磅值会再被 GDI+ 按 DPI 放大一次
            public static readonly Font Meta = new Font(Fam, 12f, FontStyle.Regular, GraphicsUnit.Pixel);
            public static readonly Font MetaReg = new Font(Fam, 12f, FontStyle.Regular, GraphicsUnit.Pixel);   // 括号内的说明用常规字重
            public static readonly Font Name = new Font(Fam, 13f, FontStyle.Bold, GraphicsUnit.Pixel);
            public static readonly Font Pct = new Font(Fam, 17f, FontStyle.Bold, GraphicsUnit.Pixel);
            public static readonly Font Opt = new Font(Fam, 13f, FontStyle.Regular, GraphicsUnit.Pixel);
            public static readonly Font OptCur = new Font(Fam, 13f, FontStyle.Bold, GraphicsUnit.Pixel);
            public static readonly Font Footer = new Font(Fam, 12f, FontStyle.Bold, GraphicsUnit.Pixel);
            public static readonly Font Empty = new Font(Fam, 13f, FontStyle.Regular, GraphicsUnit.Pixel);

            public static readonly SolidBrush Dim = new SolidBrush(Color.FromArgb(158, 158, 158));
            public static readonly SolidBrush TimeFg = new SolidBrush(Color.FromArgb(148, 148, 148));
            public static readonly SolidBrush RateFg = new SolidBrush(Color.FromArgb(205, 205, 205));   // 回报率：比名称略暗
            public static readonly SolidBrush MetaHi = new SolidBrush(Color.FromArgb(122, 196, 255));
            public static readonly SolidBrush MetaHover = new SolidBrush(Color.FromArgb(212, 212, 212));
            public static readonly SolidBrush White = new SolidBrush(Color.White);
            public static readonly SolidBrush NameFg = new SolidBrush(Color.FromArgb(232, 232, 232));
            public static readonly SolidBrush NameDim = new SolidBrush(Color.FromArgb(150, 150, 150));
            public static readonly SolidBrush PctDim = new SolidBrush(Color.FromArgb(132, 132, 132));
            public static readonly SolidBrush OptFg = new SolidBrush(Color.FromArgb(200, 200, 200));
            public static readonly SolidBrush OptHover = new SolidBrush(Color.FromArgb(238, 238, 238));
            public static readonly SolidBrush OptHoverBg = new SolidBrush(Color.FromArgb(34, 255, 255, 255));
            public static readonly SolidBrush OptPressBg = new SolidBrush(Color.FromArgb(66, 255, 255, 255));
            public static readonly SolidBrush MetaActiveBg = new SolidBrush(Color.FromArgb(28, 122, 196, 255));
            public static readonly SolidBrush SuccessFg = new SolidBrush(Color.FromArgb(112, 214, 149));
            public static readonly SolidBrush WarningFg = new SolidBrush(Color.FromArgb(246, 178, 96));
            public static readonly SolidBrush FooterFg = new SolidBrush(Color.FromArgb(160, 160, 160));
            public static readonly SolidBrush FooterHover = new SolidBrush(Color.FromArgb(228, 228, 228));
            public static readonly SolidBrush EmptyFg = new SolidBrush(Color.FromArgb(150, 150, 150));
            public static readonly SolidBrush Bolt = new SolidBrush(Color.FromArgb(80, 205, 125));

            public static readonly Pen Border = new Pen(Color.FromArgb(93, 93, 93), 1f);
            public static readonly Pen SepLine = new Pen(Color.FromArgb(62, 62, 62));
            public static readonly Pen RingLight = new Pen(Color.FromArgb(200, 200, 200));
            public static readonly Pen RingDark = new Pen(Color.FromArgb(30, 0, 0, 0));
            public static readonly Pen RingHover = new Pen(Color.FromArgb(236, 236, 236), 2.4f);
            public static readonly Pen LinkPen = new Pen(Color.FromArgb(88, 214, 132), 1.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            public static readonly SolidBrush LinkFg = new SolidBrush(Color.FromArgb(88, 214, 132));
        }

        // 无线图标（20×20，绿色，画在电量左侧；有线不画图标，由充电闪电提示）
        static void DrawLinkIcon(Graphics g, float x, float y)
        {
            // Wi-Fi：三段等距弧 + 实心圆点
            float cx = x + 10, cy = y + 16.5f;
            float[] rs = { 10f, 6.6f, 3.2f };
            foreach (float r in rs)
                g.DrawArc(Gfx.LinkPen, cx - r, cy - r, r * 2, r * 2, 225, 90);
            g.FillEllipse(Gfx.LinkFg, cx - 1.5f, cy - 1.5f, 3f, 3f);
        }



        static void DrawBolt(Graphics g, float x, float y)
        {
            var pts = new[]
            {
                new PointF(x + 7, y), new PointF(x + 1, y + 8.5f), new PointF(x + 5, y + 8.5f),
                new PointF(x + 3, y + 15), new PointF(x + 10, y + 6f), new PointF(x + 6, y + 6f)
            };
            g.FillPolygon(Gfx.Bolt, pts);
        }

        // 把图片按等比铺满目标矩形（多余部分裁掉），居中
        static void DrawCover(Graphics g, Image img, Rectangle r)
        {
            float ir = (float)img.Width / img.Height;
            float rr = (float)r.Width / r.Height;
            float w, h;
            if (ir > rr) { h = r.Height; w = h * ir; }
            else { w = r.Width; h = w / ir; }
            g.DrawImage(img, r.X + (r.Width - w) / 2f, r.Y + (r.Height - h) / 2f, w, h);
        }

        // 拉伸匹配 / X/Y 独立标识（4:3 橙、16:10 蓝、独立灰）
        float DrawStretchBadge(Graphics g, float x, float y, string text, Color fg)
        {
            var sz = g.MeasureString(text, Gfx.Meta);
            int w = (int)Math.Ceiling(sz.Width) + 10;
            var rc = new Rectangle((int)x, (int)y + 1, w, 17);
            using (var p = Rounded(rc, 4))
            using (var b = new SolidBrush(Color.FromArgb(40, fg)))
            using (var pen = new Pen(Color.FromArgb(125, fg)))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
            using (var b = new SolidBrush(fg))
                g.DrawString(text, Gfx.Meta, b, new RectangleF(rc.X + 5, rc.Y, rc.Width - 5, rc.Height), MetaSf);
            return w;
        }

        // 画信息行的一段，返回该段宽度；clickable=true 时记录命中区
        // 统一按"整行字高垂直居中"绘制，避免中/英各段基线不一致导致高低不齐
        float DrawMeta(Graphics g, Font f, string s, float mx, float my, bool clickable, bool active, DeviceInfo d, int kind, SolidBrush dim, SolidBrush hi)
        {
            clickable = clickable && (d.Ok || kind == MetaViperOpenConfig);
            float w = g.MeasureString(s, f).Width;
            var hit = new Rectangle((int)mx - 3, (int)my - 2, (int)w + 6, f.Height + 4);
            int sig = 100 + metaRects.Count;
            bool enabled = clickable && !IoBusy;
            bool pressed = enabled && pressSig == sig;
            bool hover = enabled && (pressed || hit.Contains(hoverPt));
            if (enabled && (active || hover))
                using (var gp = Rounded(hit, 4))
                    g.FillPath(pressed ? Gfx.OptPressBg : active ? Gfx.MetaActiveBg : Gfx.OptHoverBg, gp);
            SolidBrush b = clickable && IoBusy ? Gfx.Dim : active ? hi : pressed ? Gfx.White : hover ? Gfx.White : dim;
            g.DrawString(s, f, b, new RectangleF(mx, my, w + 2f, f.Height), MetaSf);
            if (clickable)
            {
                metaRects.Add(hit);
                metaDevs.Add(d); metaKinds.Add(kind);
            }
            return w;
        }

        // 计算鼠标所在元素的签名（0=无）
        int SigAt(Point p)
        {
            if (!IoBusy)
                for (int i = 0; i < metaRects.Count; i++) if (metaRects[i].Contains(p)) return 100 + i;
            for (int i = 0; i < circleRects.Count; i++) if (circleRects[i].Contains(p) && HasDriver(circleDevs[i])) return 200 + i;
            if (!IoBusy)
                for (int i = 0; i < optRects.Count; i++) if (optRects[i].Contains(p)) return 300 + i;
            for (int i = 0; i < speedRects.Count; i++) if (speedRects[i].Contains(p)) return 400 + i;
            if (refreshRect.Contains(p)) return 1;
            if (settingsRect.Contains(p)) return 7;
            if (setupRect.Contains(p)) return 2;
            if (exitRect.Contains(p)) return 3;
            if (speedRect.Contains(p)) return 4;
            if (advRect.Contains(p)) return 5;
            if (syncRect.Contains(p)) return 6;
            return 0;
        }

        // 鼠标坐标（物理像素）→ 逻辑坐标
        Point ToLogical(Point p) { return z == 1f ? p : new Point((int)(p.X / z), (int)(p.Y / z)); }

        // 与 SigAt 共用命中区。仅底部操作和支持网驱的头像需要提示。
        static string HoverHint(int sig)
        {
            switch (sig)
            {
                case 1: return "立即读取所有鼠标";
                case 2: return "更换鼠标头像";
                case 3: return "退出并停止监测";
                case 4: return "左键切换，右键选档";
                case 5: return "测试回报率和延迟";
                case 6: return "对比两只鼠标的灵敏度";
                case 7: return "刷新频率、续航和迁移";
                default: return sig >= 200 && sig < 300 ? "双击打开网驱" : "";
            }
        }

        string HintForSig(int sig)
        {
            if (sig >= 100 && sig < 200)
            {
                int index = sig - 100;
                if (index >= 0 && index < metaKinds.Count && metaKinds[index] == MetaViperOpenConfig)
                    return "双击打开 ViperConfig 4（第三方配置工具）";
            }
            return HoverHint(sig);
        }

        void UpdateHoverTip(int sig)
        {
            string next = HintForSig(sig);
            if (next == HintForSig(hovSig) || IsDisposed || Disposing) return;
            if (IsHandleCreated) hoverTip.Hide(this);
            hoverTip.SetToolTip(this, next);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var lp = ToLogical(e.Location);
            hoverPt = lp;
            int sig = SigAt(lp);
            if (sig != hovSig)   // 仅当所指元素变化时才重绘
            {
                UpdateHoverTip(sig);
                hovSig = sig;
                Cursor = sig != 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            ClearHover();
            base.OnMouseLeave(e);
        }

        void ClearHover()
        {
            hoverPt = new Point(-9999, -9999);
            UpdateHoverTip(0);
            hovSig = 0; pressSig = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            pressSig = SigAt(ToLogical(e.Location));   // 按下反馈
            if (pressSig != 0) Invalidate();
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (pressSig != -1) { pressSig = -1; Invalidate(); }
            base.OnMouseUp(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            Point p = ToLogical(e.Location);
            // 右键只负责速度菜单或关闭面板，不提交任何鼠标设置。
            if (e.Button == MouseButtons.Right)
            {
                if (speedRect.Contains(p)) Toggle(6, "");
                else Close();
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            for (int i = 0; i < speedRects.Count; i++)        // 选中某个指针速度
                if (speedRects[i].Contains(p))
                {
                    if (PointerSpeed.Get() != speedVals[i]) PointerSpeed.Set(speedVals[i]);
                    Collapse();
                    return;
                }

            for (int i = 0; i < optRects.Count; i++)          // 选中某档位
                if (optRects[i].Contains(p))
                {
                    if (IoBusy) return;
                    if (pickKind == 8 && optVals[i] == DpiModes.ConfigureGain)
                    {
                        Action adjust = DpiGainAction;
                        Close();
                        if (adjust != null) adjust();
                        return;
                    }
                    DeviceInfo dev = null;
                    foreach (var d in Devices) if (d.Path == pickPath) { dev = d; break; }
                    if (dev != null)
                    {
                        if (!dev.Ok || (pickKind == 8 && !Reader.CanWriteDpiMode(dev)) ||
                            OptionCurrent(pickKind, dev, optVals[i])) { Collapse(); return; }
                        Action<DeviceInfo, int> a;
                        if (pickKind == 1) a = RatePickAction;
                        else if (pickKind == 8) a = DpiModePickAction;
                        else if (pickKind == 2) a = dev.Kind == "Darmo" ? DarmoModePickAction : SensorPickAction;
                        else if (pickKind == 3) a = SleepPickAction;
                        else if (pickKind == 5) a = K20PickAction;
                        else a = MotionPickAction;
                        if (a != null) a(dev, optVals[i]);
                    }
                    return;
                }

            for (int i = 0; i < metaRects.Count; i++)         // 点信息段展开/收起
                if (metaRects[i].Contains(p))
                {
                    if (metaKinds[i] == MetaViperOpenConfig) return;
                    if (!IoBusy) Toggle(metaKinds[i], metaDevs[i].Path);
                    return;
                }

            if (speedRect.Contains(p))   // 指针速度：左键在 8/6/4 间循环，右键展开 4-15
            {
                int now = PointerSpeed.Get();
                PointerSpeed.Set(now == 8 ? 6 : now == 6 ? 4 : 8);
                Invalidate();
                return;
            }
            if (refreshRect.Contains(p)) { var r = RefreshAction; if (r != null) r(); return; }
            if (settingsRect.Contains(p)) { var open = SettingsAction; Close(); if (open != null) open(); return; }
            if (setupRect.Contains(p)) { var s = SetupAction; if (s != null) s(); return; }
            if (advRect.Contains(p))
            {
                OpenTool("ClickSyncMouseTester.exe");
                return;
            }
            if (syncRect.Contains(p)) { var s = SyncAction; Close(); if (s != null) s(); return; }
            if (exitRect.Contains(p)) { var x = ExitAction; if (x != null) x(); return; }
            base.OnMouseClick(e);
        }

        // 双击头像圆圈：打开该鼠标的官方驱动页（雷云 / ATK Hub）
        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            Point p = ToLogical(e.Location);
            for (int i = 0; i < metaRects.Count; i++)
                if (metaRects[i].Contains(p) && metaKinds[i] == MetaViperOpenConfig)
                {
                    if (!IoBusy && HasViperOpenConfig(metaDevs[i])) OpenTool(ViperOpenConfigExe);
                    return;
                }
            for (int i = 0; i < circleRects.Count; i++)
                if (circleRects[i].Contains(p)) { OpenDriver(circleDevs[i]); return; }
            base.OnMouseDoubleClick(e);
        }

        void OpenTool(string relativePath)
        {
            string exe = Path.Combine(Application.StartupPath, relativePath);
            ToolAction(new System.Diagnostics.ProcessStartInfo(exe)
                { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
        }

        void LaunchTool(System.Diagnostics.ProcessStartInfo psi)
        {
            if (!File.Exists(psi.FileName))
            {
                string missing = "未找到本地程序\n" + psi.FileName;
                if (Path.GetFileName(psi.FileName) != "ViperConfig4.exe")
                    MessageBox.Show(missing, "鼠标电量", MessageBoxButtons.OK, MessageBoxIcon.Information);
                else if (MessageBox.Show(missing + "\n\n要打开原作者的 GitHub 项目页吗？",
                    ViperOpenConfigName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    try { System.Diagnostics.Process.Start(ViperOpenConfigUrl); }
                    catch (System.ComponentModel.Win32Exception) { MessageBox.Show(ViperOpenConfigUrl, ViperOpenConfigName); }
                }
                return;
            }
            Close();   // 先收起置顶面板，后台唤起工具。
            ThreadPool.QueueUserWorkItem(_ => OpenAdvanced(psi));
        }

        static bool HasDriver(DeviceInfo d)
        {
            return d != null && !d.Unknown && (d.Kind == "ATK" || d.Kind == "Scyrox" || d.Kind == "Razer");
        }

        static void OpenDriver(DeviceInfo d)
        {
            if (!HasDriver(d)) return;
            string url = d.Kind == "ATK" ? "https://hub.atk.pro/"
                : d.Kind == "Scyrox" ? "https://gaming.scyrox.net/"
                : "https://synapse.razer.com/dashboard/";
            try { System.Diagnostics.Process.Start(url); } catch { }
        }

        // 仅在用户操作时查找相同完整路径的窗口，避免重复启动设备工具。
        static readonly object toolLaunchLock = new object();
        static void OpenAdvanced(System.Diagnostics.ProcessStartInfo psi)
        {
            string name = Path.GetFileNameWithoutExtension(psi.FileName);
            try
            {
                lock (toolLaunchLock)
                {
                    foreach (var proc in System.Diagnostics.Process.GetProcessesByName(name))
                    {
                        using (proc)
                        {
                            try
                            {
                                if (!string.Equals(proc.MainModule.FileName, psi.FileName, StringComparison.OrdinalIgnoreCase)) continue;
                                for (int i = 0; i < 10 && proc.MainWindowHandle == IntPtr.Zero && !proc.HasExited; i++)
                                { Thread.Sleep(150); proc.Refresh(); }
                                if (proc.HasExited) continue;
                                if (proc.MainWindowHandle == IntPtr.Zero || !proc.Responding)
                                    throw new IOException("程序已运行，请检查系统托盘或稍后重试。");
                                ShowWindow(proc.MainWindowHandle, 9);
                                SetForegroundWindow(proc.MainWindowHandle);
                                return;
                            }
                            catch (System.ComponentModel.Win32Exception) { }
                            catch (InvalidOperationException) { }
                        }
                    }
                    using (System.Diagnostics.Process.Start(psi)) { }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法打开 " + name + "。\n" + ex.Message, "鼠标电量",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);

        // 展开/收起/切换档位列表（1=回报率，2=竞技固件）
        void Toggle(int kind, string path)
        {
            if (pickKind == kind && pickPath == path)   // 点同一项 -> 收起并还原位置
            {
                Collapse();
                return;
            }
            else                                        // 新展开或切换到另一项
            {
                if (!hasAnchor) { anchor = Location; hasAnchor = true; }
                pickKind = kind; pickPath = path;
                optRects.Clear(); optVals.Clear(); speedRects.Clear(); speedVals.Clear();
                ClearHover();
                Relayout();
            }
            Invalidate();
        }

        static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int dd = radius * 2;
            p.AddArc(r.X, r.Y, dd, dd, 180, 90);
            p.AddArc(r.Right - dd, r.Y, dd, dd, 270, 90);
            p.AddArc(r.Right - dd, r.Bottom - dd, dd, dd, 0, 90);
            p.AddArc(r.X, r.Bottom - dd, dd, dd, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // 开始菜单请求显示面板。复用托盘的隐藏窗口，不需要常驻轮询。
    static class PanelLaunch
    {
        internal const int ShowMessage = 0x8000 + 73; // WM_APP
        internal static readonly string HostTitle = "mouseTOOLmrpt.TrayHost|" + Application.ExecutablePath;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string className, string title);
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
        [DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(int processId);
        [DllImport("user32.dll")]
        static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        internal static bool TryShowExisting()
        {
            // 登录自启动可能刚拿到互斥锁，还没创建窗口。只让第二个进程短暂等待。
            IntPtr window = FindWindow(null, HostTitle);
            for (int i = 0; window == IntPtr.Zero && i < 20; i++)
            {
                Thread.Sleep(50);
                window = FindWindow(null, HostTitle);
            }
            int pid;
            if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out pid) == 0) return false;
            try
            {
                using (var process = System.Diagnostics.Process.GetProcessById(pid))
                {
                    // 不将另一个目录的便携版或旧版当作当前安装版。
                    if (!string.Equals(process.MainModule.FileName, Application.ExecutablePath,
                        StringComparison.OrdinalIgnoreCase)) return false;
                    AllowSetForegroundWindow(pid);
                    return PostMessage(window, ShowMessage, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }
    }

    // ===== 托盘应用 =====
    // 跨线程回调、系统消息和面板唤起请求
    class MessageForm : Form
    {
        public MessageForm() { Text = PanelLaunch.HostTitle; }
        public Action<int, int> MessageHook;
        public Action<IntPtr> MouseInput;
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x00FF)
            {
                try
                {
                    if (RawMice.Measuring) RawMice.OnInput(m.LParam);
                    else if (MouseInput != null) MouseInput(m.LParam);
                }
                catch { }
                base.WndProc(ref m);
                return;
            }
            var h = MessageHook;
            if (h != null) { try { h(m.Msg, m.WParam.ToInt32()); } catch { } }
            base.WndProc(ref m);
        }
    }

    // 灵敏度换算：支持两只鼠标同步滑动与单手先后测量，只给出建议 DPI，不写入设备。
    // 算法移植自 ClickSyncMouseTester（MIT）：等时间分箱 + 时滞搜索 + 稳健最小二乘拟合
    class SyncForm : Form
    {
        readonly List<DeviceInfo> devs;
        readonly List<DeviceInfo> refs = new List<DeviceInfo>();
        readonly List<DeviceInfo> tgts = new List<DeviceInfo>();
        readonly ComboBox cmbRef = new ComboBox();
        readonly ComboBox cmbTgt = new ComboBox();
        readonly Label lblRefDpi = new Label();
        readonly Label lblTgtDpi = new Label();
        readonly Label lblStatus = new Label();
        readonly ToolTip measurements = new ToolTip { InitialDelay = 400, AutoPopDelay = 12000 };
        readonly Label lblResult = new Label();
        readonly Label lblRuns = new Label();
        readonly Button btnStart = new Button();
        readonly Button btnReset = new Button();
        readonly Button btnModeBoth = new Button();
        readonly Button btnModeOne = new Button();
        readonly Button btnAxisXY = new Button();
        readonly Button btnAxisX = new Button();
        readonly Button btnAxisY = new Button();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();

        bool measuring;
        bool singleHand;
        int singlePhase;                       // 0=参考鼠标，1=目标鼠标
        DeviceInfo refDev, tgtDev;
        List<string> refSources, tgtSources;
        double singleRefPath;
        int singleRefPackets;
        List<RawMice.Point> singleRefPoints;
        int startDpi;
        int axis;                                  // 0=双轴综合 1=水平 X 2=垂直 Y
        double readyAt, finishAt = -1, goal, progress;
        readonly List<int> runs = new List<int>();  // 已完成的推荐 DPI
        // 轨迹图：参考轨迹按比例缩放后应与目标轨迹重合，用来直观判断比例是否可信
        readonly Rectangle plotRect = new Rectangle(16, 206, 528, 178);
        List<RawMice.Point> plotRef, plotTgt;
        double plotScale = 1, plotT0;
        bool plotHasData;
        string plotNote = "";

        public SyncForm(List<DeviceInfo> list)
        {
            devs = list ?? new List<DeviceInfo>();

            Text = "DPI 换算";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = false;
            ClientSize = new Size(560, 470);
            BackColor = C(36, 36, 36);
            ForeColor = C(232, 232, 232);
            Font = new Font("Microsoft YaHei UI", 9f);
            DoubleBuffered = true;
            KeyPreview = true;
            using (var gp = Rounded(new Rectangle(0, 0, Width, Height), 12)) Region = new Region(gp);

            var title = new Label();
            title.Text = Text;
            title.SetBounds(16, 12, 116, 22);
            title.Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
            title.ForeColor = C(232, 232, 232);
            title.BackColor = Color.Transparent;
            title.MouseDown += DragStart; title.MouseMove += DragMove; title.MouseUp += DragEnd;
            Controls.Add(title);

            InitModeBtn(btnModeBoth, "两只鼠标同步", 136, 8, 112);
            InitModeBtn(btnModeOne, "单手先后测量", 256, 8, 112);
            btnModeBoth.Click += (s, e) => SetMode(false);
            btnModeOne.Click += (s, e) => SetMode(true);
            Controls.AddRange(new Control[] { btnModeBoth, btnModeOne });

            var close = new Label { Text = "×", Left = 520, Top = 8, Width = 24, Height = 24, TextAlign = ContentAlignment.MiddleCenter, ForeColor = C(160, 160, 160), BackColor = Color.Transparent };
            close.MouseEnter += (s, e) => close.ForeColor = C(246, 178, 64);
            close.MouseLeave += (s, e) => close.ForeColor = C(160, 160, 160);
            close.Click += (s, e) => Close();
            Controls.Add(close);
            MouseDown += DragStart; MouseMove += DragMove; MouseUp += DragEnd;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };

            Controls.Add(Txt("参考鼠标", 16, 62, 70));
            Controls.Add(Txt("目标鼠标", 16, 100, 70));
            InitCombo(cmbRef, 92, 58);
            InitCombo(cmbTgt, 92, 96);
            lblRefDpi.SetBounds(366, 62, 178, 20);
            lblTgtDpi.SetBounds(366, 100, 178, 20);
            lblRefDpi.TextAlign = lblTgtDpi.TextAlign = ContentAlignment.TopRight;
            lblRefDpi.ForeColor = lblTgtDpi.ForeColor = C(150, 150, 150);
            lblRefDpi.BackColor = lblTgtDpi.BackColor = Color.Transparent;
            Controls.Add(lblRefDpi); Controls.Add(lblTgtDpi);

            Controls.Add(Txt("测量方向", 16, 138, 70));
            InitAxisBtn(btnAxisXY, "双轴", 92, 88);
            InitAxisBtn(btnAxisX, "水平 X", 184, 84);
            InitAxisBtn(btnAxisY, "垂直 Y", 272, 84);
            btnAxisXY.Click += (s, e) => SetAxis(0);
            btnAxisX.Click += (s, e) => SetAxis(1);
            btnAxisY.Click += (s, e) => SetAxis(2);
            StyleAxis(btnAxisXY, true);
            StyleAxis(btnAxisX, false);
            StyleAxis(btnAxisY, false);

            lblStatus.SetBounds(16, 170, 528, 21);
            lblStatus.ForeColor = C(204, 204, 204);
            lblStatus.BackColor = Color.Transparent;
            Controls.Add(lblStatus);

            lblResult.SetBounds(16, 402, 298, 30);
            lblResult.ForeColor = C(246, 178, 64);
            lblResult.BackColor = Color.Transparent;
            lblResult.Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold);
            Controls.Add(lblResult);

            lblRuns.SetBounds(16, 437, 528, 20);
            lblRuns.ForeColor = C(168, 168, 168);
            lblRuns.BackColor = Color.Transparent;
            Controls.Add(lblRuns);

            InitBtn(btnStart, "开始测量", 426, 400, 118);
            btnStart.Click += (s, e) => { if (measuring) StopMeasure(); else StartMeasure(); };
            btnStart.BackColor = C(246, 178, 64);
            btnStart.ForeColor = C(32, 32, 32);
            btnStart.FlatAppearance.BorderSize = 0;
            btnStart.FlatAppearance.MouseOverBackColor = C(255, 194, 88);
            btnStart.FlatAppearance.MouseDownBackColor = C(218, 150, 50);
            Controls.Add(btnStart);

            InitBtn(btnReset, "清空结果", 322, 400, 94);
            btnReset.Click += (s, e) => { if (!measuring) ClearRuns(); };
            Controls.Add(btnReset);

            timer.Interval = 33;
            timer.Tick += (s, e) => Tick();

            FillCombos();
            SetModeStyle();
            ClearRuns();
        }

        static Color C(int r, int g, int b) { return Color.FromArgb(r, g, b); }

        static Label Txt(string t, int x, int y, int w)
        {
            return new Label { Text = t, Left = x, Top = y, Width = w, ForeColor = Color.FromArgb(160, 160, 160), BackColor = Color.Transparent };
        }

        void InitCombo(ComboBox c, int x, int y)
        {
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.SetBounds(x, y, 268, 24);
            c.BackColor = C(46, 46, 46);
            c.ForeColor = C(232, 232, 232);
            c.FlatStyle = FlatStyle.Flat;
            c.DropDownWidth = 300;
            c.DrawMode = DrawMode.OwnerDrawFixed;
            c.ItemHeight = 19;
            c.DrawItem += (s, e) =>
            {
                int index = e.Index >= 0 ? e.Index : c.SelectedIndex;
                bool selected = (e.State & DrawItemState.Selected) != 0;
                using (var b = new SolidBrush(selected ? C(68, 62, 52) : c.BackColor))
                    e.Graphics.FillRectangle(b, e.Bounds);
                if (index < 0 || index >= c.Items.Count) return;
                TextRenderer.DrawText(e.Graphics, c.Items[index].ToString(), c.Font, e.Bounds, c.ForeColor,
                    TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            };
            c.SelectedIndexChanged += (s, e) => { if (!measuring) { UpdateDpiLabels(); ClearRuns(); } };
            Controls.Add(c);
        }

        static void InitBtn(Button b, string t, int x, int y, int w)
        {
            b.Text = t;
            b.SetBounds(x, y, w, 34);
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = Color.FromArgb(46, 46, 46);
            b.ForeColor = Color.FromArgb(232, 232, 232);
            b.UseVisualStyleBackColor = false;
            b.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 70);
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(58, 58, 58);
        }

        static void InitModeBtn(Button b, string t, int x, int y, int w)
        {
            b.Text = t;
            b.SetBounds(x, y, w, 30);
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = Color.FromArgb(46, 46, 46);
            b.ForeColor = Color.FromArgb(200, 200, 200);
            b.UseVisualStyleBackColor = false;
            b.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 70);
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(58, 58, 58);
            b.Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
        }

        void SetModeStyle()
        {
            btnModeBoth.BackColor = singleHand ? C(46, 46, 46) : C(70, 56, 34);
            btnModeBoth.ForeColor = singleHand ? C(200, 200, 200) : C(246, 178, 64);
            btnModeBoth.FlatAppearance.BorderColor = singleHand ? C(70, 70, 70) : C(120, 90, 40);
            btnModeOne.BackColor = singleHand ? C(70, 56, 34) : C(46, 46, 46);
            btnModeOne.ForeColor = singleHand ? C(246, 178, 64) : C(200, 200, 200);
            btnModeOne.FlatAppearance.BorderColor = singleHand ? C(120, 90, 40) : C(70, 70, 70);
        }

        void SetMode(bool sequential)
        {
            if (measuring || singleHand == sequential) return;
            singleHand = sequential;
            SetModeStyle();
            ClearRuns();
        }

        void InitAxisBtn(Button b, string t, int x, int w)
        {
            b.Text = t;
            b.SetBounds(x, 134, w, 26);
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = C(46, 46, 46);
            b.ForeColor = C(200, 200, 200);
            b.UseVisualStyleBackColor = false;
            b.FlatAppearance.BorderSize = 1;
            b.Font = new Font("Microsoft YaHei UI", 8.5f);
            Controls.Add(b);
        }

        static void StyleAxis(Button b, bool on)
        {
            b.BackColor = on ? Color.FromArgb(70, 56, 34) : Color.FromArgb(46, 46, 46);
            b.ForeColor = on ? Color.FromArgb(246, 178, 64) : Color.FromArgb(200, 200, 200);
            b.FlatAppearance.BorderColor = on ? Color.FromArgb(120, 90, 40) : Color.FromArgb(70, 70, 70);
        }

        Point dragPt, dragOrigin; bool dragging;
        void DragStart(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            dragging = true; dragPt = Cursor.Position; dragOrigin = Location;
        }
        void DragMove(object s, MouseEventArgs e)
        {
            if (!dragging) return;
            var p = Cursor.Position;
            Location = new Point(dragOrigin.X + p.X - dragPt.X, dragOrigin.Y + p.Y - dragPt.Y);
        }
        void DragEnd(object s, MouseEventArgs e) { dragging = false; }

        static GraphicsPath Rounded(Rectangle r, int rad)
        {
            var p = new GraphicsPath();
            int d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(C(116, 116, 116), 2f))
            using (var gp = Rounded(new Rectangle(1, 1, Width - 3, Height - 3), 12))
                e.Graphics.DrawPath(pen, gp);
            using (var pen = new Pen(C(58, 58, 58)))
            {
                e.Graphics.DrawLine(pen, 16, 48, Width - 16, 48);
            }

            var track = new Rectangle(16, 193, Width - 32, 6);
            using (var gp = Rounded(track, 3))
            using (var b = new SolidBrush(C(52, 52, 52)))
                e.Graphics.FillPath(b, gp);
            int w = (int)Math.Round(track.Width * Math.Max(0, Math.Min(1, progress)));
            if (w > 0)
            {
                var fill = new Rectangle(track.X, track.Y, Math.Max(8, w), track.Height);
                using (var gp = Rounded(fill, 3))
                using (var b = new SolidBrush(C(246, 178, 64)))
                    e.Graphics.FillPath(b, gp);
            }

            DrawTrajectory(e.Graphics);
        }

        // 轨迹图：目标轨迹（橙）与「参考 ÷ 比例」轨迹（蓝）应基本重合；
        // 重合得好说明两只同时同向移动、比例可信；分叉/打滑会直接看出来。
        void DrawTrajectory(Graphics g)
        {
            var r = plotRect;
            using (var bg = new SolidBrush(C(30, 30, 30)))
                g.FillRectangle(bg, r);
            using (var pen = new Pen(C(60, 60, 60)))
                g.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);

            using (var grid = new Pen(C(46, 46, 46)))
            {
                for (int i = 1; i < 6; i++)
                {
                    int x = r.X + r.Width * i / 6;
                    int y = r.Y + r.Height * i / 6;
                    g.DrawLine(grid, x, r.Y + 2, x, r.Bottom - 2);
                    g.DrawLine(grid, r.X + 2, y, r.Right - 2, y);
                }
            }
            if (axis == 1 || axis == 2)
            {
                using (var ap = new Pen(C(74, 74, 74)))
                {
                    if (axis == 1) g.DrawLine(ap, r.X + 4, r.Y + r.Height / 2, r.Right - 4, r.Y + r.Height / 2);
                    else g.DrawLine(ap, r.X + r.Width / 2, r.Y + 4, r.X + r.Width / 2, r.Bottom - 4);
                }
            }

            if (!plotHasData)
            {
                using (var f = new Font("Microsoft YaHei UI", 9f))
                using (var b = new SolidBrush(C(120, 120, 120)))
                {
                    string s = measuring ? "等待移动" : "移动轨迹";
                    var sz = g.MeasureString(s, f);
                    g.DrawString(s, f, b, r.X + (r.Width - sz.Width) / 2, r.Y + (r.Height - sz.Height) / 2);
                }
                return;
            }

            double sc = plotScale > 0.001 ? plotScale : 1;
            double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
            bool any = false;
            CollectBounds(plotTgt, plotT0, 1, ref minX, ref maxX, ref minY, ref maxY, ref any);
            CollectBounds(plotRef, plotT0, 1.0 / sc, ref minX, ref maxX, ref minY, ref maxY, ref any);
            if (!any) return;

            double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
            double spanX = Math.Max(1, maxX - minX), spanY = Math.Max(1, maxY - minY);
            double k = Math.Min((r.Width - 28) / spanX, (r.Height - 28) / spanY);
            float ox = r.X + r.Width / 2f, oy = r.Y + r.Height / 2f;

            DrawPath(g, plotTgt, plotT0, 1, cx, cy, k, ox, oy, Color.FromArgb(246, 178, 64), 2.0f);
            DrawPath(g, plotRef, plotT0, 1.0 / sc, cx, cy, k, ox, oy, Color.FromArgb(112, 178, 240), 1.5f);

            using (var f = new Font("Microsoft YaHei UI", 8f))
            {
                using (var b = new SolidBrush(Color.FromArgb(246, 178, 64)))
                    g.FillRectangle(b, r.X + 12, r.Y + 10, 12, 3);
                using (var b = new SolidBrush(C(200, 200, 200)))
                    g.DrawString("目标", f, b, r.X + 28, r.Y + 3);
                using (var b = new SolidBrush(Color.FromArgb(112, 178, 240)))
                    g.FillRectangle(b, r.X + 70, r.Y + 10, 12, 3);
                using (var b = new SolidBrush(C(200, 200, 200)))
                    g.DrawString("参考（已缩放）", f, b, r.X + 86, r.Y + 3);
                if (!string.IsNullOrEmpty(plotNote))
                {
                    var sz = g.MeasureString(plotNote, f);
                    using (var b = new SolidBrush(C(150, 150, 150)))
                        g.DrawString(plotNote, f, b, r.Right - sz.Width - 12, r.Y + 3);
                }
            }
        }

        static int CountAfter(List<RawMice.Point> pts, double t0)
        {
            int n = 0;
            for (int i = 0; i < pts.Count; i++) if (pts[i].T >= t0) n++;
            return n;
        }

        // 以起点为原点累计包围盒（mul 用于把参考计数换算到目标计数）
        static void CollectBounds(List<RawMice.Point> pts, double t0, double mul,
            ref double minX, ref double maxX, ref double minY, ref double maxY, ref bool any)
        {
            if (pts == null || pts.Count < 2) return;
            double x0 = 0, y0 = 0;
            bool has = false;
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                if (p.T < t0) continue;
                if (!has) { x0 = p.X; y0 = p.Y; has = true; }
                double x = (p.X - x0) * mul, y = (p.Y - y0) * mul;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
                any = true;
            }
        }

        static void DrawPath(Graphics g, List<RawMice.Point> pts, double t0, double mul,
            double cx, double cy, double k, float ox, float oy, Color color, float width)
        {
            if (pts == null || pts.Count < 2) return;
            double x0 = 0, y0 = 0;
            bool has = false;
            int total = CountAfter(pts, t0);
            int step = Math.Max(1, total / 900);
            int idx = 0;
            using (var pen = new Pen(color, width))
            {
                pen.LineJoin = LineJoin.Round;
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                bool prev = false;
                PointF last = PointF.Empty;
                for (int i = 0; i < pts.Count; i++)
                {
                    var p = pts[i];
                    if (p.T < t0) continue;
                    if (!has) { x0 = p.X; y0 = p.Y; has = true; }
                    idx++;
                    if (idx % step != 0) continue;
                    float px = (float)(ox + ((p.X - x0) * mul - cx) * k);
                    float py = (float)(oy + ((p.Y - y0) * mul - cy) * k);
                    var cur = new PointF(px, py);
                    if (prev) g.DrawLine(pen, last, cur);
                    last = cur; prev = true;
                }
            }
        }

        static string BaseText(DeviceInfo d)
        {
            if (d.Unknown) return "未适配 " + d.HwId;
            // 名称已带厂商前缀（Razer Viper / ATK X1 / Scyrox V12L）时不再重复加 Kind
            return d.Name.StartsWith(d.Kind, StringComparison.OrdinalIgnoreCase) ? d.Name : d.Kind + " " + d.Name;
        }

        // 同型号多只时在名称后加序号，避免下拉框看起来一模一样
        static string[] LabelsFor(List<DeviceInfo> list)
        {
            var labels = new string[list.Count];
            var total = new Dictionary<string, int>();
            for (int i = 0; i < list.Count; i++)
            {
                string b = BaseText(list[i]);
                int n; total.TryGetValue(b, out n); total[b] = n + 1;
            }
            var used = new Dictionary<string, int>();
            for (int i = 0; i < list.Count; i++)
            {
                string b = BaseText(list[i]);
                int n; total.TryGetValue(b, out n);
                if (n > 1)
                {
                    int k; used.TryGetValue(b, out k); k++; used[b] = k;
                    labels[i] = b + " (" + k + ")";
                }
                else labels[i] = b;
            }
            return labels;
        }

        void FillCombos()
        {
            refs.Clear(); tgts.Clear();
            cmbRef.Items.Clear(); cmbTgt.Items.Clear();
            foreach (var d in devs)
            {
                if (d == null || string.IsNullOrEmpty(d.Id)) continue;
                refs.Add(d);                       // 参考鼠标只要能采集到原始位移即可（含未识别型号）
                if (d.Dpi > 0) tgts.Add(d);        // 目标鼠标必须有已知 DPI，才能换算绝对值
            }
            string[] rl = LabelsFor(refs), tl = LabelsFor(tgts);
            for (int i = 0; i < rl.Length; i++) cmbRef.Items.Add(rl[i]);
            for (int i = 0; i < tl.Length; i++) cmbTgt.Items.Add(tl[i]);

            int ri = 0;
            int v4 = tgts.FindIndex(d => d.Kind == "Razer" &&
                (string.Equals(d.HwId, "1532:00e5", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(d.HwId, "1532:00e6", StringComparison.OrdinalIgnoreCase)));
            int ti = -1;
            if (v4 >= 0)
            {
                ti = v4;
                int alternate = refs.FindIndex(d => !string.Equals(d.Id, tgts[ti].Id, StringComparison.OrdinalIgnoreCase));
                if (alternate >= 0) ri = alternate;
            }
            else
            {
                for (int i = 0; i < refs.Count; i++) if (refs[i].Kind == "Razer") { ri = i; break; }
                for (int i = 0; i < tgts.Count; i++)
                {
                    if (CanSameDevice(ri, i)) continue;
                    ti = i;
                    if (tgts[i].Kind == "ATK") break;
                }
            }
            if (ti < 0 && tgts.Count > 0)
            {
                ti = 0;
                int alternate = refs.FindIndex(d => !string.Equals(d.Id, tgts[0].Id, StringComparison.OrdinalIgnoreCase));
                if (alternate >= 0) ri = alternate;
            }
            if (cmbRef.Items.Count > 0) cmbRef.SelectedIndex = ri;
            if (cmbTgt.Items.Count > 0) cmbTgt.SelectedIndex = ti;
            UpdateDpiLabels();
        }

        bool CanSameDevice(int ri, int ti)
        {
            return ri < refs.Count && ti < tgts.Count && refs[ri].Id == tgts[ti].Id;
        }

        static string DpiText(DeviceInfo d)
        {
            if (d.Dpi <= 0) return "DPI 未知";
            if (d.DpiY > 0 && d.DpiY != d.Dpi) return d.Dpi + " × " + d.DpiY + " DPI";
            return d.Dpi + " DPI";
        }

        static DeviceInfo Pick(ComboBox c, List<DeviceInfo> list)
        {
            int i = c.SelectedIndex;
            return i >= 0 && i < list.Count ? list[i] : null;
        }

        void UpdateDpiLabels()
        {
            refDev = Pick(cmbRef, refs);
            tgtDev = Pick(cmbTgt, tgts);
            lblRefDpi.Text = refDev == null ? "未选择" : DpiText(refDev);
            lblTgtDpi.Text = tgtDev == null ? "未选择" : DpiText(tgtDev);
        }

        void SetAxis(int a)
        {
            if (measuring || axis == a) return;
            axis = a;
            StyleAxis(btnAxisXY, a == 0);
            StyleAxis(btnAxisX, a == 1);
            StyleAxis(btnAxisY, a == 2);
            ClearRuns();
        }

        void ClearRuns()
        {
            runs.Clear();
            progress = 0;
            finishAt = -1;
            singlePhase = 0;
            singleRefPath = 0;
            singleRefPackets = 0;
            singleRefPoints = null;
            lblResult.Text = "建议 DPI  —";
            lblRuns.Text = "仅测量，不会更改鼠标设置";
            measurements.SetToolTip(lblResult, "");
            measurements.SetToolTip(lblRuns, "");
            btnStart.Text = "开始测量";
            btnReset.Visible = false;
            string issue = SelectionIssue();
            btnStart.Enabled = issue.Length == 0;
            btnStart.BackColor = btnStart.Enabled ? C(246, 178, 64) : C(155, 155, 155);
            Msg(btnStart.Enabled ? (singleHand
                ? "单手先后滑过相同路径，建议沿" + DirText() + "直线移动"
                : "并排握稳两只鼠标，" + DirText() + "匀速滑动约 10 厘米后自动结束") : issue, !btnStart.Enabled);
            plotRef = plotTgt = null;
            plotHasData = false;
            plotNote = "";
            Invalidate();
        }

        string SelectionIssue()
        {
            if (refs.Count < 2) return "请将两只鼠标连接到这台电脑";
            if (tgts.Count == 0) return "未找到能读取 DPI 的目标鼠标";
            if (refDev == null || tgtDev == null) return "请选择参考鼠标和目标鼠标";
            if (string.Equals(refDev.Id, tgtDev.Id, StringComparison.OrdinalIgnoreCase)) return "请选择两只不同的鼠标";
            if (string.IsNullOrEmpty(refDev.Id) || string.IsNullOrEmpty(tgtDev.Id))
                return "无法识别鼠标，请重新连接后刷新";
            if (tgtDev.Dpi <= 0) return "无法读取目标鼠标的 DPI";
            return "";
        }

        string DirText() { return axis == 2 ? "向上" : "向右"; }

        void SetMeasuring(bool active)
        {
            measuring = active;
            btnStart.Text = active
                ? (singleHand ? (singlePhase == 0 ? "结束参考鼠标测量" : "结束目标鼠标测量") : "停止测量")
                : runs.Count > 0 ? "再次测量" : "开始测量";
            cmbRef.Enabled = cmbTgt.Enabled = !active;
            btnAxisXY.Enabled = btnAxisX.Enabled = btnAxisY.Enabled = !active;
            btnModeBoth.Enabled = btnModeOne.Enabled = !active;
            btnReset.Visible = !active && runs.Count > 0;
        }

        void StartMeasure()
        {
            UpdateDpiLabels();
            string issue = SelectionIssue();
            if (issue.Length > 0) { Msg(issue, true); return; }
            startDpi = axis == 2 && tgtDev.DpiY > 0 ? tgtDev.DpiY : tgtDev.Dpi;
            singlePhase = 0;
            singleRefPath = 0;
            singleRefPackets = 0;
            singleRefPoints = null;
            int phaseDpi = singleHand && axis == 2 && refDev.DpiY > 0 ? refDev.DpiY : refDev.Dpi;
            if (!singleHand) phaseDpi = startDpi;
            if (phaseDpi < 50) phaseDpi = startDpi;
            goal = phaseDpi * SensMatch.GoalCm / 2.54;
            progress = 0; finishAt = -1;
            // 只查询 Windows 接口映射，每次测量重建一次，不向鼠标发送额外的 HID 命令。
            List<RawMice.MouseRef> raw;
            try { raw = RawMice.ListMice(); }
            catch { raw = Reader.MouseRefs; }
            var containers = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            Func<string, Guid> lookup = path =>
            {
                if (string.IsNullOrEmpty(path)) return Guid.Empty;
                Guid group;
                if (!containers.TryGetValue(path, out group)) containers[path] = group = ActiveMouse.Container(path);
                return group;
            };
            refSources = RawMice.Sources(refDev, devs, raw, lookup);
            tgtSources = RawMice.Sources(tgtDev, devs, raw, lookup);
            if (refSources.Count == 0 || tgtSources.Count == 0)
            {
                Msg("无法匹配" + (refSources.Count == 0 ? "参考" : "目标") + "鼠标的输入接口，请刷新后重新打开换算", true);
                return;
            }
            if (refSources.Intersect(tgtSources, StringComparer.OrdinalIgnoreCase).Any())
            { Msg("无法区分两只鼠标，请重新连接后刷新", true); return; }
            if (!RawMice.Begin()) { Msg("无法启动鼠标采样，请关闭换算窗口后重试", true); return; }
            readyAt = SensMatch.PrepMs;
            SetMeasuring(true);
            Msg(singleHand ? "准备好参考鼠标后，沿" + DirText() + "直线滑动，再点击结束" : "请并排握稳两只鼠标", false);
            plotRef = plotTgt = null;
            plotHasData = false;
            plotNote = "";
            Invalidate();
            timer.Start();
        }

        void StopMeasure()
        {
            if (!measuring) return;
            if (singleHand) { StopSinglePhase(); return; }
            if (finishAt >= 0) { Complete(); return; }
            timer.Stop();
            RawMice.End();
            SetMeasuring(false);
            progress = 0;
            Msg(runs.Count > 0 ? "本次已取消，保留上次结果" : "本次已取消", false);
            Invalidate();
        }

        void Tick()
        {
            if (!measuring) return;
            double now = RawMice.Now;
            if (now < readyAt) return;

            RawMice.Track rt = RawMice.SnapshotFor(refSources, axis, readyAt);
            RawMice.Track tt = RawMice.SnapshotFor(tgtSources, axis, readyAt);
            if (singleHand)
            {
                TickSingle(now, rt, tt);
                return;
            }
            double rpath = rt == null ? 0 : SensMatch.AxisPath(rt.Points, readyAt, axis);
            double tpath = tt == null ? 0 : SensMatch.AxisPath(tt.Points, readyAt, axis);
            progress = Math.Min(1, tpath / Math.Max(1, goal));
            // 单边也画出真实轨迹，便于分辨是哪只鼠标没有输入。
            plotRef = rt == null ? null : rt.Points;
            plotTgt = tt == null ? null : tt.Points;
            plotT0 = readyAt;
            plotScale = (rpath > 1 && tpath > 1) ? rpath / tpath : 1;
            bool haveRef = plotRef != null && plotRef.Count >= 2, haveTgt = plotTgt != null && plotTgt.Count >= 2;
            plotHasData = haveRef || haveTgt;
            plotNote = haveRef && haveTgt ? "实时比例 " + plotScale.ToString("0.000") :
                haveRef ? "仅参考鼠标有输入" : haveTgt ? "仅目标鼠标有输入" : "";
            if (finishAt < 0 && tpath + 0.5 >= goal && rpath >= 30) finishAt = now;
            if (finishAt < 0 && now - readyAt > SensMatch.TimeoutMs)
            {
                FinishWith(SensMatch.Fail.Timeout);
                return;
            }

            if (finishAt >= 0) Msg("计算中…", false);
            else if (tpath < 30 && rpath >= 30) Msg(haveTgt ? "目标鼠标沿所选方向移动不足" : "未收到目标鼠标的移动数据", true);
            else if (rpath < 30 && tpath >= 30) Msg(haveRef ? "参考鼠标沿所选方向移动不足" : "未收到参考鼠标的移动数据", true);
            else Msg("两只鼠标一起" + DirText() + "匀速滑动  ·  " + (progress * 100).ToString("0") + "%", false);
            Invalidate(new Rectangle(16, 192, 528, 8));
            Invalidate(plotRect);

            if (finishAt >= 0 && now >= finishAt + SensMatch.DrainMs) Complete();
        }

        void TickSingle(double now, RawMice.Track rt, RawMice.Track tt)
        {
            RawMice.Track active = singlePhase == 0 ? rt : tt;
            double path = active == null ? 0 : SensMatch.AxisPath(active.Points, readyAt, axis);
            progress = Math.Min(1, path / Math.Max(1, goal));
            plotRef = singlePhase == 0 ? (rt == null ? null : rt.Points) : singleRefPoints;
            plotTgt = singlePhase == 0 || tt == null ? null : tt.Points;
            plotT0 = readyAt;
            plotScale = singlePhase == 0 || path <= 1 ? 1 : singleRefPath / path;
            plotHasData = (plotRef != null && plotRef.Count >= 2) || (plotTgt != null && plotTgt.Count >= 2);
            plotNote = singlePhase == 0 ? "参考路径" :
                path > 1 ? "路径比例 " + plotScale.ToString("0.000") : "等待目标鼠标输入";

            if (now - readyAt > SensMatch.TimeoutMs * 4)
            {
                FinishWith(SensMatch.Fail.Timeout);
                return;
            }
            string mouse = singlePhase == 0 ? "参考鼠标" : "目标鼠标";
            if (path < 30)
                Msg("正在记录" + mouse + "，沿" + DirText() + "方向滑动后点击结束", false);
            else
                Msg("正在记录" + mouse + "  ·  路径 " + path.ToString("0") +
                    "  ·  点击「" + (singlePhase == 0 ? "结束参考鼠标测量" : "结束目标鼠标测量") + "」", false);
            Invalidate(new Rectangle(16, 192, 528, 8));
            Invalidate(plotRect);
        }

        void StopSinglePhase()
        {
            double now = RawMice.Now;
            List<string> sources = singlePhase == 0 ? refSources : tgtSources;
            RawMice.Track track = RawMice.SnapshotFor(sources, axis, readyAt);
            List<RawMice.Point> window = track == null ? new List<RawMice.Point>() : PointsAfter(track.Points, readyAt);
            double path = SensMatch.AxisPath(window, double.NegativeInfinity, axis);
            int packets = window.Count;
            double first = window.Count == 0 ? now : window[0].T;
            double last = window.Count == 0 ? now : window[window.Count - 1].T;
            double duration = last - first;
            double straight = SensMatch.DirectionConsistency(window, double.NegativeInfinity, axis);
            if (packets < 12 || path < 400 || duration < 300)
            {
                RestartSinglePhase(now, "采样距离或时间不足，请滑得更远一些后再点结束");
                return;
            }
            if (straight < 0.70)
            {
                RestartSinglePhase(now, "路径里有较多来回修正，请沿直线重新滑动");
                return;
            }

            if (singlePhase == 0)
            {
                singleRefPath = path;
                singleRefPackets = packets;
                singlePhase = 1;
                readyAt = now + SensMatch.PrepMs;
                singleRefPoints = RebasePoints(window, readyAt);
                int phaseDpi = axis == 2 && tgtDev.DpiY > 0 ? tgtDev.DpiY : tgtDev.Dpi;
                goal = Math.Max(1, phaseDpi * SensMatch.GoalCm / 2.54);
                progress = 0;
                finishAt = -1;
                plotRef = singleRefPoints;
                plotTgt = null;
                plotT0 = readyAt;
                plotScale = 1;
                plotHasData = singleRefPoints.Count >= 2;
                plotNote = "参考路径已记录";
                SetMeasuring(true);
                Msg("参考鼠标已记录。换成目标鼠标，从相同起点沿相同路径滑动", false);
                Invalidate();
                return;
            }

            SensMatch.Result result;
            SensMatch.Fail fail = SensMatch.AnalyzeSequential(singleRefPath, path, startDpi, out result);
            if (fail != SensMatch.Fail.None)
            {
                RestartSinglePhase(now, FailText(fail));
                return;
            }
            result.PacketsRef = singleRefPackets;
            result.PacketsTgt = packets;
            timer.Stop();
            RawMice.End();
            SetMeasuring(false);
            progress = 1;
            SaveResult(result, singleRefPoints, window, readyAt);
        }

        void RestartSinglePhase(double now, string message)
        {
            readyAt = now + SensMatch.PrepMs;
            progress = 0;
            finishAt = -1;
            if (singlePhase == 0)
            {
                plotRef = plotTgt = null;
                plotHasData = false;
                plotNote = "";
            }
            else
            {
                singleRefPoints = RebasePoints(singleRefPoints, readyAt);
                plotRef = singleRefPoints;
                plotTgt = null;
                plotT0 = readyAt;
                plotHasData = singleRefPoints != null && singleRefPoints.Count >= 2;
                plotNote = "参考路径已记录";
            }
            Msg(message + "  ·  正在重新准备", true);
            Invalidate();
        }

        static List<RawMice.Point> PointsAfter(List<RawMice.Point> points, double from)
        {
            var copy = new List<RawMice.Point>();
            if (points == null) return copy;
            for (int i = 0; i < points.Count; i++)
                if (points[i].T >= from)
                    copy.Add(new RawMice.Point { T = points[i].T, X = points[i].X, Y = points[i].Y });
            return copy;
        }

        static List<RawMice.Point> RebasePoints(List<RawMice.Point> points, double newStart)
        {
            var copy = new List<RawMice.Point>();
            if (points == null || points.Count == 0) return copy;
            double oldStart = points[0].T;
            for (int i = 0; i < points.Count; i++)
                copy.Add(new RawMice.Point {
                    T = newStart + (points[i].T - oldStart), X = points[i].X, Y = points[i].Y
                });
            return copy;
        }

        void Complete()
        {
            timer.Stop();
            RawMice.Track rt = RawMice.SnapshotFor(refSources, axis, readyAt);
            RawMice.Track tt = RawMice.SnapshotFor(tgtSources, axis, readyAt);
            RawMice.End();
            if (rt == null || tt == null || rt.Points.Count < 2 || tt.Points.Count < 2)
            { FinishWith(SensMatch.Fail.InsufficientPackets); return; }
            if (string.Equals(rt.Id, tt.Id, StringComparison.OrdinalIgnoreCase))
            { FinishWith(SensMatch.Fail.InvalidInput); return; }
            if (rt.Packets < 30 || tt.Packets < 30) { FinishWith(SensMatch.Fail.InsufficientPackets); return; }

            double begin = Math.Max(readyAt, tt.Points[0].T);
            double end = Math.Min(finishAt, tt.Points[tt.Points.Count - 1].T);
            if (end <= begin || end - begin < 400) { FinishWith(SensMatch.Fail.TooFast); return; }

            SensMatch.Result r;
            SensMatch.Fail f = SensMatch.Analyze(rt.Points, tt.Points, begin, end, startDpi, axis, out r);
            if (f != SensMatch.Fail.None) { FinishWith(f); return; }

            SaveResult(r, rt.Points, tt.Points, readyAt);
        }

        void SaveResult(SensMatch.Result r, List<RawMice.Point> reference, List<RawMice.Point> target, double from)
        {
            runs.Add(r.Dpi);
            int avg = Average(runs);
            progress = 1;
            SetMeasuring(false);
            lblResult.Text = "建议 " + avg + " DPI";
            lblRuns.Text = runs.Count == 1 ? "再次测量可取平均值" :
                runs.Count + " 次平均  ·  最大偏差 " + SpreadPercent(runs, avg).ToString("0.0") + "%";
            string detail;
            if (r.Sequential)
            {
                detail = string.Format("本次 {0} → {1} DPI（{2}）\n参考路径 {3:0}  ·  目标路径 {4:0}",
                    startDpi, r.Dpi, Percent(r.Scale - 1), r.ReferencePath, r.TargetPath);
                detail += "\n单手先后测量依赖两次滑动经过相同距离";
            }
            else
            {
                detail = string.Format("本次 {0} → {1} DPI（{2}）\n残差 {3:0.0}%  ·  分段偏差 {4:0.00}%",
                    startDpi, r.Dpi, Percent(r.Scale - 1), r.Residual * 100, r.Spread * 100);
                if (axis == 0) detail += string.Format("  ·  角度 {0:0.0}°", r.RotationDeg);
            }
            detail += string.Format("\n采样点  参考 {0}  ·  目标 {1}", r.PacketsRef, r.PacketsTgt);
            if (runs.Count > 1) detail += "\n最近结果  " + RecentText(runs);
            measurements.SetToolTip(lblResult, detail);
            measurements.SetToolTip(lblRuns, detail);
            plotRef = reference; plotTgt = target; plotT0 = from;
            plotScale = r.Scale;
            plotHasData = true;
            plotNote = (r.Sequential ? "先后路径比例 " : "比例 ") + r.Scale.ToString("0.000");
            Msg("建议值仅供参考，请手动设置目标鼠标 DPI", false);
            Invalidate();
        }

        static int Average(List<int> v)
        {
            double s = 0;
            for (int i = 0; i < v.Count; i++) s += v[i];
            return (int)Math.Round(s / v.Count);
        }

        static double SpreadPercent(List<int> v, int avg)
        {
            if (v.Count < 2 || avg <= 0) return 0;
            int mx = 0;
            for (int i = 0; i < v.Count; i++)
            {
                int d = Math.Abs(v[i] - avg);
                if (d > mx) mx = d;
            }
            return mx * 100.0 / avg;
        }

        static string RecentText(List<int> v)
        {
            int from = Math.Max(0, v.Count - 4);
            var sb = new StringBuilder();
            for (int i = from; i < v.Count; i++)
            {
                if (sb.Length > 0) sb.Append(" / ");
                sb.Append(v[i]);
            }
            return sb.ToString();
        }

        static string Percent(double v)
        {
            return (v >= 0 ? "+" : "") + (v * 100).ToString("0.0") + "%";
        }

        void FinishWith(SensMatch.Fail f)
        {
            timer.Stop();
            RawMice.End();
            SetMeasuring(false);
            bool keep = runs.Count > 0;
            string reason = FailText(f);
            if (f == SensMatch.Fail.Timeout && plotHasData)
            {
                if (plotTgt == null || plotTgt.Count < 2) reason = "未收到目标鼠标输入，请检查连接";
                else if (plotRef == null || plotRef.Count < 2) reason = "未收到参考鼠标输入，请检查连接";
            }
            Msg(reason + (keep ? "  ·  已保留上次结果" : ""), true);
            Invalidate();
        }

        static string FailText(SensMatch.Fail f)
        {
            switch (f)
            {
                case SensMatch.Fail.Timeout: return "测量超时，请再滑动一次";
                case SensMatch.Fail.TooFast: return "请放慢速度，滑满 10 厘米";
                case SensMatch.Fail.InsufficientPackets: return "采样不足，请滑动更长距离";
                case SensMatch.Fail.Unsynchronized: return "两只鼠标不同步，请并排握稳";
                case SensMatch.Fail.DirectionMismatch: return "请保持两只鼠标同向移动";
                case SensMatch.Fail.PathShapeMismatch: return "轨迹不一致，请避免打滑或旋转";
                case SensMatch.Fail.UnstableScale: return "请保持匀速平移";
                case SensMatch.Fail.InvalidInput: return "测量结果无效，请重试";
            }
            return "测量失败";
        }

        void Msg(string s, bool err)
        {
            lblStatus.Text = s;
            lblStatus.ForeColor = err ? C(255, 145, 130) : C(204, 204, 204);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Dispose();
            measurements.Dispose();
            RawMice.End();
            base.OnFormClosed(e);
        }
    }

    class TrayApp : ApplicationContext
    {
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly DevicePolling schedule = new DevicePolling();
        readonly ActiveMouse active;
        RefreshProfiles preferences;
        DeviceSettingsForm settings;
        bool matching, transferring;
        readonly ReadingFilter filter = new ReadingFilter();
        readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        RefreshReason pending, deviceEvent;
        long lastManual = -10;
        bool writing, exitRequested, manualInFlight;
        readonly System.Windows.Forms.Timer devTimer = new System.Windows.Forms.Timer();   // 插拔防抖
        readonly System.Windows.Forms.Timer topTimer = new System.Windows.Forms.Timer();   // 小条置顶保持（任务栏每秒会自己提到最前）
        readonly System.Windows.Forms.Timer promoteTimer = new System.Windows.Forms.Timer();   // 托盘图标常驻
        readonly MessageForm host = new MessageForm();   // 跨线程回调 + 系统消息
        List<DeviceInfo> devices = new List<DeviceInfo>();
        readonly SettingFeedback settingFeedback = new SettingFeedback();
        PopupForm popup;
        TaskbarStrip strip;
        DateTime lastPopupClosed = DateTime.MinValue;
        bool busy;
        IntPtr hIcon = IntPtr.Zero;
        int iconState = int.MinValue;               // 仅区分无电量、低电量和正常
        int iconPx;
        bool iconLight;

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr hIcon);

        [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        // 距上次键鼠输入的空闲毫秒数
        static uint IdleMs()
        {
            var li = new LASTINPUTINFO();
            li.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (!GetLastInputInfo(ref li)) return 0;
            return unchecked((uint)Environment.TickCount - li.dwTime);
        }

        // 全屏游戏 / 演示模式检测：此时本程序应当让路，不抢 CPU、USB 与窗口合成资源。
        // SHQueryUserNotificationState 返回 2=全屏应用/演示设置 3=D3D 全屏 4=演示模式。
        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
        static bool gameBusy;

        static bool CheckGame()
        {
            try
            {
                int st;
                gameBusy = SHQueryUserNotificationState(out st) == 0 && (st == 2 || st == 3 || st == 4);
            }
            catch { gameBusy = false; }
            return gameBusy;
        }

        const int WM_DEVICECHANGE = 0x0219, WM_POWERBROADCAST = 0x0218;
        const int PBT_APMRESUMEAUTOMATIC = 0x0012, PBT_APMRESUMESUSPEND = 0x0007;

        public TrayApp(bool showPanel)
        {
            host.ShowInTaskbar = false;
            host.FormBorderStyle = FormBorderStyle.None;
            host.Size = new Size(1, 1);
            host.Visible = false;
            IntPtr _ = host.Handle;
            try { preferences = RefreshProfiles.Load(); }
            catch (IOException) { preferences = new RefreshProfiles(); }
            catch (UnauthorizedAccessException) { preferences = new RefreshProfiles(); }
            active = new ActiveMouse(host.Handle);
            host.MouseInput = active.OnInput;
            active.Changed += UpdateStrip;

            tray.Text = "正在读取电量…";
            tray.MouseClick += (s, e) => TogglePopup();
            tray.Visible = true;

            // 定时器只检查是否到期，未到期不枚举、不发送 HID 请求。
            timer.Interval = 5000;
            timer.Tick += (s, e) => RefreshNow(RefreshReason.Tick);
            timer.Start();

            devTimer.Interval = 800;
            devTimer.Tick += (s, e) =>
            {
                devTimer.Stop();
                var reason = deviceEvent;
                deviceEvent = RefreshReason.Tick;
                RefreshNow(reason);
            };

            // 只有需要显示小条时才检查位置。全屏期间由已有的 5 秒检查负责恢复。
            topTimer.Interval = 1000;
            topTimer.Tick += (s, e) =>
            {
                SampleActive();
                if (strip != null) strip.CheckPosition();
            };

            host.MessageHook = OnHostMessage;

            SetIcon(-1);
            host.BeginInvoke(new Action(() =>
            {
                if (showPanel) TogglePopup(true);
                else RefreshNow(RefreshReason.Tick);
            }));

            // 让托盘图标常驻通知区域（Windows 11 的 NotifyIconSettings 标记 IsPromoted）
            promoteTimer.Interval = 3000;
            int attempt = 0;
            promoteTimer.Tick += (s, e) =>
            {
                attempt++;
                PromoteTrayIcon();
                if (attempt >= 3) promoteTimer.Stop();
            };
            promoteTimer.Start();
        }

        // 把本程序的托盘图标标记为「始终显示」，避免被折叠进溢出区。
        // Windows 11 把每个托盘项的状态存在 HKCU\Control Panel\NotifyIconSettings\<hash>，IsPromoted=1 即常驻。
        static void PromoteTrayIcon()
        {
            try
            {
                string exe = Application.ExecutablePath;
                using (var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", true))
                {
                    if (root == null) return;
                    foreach (string name in root.GetSubKeyNames())
                    {
                        using (var k = root.OpenSubKey(name, true))
                        {
                            if (k == null) continue;
                            string path = k.GetValue("ExecutablePath") as string;
                            if (path != null && string.Equals(path, exe, StringComparison.OrdinalIgnoreCase))
                                k.SetValue("IsPromoted", 1, Microsoft.Win32.RegistryValueKind.DWord);
                        }
                    }
                }
            }
            catch { }
        }

        void FinishIo()
        {
            busy = writing = manualInFlight = false;
            if (host.IsDisposed) return;
            if (exitRequested) { ExitApp(); return; }
            if (pending == RefreshReason.Tick) return;
            RefreshReason next = pending;
            pending = RefreshReason.Tick;
            RefreshNow(next);
        }

        // 同一时刻只执行一个读写任务。合并插拔、打开面板和手动刷新，忙时不堆积定时请求。
        async void RefreshNow(RefreshReason reason)
        {
            if (busy)
            {
                // 自动轮询正在执行时保留手动请求，已是手动刷新时不重复排队。
                if (manualInFlight) reason &= ~RefreshReason.Manual;
                pending |= reason;
                return;
            }
            bool panel = popup != null && popup.Visible;
            if (!panel) reason &= ~RefreshReason.Open;
            long now = clock.ElapsedMilliseconds / 1000;
            if ((reason & RefreshReason.Manual) != 0)
            {
                if (now - lastManual < 3) reason &= ~RefreshReason.Manual;
                else lastManual = now;
            }
            bool wasGame = gameBusy;
            bool game = CheckGame();
            if (game != wasGame) { SampleActive(); UpdateStrip(); }
            var plan = schedule.Next(now, reason, game, panel, IdleMs() >= 1800000, devices, preferences);
            if (plan.Empty) return;

            busy = true;
            manualInFlight = (reason & RefreshReason.Manual) != 0;
            if (popup != null) popup.SetActivity("读取中");
            try
            {
                var list = await Task.Run(() => Reader.ReadAll(plan));
                if (host.IsDisposed) return;
                MergeExtras(devices, list, plan);
                CarryOver(devices, list, plan);
                filter.Confirm(list);
                schedule.Commit(plan, list, preferences);
                devices = list;
                UpdateTray();
                BatteryTrend.Observe(list);
                if (!plan.PauseRazer && !(list.Count > 0 && list[0].Kind == "Razer" && !list[0].Ok))
                {
                    int speed = AutoSpeed.NextSpeed(list);
                    if (speed != 0) await Task.Run(() => PointerSpeed.Set(speed));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                if ((reason & RefreshReason.Manual) != 0 && !host.IsDisposed)
                    tray.ShowBalloonTip(2500, "mouseTOOLmrpt", "刷新未完成，请稍后再试。", ToolTipIcon.Warning);
            }
            finally
            {
                if (popup != null) popup.SetActivity("");
                FinishIo();
            }
        }

        // 区分「本轮主动跳过」「已尝试但无应答」「已拔出」。只保留系统仍能枚举到的设备。
        static void CarryOver(List<DeviceInfo> prev, List<DeviceInfo> now, RefreshPlan plan)
        {
            var have = new HashSet<string>(now.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var p in prev)
            {
                if (p.Unknown || p.Id.Length == 0 || !have.Add(p.Id) || !Reader.Present(p.Id)) continue;
                var d = p.Copy();
                d.Cached = true;
                if (p.Kind == "Razer" ? plan.RazerProbed.Contains(p.Id) :
                    p.Kind == "Scyrox" ? plan.TriedScyrox(p.Id) : plan.For(p.Id) != ReadMode.None)
                {
                    d.Ok = false;
                    d.Charge = 0;
                }
                now.Add(d);
            }
            // 分组轮询不能改变首选设备、面板顺序或鼠标设置的点击目标。
            var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < prev.Count; i++) order[prev[i].Id] = i;
            var sorted = now.OrderBy(d => d.Kind == "Razer" ? 0 : d.Unknown ? 2 : 1)
                            .ThenBy(d => order.ContainsKey(d.Id) ? order[d.Id] : int.MaxValue).ToList();
            now.Clear();
            now.AddRange(sorted);
        }

        // 轻量轮询不含回报率/竞技模式/休眠，用上一轮完整数据补全，避免面板打开瞬间这些字段消失
        internal static void MergeExtras(List<DeviceInfo> prev, List<DeviceInfo> now, RefreshPlan plan = null)
        {
            if (prev == null || prev.Count == 0) return;
            var map = new Dictionary<string, DeviceInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in prev)
            {
                string k = p.Id.Length > 0 ? p.Id : p.Path;
                if (k.Length > 0) map[k] = p;
            }
            foreach (var d in now)
            {
                string k = d.Id.Length > 0 ? d.Id : d.Path;
                DeviceInfo p;
                if (k.Length == 0 || !map.TryGetValue(k, out p) || d.HwId != p.HwId) continue;
                if (!d.Ok) { d.ReadAtUtc = p.ReadAtUtc; d.Charge = 0; }
                if (d.Dpi == 0)
                {
                    d.Dpi = p.Dpi; d.DpiY = p.DpiY;
                    // 电量轮询不查挡位。仅同一在线设备沿用完整快照，详情读取失败时不能恢复旧的写权限。
                    if (d.Ok && p.Ok && d.Kind == p.Kind && d.Path == p.Path &&
                        d.Slot == 0 && plan != null && plan.For(d.Id) == ReadMode.Battery &&
                        (d.Kind == "Scyrox" || d.Kind == "ATK"))
                    {
                        d.Slot = p.Slot;
                        d.ScyroxNormalDpi = p.ScyroxNormalDpi;
                        d.DpiIndependent = p.DpiIndependent;
                    }
                }
                if (d.DpiOffset == -999) d.DpiOffset = p.DpiOffset;
                if (d.Rate == 0) d.Rate = p.Rate;
                if (d.SensorMode < 0) d.SensorMode = p.SensorMode;
                if (d.K20 < 0) d.K20 = p.K20;
                if (d.MotionSync < 0 && (d.Kind != "ATK" || ((plan == null || plan.For(d.Id) < ReadMode.Details) && d.Ok && d.AtkMotionInterface)))
                    d.MotionSync = p.MotionSync;
                if (d.ESports < 0) d.ESports = p.ESports;
                if (d.Boost < 0) d.Boost = p.Boost;
                if (d.SleepSec < 0) d.SleepSec = p.SleepSec;
                if (d.Slot == 0 && d.Kind != "Scyrox" && d.Kind != "ATK") d.Slot = p.Slot;
                if (string.IsNullOrEmpty(d.Link)) d.Link = p.Link;
                if (string.IsNullOrEmpty(d.Firmware)) d.Firmware = p.Firmware;
                if (d.FeatLen == 0) d.FeatLen = p.FeatLen;
            }
        }

        // 插拔和唤醒都等枚举稳定再更新，避免一连串系统事件触发多次刷新。
        void OnHostMessage(int msg, int wParam)
        {
            if (msg == PanelLaunch.ShowMessage)
            {
                if (!exitRequested) TogglePopup(true);
                return;
            }
            if (msg == WM_DEVICECHANGE ||
                (msg == WM_POWERBROADCAST && (wParam == PBT_APMRESUMEAUTOMATIC || wParam == PBT_APMRESUMESUSPEND)))
            {
                deviceEvent |= msg == WM_POWERBROADCAST ? RefreshReason.Resume : RefreshReason.Devices;
                devTimer.Stop(); devTimer.Start();
            }
        }

        DeviceInfo lowest;
        bool wiredOnly;

        void SampleActive()
        {
            // 无输入、全屏、测量或关闭跟随时，不注册鼠标采样。
            active.Update(devices, !preferences.FollowActive || gameBusy || matching || transferring || IdleMs() > 1200);
        }

        DeviceInfo DisplayMouse()
        {
            if (preferences.FollowActive && active.PreferredId != null)
                foreach (var d in devices)
                    if (d.Ok && !Reader.IsNoBattery(d) && d.Id == active.PreferredId) return d;
            return lowest;
        }

        void UpdateStrip()
        {
            if (gameBusy || (lowest == null && !wiredOnly))
            {
                topTimer.Stop();
                if (strip != null && strip.Visible) strip.Hide();
                return;
            }
            if (strip == null) strip = new TaskbarStrip();
            DeviceInfo shown = DisplayMouse();
            strip.Apply(wiredOnly ? -3 : shown.Level, !wiredOnly && shown.Charge != 0);
            if (!topTimer.Enabled) topTimer.Start();
        }

        void UpdateTray()
        {
            var ok = devices.Where(d => d.Ok && !Reader.IsNoBattery(d)).ToList();   // 拆电池直供的不参与电量告警
            // 托盘保留最低电量告警，任务栏可独立跟随当前鼠标。
            lowest = null;
            foreach (var mouse in ok) if (lowest == null || mouse.Level < lowest.Level) lowest = mouse;
            wiredOnly = lowest == null && devices.Any(Reader.IsNoBattery);
            SetIcon(lowest == null ? -1 : lowest.Charge != 0 ? 100 : lowest.Level);

            string tip;
            if (ok.Count > 0) tip = string.Join("　|　", ok.Select(d => d.Name + " " + d.Level + "%"));
            else
            {
                var noBat = devices.Where(d => Reader.IsNoBattery(d)).ToList();
                if (noBat.Count > 0) tip = string.Join("　|　", noBat.Select(d => d.Name + " 有线"));
                else if (devices.Any(d => d.Connecting)) tip = "正在连接鼠标…";
                else if (devices.Any(d => d.ScyroxDisconnected)) tip = "接收器已连接，请唤醒鼠标";
                else if (devices.Any(d => !d.Unknown)) tip = "请唤醒鼠标后刷新";
                else if (devices.Count > 0) tip = "此型号暂不支持读取电量";
                else tip = "未检测到鼠标";
            }
            if (ReleaseCheck.IsPreview) tip = ReleaseCheck.PreviewTitle + "　" + tip;
            if (tip.Length > 62) tip = tip.Substring(0, 61) + "…";
            if (tray.Text != tip) tray.Text = tip;

            SampleActive();
            UpdateStrip();

            if (popup != null && popup.Visible)
            {
                Avatars.Apply(devices);
                popup.Devices = devices;
                popup.Relayout();
                popup.Invalidate();
            }

        }

        // 使用设置函数已校验的结果。修改一只鼠标不再触发其他鼠标的查询。
        async void ChangeSetting(DeviceInfo dev, int value, Func<DeviceInfo, int, bool> write,
                                 Action<DeviceInfo, int> apply)
        {
            if (busy || !dev.Ok)
            {
                tray.ShowBalloonTip(2000, "mouseTOOLmrpt", busy ? "正在更新，请稍后再试。" : "请唤醒鼠标后刷新。", ToolTipIcon.Info);
                return;
            }
            busy = writing = true;
            settingFeedback.Begin(dev);
            if (popup != null)
            {
                popup.SetActivity("设置中");
                popup.SetFeedback(settingFeedback);
            }
            bool ok = false;
            try
            {
                try { ok = await Task.Run(() => write(dev, value)); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
                if (ok) apply(dev, value);
                else
                {
                    if (dev.Kind == "ATK" && write == Reader.SetMotionSync) dev.MotionSync = -1;
                    if (write == Reader.SetDpiMode && (dev.Kind == "ATK" || dev.Kind == "Scyrox"))
                    {
                        dev.Slot = 0;
                        dev.ScyroxNormalDpi = 0;
                        dev.DpiIndependent = -1;
                    }
                    tray.ShowBalloonTip(3500, "mouseTOOLmrpt", dev.Name + " 设置未确认，请刷新核对。", ToolTipIcon.Warning);
                }
                if (popup != null) popup.Invalidate();
            }
            finally
            {
                settingFeedback.Complete(dev, ok);
                if (popup != null)
                {
                    popup.SetActivity("");
                    popup.SetFeedback(settingFeedback);
                }
                FinishIo();
            }
        }

        void SavePreferences(RefreshProfiles value)
        {
            value.Save();
            value.Bind(devices);
            preferences = value;
            SampleActive();
            UpdateStrip();
        }

        async Task<string> TransferConfig(string path, bool import)
        {
            if (busy) throw new InvalidOperationException("正在刷新设备，请稍后重试。");
            busy = transferring = true;
            try
            {
                SampleActive();
                BatteryTrend.FlushForTransfer();
                string result = await Task.Run(() =>
                {
                    if (import) return PortableConfig.Import(path);
                    PortableConfig.Export(path);
                    return path;
                });
                if (import)
                {
                    Models.Invalidate(); DpiProfile.Invalidate(); DpiGainProfile.Invalidate(); Avatars.Invalidate();
                    foreach (var d in devices) Models.Apply(d);
                    BatteryTrend.ReloadImported();
                    preferences = RefreshProfiles.Load();
                    preferences.Bind(devices);
                    UpdateTray();
                }
                return result;
            }
            finally { transferring = false; FinishIo(); }
        }

        void ShowSettings()
        {
            if (settings != null) { settings.Activate(); return; }
            if (!busy) BatteryTrend.Flush();
            var current = DisplayMouse();
            using (var window = new DeviceSettingsForm(devices, preferences, current == null ? null : current.Id, SavePreferences, TransferConfig))
            {
                settings = window;
                try { window.ShowDialog(); }
                finally { settings = null; }
            }
        }

        void ShowDpiGainSettings()
        {
            using (var window = new DpiGainForm()) window.ShowDialog();
        }

        void TogglePopup(bool showOnly = false)
        {
            if (showOnly)
            {
                // 测量和设置期间只唤回当前对话框，避免在它上方再弹出面板。
                foreach (Form form in Application.OpenForms)
                    if (form.Modal && form.Visible && form.Enabled) { form.Activate(); return; }
            }
            if (settings != null) { settings.Activate(); return; }
            if (popup != null && popup.Visible)
            {
                if (showOnly) popup.Activate();
                else popup.Close();
                return;
            }
            if (!showOnly && (DateTime.Now - lastPopupClosed).TotalMilliseconds < 250) return;

            // 头像只由面板使用。打开时读本地配置，即使所有设备都在冷却期也能更新。
            Avatars.Apply(devices);
            popup = new PopupForm();
            popup.SettingsAction = ShowSettings;
            popup.Devices = devices;
            popup.SetFeedback(settingFeedback);
            popup.SetActivity(writing ? "设置中" : busy ? "读取中" : "");
            popup.RefreshAction = () => RefreshNow(RefreshReason.Manual);
            popup.ExitAction = () => ExitApp();
            popup.SetupAction = () => { popup.Close(); OpenSetup(); };
            popup.RatePickAction = (dev, hz) => ChangeSetting(dev, hz, Reader.SetRate, (d, v) => d.Rate = v);
            popup.DpiModePickAction = (dev, mode) => ChangeSetting(dev, mode, Reader.SetDpiMode, DpiModes.ApplyConfirmed);
            popup.DpiGainAction = ShowDpiGainSettings;
            popup.SensorPickAction = (dev, mode) => ChangeSetting(dev, mode, Reader.SetSensorMode, (d, v) =>
            {
                d.SensorMode = v;
                if (d.Kind == "Scyrox" && v == 0) d.K20 = 0;
            });
            popup.SleepPickAction = (dev, sec) => ChangeSetting(dev, sec, Reader.SetSleep, (d, v) => d.SleepSec = v);
            popup.K20PickAction = (dev, on) => ChangeSetting(dev, on, Reader.SetK20, (d, v) =>
            {
                d.K20 = v;
                if (v == 1) d.SensorMode = 1;
            });
            popup.MotionPickAction = (dev, on) => ChangeSetting(dev, on, Reader.SetMotionSync, (d, v) => d.MotionSync = v);
            popup.DarmoModePickAction = (dev, mode) => ChangeSetting(dev, mode, Reader.SetDarmoMode, (d, v) =>
            {
                d.ESports = v == 1 ? 1 : 0;
                d.Boost = v == 2 ? 1 : 0;
            });
            popup.SyncAction = () =>
            {
                matching = true;
                SampleActive();
                try { using (var f = new SyncForm(devices)) f.ShowDialog(); }
                finally { matching = false; SampleActive(); }
            };
            popup.Relayout();

            var mp = Cursor.Position;
            var wa = Screen.FromPoint(mp).WorkingArea;
            int x = mp.X, y = mp.Y;
            if (x + popup.Width > wa.Right) x = wa.Right - popup.Width - 4;
            if (y + popup.Height > wa.Bottom) y = wa.Bottom - popup.Height - 4;
            if (x < wa.Left) x = wa.Left + 4;
            if (y < wa.Top) y = wa.Top + 4;
            popup.Location = new Point(x, y);

            popup.FormClosed += (s, e) => { popup = null; lastPopupClosed = DateTime.Now; };
            popup.Show();
            popup.Activate();

            RefreshNow(RefreshReason.Open);
        }

        // 托盘图标：用 GDI（系统字体提示）把文字栅格化成灰度蒙版，再自行合成。
        // 思路参考 krisgfx9/Wireless-Device-Battery-Monitor：不入 GDI+ 的抗锯齿路径，
        // 16px 下笔画能落在整像素上，边缘不会糊成一圈灰边。
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFontW(int h, int w, int esc, int orient, int weight, uint italic,
            uint underline, uint strike, uint charset, uint outPrec, uint clipPrec, uint quality, uint pitch, string face);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        static extern bool TextOutW(IntPtr hdc, int x, int y, string s, int len);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] static extern int SetBkMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")] static extern uint SetTextColor(IntPtr hdc, uint color);
        [DllImport("gdi32.dll")] static extern bool GdiFlush();

        void SetIcon(int pct)
        {
            // 按托盘真实尺寸直接绘制（不再 32px 画完由系统缩回，避免数字被降采样糊掉）
            int px = SystemInformation.SmallIconSize.Width;
            if (px <= 0) px = 16;
            bool light = TaskbarStrip.ThemeLight();
            int state = pct < 0 ? -1 : pct <= 15 ? 0 : 1;
            if (state == iconState && px == iconPx && light == iconLight && tray.Icon != null) return;
            iconState = state; iconPx = px; iconLight = light;

            var old = tray.Icon;
            using (var bmp = new Bitmap(px, px, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.None;
                    g.Clear(Color.Transparent);

                    // 造型照搬 Wireless Device Battery：鼠标字形 + 单色前景，只有低电量才变红
                    Color fg = pct < 0 ? Color.FromArgb(150, 150, 150)
                             : pct <= 15 ? (light ? Color.FromArgb(196, 30, 40) : Color.FromArgb(255, 90, 90))
                                         : (light ? Color.Black : Color.White);
                    int gw = 0, gh = 0;
                    byte[] gm = TextMaskCached(GlyphMouse, Math.Max(8, (int)Math.Round(px * 0.88)), IconFace, 400, out gw, out gh);
                    if (gm != null && gw > 0)
                        BlendMask(g, gm, gw, gh, (px - gw) / 2, (px - gh) / 2, fg);
                }
                IntPtr h = bmp.GetHicon();
                tray.Icon = Icon.FromHandle(h);
                if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
                hIcon = h;
            }
            if (old != null) old.Dispose();
        }

        // 以「字符高度」栅格化文本，返回裁到墨迹范围的灰度覆盖率蒙版
        internal static byte[] TextMask(string s, int charH, out int mw, out int mh)
        {
            return TextMask(s, charH, "Segoe UI", 700, out mw, out mh);
        }

        internal static byte[] TextMask(string s, int charH, string face, int weight, out int mw, out int mh)
        {
            mw = mh = 0;
            IntPtr hf = CreateFontW(-charH, 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 4 /*ANTIALIASED*/, 0, face);
            if (hf == IntPtr.Zero) return null;
            int w = Math.Max(64, charH * s.Length + 16), h = charH * 2 + 8;
            var buf = new byte[w * h * 4];
            try
            {
                using (var tmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(tmp))
                    {
                        g.Clear(Color.Black);
                        IntPtr hdc = g.GetHdc();
                        IntPtr oldFont = SelectObject(hdc, hf);
                        SetBkMode(hdc, 1);                    // TRANSPARENT
                        SetTextColor(hdc, 0x00FFFFFF);
                        TextOutW(hdc, 4, 4, s, s.Length);
                        GdiFlush();
                        SelectObject(hdc, oldFont);
                        g.ReleaseHdc(hdc);
                    }
                    var bd = tmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try { Marshal.Copy(bd.Scan0, buf, 0, buf.Length); }
                    finally { tmp.UnlockBits(bd); }
                }

                int x0 = w, y0 = h, x1 = -1, y1 = -1;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int i = (y * w + x) * 4;
                        if (buf[i] + buf[i + 1] + buf[i + 2] > 24)
                        {
                            if (x < x0) x0 = x;
                            if (x > x1) x1 = x;
                            if (y < y0) y0 = y;
                            if (y > y1) y1 = y;
                        }
                    }
                if (x1 < 0) return null;

                mw = x1 - x0 + 1;
                mh = y1 - y0 + 1;
                var mask = new byte[mw * mh];
                for (int y = 0; y < mh; y++)
                    for (int x = 0; x < mw; x++)
                    {
                        int i = ((y + y0) * w + x + x0) * 4;
                        mask[y * mw + x] = (byte)((buf[i] + buf[i + 1] + buf[i + 2]) / 3);
                    }
                return mask;
            }
            finally { DeleteObject(hf); }
        }

        // 系统图标字体：Win11 用 Segoe Fluent Icons，Win10 回退 Segoe MDL2 Assets
        internal const string GlyphMouse = "\uE962";    // Mouse（与 Wireless Device Battery 同款码位）
        internal const string GlyphDevice = "\uE772";   // 通用外设（兜底）
        internal const string GlyphBolt = "\uE945";     // 充电闪电
        static string iconFace;

        internal static string IconFace
        {
            get
            {
                if (iconFace != null) return iconFace;
                int w, h;
                iconFace = (TextMask(GlyphMouse, 24, "Segoe Fluent Icons", 400, out w, out h) != null && w > 0)
                    ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
                return iconFace;
            }
        }

        // 正文无衬线字体：Win11 优先 Segoe UI Variable Text（小字号更清晰），否则 Segoe UI
        static string textFace;

        internal static string TextFace
        {
            get
            {
                if (textFace != null) return textFace;
                textFace = "Segoe UI";
                try
                {
                    using (var fonts = new InstalledFontCollection())
                        foreach (var f in fonts.Families)
                            if (string.Equals(f.Name, "Segoe UI Variable Text", StringComparison.OrdinalIgnoreCase))
                            { textFace = f.Name; break; }
                }
                catch { }
                return textFace;
            }
        }

        // 蒙版缓存：文字内容与字号几乎不变，避免每次重绘都新建字体、位图并做一次全量拷贝
        class MaskEntry { public byte[] Data; public int W, H; }
        static readonly Dictionary<string, MaskEntry> maskCache = new Dictionary<string, MaskEntry>();

        internal static byte[] TextMaskCached(string s, int charH, string face, int weight, out int mw, out int mh)
        {
            string key = face + "|" + weight + "|" + charH + "|" + s;
            MaskEntry e;
            if (maskCache.TryGetValue(key, out e)) { mw = e.W; mh = e.H; return e.Data; }
            byte[] m = TextMask(s, charH, face, weight, out mw, out mh);
            if (m != null)
            {
                if (maskCache.Count > 128) maskCache.Clear();
                maskCache[key] = new MaskEntry { Data = m, W = mw, H = mh };
            }
            return m;
        }

        // 把灰度蒙版按指定颜色合成到图标上
        internal static void BlendMask(Graphics g, byte[] mask, int mw, int mh, int x, int y, Color c)
        {
            using (var mb = new Bitmap(mw, mh, PixelFormat.Format32bppArgb))
            {
                var bd = mb.LockBits(new Rectangle(0, 0, mw, mh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                var buf = new byte[mw * mh * 4];
                for (int i = 0; i < mask.Length; i++)
                {
                    buf[i * 4] = c.B;
                    buf[i * 4 + 1] = c.G;
                    buf[i * 4 + 2] = c.R;
                    buf[i * 4 + 3] = mask[i];
                }
                Marshal.Copy(buf, 0, bd.Scan0, buf.Length);
                mb.UnlockBits(bd);
                g.DrawImageUnscaled(mb, x, y);
            }
        }

        internal static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        void ExitApp()
        {
            if (busy) { exitRequested = true; return; }
            timer.Stop();
            devTimer.Stop();
            topTimer.Stop();
            promoteTimer.Stop();
            host.MouseInput = null;
            active.Stop();
            try { BatteryTrend.Flush(); } catch { }   // 退出前把未落盘的电量采样写掉
            tray.Visible = false;
            tray.Dispose();
            if (strip != null) { try { strip.Dispose(); } catch { } strip = null; }
            if (hIcon != IntPtr.Zero) { DestroyIcon(hIcon); hIcon = IntPtr.Zero; }
            host.Dispose();
            ExitThread();
        }

        // 启动「头像设置」小工具（与托盘同目录）
        void OpenSetup()
        {
            try
            {
                string exe = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "AvatarSetup.exe");
                if (File.Exists(exe)) System.Diagnostics.Process.Start(exe);
                else tray.ShowBalloonTip(3000, "mouseTOOLmrpt", "未找到 AvatarSetup.exe", ToolTipIcon.Warning);
            }
            catch { }
        }
    }

    // ===== 任务栏小条：贴在通知区域左侧，显示「鼠标 + 百分比」 =====
    // 分层窗口（UpdateLayeredWindow）自绘，per-pixel alpha；不抢焦点、不进 Alt+Tab。
    class TaskbarStrip : Form
    {
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int Cx, Cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string win);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string win);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref POINT dst,
            ref SIZE size, IntPtr srcDc, ref POINT src, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

        const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x8000000, WS_EX_TOPMOST = 0x8;
        const int WS_EX_TRANSPARENT = 0x20;
        const int ULW_ALPHA = 2, AC_SRC_ALPHA = 1;
        IntPtr shell, notify;
        int showLevel, lastLevel, lastRight, lastTop, lastHeight;
        bool charging, lastCharging, lastLight, painted;
        float lastScale;

        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint command);

        bool AboveTaskbar()
        {
            // 短距离检查相对层级。已在任务栏上方时不再每秒强制调整两次窗口顺序。
            IntPtr next = Handle;
            for (int i = 0; i < 12; i++)
            {
                next = GetWindow(next, 2);   // GW_HWNDNEXT
                if (next == IntPtr.Zero) break;
                if (next == shell) return true;
            }
            return false;
        }

        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;

        // 重新压到最上层：资源管理器刷新或其他置顶窗口出现后，小条可能被盖住。
        // 两步都要做：HWND_TOPMOST 回到 topmost 带，HWND_TOP 在同一带内抬到最前
        void EnsureTopmost()
        {
            try
            {
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            catch { }
        }

        public TaskbarStrip()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Size = new Size(1, 1);
            IntPtr _ = Handle;   // 提前建句柄，扩展样式才会在创建时生效
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TRANSPARENT;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        // 任务栏当前是浅色还是深色（决定小条文字用深色还是浅色）；10 秒缓存，避免每次刷新都读注册表
        static bool themeLight;
        static DateTime themeAt = DateTime.MinValue;

        internal static bool ThemeLight()
        {
            if ((DateTime.Now - themeAt).TotalSeconds < 10) return themeLight;
            themeAt = DateTime.Now;
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("SystemUsesLightTheme");
                    themeLight = v != null && Convert.ToInt32(v) != 0;
                }
            }
            catch { themeLight = false; }
            return themeLight;
        }

        public void Apply(int level, bool isCharging)
        {
            showLevel = level;
            charging = isCharging;
            CheckPosition();
        }

        public void CheckPosition()
        {
            try
            {
                RECT bar;
                if (shell == IntPtr.Zero || !GetWindowRect(shell, out bar))
                {
                    shell = FindWindow("Shell_TrayWnd", null);
                    notify = IntPtr.Zero;
                    painted = false;
                    if (shell == IntPtr.Zero || !GetWindowRect(shell, out bar)) { if (Visible) Hide(); return; }
                }
                int barH = bar.Bottom - bar.Top, barW = bar.Right - bar.Left;
                if (barH < 24 || barW < barH || bar.Top >= Screen.PrimaryScreen.Bounds.Bottom - 2)
                {
                    if (Visible) Hide();
                    return;
                }

                RECT nr;
                int right;
                if (notify == IntPtr.Zero) notify = FindWindowEx(shell, IntPtr.Zero, "TrayNotifyWnd", null);
                if (notify != IntPtr.Zero && GetWindowRect(notify, out nr) && nr.Right > nr.Left)
                    right = nr.Left - 6;
                else { notify = IntPtr.Zero; right = bar.Right - 240; }

                bool light = ThemeLight();
                float s = Ui.Scale <= 0 ? 1f : Ui.Scale;
                if (painted && Visible && lastLevel == showLevel && lastCharging == charging &&
                    lastLight == light && lastScale == s && lastRight == right && lastTop == bar.Top && lastHeight == barH)
                {
                    if (!AboveTaskbar()) EnsureTopmost();
                    return;
                }
                bool noBatOnly = showLevel == -3;
                bool low = showLevel >= 0 && !charging && showLevel <= 15;
                Color fg = light ? Color.Black : Color.White;
                Color txt = low ? (light ? Color.FromArgb(196, 30, 40) : Color.FromArgb(255, 90, 90)) : fg;
                Color boltColor = light ? Color.FromArgb(0, 120, 212) : Color.FromArgb(96, 205, 255);

                int pad = (int)Math.Round(8 * s), gap = (int)Math.Round(5 * s), boltGap = (int)Math.Round(2 * s);
                int gw = 0, gh = 0, tw = 0, th = 0, bw = 0, bh2 = 0;
                byte[] gm = TrayApp.TextMaskCached(TrayApp.GlyphMouse, (int)Math.Round(16 * s), TrayApp.IconFace, 400, out gw, out gh);
                string label = noBatOnly ? "有线" : (showLevel < 0 ? "?" : showLevel + "%");
                byte[] tm2 = TrayApp.TextMaskCached(label, (int)Math.Round(13 * s), TrayApp.TextFace, 400, out tw, out th);
                byte[] bm = charging ? TrayApp.TextMaskCached(TrayApp.GlyphBolt, (int)Math.Round(11 * s), TrayApp.IconFace, 400, out bw, out bh2) : null;
                if (gm == null || tm2 == null) { painted = false; if (Visible) Hide(); return; }

                int w = pad + gw + gap + tw + (bm != null ? boltGap + bw : 0) + pad;
                int h = barH;

                using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.Clear(Color.Transparent);
                        TrayApp.BlendMask(g, gm, gw, gh, pad, (h - gh) / 2, fg);
                        int tx = pad + gw + gap;
                        TrayApp.BlendMask(g, tm2, tw, th, tx, (h - th) / 2, txt);
                        if (bm != null)
                            TrayApp.BlendMask(g, bm, bw, bh2, tx + tw + boltGap, (h - bh2) / 2, boltColor);
                    }
                    painted = Commit(bmp, right - w, bar.Top);
                    lastLevel = showLevel; lastCharging = charging; lastLight = light; lastScale = s;
                    lastRight = right; lastTop = bar.Top; lastHeight = h;
                }
            }
            catch (Exception ex) { try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "strip-error.log"), DateTime.Now.ToString("HH:mm:ss") + " " + ex + "\r\n"); } catch { } }
        }

        // 把整块位图提交给分层窗口
        bool Commit(Bitmap bmp, int x, int y)
        {
            if (!Visible) Show();
            IntPtr screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return false;
            IntPtr mem = IntPtr.Zero, hb = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                mem = CreateCompatibleDC(screen);
                if (mem == IntPtr.Zero) return false;
                hb = bmp.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(mem, hb);
                var size = new SIZE { Cx = bmp.Width, Cy = bmp.Height };
                var src = new POINT();
                var dst = new POINT { X = x, Y = y };
                var bf = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
                if (!UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref bf, ULW_ALPHA)) return false;
                EnsureTopmost();
                return true;
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(mem, old);
                if (hb != IntPtr.Zero) DeleteObject(hb);
                if (mem != IntPtr.Zero) DeleteDC(mem);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    static class Program
    {
        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

        internal static string DpiReading(DeviceInfo d, string unit)
        {
            int mode = DpiModes.RatioMode(d);
            string axes = d.DpiY > 0 && d.DpiY != d.Dpi ? "x" + d.DpiY : "";
            string label = DpiModes.Label(mode);
            if (mode == DpiModes.SuperLowY)
                label += " +" + DpiGainProfile.Percent.ToString("0.00", CultureInfo.InvariantCulture) + "%";
            return d.Dpi + axes + unit + (mode == 0 ? "" : "(" + label + "匹配)");
        }

        [STAThread]
        static void Main(string[] args)
        {
            Ui.Init();   // 先声明 DPI 感知，再创建任何窗口

            if (args.Length > 0 && args[0] == "--log")
            {
                AttachConsole(-1);
                for (int i = 0; i < 3; i++)
                {
                    int t0 = Environment.TickCount;
                    var list = Reader.ReadAll();
                    Console.WriteLine(string.Format("第{0}次: 总 {1}ms  枚举 {2}  雷蛇 {3}  ATK {4}  达摩鲨 {5}  设备 {6}",
                        i + 1, Environment.TickCount - t0, Reader.MsEnum, Reader.MsRazer, Reader.MsAtk, Reader.MsDarmo, list.Count));
                    foreach (var d in list)
                        Console.WriteLine("   " + d.Kind + " " + d.Name + "  " + (!d.Ok ? d.OfflineLabel : Reader.IsNoBattery(d) ? "有线" : d.Level + "%")
                            + "  dpi=" + DpiReading(d, ""));
                }
                Console.Out.Flush();
                return;
            }

            if (args.Length > 0 && args[0] == "--cli")
            {
                AttachConsole(-1);
                var list = Reader.ReadAll();
                if (list.Count == 0) { Console.WriteLine("未检测到受支持的鼠标（ATK / Razer / 达摩鲨）"); Console.Out.Flush(); return; }
                foreach (var d in list)
                {
                    if (d.Unknown) { Console.WriteLine("[Mouse] 我的鼠标  未识别  " + d.HwId + "  只读"); continue; }
                    if (!d.Ok) { Console.WriteLine(string.Format("[{0}] {1}  {2}  {3}", d.Kind, d.Name, d.Link, d.OfflineLabel)); continue; }
                    string extra = d.Rate > 0 ? " " + d.Rate + "Hz" : "";
                    if (d.Kind == "ATK" && d.SensorMode >= 0) extra += "  sensor=0x" + d.SensorMode.ToString("X2");
                    if (d.Kind == "ATK" && d.MotionSync >= 0) extra += "  motion=" + d.MotionSync;
                    if (d.Kind == "Scyrox")
                    {
                        if (d.SensorMode == 1) extra += "  赛场模式";
                        if (d.K20 == 1) extra += " 20kFps+";
                        if (d.MotionSync >= 0) extra += "  motion=" + d.MotionSync;
                    }
                    if ((d.Kind == "ATK" || d.Kind == "Scyrox" || d.Kind == "Darmo") && d.SleepSec >= 0)
                        extra += "  sleep=" + (d.Kind == "Darmo" ? Reader.DarmoSleepLabel(d.SleepSec) : d.SleepSec + "s");
                    if (d.Kind == "Darmo")
                    {
                        int dm = Reader.DarmoMode(d);
                        extra += "  motion=" + d.MotionSync + "  mode=" + (dm == 2 ? "超频电竞" : dm == 1 ? "电竞模式" : dm == 0 ? "关闭" : "?");
                    }
                    if (d.Dpi > 0) extra += "  " + DpiReading(d, "dpi");
                    if (!string.IsNullOrEmpty(d.Firmware)) extra += "  fw " + d.Firmware;
                    if (d.DpiOffset >= -20 && d.DpiOffset <= 20)
                        extra += "  offset" + (d.DpiOffset >= 0 ? "+" + d.DpiOffset : d.DpiOffset.ToString());
                    var fc = BatteryTrend.Forecast(d);
                    if (fc.Has) extra += string.Format("  预计{0:0.#}h", fc.Min);
                    bool noBat = Reader.IsNoBattery(d);
                    Console.WriteLine(string.Format("[{0}] {1}  {2}{3}  {4}  {5}", d.Kind, d.Name, d.Link, extra,
                        noBat ? "有线" : d.Level + "%", noBat ? "无电池直供" : (d.Charge != 0 ? "充电中" : "未充电")));
                }
                Console.Out.Flush();
                return;
            }

            bool showPanel = args.Length > 0 && args[0] == "--show";
            bool createdNew;
            using (var mutex = new Mutex(true, "MouseBatteryTray_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    if (args.Length > 0 && args[0] == "--startup") return;
                    if (showPanel && PanelLaunch.TryShowExisting()) return;
#if UI_PREVIEW || BETA_BUILD
                    MessageBox.Show("已有 mouseTOOLmrpt 正在运行。\n请单击托盘图标打开面板。如需切换版本，请先从托盘退出旧版。",
                        "mouseTOOLmrpt " + ReleaseCheck.PreviewTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
#else
                    if (showPanel) MessageBox.Show("请单击托盘图标打开面板。如需切换版本，请先从托盘退出旧版。", "mouseTOOLmrpt");
#endif
                    return;
                }
                // 常驻工具让出调度优先级：全屏游戏满载时，本程序只在系统有空闲时运行
                try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal; } catch { }
                try { BatteryTrend.Preload(); } catch { }   // 窗口出现前读完历史，避免首次刷新时卡一下
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp(showPanel));
            }
        }
    }
}
