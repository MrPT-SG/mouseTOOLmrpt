using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

namespace mouseTOOLmrpt
{
    // 使用模拟设备和本地回调，不显示窗口、不读写 HID、不修改 Windows 指针速度。
    internal static class PopupInteractionTests
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        static int checks;
        static long latestLiveCompletion;
        static void Check(bool condition, string label)
        {
            if (!condition)
            {
                Console.Error.WriteLine("FAILED: " + label);
                throw new InvalidOperationException(label);
            }
            checks++;
        }
        static T Field<T>(PopupForm form, string name)
        {
            return (T)typeof(PopupForm).GetField(name, Private).GetValue(form);
        }
        static void Set(PopupForm form, string name, object value)
        {
            typeof(PopupForm).GetField(name, Private).SetValue(form, value);
        }
        static object Call(PopupForm form, string name, params object[] args)
        {
            return typeof(PopupForm).GetMethod(name, Private).Invoke(form, args);
        }
        static DeviceInfo Device(string kind)
        {
            return new DeviceInfo { Kind = kind, Name = kind == "Razer" ? "Razer Viper V4 Pro" :
                kind == "ATK" ? "ATK A9 Air+" : "Scyrox V12 M", Id = kind, Path = kind,
                Key = kind == "Razer" ? "razer" : kind == "ATK" ? "a9" : "v12m",
                HwId = kind == "Razer" ? "1532:00e6" : kind == "ATK" ? "atk:01361e" : "395a:0006",
                FeatLen = (ushort)(kind == "Razer" ? 90 : 0), Ok = true, Level = 82,
                WriteCaps = "rate,dpi,sensor,motion,sleep", AtkMotionInterface = kind == "ATK",
                Dpi = 808, DpiY = 808, Slot = 1, DpiIndependent = kind == "Scyrox" ? 0 : -1,
                ScyroxNormalDpi = kind == "Scyrox" ? 808 : 0,
                Rate = 4000, SleepSec = 60, SensorMode = 1, MotionSync = 1, K20 = 1,
                Firmware = kind == "Razer" ? "v1.00" : "", Link = "无线" };
        }
        static Bitmap Paint(PopupForm form)
        {
            var bitmap = new Bitmap(form.ClientSize.Width, form.ClientSize.Height);
            using (var g = Graphics.FromImage(bitmap))
            using (var e = new PaintEventArgs(g, form.ClientRectangle))
            {
                g.Clear(form.BackColor);
                Call(form, "OnPaint", e);
            }
            return bitmap;
        }
        static void Repaint(PopupForm form) { using (var bmp = Paint(form)) { } }
        static IList AvatarCache(PopupForm form)
        {
            return (IList)typeof(PopupForm).GetField("avatarRenderCache", Private).GetValue(form);
        }
        static Bitmap CachedBitmap(object entry)
        {
            return (Bitmap)entry.GetType().GetField("Bitmap", Private).GetValue(entry);
        }
        static bool IsDisposed(Bitmap bitmap)
        {
            try { bitmap.GetPixel(0, 0); return false; }
            catch (ArgumentException) { return true; }
            catch (ObjectDisposedException) { return true; }
        }
        static void AvatarCaching(float scale)
        {
            float oldScale = Ui.Scale;
            int oldCircle = Avatars.CircleSize;
            Ui.Scale = scale;
            try
            {
                using (var first = new Bitmap(180, 120))
                using (var second = new Bitmap(240, 160))
                using (var form = new PopupForm(false))
                {
                    first.SetPixel(20, 20, Color.Red);
                    second.SetPixel(30, 30, Color.Blue);
                    var device = Device("Razer");
                    device.Avatar = first;
                    form.Devices.Add(device);
                    form.Relayout();
                    Repaint(form);
                    IList cache = AvatarCache(form);
                    Check(cache.Count == 1, "First paint creates one popup avatar thumbnail");
                    Bitmap initial = CachedBitmap(cache[0]);
                    int expected = (int)Math.Round(Avatars.CircleSize * Ui.Scale);
                    Check(initial.Width == expected && initial.Height == expected,
                        "Avatar thumbnail uses physical display size");
                    Repaint(form);
                    Check(cache.Count == 1 && Object.ReferenceEquals(initial, CachedBitmap(cache[0])),
                        "Repeated paint reuses avatar thumbnail");

                    device.Avatar = second;
                    Repaint(form);
                    Check(cache.Count == 1 && !Object.ReferenceEquals(initial, CachedBitmap(cache[0])) &&
                        IsDisposed(initial), "Replacing avatar releases the old thumbnail");
                    Bitmap replaced = CachedBitmap(cache[0]);

                    Avatars.CircleSize += 4;
                    Repaint(form);
                    Check(cache.Count == 1 && CachedBitmap(cache[0]).Width ==
                        (int)Math.Round(Avatars.CircleSize * Ui.Scale) && IsDisposed(replaced),
                        "Changing avatar size replaces and releases the thumbnail");
                    Bitmap resized = CachedBitmap(cache[0]);

                    device.Avatar = null;
                    Repaint(form);
                    Check(cache.Count == 0 && IsDisposed(resized),
                        "Removing avatar releases its thumbnail");
                    device.Avatar = first;
                    Repaint(form);
                    Bitmap onClose = CachedBitmap(cache[0]);
                    form.Dispose();
                    Check(IsDisposed(onClose) && cache.Count == 0,
                        "Closing popup releases cached avatar thumbnails");
                }
            }
            finally { Ui.Scale = oldScale; Avatars.CircleSize = oldCircle; }
        }
        static Point Center(Rectangle rect)
        {
            return new Point((int)Math.Round((rect.X + rect.Width / 2) * Ui.Scale),
                (int)Math.Round((rect.Y + rect.Height / 2) * Ui.Scale));
        }
        static void Mouse(PopupForm form, string method, Rectangle rect)
        {
            Point p = Center(rect);
            Call(form, method, new MouseEventArgs(MouseButtons.Left, method == "OnMouseDoubleClick" ? 2 : 1, p.X, p.Y, 0));
        }
        static Rectangle Meta(PopupForm form, DeviceInfo d, int kind)
        {
            var devices = Field<List<DeviceInfo>>(form, "metaDevs");
            var kinds = Field<List<int>>(form, "metaKinds");
            for (int i = 0; i < devices.Count; i++)
                if (devices[i] == d && kinds[i] == kind) return Field<List<Rectangle>>(form, "metaRects")[i];
            throw new InvalidOperationException("Missing setting hit area");
        }
        static void FinishFrame(PopupForm form, int elapsed)
        {
            Set(form, "animStart", Field<Stopwatch>(form, "motionClock").ElapsedMilliseconds - elapsed);
            Call(form, "AnimTick");
        }
        static void Motion(float scale)
        {
            Ui.Scale = scale;
            using (var form = new PopupForm())
            {
                Check(Field<bool>(form, "animationsEnabled"), "Default popup animates regardless of Windows menu animation");
                form.Devices.Add(Device("Razer")); form.Relayout();
                var wa = Screen.PrimaryScreen.WorkingArea;
                form.Location = new Point(wa.Right - form.Width - 8, wa.Bottom - form.Height);
                Rectangle original = form.Bounds;
                int expandedH = Field<int>(form, "logicalH") + 156;
                Point target = (Point)Call(form, "LocationFor", expandedH, original.Location);
                var expanded = new Rectangle(target, new Size(original.Width, (int)Math.Round(expandedH * scale)));
                Call(form, "StartMotion", expanded, expandedH);
                Check(form.Bounds == original, "Expansion must start without moving");
                Check(Field<System.Windows.Forms.Timer>(form, "anim").Enabled, "Animation starts");
                FinishFrame(form, 65);
                Rectangle middle = form.Bounds;
                Check(middle.Top < original.Top && middle.Top > expanded.Top, "Intermediate Y");
                Check(middle.Height > original.Height && middle.Height < expanded.Height, "Intermediate height");
                Check(middle.Bottom == wa.Bottom, "Bottom stays anchored");
                Call(form, "StartMotion", original, (int)Math.Round(original.Height / scale));
                Check(form.Bounds == middle, "Reverse without jumping");
                FinishFrame(form, 70);
                Check(form.Top > middle.Top && form.Top < original.Top, "Reverse Y");
                Check(form.Bottom == original.Bottom, "Reverse bottom stays anchored");
                FinishFrame(form, 260);
                Check(form.Bounds == original, "Exact original bounds");
                Check(!Field<System.Windows.Forms.Timer>(form, "anim").Enabled, "Animation stops");
                for (int i = 0; i < 50; i++)
                {
                    Call(form, "StartMotion", expanded, expandedH);
                    FinishFrame(form, 30);
                    Rectangle interrupted = form.Bounds;
                    Call(form, "StartMotion", original, (int)Math.Round(original.Height / scale));
                    Check(form.Bounds == interrupted, "Rapid reversal starts at current frame");
                    FinishFrame(form, 260);
                    Check(form.Bounds == original && !Field<System.Windows.Forms.Timer>(form, "anim").Enabled,
                        "Rapid reversal finishes and stops");
                }
                for (int t = 0; t <= 160; t++)
                {
                    Rectangle frame = PopupForm.MotionBounds(original, expanded, t / 160.0);
                    Check(frame.Bottom == original.Bottom && wa.Contains(frame), "Interpolated frame within screen");
                }
                Check(PopupForm.MotionBounds(original, expanded, -1) == original, "Clamp negative progress");
                Check(PopupForm.MotionBounds(original, expanded, 2) == expanded, "Clamp excess progress");
                Check(!form.Visible, "No visible test window");
            }
            using (var form = new PopupForm(false))
            {
                form.Devices.Add(Device("Razer")); form.Relayout(); Repaint(form);
                Mouse(form, "OnMouseClick", Meta(form, form.Devices[0], 8));
                Check(!Field<System.Windows.Forms.Timer>(form, "anim").Enabled, "Reduced motion stays idle");
                form.Collapse();
                Check(!Field<System.Windows.Forms.Timer>(form, "anim").Enabled, "Reduced motion collapse stays idle");
            }
        }
        static void Feedback()
        {
            long now = 100;
            var feedback = new SettingFeedback(() => now);
            var a = Device("ATK"); var b = Device("Razer");
            Check(feedback.Get(a) == null && feedback.NextExpiry == 0, "Initial feedback idle");
            feedback.Begin(a);
            Check(feedback.Get(a).Status == SettingFeedback.State.Pending && feedback.NextExpiry == 0, "Pending has no ticking timer");
            Check(feedback.Get(b) == null, "Feedback targets one device");
            feedback.Complete(a, true);
            Check(feedback.Get(a).Status == SettingFeedback.State.Confirmed &&
                feedback.Get(a).Text == "已更改" && feedback.NextExpiry == 800, "Updated feedback and short expiry");
            now += 799;
            Check(feedback.Get(a) != null && feedback.NextExpiry == 1, "Success remains until deadline");
            now++;
            Check(feedback.Get(a) == null && feedback.NextExpiry == 0, "Success expires");
            feedback.Complete(a, false);
            now += 100000;
            Check(feedback.Get(a).Status == SettingFeedback.State.Unconfirmed && feedback.NextExpiry == 0, "Warning persists without a timer");
            feedback.Begin(b); feedback.Complete(b, true);
            now += 800;
            Check(feedback.NextExpiry == 0, "Removed device cannot leave expiry timer spinning");
            Check(feedback.Get(a) != null, "Another device success preserves warning");
            feedback.Begin(a);
            Check(feedback.Get(a).Status == SettingFeedback.State.Pending, "New attempt replaces warning");
            var copy = Device("ATK"); copy.Path = "replacement-interface";
            Check(feedback.Get(copy).Status == SettingFeedback.State.Pending, "Feedback survives interface changes");
        }
        // 直接重放 V12 M 25.25 的三个 DPI 回包，保留原校验字节。
        static byte[] V12Report(byte sum, params byte[] prefix)
        {
            var report = new byte[64];
            Array.Copy(prefix, report, prefix.Length);
            report[63] = sum;
            return report;
        }
        static void ScyroxDpiMenu(float scale)
        {
            Ui.Scale = scale;
            var dpi = V12Report(0x4F, 8, 0x0B, 0, 0, 1, 2, 0x28, 3, 0x20, 3, 0x40, 6, 0x80, 0x0C, 0, 0x19);
            var xy = V12Report(0x59, 8, 0x23, 0, 2, 1, 0x20, 3, 0x67, 3, 0x28, 3, 0x70, 3);
            var flags = V12Report(0x35, 8, 0x25, 0, 5, 1, 1, 1, 0, 0);
            Reader.ScyroxDpiState state;
            Check(Reader.TryDecodeScyroxDpiState(dpi, xy, flags, out state), "V12 M captured DPI reports");
            var device = Device("Scyrox");
            state.ApplyTo(device);
            Check(device.Slot == 2 && device.Dpi == 808 && device.DpiY == 880 &&
                device.ScyroxNormalDpi == 800 && device.DpiIndependent == 1, "V12 M effective axes");
            using (var form = new PopupForm(false))
            {
                int writes = 0;
                form.DpiModePickAction = (d, mode) => writes++;
                form.Devices.Add(device); form.Relayout(); Repaint(form);
                var hit = Meta(form, device, 8);
                Mouse(form, "OnMouseMove", hit);
                Check(form.Cursor == Cursors.Hand, "V12 M DPI is clickable");
                Mouse(form, "OnMouseClick", hit); Repaint(form);
                Check(Field<int>(form, "pickKind") == 8 && Field<string>(form, "pickPath") == device.Path &&
                    Field<List<int>>(form, "optVals").SequenceEqual(new[] { DpiModes.Normal, DpiModes.Stretch43,
                        DpiModes.Stretch1610, DpiModes.SuperLowY, DpiModes.ConfigureGain }), "V12 M opens DPI options");
                Mouse(form, "OnMouseClick", Meta(form, device, 8));
                Check(Field<int>(form, "pickKind") == 0 && writes == 0, "V12 M open and close without writing");
            }
        }
        static void Interactions(float scale, string images)
        {
            Ui.Scale = scale;
            long now = 100;
            var feedback = new SettingFeedback(() => now);
            using (var form = new PopupForm(false))
            {
                foreach (string kind in new[] { "Razer", "ATK", "Scyrox" }) form.Devices.Add(Device(kind));
                if (images != null) Avatars.Apply(form.Devices);
                form.Relayout(); form.SetFeedback(feedback); Repaint(form);
                var tools = new List<ProcessStartInfo>();
                form.ToolAction = tools.Add;
                Rectangle viperLink = Meta(form, form.Devices[0], 11);
                Check(viperLink.Width > 0 && !viperLink.IntersectsWith(Meta(form, form.Devices[0], 8)),
                    "Viper V4 Pro tool and DPI hit areas are separate");
                Check(Field<List<int>>(form, "metaKinds").Count(k => k == 11) == 1,
                    "Tool appears only in Viper entry");
                Mouse(form, "OnMouseClick", viperLink);
                Check(tools.Count == 0 && Field<int>(form, "pickKind") == 0, "Single click cannot launch tool");
                Point linkCenter = Center(viperLink);
                Call(form, "OnMouseDoubleClick", new MouseEventArgs(MouseButtons.Right, 2, linkCenter.X, linkCenter.Y, 0));
                form.SetActivity("设置中");
                Mouse(form, "OnMouseDoubleClick", viperLink);
                Check(tools.Count == 0, "Right click or busy double click cannot launch tool");
                form.SetActivity("");
                Mouse(form, "OnMouseDoubleClick", viperLink);
                Check(tools.Count == 1 && tools[0].FileName == Path.Combine(Application.StartupPath, "ViperConfig4", "ViperConfig4.exe")
                    && tools[0].Arguments == "" && tools[0].Verb == "", "Double click starts only the local client");
                form.Devices[0].HwId = "1532:00E5";
                form.Relayout(); Repaint(form);
                Mouse(form, "OnMouseDoubleClick", Meta(form, form.Devices[0], 11));
                Check(tools.Count == 2 && tools[1].FileName == tools[0].FileName, "Same tool for wired Viper V4 Pro");
                form.Devices[0].HwId = "1532:0001";
                form.Relayout(); Repaint(form);
                Check(!Field<List<int>>(form, "metaKinds").Contains(11), "Other Razer devices with a Viper name have no tool");
                form.Devices[0].HwId = "1532:00e6";
                form.Relayout(); Repaint(form);
                var a = form.Devices[1];
                Rectangle dpi = Meta(form, a, 8);
                using (var normal = Paint(form))
                {
                    Mouse(form, "OnMouseMove", dpi);
                    using (var hover = Paint(form))
                    {
                        var p = Center(new Rectangle(dpi.Left + 1, dpi.Top + 1, 2, 2));
                        Check(normal.GetPixel(p.X, p.Y) != hover.GetPixel(p.X, p.Y), "Hover background visible");
                        if (images != null) hover.Save(Path.Combine(images, "hover.png"), ImageFormat.Png);
                    }
                }
                Check(form.Cursor == Cursors.Hand, "Setting has hand cursor");
                Check(Field<ToolTip>(form, "hoverTip").GetToolTip(form) == "", "No extra setting tooltip");
                Mouse(form, "OnMouseClick", dpi); Repaint(form);
                Check(Field<int>(form, "pickKind") == 8, "DPI menu opens");
                if (images != null) using (var bmp = Paint(form)) bmp.Save(Path.Combine(images, "menu.png"), ImageFormat.Png);
                int writes = 0;
                form.DpiModePickAction = (d, mode) => writes++;
                var staleOption = Field<List<Rectangle>>(form, "optRects")[1];
                feedback.Begin(a); form.SetFeedback(feedback); form.SetActivity("设置中");
                Check(Field<int>(form, "pickKind") == 0 && Field<List<Rectangle>>(form, "optRects").Count == 0,
                    "Busy collapses menu and removes stale options");
                Mouse(form, "OnMouseClick", staleOption);
                Repaint(form); Mouse(form, "OnMouseMove", Meta(form, a, 8));
                Check(form.Cursor == Cursors.Default, "Busy setting has default cursor");
                Mouse(form, "OnMouseClick", Meta(form, a, 8));
                Check(Field<int>(form, "pickKind") == 0 && writes == 0, "Busy setting cannot open or submit");
                Check(Field<System.Windows.Forms.Timer>(form, "feedbackTimer").Enabled == false, "Pending feedback uses no animation timer");
                if (images != null) using (var bmp = Paint(form)) bmp.Save(Path.Combine(images, "pending.png"), ImageFormat.Png);
                form.SetActivity(""); feedback.Complete(a, true); form.SetFeedback(feedback); Repaint(form);
                Check(Field<System.Windows.Forms.Timer>(form, "feedbackTimer").Enabled, "Success gets one expiry timer");
                if (images != null) using (var bmp = Paint(form)) bmp.Save(Path.Combine(images, "confirmed.png"), ImageFormat.Png);
                now += 800; Call(form, "RefreshFeedback");
                Check(!Field<System.Windows.Forms.Timer>(form, "feedbackTimer").Enabled, "Expiry timer stops");
                feedback.Complete(a, false); form.SetFeedback(feedback); Repaint(form);
                Check(!Field<System.Windows.Forms.Timer>(form, "feedbackTimer").Enabled, "Warning timer stays off");
                if (images != null) using (var bmp = Paint(form)) bmp.Save(Path.Combine(images, "warning.png"), ImageFormat.Png);
                Mouse(form, "OnMouseClick", Meta(form, a, 8)); Repaint(form);
                Mouse(form, "OnMouseClick", Field<List<Rectangle>>(form, "optRects")[1]);
                Check(writes == 1, "After busy, one click submits once");
                var timer = Field<System.Windows.Forms.Timer>(form, "feedbackTimer");
                form.Dispose();
                Check(!timer.Enabled, "Disposing form stops feedback timer");
            }
            using (var reopened = new PopupForm(false))
            {
                reopened.Devices.Add(Device("ATK")); reopened.Relayout(); reopened.SetFeedback(feedback);
                Repaint(reopened);
                Check(feedback.Get(reopened.Devices[0]).Status == SettingFeedback.State.Unconfirmed,
                    "Reopened popup preserves last unconfirmed result");
            }
        }
        // 可选 Windows 消息循环验证。窗口全透明且不激活，仍只使用模拟设备。
        sealed class HiddenPopup : PopupForm
        {
            internal HiddenPopup() : base() { Enabled = false; }
            internal HiddenPopup(bool animations) : base(animations) { Enabled = false; }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override void OnShown(EventArgs e) { }
            protected override void OnDeactivate(EventArgs e) { }
        }
        static void Pump(int milliseconds)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < milliseconds)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(4);
            }
        }
        // Windows 消息循环可能延后派发 Tick，按实际状态等待，超时仍判失败。
        static void PumpUntil(Func<bool> done, string label)
        {
            var clock = Stopwatch.StartNew();
            while (!done() && clock.ElapsedMilliseconds < 1500) Pump(8);
            Check(done(), label);
        }
        static void FinishAnimation(PopupForm form)
        {
            var timer = Field<System.Windows.Forms.Timer>(form, "anim");
            bool started = timer.Enabled;
            PumpUntil(() => !timer.Enabled, "Live animation completes within timeout");
            if (started) latestLiveCompletion = Math.Max(latestLiveCompletion,
                Field<Stopwatch>(form, "motionClock").ElapsedMilliseconds - Field<long>(form, "animStart"));
        }
        static void DefaultLiveMotion(float scale)
        {
            Ui.Scale = scale;
            using (var form = new HiddenPopup())
            {
                form.Devices.Add(Device("ATK")); form.Relayout();
                var wa = Screen.PrimaryScreen.WorkingArea;
                form.Location = new Point(wa.Left + 10, wa.Bottom - form.Height - 4);
                form.Show(); Repaint(form);
                Rectangle original = form.Bounds;
                var dpi = Meta(form, form.Devices[0], 8);
                Mouse(form, "OnMouseClick", dpi);
                Check(Field<System.Windows.Forms.Timer>(form, "anim").Enabled, "Default click starts animation");
                Check(form.Bounds == original, "Default click has no initial jump");
                var expanded = Field<Rectangle>(form, "animToBounds");
                var frames = new HashSet<Rectangle>();
                PumpUntil(() => { frames.Add(form.Bounds); return !Field<System.Windows.Forms.Timer>(form, "anim").Enabled; },
                    "Default expansion finishes");
                Check(form.Bounds == expanded, "Default expansion reaches target");
                Check(frames.Count >= 4, "Default expansion has multiple intermediate frames");
                Check(frames.All(frame => wa.Contains(frame)), "Default expansion stays within screen");
                Repaint(form);
                Mouse(form, "OnMouseClick", Meta(form, form.Devices[0], 8));
                Check(form.Bounds == expanded, "Default collapse has no initial jump");
                frames.Clear();
                PumpUntil(() => { frames.Add(form.Bounds); return !Field<System.Windows.Forms.Timer>(form, "anim").Enabled; },
                    "Default collapse finishes");
                Check(frames.Count >= 4, "Default collapse has multiple intermediate frames");
                Check(form.Bounds == original && !Field<bool>(form, "hasAnchor"), "Default collapse restores anchor");
                var feedback = new SettingFeedback();
                var elapsed = Stopwatch.StartNew();
                feedback.Complete(form.Devices[0], true); form.SetFeedback(feedback);
                var feedbackTimer = Field<System.Windows.Forms.Timer>(form, "feedbackTimer");
                Check(feedback.Get(form.Devices[0]).Text == "已更改", "Live success uses updated text");
                Check(feedbackTimer.Enabled && feedbackTimer.Interval > 0 && feedbackTimer.Interval <= 800,
                    "Live success schedules short expiry");
                PumpUntil(() => !feedbackTimer.Enabled, "Live success expires through Windows timer");
                Check(feedback.Get(form.Devices[0]) == null && elapsed.ElapsedMilliseconds >= 750 &&
                    elapsed.ElapsedMilliseconds < 1500, "Live success clears around 800 milliseconds");
                Check(form.Opacity == 0, "Default smoke window remains transparent");
                form.Close();
            }
        }
        static void LiveMotion(float scale)
        {
            Ui.Scale = scale;
            foreach (bool animations in new[] { true, false })
                using (var form = new HiddenPopup(animations))
                {
                    form.Devices.Add(Device("ATK")); form.Relayout();
                    var wa = Screen.PrimaryScreen.WorkingArea;
                    form.Location = new Point(wa.Left + 10, wa.Bottom - form.Height - 4);
                    form.Show();
                    Rectangle original = form.Bounds;
                    Call(form, "Toggle", 8, form.Devices[0].Path);
                    if (animations)
                    {
                        Check(form.Bounds == original, "Live expansion does not jump");
                        PumpUntil(() => form.Height > original.Height, "Live timer updates height");
                        Rectangle middle = form.Bounds;
                        form.Collapse();
                        Check(form.Bounds == middle, "Live collapse does not jump");
                    }
                    else
                    {
                        Check(!Field<System.Windows.Forms.Timer>(form, "anim").Enabled, "Live reduced motion immediate");
                        form.Collapse();
                    }
                    FinishAnimation(form);
                    Check(form.Bounds == original && !Field<bool>(form, "hasAnchor"), "Live collapse restores anchor");
                    for (int i = 0; i < 5; i++)
                    {
                        Call(form, "Toggle", 8, form.Devices[0].Path); Pump(20);
                        form.Collapse(); Pump(20);
                        Call(form, "Toggle", 1, form.Devices[0].Path); Pump(20);
                        form.Relayout(); FinishAnimation(form);
                        Check(form.Bottom <= wa.Bottom, "Live rapid toggle stays within screen");
                        form.Collapse(); FinishAnimation(form);
                        Check(form.Bounds == original, "Live rapid toggle preserves original anchor");
                        Check(!Field<System.Windows.Forms.Timer>(form, "anim").Enabled, "Live rapid toggle timer stops");
                    }
                    Check(form.Opacity == 0, "Live smoke window remains transparent");
                    form.Close();
                }
        }
        [STAThread]
        static int Main(string[] args)
        {
            float original = Ui.Scale;
            string images = args.Length == 2 && args[0] == "--render" ? Path.GetFullPath(args[1]) : null;
            if (images != null) Directory.CreateDirectory(images);
            try
            {
                Feedback();
                foreach (float scale in new[] { 1f, 1.25f, 1.5f, 2f })
                {
                    AvatarCaching(scale);
                    Motion(scale);
                    ScyroxDpiMenu(scale);
                    Interactions(scale, scale == 1.5f ? images : null);
                    if (args.Length == 1 && args[0] == "--live")
                    {
                        DefaultLiveMotion(scale);
                        LiveMotion(scale);
                    }
                }
            }
            catch (Exception ex)
            {
                var cause = ex.GetBaseException();
                Console.Error.WriteLine(cause.GetType().Name + " - " + cause.Message);
                return 1;
            }
            finally { Ui.Scale = original; }
            Console.WriteLine("Popup interaction checks passed: " + checks);
            if (args.Length == 1 && args[0] == "--live")
                Console.WriteLine("Windows menu animation enabled: " + SystemInformation.IsMenuAnimationEnabled);
            if (latestLiveCompletion > 0) Console.WriteLine("Latest observed animation completion: " + latestLiveCompletion + " ms");
            return 0;
        }
    }
}
