using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace mouseTOOLmrpt
{
    // Offline hit testing. No Show, real input, or hardware writes. DPI actions use a local callback.
    internal static class PopupHoverTests
    {
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        const string Hint = "双击打开网驱";
        static int checks;

        static T Field<T>(PopupForm form, string name)
        {
            return (T)typeof(PopupForm).GetField(name, Private).GetValue(form);
        }

        static void Invoke(PopupForm form, string name, EventArgs args)
        {
            typeof(PopupForm).GetMethod(name, Private).Invoke(form, new object[] { args });
        }

        static void Expect(PopupForm form, string expected, string label)
        {
            var actual = Field<ToolTip>(form, "hoverTip").GetToolTip(form) ?? "";
            if (actual != expected) throw new InvalidOperationException(label + " unexpected hint [" + actual + "]");
            checks++;
        }

        static void Hover(PopupForm form, Rectangle rect, string expected, string label)
        {
            if (rect.Width <= 1 || rect.Height <= 1) throw new InvalidOperationException("Missing hit area " + label);
            int x = (int)Math.Round((rect.X + rect.Width / 2) * Ui.Scale);
            int y = (int)Math.Round((rect.Y + rect.Height / 2) * Ui.Scale);
            Invoke(form, "OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, x, y, 0));
            Expect(form, expected, label);
        }

        static void Test(float scale)
        {
            Ui.Scale = scale;
            using (var form = new PopupForm())
            {
                foreach (string kind in new[] { "Razer", "ATK", "Scyrox", "Darmo", "Mouse" })
                    form.Devices.Add(new DeviceInfo { Id = kind, Kind = kind, Name = kind + " Test Mouse",
                        Level = 72, Ok = kind != "Mouse", Unknown = kind == "Mouse", Firmware = "v1.0" });
                Paint(form);

                var circles = Field<List<Rectangle>>(form, "circleRects");
                if (circles.Count != form.Devices.Count) throw new InvalidOperationException("Missing avatar");
                Expect(form, "", "initial");
                for (int i = 0; i < circles.Count; i++)
                {
                    var avatar = circles[i];
                    Hover(form, avatar, i < 3 ? Hint : "", form.Devices[i].Kind);
                    int y = avatar.Y + avatar.Height / 2 - 10;
                    Hover(form, new Rectangle(avatar.Right + 12, y - 4, 20, 8), "", "name");
                    Hover(form, avatar, i < 3 ? Hint : "", "return to avatar");
                    Hover(form, new Rectangle(450, y - 4, 20, 8), "", "battery");
                }
                string[,] footer = {
                    { "speedRect", "左键切换，右键选档" },
                    { "syncRect", "对比两只鼠标的灵敏度" },
                    { "advRect", "测试回报率和延迟" },
                    { "setupRect", "更换鼠标头像" },
                    { "settingsRect", "刷新频率、续航和迁移" },
                    { "refreshRect", "立即读取所有鼠标" },
                    { "exitRect", "退出并停止监测" }
                };
                Hover(form, circles[1], Hint, "avatar to footer");
                for (int i = 0; i < footer.GetLength(0); i++)
                {
                    string button = footer[i, 0];
                    Hover(form, Field<Rectangle>(form, button), footer[i, 1], button);
                }
                var first = circles[0];
                Hover(form, new Rectangle(first.Right + 12, first.Y + first.Height / 2 - 14, 20, 8), "", "footer to name");
                Hover(form, Field<Rectangle>(form, "speedRect"), footer[0, 1], "footer before leave");
                Invoke(form, "OnMouseLeave", EventArgs.Empty);
                Expect(form, "", "leave footer");
                Hover(form, Field<Rectangle>(form, "speedRect"), footer[0, 1], "re-enter footer");
                Hover(form, circles[0], Hint, "before unsupported");
                Hover(form, circles[3], "", "unsupported");
                Hover(form, circles[2], Hint, "before leave");
                Invoke(form, "OnMouseLeave", EventArgs.Empty);
                Expect(form, "", "leave");
                Hover(form, circles[2], Hint, "re-enter same avatar");
                if (form.Visible) throw new InvalidOperationException("Popup unexpectedly visible");
                Field<ToolTip>(form, "hoverTip").Dispose();
            }
        }

        static void Paint(PopupForm form)
        {
            form.Relayout();
            using (var bmp = new Bitmap(form.ClientSize.Width, form.ClientSize.Height))
            using (var graphics = Graphics.FromImage(bmp))
            using (var args = new PaintEventArgs(graphics, form.ClientRectangle))
                Invoke(form, "OnPaint", args);
        }

        static void Click(PopupForm form, Rectangle rect)
        {
            int x = (int)Math.Round((rect.X + rect.Width / 2) * Ui.Scale);
            int y = (int)Math.Round((rect.Y + rect.Height / 2) * Ui.Scale);
            Invoke(form, "OnMouseClick", new MouseEventArgs(MouseButtons.Left, 1, x, y, 0));
        }

        static void DpiMenu(float scale)
        {
            Ui.Scale = scale;
            using (var form = new PopupForm())
            {
                foreach (string kind in new[] { "Razer", "ATK", "Scyrox" })
                {
                    var d = new DeviceInfo { Kind = kind, Name = kind, Id = kind, Path = kind,
                        HwId = kind == "Razer" ? "1532:00e6" : kind == "ATK" ? "atk:01361e" : "395a:0006", Ok = true,
                        FeatLen = (ushort)(kind == "Razer" ? 90 : 0),
                        WriteCaps = "rate,sleep,dpi", AtkMotionInterface = kind == "ATK", Level = 90,
                        Rate = 4000, SleepSec = 60, Dpi = 808, DpiY = 808, Slot = 1,
                        DpiIndependent = kind == "Scyrox" ? 0 : -1 };
                    form.Devices.Add(d);
                }
                foreach (var d in form.Devices)
                {
                    d.DpiY = 1077; // 旧版的奇数值必须可以手动更新，不能被当作已选中的新值。
                    if (d.Kind == "Scyrox") d.DpiIndependent = 1;
                    foreach (int mode in new[] { DpiModes.Stretch43, DpiModes.Stretch43, DpiModes.Stretch1610,
                        DpiModes.Stretch1610, DpiModes.Normal, DpiModes.Normal })
                    {
                        int before = d.DpiY;
                        int target = new[] { 808, 1076, 896 }[mode];
                        int received = -1;
                        form.DpiModePickAction = (dev, value) => { received = dev == d ? value : -2; };
                        Paint(form);
                        var kinds = Field<List<int>>(form, "metaKinds");
                        var devs = Field<List<DeviceInfo>>(form, "metaDevs");
                        int index = -1;
                        for (int i = 0; i < kinds.Count; i++)
                            if (devs[i] == d && kinds[i] == 8) index = i;
                        if (index < 0) throw new Exception("DPI hit area missing for " + d.Kind);
                        checks++;
                        Click(form, Field<List<Rectangle>>(form, "metaRects")[index]);
                        Paint(form);
                        var values = Field<List<int>>(form, "optVals");
                        if (values.Count != 3 || values[0] != DpiModes.Normal ||
                            values[1] != DpiModes.Stretch43 || values[2] != DpiModes.Stretch1610 || received != -1 || d.DpiY != before)
                            throw new Exception("Expected normal, 4:3, and 16:10; opening must not select a value");
                        checks++;
                        Click(form, Field<List<Rectangle>>(form, "optRects")[mode]);
                        if (received != (before == target ? -1 : mode)) throw new Exception("Wrong DPI action for " + d.Kind);
                        checks++;
                        if (received >= 0) DpiModes.ApplyConfirmed(d, received);
                        if (d.DpiY != target || d.Dpi != 808 || !Reader.CanWriteDpiMode(d))
                            throw new Exception("DPI state mismatch after " + mode + " on " + d.Kind);
                        checks++;
                        form.Collapse();
                    }
                    d.WriteCaps = "none";
                    Paint(form);
                    if (Field<List<DeviceInfo>>(form, "metaDevs").Contains(d))
                        throw new Exception("Read-only device still interactive");
                    checks++;
                }
                Field<ToolTip>(form, "hoverTip").Dispose();
            }
        }

        [STAThread]
        static void Main()
        {
            float original = Ui.Scale;
            try { Test(1f); Test(1.5f); DpiMenu(1f); DpiMenu(1.25f); DpiMenu(1.5f); DpiMenu(2f); }
            finally { Ui.Scale = original; }
            Console.WriteLine("Popup hover checks passed: " + checks);
        }
    }
}
