// mouseTOOLmrpt 头像设置（独立小工具，不常驻、不参与托盘运行）
// 编译： csc /target:winexe /out:AvatarSetup.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll AvatarSetup.cs
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Text;
using System.Windows.Forms;

static class Program
{
    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new SetupForm());
    }
}

class SetupForm : Form
{
    public static string DirPath { get { return Path.GetDirectoryName(Application.ExecutablePath); } }
    static string IniPath { get { return Path.Combine(DirPath, "avatar.ini"); } }

    static readonly string[] Keys = { "razer", "x1", "a9", "m3pro", "v12l", "v12m", "default" };
    static readonly string[] Labels = { "雷蛇毒蝰 V4 Pro", "ATK X1 Air+", "ATK A9 Air+", "达摩鲨 M3 PRO", "Scyrox V12L", "Scyrox V12 M", "其他型号" };

    readonly Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, PreviewBox> previews = new Dictionary<string, PreviewBox>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Bitmap> images = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> pendingImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly ToolTip tips = new ToolTip();

    int circleSize = 34;                 // 圆点直径（写入 avatar.ini 的 size 项）
    NumericUpDown numSize;
    SizePreview sizePreview;

    public int CircleSizeValue { get { return circleSize; } }

    public string ValueOf(string key)
    {
        string v;
        return map.TryGetValue(key, out v) || map.TryGetValue("default", out v) ? v : null;
    }

    // 所有预览借用窗体持有的位图。继承默认头像时不复制图片。
    public Image ImageOf(string key)
    {
        Bitmap image;
        return images.TryGetValue(map.ContainsKey(key) ? key : "default", out image) ? image : null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            tips.Dispose();
            foreach (var image in images.Values) image.Dispose();
            images.Clear();
        }
        base.Dispose(disposing);
    }

    public SetupForm()
    {
        Text = "鼠标头像";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(386, 12 + Keys.Length * 46 + 44 + 48);
        BackColor = Color.FromArgb(32, 32, 32);
        ForeColor = Color.FromArgb(232, 232, 232);
        Font = new Font("Microsoft YaHei UI", 9f);

        LoadIni();

        for (int i = 0; i < Keys.Length; i++) AddRow(Keys[i], Labels[i], 12 + i * 46);

        AddSizeRow(12 + Keys.Length * 46 + 2);
        int by = 12 + Keys.Length * 46 + 44;

        var bSave = new Button { Text = "保存", Left = 198, Top = by, Size = new Size(80, 28) };
        bSave.Click += delegate { if (SaveIni()) Close(); };
        Controls.Add(bSave);

        var bClose = new Button { Text = "取消", Left = 286, Top = by, Size = new Size(80, 28), DialogResult = DialogResult.Cancel };
        bClose.Click += delegate { Close(); };
        Controls.Add(bClose);

        foreach (Control c in Controls)
        {
            Button button = c as Button;
            if (button == null) continue;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = Color.FromArgb(72, 72, 72);
            button.BackColor = Color.FromArgb(43, 43, 43);
            button.ForeColor = Color.FromArgb(224, 224, 224);
        }
        AcceptButton = bSave;
        CancelButton = bClose;
    }

    void AddRow(string key, string label, int y)
    {
        Controls.Add(new Label { Text = label, Left = 14, Top = y + 11, Width = 132, ForeColor = ForeColor });

        var pv = new PreviewBox(this, key) { Left = 150, Top = y + 5, Size = new Size(30, 30) };
        Controls.Add(pv);
        previews[key] = pv;

        var bImg = new Button { Text = "图片…", Left = 190, Top = y + 6, Size = new Size(58, 26) };
        bImg.Click += delegate { PickImage(key); };
        Controls.Add(bImg);

        var bCol = new Button { Text = "颜色…", Left = 252, Top = y + 6, Size = new Size(58, 26) };
        bCol.Click += delegate { PickColor(key); };
        Controls.Add(bCol);

        var bClr = new Button { Text = "清除", Left = 314, Top = y + 6, Size = new Size(52, 26) };
        bClr.Click += delegate { SetAvatar(key, null, null); };
        tips.SetToolTip(bClr, key == "default" ? "清除默认头像，保留图片文件" : "恢复默认头像，保留图片文件");
        Controls.Add(bClr);

        string value;
        if (map.TryGetValue(key, out value) && !value.StartsWith("#"))
        {
            try
            {
                using (var src = Image.FromFile(Path.Combine(DirPath, value)))
                    images[key] = new Bitmap(src);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        }
        Refresh(key);
    }

    void AddSizeRow(int y)
    {
        Controls.Add(new Label { Text = "头像大小", Left = 14, Top = y + 11, Width = 132, ForeColor = ForeColor });

        numSize = new NumericUpDown
        {
            Left = 150, Top = y + 7, Width = 62,
            Minimum = 20, Maximum = 64, Value = circleSize
        };
        numSize.ValueChanged += delegate
        {
            circleSize = (int)numSize.Value;
            if (sizePreview != null) sizePreview.Invalidate();
        };
        Controls.Add(numSize);

        sizePreview = new SizePreview(this) { Left = 222, Top = y + 1, Size = new Size(148, 38) };
        Controls.Add(sizePreview);
    }

    void SetAvatar(string key, string value, Bitmap image)
    {
        Bitmap old;
        if (images.TryGetValue(key, out old)) { images.Remove(key); old.Dispose(); }
        if (image == null) pendingImages.Remove(key);
        else { images[key] = image; pendingImages.Add(key); }
        if (value == null) map.Remove(key);
        else map[key] = value;
        Refresh(key);
        if (key == "default")
            foreach (string k in Keys)
                if (k != "default" && !map.ContainsKey(k)) Refresh(k);
    }

    void Refresh(string key)
    {
        string v = ValueOf(key);
        PreviewBox pv;
        if (!previews.TryGetValue(key, out pv)) return;
        tips.SetToolTip(pv, !map.ContainsKey(key) ? "默认头像" : v);
        pv.Invalidate();
    }

    void PickImage(string key)
    {
        using (var dlg = new OpenFileDialog())
        {
            dlg.Title = "选择头像图片";
            dlg.Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif|所有文件|*.*";
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            Image src;
            try { using (var f = Image.FromFile(dlg.FileName)) src = new Bitmap(f); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "无法读取图片", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }

            using (src)
            {
                Rectangle rect;
                using (var cf = new CropForm(src))
                {
                    if (cf.ShowDialog(this) != DialogResult.OK) return;
                    rect = cf.CropRect;
                }
                rect.Intersect(new Rectangle(0, 0, src.Width, src.Height));
                if (rect.Width < 8 || rect.Height < 8) return;

                const int Out = 256;
                Bitmap bmp = null;
                try
                {
                    bmp = new Bitmap(Out, Out);
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(src, new Rectangle(0, 0, Out, Out), rect, GraphicsUnit.Pixel);
                    }
                }
                catch (Exception ex)
                {
                    if (bmp != null) bmp.Dispose();
                    MessageBox.Show(this, ex.Message, "裁剪图片失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                SetAvatar(key, "avatar_" + key + ".png", bmp);
            }
        }
    }

    void PickColor(string key)
    {
        string cur = ValueOf(key);
        using (var dlg = new ColorDialog { FullOpen = true, AnyColor = true })
        {
            if (!string.IsNullOrEmpty(cur) && cur[0] == '#')
            {
                try { dlg.Color = ColorTranslator.FromHtml(cur); } catch { }
            }
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            SetAvatar(key, string.Format("#{0:X2}{1:X2}{2:X2}", dlg.Color.R, dlg.Color.G, dlg.Color.B), null);
        }
    }

    void LoadIni()
    {
        try
        {
            if (!File.Exists(IniPath)) return;
            foreach (var raw in File.ReadAllLines(IniPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                if (k.Length > 0 && v.Length > 0) map[k] = v;
            }
            string sz;
            if (map.TryGetValue("size", out sz))
            {
                int n;
                if (int.TryParse(sz, out n) && n >= 20 && n <= 64) circleSize = n;
            }
        }
        catch { }
    }

    bool SaveIni()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# mouseTOOLmrpt 头像配置（由“头像设置”工具生成）");
        sb.AppendLine("# 机型 = #颜色  或  机型 = 图片路径（相对本目录或绝对路径）");
        sb.AppendLine();
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in Keys)
        {
            string v;
            if (map.TryGetValue(k, out v) && !string.IsNullOrEmpty(v))
            {
                sb.AppendLine(k + " = " + v);
                done.Add(k);
            }
        }
        sb.AppendLine();
        sb.AppendLine("# 圆点直径（像素）");
        sb.AppendLine("size = " + circleSize);
        done.Add("size");
        foreach (var kv in map)
        {
            if (done.Contains(kv.Key) || string.IsNullOrEmpty(kv.Value)) continue;
            sb.AppendLine(kv.Key + " = " + kv.Value);
        }
        try
        {
            SaveFiles(sb.ToString());
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    // 同目录暂存全部文件，图片就绪后才更新配置。保存中断时还原已替换的图片。
    void SaveFiles(string ini)
    {
        string suffix = "." + Guid.NewGuid().ToString("N");
        var targets = new List<string>();
        var backups = new Dictionary<string, string>();
        int installed = 0;
        try
        {
            foreach (string key in pendingImages)
            {
                string path = Path.Combine(DirPath, map[key]);
                targets.Add(path);
                images[key].Save(path + suffix + ".tmp", System.Drawing.Imaging.ImageFormat.Png);
            }
            targets.Add(IniPath);
            File.WriteAllText(IniPath + suffix + ".tmp", ini, new UTF8Encoding(false));

            foreach (string path in targets)
            {
                string temp = path + suffix + ".tmp";
                if (File.Exists(path))
                {
                    string backup = path + suffix + ".bak";
                    backups.Add(path, backup);
                    File.Replace(temp, path, backup);
                }
                else File.Move(temp, path);
                installed++;
            }
        }
        catch
        {
            for (int i = installed - 1; i >= 0; i--)
            {
                string path = targets[i], backup;
                try
                {
                    if (backups.TryGetValue(path, out backup)) File.Replace(backup, path, null);
                    else File.Delete(path);   // 仅移除本次保存新建的文件
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }  // 保留无法还原的备份
            }
            throw;
        }
        finally
        {
            foreach (string path in targets) DeleteTemporary(path + suffix + ".tmp");
        }
        foreach (string backup in backups.Values) DeleteTemporary(backup);
    }

    static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }
}

// 圆点预览
class PreviewBox : Panel
{
    readonly SetupForm owner;
    readonly string key;

    public PreviewBox(SetupForm o, string k)
    {
        owner = o; key = k;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(46, 46, 46);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new Rectangle(1, 1, Width - 3, Height - 3);

        string v = owner.ValueOf(key);
        Color col = Color.FromArgb(90, 90, 90);
        Image img = owner.ImageOf(key);
        if (!string.IsNullOrEmpty(v) && v[0] == '#')
            try { col = ColorTranslator.FromHtml(v); } catch { }

        using (var b = new SolidBrush(col)) g.FillEllipse(b, r);

        if (img != null)
        {
            var old = g.Save();
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(r);
                g.SetClip(gp, CombineMode.Replace);
                float ir = (float)img.Width / img.Height, rr = (float)r.Width / r.Height, w, h;
                if (ir > rr) { h = r.Height; w = h * ir; } else { w = r.Width; h = w / ir; }
                g.DrawImage(img, r.X + (r.Width - w) / 2f, r.Y + (r.Height - h) / 2f, w, h);
            }
            g.Restore(old);
        }

        using (var pen = new Pen(Color.FromArgb(100, 100, 100))) g.DrawEllipse(pen, r);
    }
}

// 裁切对话框：固定圆形遮罩，拖动图片移动、滚轮缩放；圆内即最终头像
class CropForm : Form
{
    readonly Image img;
    readonly Rectangle canvas;
    readonly Rectangle circleRect;
    readonly double R;
    readonly PointF C;
    readonly double sMin, sMax;
    double s;                       // 显示比例（图片像素 -> 屏幕像素）
    double cx, cy;                  // 圆心对应的图片坐标
    bool dragging;
    Point last;

    public Rectangle CropRect
    {
        get
        {
            double side = 2.0 * R / s;
            int w = Math.Max(1, (int)Math.Round(side));
            return new Rectangle((int)Math.Round(cx - side / 2.0), (int)Math.Round(cy - side / 2.0), w, w);
        }
    }

    public CropForm(Image image)
    {
        img = image;
        Text = "裁剪头像";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(620, 548);
        BackColor = Color.FromArgb(26, 26, 26);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

        canvas = new Rectangle(10, 10, ClientSize.Width - 20, ClientSize.Height - 76);
        int d = Math.Min(canvas.Width, canvas.Height) - 36;
        if (d < 100) d = Math.Min(canvas.Width, canvas.Height);
        circleRect = new Rectangle(canvas.X + (canvas.Width - d) / 2, canvas.Y + (canvas.Height - d) / 2, d, d);
        R = d / 2.0;
        C = new PointF(circleRect.X + d / 2f, circleRect.Y + d / 2f);

        sMin = d / (double)Math.Min(img.Width, img.Height);   // 图片短边正好填满圆
        sMax = sMin * 8.0;
        s = sMin;
        cx = img.Width / 2.0;
        cy = img.Height / 2.0;
        ClampView();

        var ok = new Button { Text = "确定", Left = ClientSize.Width - 196, Top = ClientSize.Height - 52, Size = new Size(84, 28), DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "取消", Left = ClientSize.Width - 104, Top = ClientSize.Height - 52, Size = new Size(84, 28), DialogResult = DialogResult.Cancel };
        Controls.Add(ok); Controls.Add(cancel);
        Controls.Add(new Label
        {
            Text = "拖动调整位置，滚轮缩放",
            Left = 14, Top = ClientSize.Height - 46, Width = 320, Height = 20,
            ForeColor = Color.FromArgb(150, 150, 150)
        });
        AcceptButton = ok; CancelButton = cancel;
    }

    // 保证裁切方块始终落在图片内
    void ClampView()
    {
        double side = 2.0 * R / s;
        cx = (side >= img.Width) ? img.Width / 2.0 : Math.Max(side / 2.0, Math.Min(img.Width - side / 2.0, cx));
        cy = (side >= img.Height) ? img.Height / 2.0 : Math.Max(side / 2.0, Math.Min(img.Height - side / 2.0, cy));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        double ox = C.X - cx * s, oy = C.Y - cy * s;
        g.DrawImage(img, (float)ox, (float)oy, (float)(img.Width * s), (float)(img.Height * s));

        // 圆外压暗（圆形遮罩）
        var oldClip = g.Save();
        using (var reg = new Region(canvas))
        {
            using (var gp = new GraphicsPath()) { gp.AddEllipse(circleRect); reg.Exclude(gp); }
            g.SetClip(reg, CombineMode.Replace);
            using (var b = new SolidBrush(Color.FromArgb(170, 0, 0, 0))) g.FillRectangle(b, canvas);
        }
        g.Restore(oldClip);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(Color.FromArgb(235, 255, 255, 255), 2)) g.DrawEllipse(pen, circleRect);
        g.SmoothingMode = SmoothingMode.None;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        dragging = true;
        last = e.Location;
        Cursor = Cursors.SizeAll;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragging) return;
        cx -= (e.X - last.X) / s;
        cy -= (e.Y - last.Y) / s;
        last = e.Location;
        ClampView();
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        dragging = false;
        Cursor = Cursors.Default;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        double ns = s * Math.Pow(1.05, e.Delta / 120.0);   // 每格 5%，与鼠标位置无关
        ns = Math.Max(sMin, Math.Min(sMax, ns));
        if (Math.Abs(ns - s) < 1e-9) return;
        s = ns;                                           // 以圆心为中心缩放
        ClampView();
        Invalidate();
    }
}

// 圆点大小预览
class SizePreview : Panel
{
    readonly SetupForm owner;

    public SizePreview(SetupForm o)
    {
        owner = o;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(46, 46, 46);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int d = (int)(owner.CircleSizeValue * 0.55);   // 缩放显示，最大值 64 -> 35
        if (d > Height - 6) d = Height - 6;
        if (d < 6) d = 6;
        var r = new Rectangle(8, (Height - d) / 2, d, d);

        using (var b = new SolidBrush(Color.FromArgb(212, 212, 212))) g.FillEllipse(b, r);
        using (var pen = new Pen(Color.FromArgb(110, 110, 110))) g.DrawEllipse(pen, r);

        using (var f = new Font("Microsoft YaHei UI", 8f))
        using (var b = new SolidBrush(Color.FromArgb(150, 150, 150)))
            g.DrawString(owner.CircleSizeValue + " px", f, b, r.Right + 10, (Height - 16) / 2f);
    }
}
