using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace mouseTOOLmrpt
{
    // 仅在打开设置时创建。统计只读本地记录，切换下拉项不触发 HID 查询。
    sealed class DeviceSettingsForm : Form
    {
        readonly List<DeviceInfo> devices;
        readonly ComboBox picker = new ComboBox(), background = new ComboBox(), panel = new ComboBox();
        readonly CheckBox follow = new CheckBox();
        readonly Label hint = new Label(), summary = new Label(), usage = new Label(), status = new Label();
        readonly Button save = new Button(), cancel = new Button(), export = new Button(), import = new Button();
        readonly Button checkUpdate = new Button();
        readonly Label updateStatus = new Label();
        CancellationTokenSource checkRequest;
        bool updateAvailable;
        readonly Func<string, bool, Task<string>> transfer;
        readonly Action<RefreshProfiles> apply;
        readonly Dictionary<string,string> summaries = new Dictionary<string,string>();
        RefreshProfiles draft;
        bool loading, changed, transferring;
        int selectionVersion;
        static readonly Color Ink = Color.FromArgb(238, 238, 238), Muted = Color.FromArgb(176,176,176),
            Accent = Color.FromArgb(246,178,64), Surface = Color.FromArgb(46,46,46);

        sealed class Option
        {
            public int Seconds;
            public override string ToString()
            {
                if (Seconds == 0) return "自动";
                if (Seconds == -1) return "仅手动";
                return Seconds < 60 ? Seconds + " 秒" : (Seconds / 60) + " 分钟";
            }
        }

        public DeviceSettingsForm(List<DeviceInfo> current, RefreshProfiles profiles, string selectedId,
            Action<RefreshProfiles> onSave, Func<string,bool,Task<string>> doTransfer)
        {
            devices = current.Where(d => !d.Unknown && d.Id.Length > 0).Select(d => d.Copy()).ToList();
            apply = onSave;
            transfer = doTransfer;
            draft = profiles.Copy();
            draft.Bind(devices);
            Text = "mouseTOOLmrpt 设置" + (ReleaseCheck.IsPreview ? "（" + ReleaseCheck.PreviewTitle + "）" : "");
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            ClientSize = new Size(488, 530);
            BackColor = Color.FromArgb(34,34,34);
            ForeColor = Ink;
            Font = new Font("Microsoft YaHei UI",9f);
            LabelAt(new Label(), "鼠标", 20, 22, 72, 22, Muted);
            Combo(picker, 100, 18, 368);
            LabelAt(new Label(), "后台刷新", 20, 68, 78, 22, Muted);
            Combo(background, 100, 64, 128);
            LabelAt(new Label(), "面板刷新", 258, 68, 80, 22, Muted);
            Combo(panel, 340, 64, 128);
            LabelAt(hint, "", 20, 101, 448, 40, Muted);

            follow.SetBounds(20, 145, 448, 24);
            follow.Text = "任务栏优先显示正在使用的鼠标";
            follow.Checked = draft.FollowActive;
            follow.FlatStyle = FlatStyle.Flat;
            Controls.Add(follow);
            LabelAt(new Label(), "无法区分时显示最低电量。全屏游戏和 DPI 测量时暂停识别。", 20, 172, 448, 23, Muted);
            Line(204);
            LabelAt(new Label(), "续航对比", 20, 219, 110, 24, Accent);
            LabelAt(usage, "", 132, 219, 336, 24, Muted);
            usage.TextAlign = ContentAlignment.TopRight;
            LabelAt(summary, "", 20, 250, 448, 76, Ink);
            LabelAt(new Label(), "按同型号、同档位的有效时长对半比较，不代表电池健康度。",20,326,448,24,Muted);
            Line(357);
            LabelAt(new Label { TextAlign = ContentAlignment.MiddleLeft }, "当前版本  " + ReleaseCheck.Current, 20, 371, 174, 34, Ink);
            LabelAt(updateStatus, "", 194, 371, 170, 34, Muted);
            updateStatus.TextAlign = ContentAlignment.MiddleRight;
            ButtonAt(checkUpdate,"检查更新",376,371,92);
            checkUpdate.Click += async (s,e) => await CheckForUpdates();
            Line(419);
            LabelAt(status, "配置包包含刷新偏好、型号、Y 增益、DPI 标记、头像和电量历史。", 20, 431, 448, 40, Muted);
            ButtonAt(export,"导出配置",20,475,92);
            ButtonAt(import,"导入配置",120,475,92);
            ButtonAt(cancel,"取消",294,475,78);
            ButtonAt(save,"保存",380,475,88);
            save.BackColor = Accent; save.ForeColor = Color.FromArgb(30,30,30);
            save.FlatAppearance.BorderSize = 0;
            save.FlatAppearance.MouseOverBackColor = Color.FromArgb(255,192,89);
            AcceptButton = save; CancelButton = cancel;
            cancel.Click += (s,e) => Close();
            save.Click += (s,e) => { if (Commit()) Close(); };
            export.Click += async (s,e) => await Transfer(false);
            import.Click += async (s,e) => await Transfer(true);

            foreach (var d in devices)
            {
                var same = devices.Where(x => x.Name == d.Name).OrderBy(x => x.Id).ToList();
                string label = d.Name + (same.Count > 1 ? "  #" + (same.IndexOf(d)+1) : "");
                picker.Items.Add(label + (!d.Ok ? "  ·  " + d.OfflineLabel : ""));
            }
            if (devices.Count == 0) picker.Items.Add("暂无已适配的鼠标");
            picker.SelectedIndex = Math.Max(0, devices.FindIndex(d => d.Id == selectedId));
            picker.Enabled = devices.Count > 1;
            picker.SelectedIndexChanged += (s,e) => SelectDevice();
            background.SelectedIndexChanged += (s,e) => Edit();
            panel.SelectedIndexChanged += (s,e) => Edit();
            follow.CheckedChanged += (s,e) => { if (!loading) { draft.FollowActive = follow.Checked; changed = true; } };
            Shown += (s,e) => SelectDevice();
            FormClosing += (s,e) => { if (transferring) e.Cancel = true; };
            FormClosed += (s,e) => { if (checkRequest != null) checkRequest.Cancel(); };
        }

        async Task CheckForUpdates()
        {
            if (checkRequest != null) return;
            if (updateAvailable)
            {
                try { System.Diagnostics.Process.Start(ReleaseCheck.DownloadPage); }
                catch (System.ComponentModel.Win32Exception) { Error("无法打开浏览器，请访问\r\n" + ReleaseCheck.DownloadPage); }
                return;
            }
            checkUpdate.Enabled = false;
            checkUpdate.Text = "检查中…";
            updateStatus.Text = "";
            checkRequest = new CancellationTokenSource();
            try
            {
                var result = await ReleaseCheck.LatestAsync(checkRequest.Token);
                if (IsDisposed || checkRequest.IsCancellationRequested) return;
                updateAvailable = result.HasUpdate;
                updateStatus.Text = result.Message;
                updateStatus.ForeColor = updateAvailable ? Accent : Muted;
            }
            catch (Exception)
            {
                if (!IsDisposed && !checkRequest.IsCancellationRequested)
                    updateStatus.Text = "检查失败，请稍后重试";
            }
            finally
            {
                checkRequest.Dispose();
                checkRequest = null;
                if (!IsDisposed && !Disposing)
                {
                    checkUpdate.Text = updateAvailable ? "查看新版" : "检查更新";
                    checkUpdate.Enabled = true;
                }
            }
        }

        void LabelAt(Label label,string text,int x,int y,int w,int h,Color color)
        {
            label.Text=text; label.ForeColor=color; label.SetBounds(x,y,w,h);
            Controls.Add(label);
        }

        void Line(int top)
        {
            Controls.Add(new Panel { Left=20,Top=top,Width=448,Height=1,BackColor=Color.FromArgb(69,69,69) });
        }

        void ButtonAt(Button b,string title,int left,int top,int width)
        {
            b.Text=title; b.SetBounds(left,top,width,34);
            b.FlatStyle=FlatStyle.Flat; b.BackColor=Surface; b.ForeColor=Ink;
            b.FlatAppearance.BorderColor=Color.FromArgb(76,76,76);
            b.FlatAppearance.MouseOverBackColor=Color.FromArgb(64,64,64);
            Controls.Add(b);
        }

        void Combo(ComboBox box,int left,int top,int width)
        {
            box.DropDownStyle=ComboBoxStyle.DropDownList;
            box.FlatStyle=FlatStyle.Flat;
            box.DrawMode=DrawMode.OwnerDrawFixed;
            box.ItemHeight=22;
            box.SetBounds(left,top,width,28);
            box.BackColor=Surface; box.ForeColor=Ink;
            box.DrawItem += (s,e) =>
            {
                int i=e.Index < 0 ? box.SelectedIndex : e.Index;
                using (var b=new SolidBrush((e.State & DrawItemState.Selected)!=0 ? Color.FromArgb(75,63,43) : Surface))
                    e.Graphics.FillRectangle(b,e.Bounds);
                if (i>=0 && i<box.Items.Count)
                    TextRenderer.DrawText(e.Graphics,box.Items[i].ToString(),box.Font,e.Bounds,Ink,
                        TextFormatFlags.NoPrefix|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis|TextFormatFlags.SingleLine);
            };
            Controls.Add(box);
        }

        static void Fill(ComboBox box,int seconds,bool razer)
        {
            box.Items.Clear();
            foreach (var n in RefreshProfiles.Seconds)
            {
                if (razer && n == 30) continue;
                var item = new Option { Seconds = n };
                box.Items.Add(item);
                if (n == seconds) box.SelectedItem = item;
            }
            if (box.SelectedIndex < 0) box.SelectedIndex = 0;
        }

        async void SelectDevice()
        {
            int version = ++selectionVersion;
            var d = devices.Count == 0 ? null : devices[picker.SelectedIndex];
            var rule = d == null ? new PollRule() : draft.Find(d) ?? new PollRule();
            bool razer = d != null && d.Kind == "Razer";
            loading = true;
            Fill(background, rule.Background, razer);
            Fill(panel, rule.Panel, razer);
            background.Enabled = panel.Enabled = d != null;
            loading = false;
            if (d == null)
            {
                hint.Text = "连接鼠标后重新打开设置即可调整刷新频率。";
                summary.Text = "暂无可分析的设备";
                return;
            }
            Explain(razer, rule);
            string mode = Reader.SensorLabelFor(d);
            if (d.Kind == "Scyrox" && d.K20 == 1) mode = "20K+";
            usage.Text = d.Name + (mode.Length == 0 ? "" : "  ·  " + mode);
            usage.AutoEllipsis = true;
            if (devices.Count(item => item.HwId == d.HwId) > 1)
            {
                summary.Text = "两只同型号鼠标共用历史记录，无法区分单只鼠标的耗电变化。";
                return;
            }
            string text;
            if (!summaries.TryGetValue(d.Id, out text))
            {
                summary.Text = "正在读取历史…";
                try { text = await Task.Run(() => BatteryComparison.Describe(d)); }
                catch (Exception) { text = "暂时无法读取电量历史。"; }
                if (IsDisposed || version != selectionVersion) return;
                summaries[d.Id] = text;
            }
            summary.Text = text.Replace("\n", "\r\n");
        }

        void Explain(bool razer, PollRule r)
        {
            string auto = razer ? "自动时后台 5 分钟，面板 1 分钟。全屏暂停自动查询。" :
                "自动时后台 2 分钟，充电 1 分钟，面板 30 秒。";
            string note = r.Background < 0 || r.Panel < 0 ? "仅手动模式下，首次识别后请点“刷新”读取。" :
                r.Background > 600 || r.Panel > 600 ? "间隔超过 10 分钟时，续航对比可能缺少连续记录。" :
                "切换鼠标可分别设置，保存后一起生效。";
            hint.Text = auto + "\r\n" + note;
        }

        void Edit()
        {
            if (loading || devices.Count == 0) return;
            var d = devices[picker.SelectedIndex];
            var r = new PollRule(((Option)background.SelectedItem).Seconds,((Option)panel.SelectedItem).Seconds);
            draft.Set(d,r);
            Explain(d.Kind == "Razer",r);
            changed = true;
        }

        bool Commit()
        {
            try { apply(draft.Copy()); changed = false; return true; }
            catch (Exception ex) { Error("无法保存设置。"+ex.Message); return false; }
        }

        void Error(string error)
        {
            MessageBox.Show(this,error,"mouseTOOLmrpt",MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }

        async Task Transfer(bool importing)
        {
            if (transferring) return;
            if (!importing && changed && (MessageBox.Show(this,"先保存当前修改，再导出配置？","导出配置",
                MessageBoxButtons.OKCancel,MessageBoxIcon.Question) != DialogResult.OK || !Commit())) return;
            string path;
            using (FileDialog dlg = importing ? (FileDialog)new OpenFileDialog { CheckFileExists=true } :
                new SaveFileDialog { FileName="mouseTOOLmrpt-"+DateTime.Now.ToString("yyyyMMdd")+".zip", OverwritePrompt=true })
            {
                dlg.Filter="mouseTOOLmrpt 配置包 (*.zip)|*.zip";
                dlg.DefaultExt="zip"; dlg.RestoreDirectory=true;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                path=dlg.FileName;
            }
            if (importing && MessageBox.Show(this,
                "将替换本机头像、型号、Y 增益、DPI 标记、刷新设置及全部电量历史，未保存的修改会丢失。包内缺失的项目恢复默认。\r\n\r\n导入前自动备份当前配置。只导入可信来源的文件，继续吗？",
                "导入配置", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
            transferring=true;
            Enabled=false;
            bool done=false;
            status.Text=importing ? "正在备份并导入…" : "正在导出…";
            try
            {
                string result=await transfer(path,importing);
                done=true;
                status.Text=importing ? "配置已导入" : "已导出  "+Path.GetFileName(path);
                if (importing) MessageBox.Show(this,"已导入。原配置备份在\r\n"+result,"mouseTOOLmrpt", MessageBoxButtons.OK,MessageBoxIcon.Information);
            }
            catch (Exception ex) { status.Text="操作未完成"; Error(ex.Message); }
            finally { Enabled=true; transferring=false; }
            if (importing && done) Close();
        }
    }

    // DPI 模式菜单中的独立全局 Y 增益设置。
    sealed class DpiGainForm : Form
    {
        readonly NumericUpDown gain = new NumericUpDown();
        readonly Button save = new Button(), cancel = new Button();
        static readonly Color Ink = Color.FromArgb(238, 238, 238), Muted = Color.FromArgb(176, 176, 176),
            Accent = Color.FromArgb(246, 178, 64), Surface = Color.FromArgb(34, 34, 34);

        public DpiGainForm()
        {
            Text = "Y 轴 DPI 增益" + (ReleaseCheck.IsPreview ? "（" + ReleaseCheck.PreviewTitle + "）" : "");
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            ClientSize = new Size(400, 184);
            BackColor = Surface;
            ForeColor = Ink;
            Font = new Font("Microsoft YaHei UI", 9f);

            var title = new Label { Text = "超低敏 Y 补偿增益", ForeColor = Ink, Location = new Point(22, 20),
                Size = new Size(190, 25), TextAlign = ContentAlignment.MiddleLeft };
            Controls.Add(title);
            gain.DecimalPlaces = 2;
            gain.Minimum = DpiGainProfile.MinimumPercent;
            gain.Maximum = DpiGainProfile.MaximumPercent;
            gain.Increment = 0.01m;
            gain.Value = DpiGainProfile.Percent;
            gain.TextAlign = HorizontalAlignment.Right;
            gain.Location = new Point(218, 21);
            gain.Size = new Size(112, 25);
            Controls.Add(gain);
            var unit = new Label { Text = "%", ForeColor = Ink, Location = new Point(338, 21),
                Size = new Size(30, 25), TextAlign = ContentAlignment.MiddleLeft };
            Controls.Add(unit);
            var help = new Label { Text = "Y DPI = X DPI × (1 + 增益)，六舍七入，允许奇数。\r\n范围 0.00%–100.00%，精度 0.01%。\r\n保存后，重新选择「超低敏 Y 补偿」即可应用。",
                ForeColor = Muted, Location = new Point(22, 55), Size = new Size(356, 65), TextAlign = ContentAlignment.MiddleLeft };
            Controls.Add(help);

            cancel.Text = "取消";
            cancel.Location = new Point(197, 130);
            cancel.Size = new Size(78, 30);
            cancel.FlatStyle = FlatStyle.Flat;
            cancel.ForeColor = Ink;
            Controls.Add(cancel);
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

            save.Text = "保存";
            save.Location = new Point(286, 130);
            save.Size = new Size(82, 30);
            save.FlatStyle = FlatStyle.Flat;
            save.FlatAppearance.BorderSize = 0;
            save.BackColor = Accent;
            save.ForeColor = Color.FromArgb(30, 30, 30);
            Controls.Add(save);
            save.Click += (s, e) =>
            {
                try
                {
                    DpiGainProfile.Save(gain.Value);
                    DialogResult = DialogResult.OK;
                    Close();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Y 增益未保存。\r\n" + ex.Message, "mouseTOOLmrpt",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            AcceptButton = save;
            CancelButton = cancel;
        }
    }
}
