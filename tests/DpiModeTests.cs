using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace mouseTOOLmrpt
{
    internal static class DpiModeTests
    {
        static int checks;

        static void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException("DPI mode: " + name);
            checks++;
        }

        static byte[] Response(int slot, int count, int x, int y)
        {
            var r = new byte[90];
            r[1] = 0x02;
            r[10] = (byte)slot;
            r[11] = (byte)count;
            for (int i = 1; i <= count; i++)
            {
                int at = 9 + 3 + (i - 1) * 7;
                r[at] = (byte)i;
                int stageX = i == slot ? x : 400 * i;
                int stageY = i == slot ? y : stageX;
                r[at + 1] = (byte)(stageX >> 8); r[at + 2] = (byte)stageX;
                r[at + 3] = (byte)(stageY >> 8); r[at + 4] = (byte)stageY;
                r[at + 5] = (byte)(0xA0 + i); r[at + 6] = (byte)(0xB0 + i);
            }
            return r;
        }

        static byte[] SignScyrox(byte[] r)
        {
            r[0] = 8; r[62] = 0;
            int sum = 0;
            for (int i = 0; i < 63; i++) sum = (sum + r[i]) & 255;
            r[63] = (byte)sum;
            return r;
        }

        static byte[] ScyroxDpiReply(int slot, int activeCount, int[] dpi)
        {
            var r = new byte[64];
            r[1] = 0x0B; r[4] = (byte)slot; r[5] = (byte)activeCount;
            for (int i = 0; i < dpi.Length && i < 6; i++)
            { r[6 + i * 2] = (byte)dpi[i]; r[7 + i * 2] = (byte)(dpi[i] >> 8); }
            return SignScyrox(r);
        }

        static byte[] ScyroxXYPacket(int slot, int pairs, int[] xs, int[] ys)
        {
            var r = new byte[64];
            r[1] = 0x23; r[3] = (byte)pairs; r[4] = (byte)slot;
            for (int i = 0; i < pairs; i++)
            {
                r[5 + i * 4] = (byte)xs[i]; r[6 + i * 4] = (byte)(xs[i] >> 8);
                r[7 + i * 4] = (byte)ys[i]; r[8 + i * 4] = (byte)(ys[i] >> 8);
            }
            return SignScyrox(r);
        }

        static byte[] ScyroxIndependentPacket(byte[] splits)
        {
            var r = new byte[64];
            r[1] = 0x25; r[3] = (byte)splits.Length;
            Array.Copy(splits, 0, r, 4, splits.Length);
            return SignScyrox(r);
        }

        static void ScyroxModeChecks()
        {
            int[] dpi = { 800, 1200, 1600, 3200, 6400 };
            int[] xs = { 800, 1200, 1600, 3200, 6400 };
            int[] ys = { 800, 1500, 1600, 3200, 6400 };
            byte[] splits = { 0, 1, 0, 0, 0 };
            Reader.ScyroxDpiState original;
            Check(Reader.TryDecodeScyroxDpiState(ScyroxDpiReply(1, 5, dpi),
                ScyroxXYPacket(1, 5, xs, ys), ScyroxIndependentPacket(splits), out original),
                "decode Scyrox DPI tables");
            Check(original.Slots == 5 && original.ActiveCount == 5 && original.Slot == 1 &&
                original.Y[1] == 1500 && original.Independent[1] == 1,
                "read current Scyrox stage and split flag");

            // 实机 V12 M 只有一个启用挡位：0x23 只回传当前档，0x25 仍回传 5 个开关位。
            int[] realDpi = { 808, 800, 1600, 3200, 6400 };
            int[] realXs = { 808, 800, 1600, 3200, 6400 };
            int[] realYs = { 820, 800, 1600, 3200, 6400 };
            byte[] realSplits = { 0, 0, 0, 0, 0 };
            Reader.ScyroxDpiState realState;
            Check(Reader.TryDecodeScyroxDpiState(ScyroxDpiReply(0, 1, realDpi),
                ScyroxXYPacket(0, 1, realXs, realYs), ScyroxIndependentPacket(realSplits), out realState),
                "decode real V12 M stream (active=1, capacity=5)");
            Check(realState.Slots == 5 && realState.ActiveCount == 1 && realState.Slot == 0 &&
                realState.X[0] == 808 && realState.Y[0] == 820 && realState.X[4] == 6400,
                "inactive Scyrox stages filled from 0x0B DPI table");

            Reader.ScyroxDpiState rejected;
            Check(!Reader.TryDecodeScyroxDpiState(ScyroxDpiReply(1, 2, realDpi),
                ScyroxXYPacket(1, 1, realXs, realYs), ScyroxIndependentPacket(realSplits), out rejected),
                "missing active slot must not be invented");
            Reader.ScyroxDpiState partial;
            Check(Reader.TryDecodeScyroxDpiState(ScyroxDpiReply(0, 1, realDpi),
                ScyroxXYPacket(0, 1, realXs, realYs), ScyroxIndependentPacket(splits), out partial),
                "unreported inactive split stage does not block current stage");
            Check(partial.Independent[1] == 1 && partial.X.Length == 1 &&
                Reader.ScyroxDpiXYFrame(partial).SequenceEqual(ScyroxXYPacket(0, 1, realXs, realYs)),
                "unreported stage is excluded from XY write frame");
            var single = ScyroxXYPacket(0, 1, realXs, realYs);
            single[6] ^= 1;
            Check(!Reader.TryDecodeScyroxDpiState(ScyroxDpiReply(0, 1, realDpi),
                single, ScyroxIndependentPacket(realSplits), out rejected), "corrupt XY response");
            Reader.ScyroxDpiState enabled, disabled;
            Check(Reader.TryPrepareScyroxDpiMode(realState, 0, 808, 808, 0, 1, out enabled) &&
                enabled.Y[0] == 1076 && enabled.Independent[0] == 1 && enabled.ActiveCount == 1,
                "V12 M one active stage to 4:3");
            Check(Reader.TryPrepareScyroxDpiMode(enabled, 0, 808, 1076, 1, 0, out disabled) &&
                disabled.CurrentX == 808 && disabled.CurrentY == 808 && disabled.Y[0] == 1076 &&
                disabled.Independent[0] == 0 && disabled.ActiveCount == 1,
                "V12 M one active stage back to normal");
            Check(enabled.X.SequenceEqual(realState.X) && disabled.Y.Skip(1).SequenceEqual(realState.Y.Skip(1))
                && disabled.Independent.SequenceEqual(realState.Independent), "inactive slots unchanged");
            Reader.ScyroxDpiState wide;
            Check(Reader.TryPrepareScyroxDpiMode(realState, 0, 808, 808, 0,
                DpiModes.Stretch1610, out wide) && wide.Y[0] == 896 && wide.Independent[0] == 1 &&
                wide.ActiveCount == 1, "V12 M one active stage to 16:10");
            Check(Reader.TryPrepareScyroxDpiMode(realState, 0, 808, 808, 0,
                DpiModes.SuperLowY, out wide) && wide.Y[0] == DpiModes.CompensatedY(808, DpiGainProfile.Percent) &&
                wide.Independent[0] == 1, "Scyrox supports configurable Y compensation");

            Reader.ScyroxDpiState stretched;
            Check(Reader.TryPrepareScyroxDpiMode(original, 1, 1200, 1500, 1, 1, out stretched), "prepare Scyrox 4:3 mode");
            Check(stretched.Y[1] == 1598 && stretched.Independent[1] == 1, "4:3 rounds down to an even Y and enables split");
            Check(stretched.X[0] == original.X[0] && stretched.Y[0] == original.Y[0] &&
                stretched.Independent[0] == original.Independent[0] && stretched.Y[2] == original.Y[2],
                "other Scyrox stages are preserved");

            byte[] xyFrame = Reader.ScyroxDpiXYFrame(stretched);
            Check(xyFrame[1] == 0x23 && xyFrame[3] == 5 && xyFrame[4] == 1 &&
                (xyFrame[11] | (xyFrame[12] << 8)) == 1598, "Scyrox 0x23 full-table frame");
            byte[] splitFrame = Reader.ScyroxDpiIndependentFrame(stretched);
            Check(splitFrame[1] == 0x25 && splitFrame[3] == 5 && splitFrame[4] == 0 &&
                splitFrame[5] == 1 && splitFrame[6] == 0, "Scyrox 0x25 full switch table");
            Check(Reader.TryPrepareScyroxDpiMode(stretched, 1, 1200, 1598, 1,
                DpiModes.Stretch1610, out wide) && wide.Y[1] == 1332 && wide.Independent[1] == 1 &&
                wide.Y[0] == original.Y[0] && wide.Y[2] == original.Y[2],
                "16:10 updates current Scyrox stage and enables split");
            xyFrame = Reader.ScyroxDpiXYFrame(wide);
            splitFrame = Reader.ScyroxDpiIndependentFrame(wide);
            Check((xyFrame[11] | (xyFrame[12] << 8)) == 1332 &&
                splitFrame.Skip(4).Take(5).SequenceEqual(splits), "Scyrox 16:10 sends only binary independent flags");

            Reader.ScyroxDpiState normal;
            Check(Reader.TryPrepareScyroxDpiMode(wide, 1, 1200, 1332, 1, DpiModes.Normal, out normal) &&
                normal.CurrentY == 1200 && normal.Y[1] == 1332 && normal.Independent[1] == 0, "Scyrox 16:10 back to normal");
            Check(Reader.TryPrepareScyroxDpiMode(stretched, 1, 1200, 1598, 1, 0, out normal) &&
                normal.CurrentY == 1200 && normal.Y[1] == 1598 && normal.Independent[1] == 0,
                "normal mode links the axes without overwriting the saved Y");
            Check(!Reader.TryPrepareScyroxDpiMode(original, 0, 1200, 1500, 1, 1, out normal),
                "stale current stage rejected");
            Check(!Reader.TryPrepareScyroxDpiMode(original, 1, 1200, 1500, 0, 1, out normal),
                "stale split state rejected");
            Check(!Reader.TryPrepareScyroxDpiMode(original, 1, 1200, 1500, 1, 4, out normal),
                "unknown mode rejected");

            int[] six = { 800, 1200, 1600, 3200, 6400, 808 };
            byte[] flags = { 1, 0, 0, 1, 0, 0 };
            Reader.ScyroxDpiState last;
            Check(Reader.TryDecodeScyroxDpiState(ScyroxDpiReply(5, 6, six),
                ScyroxXYPacket(5, 6, six, six), ScyroxIndependentPacket(flags), out last),
                "decode six active slots");
            Check(Reader.TryPrepareScyroxDpiMode(last, 5, 808, 808, 0, DpiModes.Stretch1610, out wide) &&
                wide.Y[5] == 896 && wide.Independent[5] == 1 && wide.X.SequenceEqual(six) &&
                wide.Y.Take(5).SequenceEqual(six.Take(5)) && wide.Independent.Take(5).SequenceEqual(flags.Take(5)) &&
                last.Y[5] == 808 && last.Independent[5] == 0, "change only sixth stage, keep rollback snapshot");
            last.Normal[5] = last.X[5] = last.Y[5] = 46000;
            Check(!Reader.TryPrepareScyroxDpiMode(last, 5, 46000, 46000, 0, DpiModes.Stretch1610, out wide),
                "Scyrox oversized 16:10 target rejected");

            var scyrox = new DeviceInfo { Kind = "Scyrox", Ok = true, WriteCaps = "rate,sensor,sleep,dpi",
                Slot = 2, Dpi = 1200, DpiY = 1500, DpiIndependent = 1, ScyroxNormalDpi = 1200 };
            Check(Reader.CanWriteDpiMode(scyrox), "Scyrox DPI write capability");
            scyrox.WriteCaps = "rate,sensor,sleep";
            Check(!Reader.CanWriteDpiMode(scyrox), "Scyrox needs explicit dpi capability");
        }

        // V12 M 25.25：普通表按已读取的 0x0B 数据构造；独立轴和开关按网驱截图模拟。
        // V12 M 25.25 实机默认样本，第二档生效，第三档未启用但保留独立开关。
        static Reader.ScyroxDpiState V25State(int slot = 1, byte split = 1, int x = 808, int y = 880, int normal = 800,
            byte third = 1)
        {
            Reader.ScyroxDpiState state;
            if (!Reader.TryDecodeScyroxDpiState(ScyroxDpiReply(slot, 2, new[] { 808, normal, 1600, 3200, 6400 }),
                ScyroxXYPacket(slot, 2, new[] { 800, x }, new[] { 871, y }),
                ScyroxIndependentPacket(new byte[] { 1, split, third, 0, 0 }), out state))
                throw new InvalidOperationException("V12 M simulated DPI stream rejected");
            return state;
        }

        // 记录生产代码产生的完整写包。读回队列耗尽时重复最后一条，模拟设备未接受写入。
        static void CheckScyroxWrite(string label, DeviceInfo d, int mode, Reader.ScyroxDpiState initial,
            bool success, byte[][] frames, params Reader.ScyroxDpiState[] replies)
        {
            int sent = 0, reads = 0;
            bool result = Reader.WriteScyroxDpiMode(d, mode, initial, frame =>
            {
                Check(sent < frames.Length && frame.SequenceEqual(frames[sent]), label + " frame " + sent);
                sent++;
            }, () =>
            {
                Check(sent > 0 && replies.Length > 0 && reads < 5 * sent, label + " bounded readback");
                return replies[Math.Min(reads++, replies.Length - 1)];
            });
            Check(result == success && sent == frames.Length && reads >= replies.Length, label);
        }

        static void ScyroxV25Checks()
        {
            Func<DeviceInfo> row = () => new DeviceInfo { Kind = "Scyrox", Id = "v12m", Path = "mock",
                HwId = "395a:0006", Ok = true, WriteCaps = "dpi" };
            var first = V25State(slot: 0);
            var second = V25State();
            var normal = V25State(split: 0);
            var d = row();
            first.ApplyTo(d);
            Check(d.Slot == 1 && d.Dpi == 800 && d.DpiY == 871 && d.ScyroxNormalDpi == 808 &&
                Reader.CanWriteDpiMode(d), "first split stage uses its own X and odd Y");
            second.ApplyTo(d);
            Check(d.Slot == 2 && d.Dpi == 808 && d.DpiY == 880 && d.ScyroxNormalDpi == 800 &&
                d.DpiIndependent == 1 && Reader.CanWriteDpiMode(d) && DpiModes.RatioMode(d) == DpiModes.SuperLowY,
                "second split stage remains writable despite normal DPI mismatch");
            d = Refresh(d, row(), ReadMode.Battery);
            Check(d.Dpi == 808 && d.DpiY == 880 && DpiModes.XForMode(d, DpiModes.Normal) == 800 &&
                Reader.CanWriteDpiMode(d), "battery refresh keeps both independent and normal values");

            var noFrames = new byte[0][];
            var off = ScyroxIndependentPacket(new byte[] { 1, 0, 1, 0, 0 });
            var on = ScyroxIndependentPacket(new byte[] { 1, 1, 1, 0, 0 });
            Func<int, int, byte[]> xy = (x, y) => ScyroxXYPacket(1, 2, new[] { 800, x }, new[] { 871, y });
            Check(second.X.Length == 2 && second.Y.Length == 2 && second.Normal.Length == 5 &&
                Reader.ScyroxDpiIndependentFrame(second).SequenceEqual(on) && Reader.ScyroxDpiXYFrame(second).SequenceEqual(xy(808, 880)),
                "V12 M keeps five flags but never invents an inactive split value");
            CheckScyroxWrite("legacy full XY frame when inactive flags are clear", d, DpiModes.Stretch43,
                V25State(third: 0), true, new[] { ScyroxXYPacket(1, 5, new[] { 800, 808, 1600, 3200, 6400 },
                    new[] { 871, 1076, 1600, 3200, 6400 }) }, V25State(y: 1076, third: 0));
            CheckScyroxWrite("already compensated", d, DpiModes.SuperLowY, second, true, noFrames);
            CheckScyroxWrite("4:3 keeps independent X", d, DpiModes.Stretch43, second, true,
                new[] { xy(808, 1076) }, second, V25State(y: 1076));
            CheckScyroxWrite("16:10 keeps independent X", d, DpiModes.Stretch1610, second, true,
                new[] { xy(808, 896) }, V25State(y: 896));
            CheckScyroxWrite("stale slot", d, DpiModes.Normal, first, false, noFrames);
            CheckScyroxWrite("stale normal value", d, DpiModes.Normal, V25State(normal: 900), false, noFrames);
            CheckScyroxWrite("stale split X", d, DpiModes.Normal, V25State(x: 800), false, noFrames);
            CheckScyroxWrite("stale split Y", d, DpiModes.Normal, V25State(y: 881), false, noFrames);
            CheckScyroxWrite("stale switch", d, DpiModes.Normal, normal, false, noFrames);
            CheckScyroxWrite("missing tables", d, DpiModes.Normal, null, false, noFrames);
            CheckScyroxWrite("disable without erasing saved axes", d, DpiModes.Normal, second, true,
                new[] { off }, normal);
            DpiModes.ApplyConfirmed(d, DpiModes.Normal);
            Check(d.Dpi == 800 && d.DpiY == 800 && d.DpiIndependent == 0 && d.Dpi == normal.CurrentX &&
                d.DpiY == normal.CurrentY, "normal confirmation restores the normal table");
            normal.ApplyTo(d);
            Check(d.Dpi == 800 && d.DpiY == 800 && Reader.CanWriteDpiMode(d), "ignore dormant split values");
            var staged = V25State(split: 0, x: 800, y: 871);
            var enabled = V25State(x: 800, y: 871);
            var change = xy(800, 871);
            CheckScyroxWrite("enable from normal uses current X", d, DpiModes.SuperLowY, normal, true,
                new[] { change, on }, staged, enabled);
            CheckScyroxWrite("saved axes already match", d, DpiModes.SuperLowY, staged, true, new[] { on }, enabled);
            CheckScyroxWrite("no switch after failed XY verification", d, DpiModes.SuperLowY, normal, false,
                new[] { change }, normal);
            CheckScyroxWrite("no switch if another stage changes", d, DpiModes.SuperLowY, normal, false,
                new[] { change }, V25State(split: 0, x: 800, y: 871, third: 0));
            CheckScyroxWrite("no rollback after disconnect", d, DpiModes.SuperLowY, normal, false,
                new[] { change, on }, staged, null);
            CheckScyroxWrite("no rollback after slot change", d, DpiModes.SuperLowY, normal, false,
                new[] { change, on }, staged, first);
            CheckScyroxWrite("normal table changed before switch", d, DpiModes.SuperLowY, normal, false,
                new[] { change }, V25State(split: 0, x: 800, y: 871, normal: 900));
            CheckScyroxWrite("rollback only verified intermediate XY", d, DpiModes.SuperLowY, normal, false,
                new[] { change, on, xy(808, 880) }, staged, staged, staged, staged, staged, staged, normal);
            Check(normal.X[1] == 808 && normal.Y[1] == 880 && normal.Independent[1] == 0 && normal.Normal[1] == 800,
                "write attempts do not mutate the saved state");

            Reader.ScyroxDpiState rejected;
            var dpi = ScyroxDpiReply(1, 2, second.Normal);
            Check(!Reader.TryDecodeScyroxDpiState(dpi, ScyroxXYPacket(0, 2, second.X, second.Y), on, out rejected),
                "stage changed between DPI and XY reports");
            Check(!Reader.TryDecodeScyroxDpiState(dpi, xy(808, 880), ScyroxIndependentPacket(new byte[] { 1, 1 }), out rejected),
                "truncated switch table cannot supply the other stages");
            Check(!Reader.TryDecodeScyroxDpiState(dpi, xy(808, 880), ScyroxIndependentPacket(new byte[] { 1, 2, 0, 0, 0 }), out rejected),
                "invalid split flag");
            Check(!Reader.TryDecodeScyroxDpiState(dpi, xy(808, 880), ScyroxIndependentPacket(new byte[] { 1, 1, 1, 2, 0 }), out rejected),
                "invalid split flag beyond reported XY table");
            on[5] ^= 1;
            Check(!Reader.TryDecodeScyroxDpiState(dpi, xy(808, 880), on, out rejected), "corrupt switch table");
            d.DpiIndependent = -1;
            Check(!Reader.CanWriteDpiMode(d), "normal table alone cannot unlock DPI writes");
        }

        static byte[] AtkStage(int x, int y, byte flags)
        {
            var raw = new byte[6];
            raw[0] = (byte)((x - 1) & 0xFF); raw[1] = (byte)((x - 1) >> 8);
            raw[2] = (byte)((y - 1) & 0xFF); raw[3] = (byte)((y - 1) >> 8);
            raw[4] = flags;
            int sum = 0;
            for (int i = 0; i < 5; i++) sum += raw[i];
            raw[5] = (byte)((0x55 - (sum & 0xFF)) & 0xFF);
            return raw;
        }

        static void AtkModeChecks()
        {
            int x, y;
            Check(Reader.TryDecodeAtkDpiStage(new byte[] { 0x27, 0x03, 0x27, 0x03, 0x00, 0x01 }, out x, out y) &&
                x == 808 && y == 808, "decode real A9 6-byte stage");
            Check(!Reader.TryDecodeAtkDpiStage(new byte[] { 0x27, 0x03, 0x27, 0x03, 0x00, 0x02 }, out x, out y),
                "reject ATK stage CRC mismatch");
            Check(!Reader.TryDecodeAtkDpiStage(new byte[5], out x, out y), "reject short ATK stage");

            // Y 倍率位：基值 999 + 倍率 2 = 2000
            byte[] scaled = AtkStage(808, 1000, 0x10);
            Check(Reader.TryDecodeAtkDpiStage(scaled, out x, out y) && x == 808 && y == 2000,
                "decode ATK Y multiplier flag");

            byte[] original = { 0x27, 0x03, 0x27, 0x03, 0x00, 0x01 };
            byte[] updated;
            int targetY;
            Check(Reader.TryPrepareAtkDpiStage(original, 808, 808, 1, out updated, out targetY),
                "prepare ATK current stage for 4:3");
            Check(targetY == 1076, "ATK 4:3 target rounds the floored DPI down to even");
            Check(updated.Length == 6 && updated[0] == original[0] && updated[1] == original[1] &&
                updated[4] == original[4], "ATK X bytes and other flags preserved");
            Check(updated[2] != original[2] || updated[3] != original[3] || updated[5] != original[5],
                "ATK Y bytes and CRC updated");
            Check(Reader.TryDecodeAtkDpiStage(updated, out x, out y) && x == 808 && y == 1076,
                "ATK updated stage decodes to 4:3");

            byte[] wide;
            Check(Reader.TryPrepareAtkDpiStage(updated, 808, 1076, DpiModes.Stretch1610, out wide, out targetY) && targetY == 896,
                "ATK 16:10 target rounds down to even");
            Check(Reader.TryDecodeAtkDpiStage(wide, out x, out y) && x == 808 && y == 896,
                "ATK 16:10 stage decodes with independent Y");
            Check(Reader.TryPrepareAtkDpiStage(AtkStage(808, 808, 0), 808, 808,
                DpiModes.SuperLowY, out wide, out targetY) &&
                targetY == DpiModes.CompensatedY(808, DpiGainProfile.Percent),
                "ATK supports configurable Y compensation");
            Check(Reader.TryDecodeAtkDpiStage(wide, out x, out y) && x == 808 &&
                y == DpiModes.CompensatedY(808, DpiGainProfile.Percent),
                "ATK compensation stage decodes with independent Y");

            Check(Reader.TryPrepareAtkDpiStage(updated, 808, 1076, 0, out original, out targetY) &&
                targetY == 808 && original.SequenceEqual(new byte[] { 0x27, 0x03, 0x27, 0x03, 0x00, 0x01 }),
                "ATK normal mode restores Y=X and clears Y multiplier");

            byte[] normalFromScaled;
            Check(Reader.TryPrepareAtkDpiStage(scaled, 808, 2000, 0, out normalFromScaled, out targetY) &&
                targetY == 808 && normalFromScaled[4] == 0x00 &&
                Reader.TryDecodeAtkDpiStage(normalFromScaled, out x, out y) && y == 808,
                "ATK normal mode clears Y multiplier flag");

            Check(!Reader.TryPrepareAtkDpiStage(original, 809, 808, 1, out updated, out targetY),
                "ATK stale X snapshot rejected");
            Check(!Reader.TryPrepareAtkDpiStage(AtkStage(808, 1077, 0), 808, 1076, 1, out updated, out targetY),
                "ATK stale Y snapshot rejected");
            Check(Reader.TryPrepareAtkDpiStage(AtkStage(808, 1077, 0), 808, 1077, DpiModes.Stretch43,
                out updated, out targetY) && targetY == 1076, "ATK can correct legacy odd 4:3 Y when selected");
            Check(Reader.TryPrepareAtkDpiStage(AtkStage(36001, 36001, 0x04), 36001, 36001, DpiModes.Stretch1610,
                out updated, out targetY) && targetY == 40000 && updated[4] == 0x14 &&
                Reader.TryDecodeAtkDpiStage(updated, out x, out y) && x == 36001 && y == 40000,
                "ATK 16:10 rounds 40001 down before encoding the multiplier and preserves odd X");
            Check(!Reader.TryPrepareAtkDpiStage(original, 808, 808, 4, out updated, out targetY),
                "ATK unknown mode rejected");
            Check(!Reader.TryPrepareAtkDpiStage(new byte[] { 0x27, 0x03, 0x27, 0x03, 0x00, 0x02 },
                808, 808, 1, out updated, out targetY), "ATK bad CRC rejected before write");
            Check(!Reader.TryPrepareAtkDpiStage(AtkStage(32000, 32000, 0), 32000, 32000, 1, out updated, out targetY),
                "ATK oversized 4:3 target rejected");
            Check(!Reader.TryPrepareAtkDpiStage(AtkStage(40000, 40000, 0), 40000, 40000,
                DpiModes.Stretch1610, out updated, out targetY), "ATK oversized 16:10 target rejected");

            var atk = new DeviceInfo { Kind = "ATK", Ok = true, AtkMotionInterface = true, HwId = "atk:01361e",
                WriteCaps = "rate,sensor,sleep,motion,dpi", Slot = 1, Dpi = 808, DpiY = 808 };
            Check(Reader.CanWriteDpiMode(atk), "ATK PAW3955 current stage can show selector");
            atk.WriteCaps = "rate,sensor,sleep,motion";
            Check(!Reader.CanWriteDpiMode(atk), "ATK needs explicit dpi capability");
            atk.WriteCaps = "rate,sensor,sleep,motion,dpi";
            atk.HwId = "atk:000001";
            Check(!Reader.CanWriteDpiMode(atk), "ATK unknown protocol stays read-only");
            atk.HwId = "atk:01361e"; atk.Slot = 9;
            Check(!Reader.CanWriteDpiMode(atk), "ATK only supports 8 stages");
            atk.Slot = 1; atk.AtkMotionInterface = false;
            Check(!Reader.CanWriteDpiMode(atk), "ATK requires command interface");
        }

        static byte[] SealAtk(byte[] packet)
        {
            packet[16] = (byte)((0x55 - packet.Take(16).Sum(v => (int)v)) & 255);
            return packet;
        }

        static void AtkResponseChecks()
        {
            byte[] slot = { 8, 8, 0, 0, 4, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x40 };
            Check(Reader.DecodeAtkStageIndex(slot) == 0, "A9 slot packet");
            slot[6] = 7;
            Check(Reader.DecodeAtkStageIndex(slot) < 0, "bad index checksum");
            Check(Reader.DecodeAtkStageIndex(SealAtk(slot)) == 7, "last slot index");
            slot[6] = 8;
            Check(Reader.DecodeAtkStageIndex(SealAtk(slot)) < 0, "invalid index");
            slot[6] = 0; slot[4] = 5;
            Check(Reader.DecodeAtkStageIndex(SealAtk(slot)) < 0, "wrong EEPROM address");
            byte[] cid = { 8, 0x10, 0, 0, 0, 3, 1, 0x36, 0x1e, 0, 0, 0, 0, 0, 0, 0, 0 };
            Check(Reader.MatchesAtkDevice("atk:01361e", SealAtk(cid)), "current receiver identity");
            Check(!Reader.MatchesAtkDevice("atk:013d17", cid), "different mouse on same receiver");
            cid[16] ^= 1;
            Check(!Reader.MatchesAtkDevice("atk:01361e", cid) && !Reader.MatchesAtkDevice("atk:01361e", null),
                "corrupt or missing identity");
        }

        static DeviceInfo Refresh(DeviceInfo old, DeviceInfo current, ReadMode mode)
        {
            var plan = new RefreshPlan { Other = ReadMode.Manual };
            plan.SetMode(current, mode);
            TrayApp.MergeExtras(new List<DeviceInfo>{old}, new List<DeviceInfo>{current}, plan);
            return current;
        }

        static void RefreshChecks()
        {
            foreach (var kind in new[] { "Scyrox", "ATK" })
            {
                Func<DeviceInfo> row = () => new DeviceInfo { Kind = kind, Id = "mouse", Path = "hid",
                    HwId = kind == "ATK" ? "atk:01361e" : "395a:0006", AtkMotionInterface = kind == "ATK",
                    Ok = true, WriteCaps = "rate,dpi" };
                foreach (int mode in new[] { DpiModes.Normal, DpiModes.Stretch43, DpiModes.Stretch1610, DpiModes.SuperLowY })
                {
                    var d = row();
                    d.Dpi = 808; d.Slot = 1;
                    if (kind == "Scyrox") d.ScyroxNormalDpi = 808;
                    DpiModes.ApplyConfirmed(d, mode);
                    Check(d.Dpi == 808 && DpiModes.RatioMode(d) == mode &&
                        d.DpiIndependent == (kind == "Scyrox" ? (mode == 0 ? 0 : 1) : -1), kind + " confirmed display");
                    var light = Refresh(d, row(), ReadMode.Battery);
                    light = Refresh(light, row(), ReadMode.Battery);
                    Check(Reader.CanWriteDpiMode(light) && light.Slot == 1 && light.DpiY == d.DpiY &&
                        light.DpiIndependent == d.DpiIndependent && light.ScyroxNormalDpi == d.ScyroxNormalDpi,
                        kind + " keeps mode on two battery ticks");
                    var detailed = Refresh(d, row(), ReadMode.Details);
                    Check(!Reader.CanWriteDpiMode(detailed) && detailed.Dpi == d.Dpi, kind + " failed detail read stays read-only");
                    var missing = row(); missing.Dpi = 1000; missing.DpiY = 1000;
                    Check(!Reader.CanWriteDpiMode(Refresh(d, missing, ReadMode.Manual)), kind + " no stale slot on a fresh response");
                    var off = row(); off.Ok = false;
                    Check(!Reader.CanWriteDpiMode(Refresh(d, off, ReadMode.Battery)), kind + " offline");
                    Check(!Reader.CanWriteDpiMode(Refresh(off, row(), ReadMode.Battery)), kind + " reconnect requires details");
                    var moved = row(); moved.Path = "other";
                    Check(!Reader.CanWriteDpiMode(Refresh(d, moved, ReadMode.Battery)), kind + " changed interface");
                    var deny = row(); deny.WriteCaps = "none";
                    Check(!Reader.CanWriteDpiMode(Refresh(d, deny, ReadMode.Battery)), kind + " disabled capability");
                }
            }
        }

        public static int Main()
        {
            try
            {
            Check(DpiGainProfile.DefaultPercent == 8.91m &&
                DpiModes.CompensatedY(808, DpiGainProfile.DefaultPercent) == 880 &&
                DpiModes.CompensatedY(800, DpiGainProfile.DefaultPercent) == 871,
                "default gain produces 808x880 and keeps odd 800x871");
            Check(DpiModes.CompensatedY(100, 8.69m) == 108 &&
                DpiModes.CompensatedY(100, 8.70m) == 109 &&
                DpiModes.CompensatedY(100, 9.69m) == 109 &&
                DpiModes.CompensatedY(100, 9.70m) == 110,
                "only fractions at least 0.70 round up regardless of parity");
            Check(DpiModes.CompensatedY(808, 8.88m) == 880 &&
                DpiModes.CompensatedY(1000, 8.88m) == 1089 &&
                DpiModes.CompensatedY(801, 0m) == 801,
                "custom compensation follows the same rounding and preserves odd integers");
            Check(DpiModes.CompensatedY(808, 0m) == 808 &&
                DpiModes.CompensatedY(808, 100m) == 1616 &&
                DpiModes.CompensatedY(808, -1m) == 0 &&
                DpiModes.CompensatedY(808, 1.001m) == 0,
                "gain bounds and precision are enforced");
            decimal parsedGain;
            Check(DpiGainProfile.TryParse("gain=8.88\r\n", out parsedGain) && parsedGain == 8.88m &&
                !DpiGainProfile.TryParse("gain=100.01", out parsedGain) &&
                !DpiGainProfile.TryParse("gain=1.001", out parsedGain),
                "gain configuration parser validates percent range and precision");
            string gainPath = Path.Combine(Path.GetTempPath(), "mouseTOOLmrpt-gain-" + Guid.NewGuid().ToString("N") + ".ini");
            try
            {
                Check(DpiGainProfile.LoadFrom(gainPath) == 8.91m, "missing gain file uses the new default");
                File.WriteAllText(gainPath, "gain=invalid");
                Check(DpiGainProfile.LoadFrom(gainPath) == 8.91m, "invalid gain file uses the new default");
                DpiGainProfile.SaveTo(gainPath, 12.34m);
                Check(DpiGainProfile.LoadFrom(gainPath) == 12.34m, "gain setting saves and reloads");
                DpiGainProfile.SaveTo(gainPath, 8.88m);
                Check(DpiGainProfile.LoadFrom(gainPath) == 8.88m, "gain setting updates and persists");
            }
            finally { if (File.Exists(gainPath)) File.Delete(gainPath); }
            Check(DpiModes.CsY(800) == 1066, "4:3 even Y DPI uses floor(X * 1.3333)");
            Check(DpiModes.CsY(808) == 1076 && (DpiModes.CsY(808) & 1) == 0,
                "odd 4:3 floor result is reduced to even");
            Check(DpiModes.CsY(1500) == 1998 && (DpiModes.CsY(1500) & 1) == 0,
                "fractional 4:3 result floors and reduces odd value to even");
            Check(DpiModes.WideY(800) == 888 && DpiModes.WideY(900) == 1000,
                "16:10 keeps even results unchanged");
            Check(DpiModes.WideY(1000) == 1110 && DpiModes.WideY(1600) == 1776,
                "16:10 reduces odd results to even");
            Check(DpiModes.YForMode(808, DpiModes.Normal) == 808 &&
                DpiModes.YForMode(808, DpiModes.Stretch43) == 1076 &&
                DpiModes.YForMode(808, DpiModes.Stretch1610) == 896 &&
                DpiModes.YForMode(808, DpiModes.SuperLowY, DpiGainProfile.DefaultPercent) == 880 &&
                DpiModes.YForMode(808, 4) == 0, "all supported DPI mode targets");
            Check(DpiModes.IsValid(0) && DpiModes.IsValid(1) && DpiModes.IsValid(2) &&
                DpiModes.IsValid(DpiModes.SuperLowY) && !DpiModes.IsValid(-1) && !DpiModes.IsValid(4),
                "supported menu modes are valid");
            Check(DpiModes.YForMode(801, DpiModes.Normal) == 801, "normal mode leaves odd X unchanged");
            Check(Program.DpiReading(new DeviceInfo { Dpi = 808, DpiY = 1076 }, "dpi") == "808x1076dpi(4:3 拉伸匹配)" &&
                Program.DpiReading(new DeviceInfo { Dpi = 808, DpiY = 896 }, "") == "808x896(16:10 拉伸匹配)" &&
                Program.DpiReading(new DeviceInfo { Dpi = 808, DpiY = 897 }, "dpi") == "808x897dpi" &&
                Program.DpiReading(new DeviceInfo { Dpi = 808, DpiY = 1077 }, "dpi") == "808x1077dpi",
                "diagnostics show the actual axes and label only exact matches");

            var response = Response(2, 3, 800, 800);
            byte[] original, updated;
            int targetY;
            Check(Reader.TryPrepareRazerDpiStage(response, 2, 800, 800, 1,
                out original, out updated, out targetY), "prepare current stage for 4:3");
            Check(targetY == 1066, "4:3 target");
            Check(original.Length == 0x26 && updated.Length == original.Length, "full stage table retained");
            int changed = 0;
            for (int i = 0; i < original.Length; i++)
            {
                if (original[i] != updated[i]) changed++;
                Check(i == 13 || i == 14 || original[i] == updated[i], "only selected stage Y bytes change at " + i);
            }
            Check(changed == 2, "only Y value bytes differ");

            Check(Reader.TryPrepareRazerDpiStage(Response(2, 3, 808, 1077), 2, 808, 1077, DpiModes.Stretch43,
                out original, out updated, out targetY) && targetY == 1076 && (updated[13] << 8 | updated[14]) == 1076,
                "Razer reselecting legacy 4:3 applies even rounding");
            Check(Reader.TryPrepareRazerDpiStage(Response(2, 3, 808, 897), 2, 808, 897, DpiModes.Stretch1610,
                out original, out updated, out targetY) && targetY == 896 && (updated[13] << 8 | updated[14]) == 896,
                "Razer reselecting 16:10 corrects odd Y");
            Check(Reader.TryPrepareRazerDpiStage(response, 2, 800, 800, DpiModes.SuperLowY,
                out original, out updated, out targetY) &&
                targetY == 871 && (updated[13] << 8 | updated[14]) == 871,
                "Razer keeps odd Y for default compensation");
            for (int i = 0; i < original.Length; i++)
                Check(i == 13 || i == 14 || original[i] == updated[i],
                    "compensation changes only selected stage Y bytes at " + i);

            Check(Reader.TryPrepareRazerDpiStage(response, 2, 800, 800, 0,
                out original, out updated, out targetY) && targetY == 800, "normal mode links Y to X");
            Check(!Reader.TryPrepareRazerDpiStage(response, 2, 801, 800, 1,
                out original, out updated, out targetY), "stale DPI snapshot rejected");
            Check(!Reader.TryPrepareRazerDpiStage(response, 1, 800, 800, 1,
                out original, out updated, out targetY), "non-current stage rejected");
            Check(!Reader.TryPrepareRazerDpiStage(response, 4, 800, 800, 1,
                out original, out updated, out targetY), "missing stage rejected");
            Check(!Reader.TryPrepareRazerDpiStage(Response(1, 1, 50000, 50000), 1, 50000, 50000, 1,
                out original, out updated, out targetY), "Y value overflow rejected before write");
            Check(!Reader.TryPrepareRazerDpiStage(Response(1, 1, 60000, 60000), 1, 60000, 60000, DpiModes.Stretch1610,
                out original, out updated, out targetY), "Razer oversized 16:10 target rejected");
            Check(!Reader.TryPrepareRazerDpiStage(response, 2, 800, 800, 4,
                out original, out updated, out targetY), "unknown mode rejected");

            var d = new DeviceInfo { Ok = true, Kind = "Razer", FeatLen = 90, Slot = 2, Dpi = 800, DpiY = 800 };
            Check(Reader.CanWriteDpiMode(d), "supported Razer current stage can show selector");
            ScyroxModeChecks();
            ScyroxV25Checks();
            AtkModeChecks();
            AtkResponseChecks();
            RefreshChecks();

            Console.WriteLine("DPI mode checks passed: " + checks);
            return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("DPI mode exception type: " + ex.GetType().FullName);
                Console.Error.WriteLine("DPI mode exception message: " + ex.Message);
                Console.Error.WriteLine("DPI mode exception stack: " + ex.StackTrace);
                return 2;
            }
        }
    }
}
