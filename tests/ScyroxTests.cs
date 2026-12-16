using System;
using System.Collections.Generic;

namespace mouseTOOLmrpt
{
    internal static class ScyroxTests
    {
        static int checks;

        static void Check(bool value, string label)
        {
            if (!value) throw new Exception("Scyrox: " + label);
            checks++;
        }

        static Hid.Dev Interface(ushort pid)
        {
            return new Hid.Dev { Vid = Hid.SCYROX_VID, Pid = pid,
                Path = @"\\?\hid#vid_395a&pid_" + pid.ToString("x4") + "&mi_02&col03#7&sample&0&0003#{guid}",
                UsagePage = 0xff00, Usage = 2, InLen = 64, OutLen = 64, Product = "V12M RECEIVER" };
        }

        static byte[] Status(bool online)
        {
            // V12 M 读卡响应。长度字段为 0，同样是有效的状态包。
            var r = new byte[64];
            r[0]=8; r[1]=0x2e; r[4]=100; r[6]=(byte)(online ? 1 : 0); r[7]=23; r[9]=23;
            for (int i = 0; i < 63; i++) r[63] = (byte)(r[63] + r[i]);
            return r;
        }

        static void VerifyState()
        {
            var d = Interface(6);
            Check(Hid.CanReuseDescriptor(d), "valid descriptor");
            d.InLen = 0;
            Check(!Hid.CanReuseDescriptor(d) && Reader.IsScyroxInterface(d), "zero input length must be retried");
            d.InLen = 64; d.OutLen = 0;
            Check(!Hid.CanReuseDescriptor(d) && Reader.IsScyroxInterface(d), "zero output length must be retried");
            d.UsagePage = 0;
            Check(!Hid.CanReuseDescriptor(d) && Reader.IsScyroxInterface(d), "uninitialized V12 command collection");
            d.UsagePage = 1;
            Check(!Reader.IsScyroxInterface(d), "skip standard HID collection");
            d = Interface(6);
            var m = Reader.ScyroxStatus(d, Status(true));
            Check(m.Ok && m.Level == 100 && m.Charge == 0 && m.Link == "无线" && m.Firmware == "v23.23", "actual V12M response");
            Check(Reader.ScyroxStatus(Interface(5), Status(true)).Link == "有线", "V12M wired");
            Check(Reader.ScyroxStatus(Interface(3), Status(true)).Link == "有线", "V12L wired");
            var off = Reader.ScyroxStatus(d, Status(false));
            Check(!off.Ok && off.OfflineLabel == "未连接" && off.Level < 0, "receiver only");
            Check(Reader.ScyroxStatus(d, null).OfflineLabel == "无响应", "timeout");
            var error = Status(true); error[62] = 1;
            Check(!Reader.ScyroxStatus(d, error).Ok, "failed command");
            var unknown = Status(true); unknown[4] = 255;
            Check(!Reader.ScyroxStatus(d, unknown).Ok, "invalid level is not full battery");
        }

        static void Retry(bool succeeds)
        {
            var sched = new DevicePolling();
            var prefs = new RefreshProfiles();
            var rows = new List<DeviceInfo>();
            var atk = new DeviceInfo { Id = "other", Kind = "ATK", HwId = "atk:01361e", Ok = true };
            var rz = new DeviceInfo { Id = "razer", Kind = "Razer", HwId = "1532:00e6", Ok = true };
            rows.Add(atk); rows.Add(rz);
            var plan = sched.Next(0, RefreshReason.Tick, false, false, false, rows, prefs);
            sched.Commit(plan, rows, prefs);
            var d = Interface(6);
            var m = Reader.ScyroxStatus(d, null);
            plan = sched.Next(1, RefreshReason.Devices, false, false, false, rows, prefs);
            plan.Other = ReadMode.Details;
            plan.MarkScyrox(m.Id,true);
            rows.Add(m);
            sched.Commit(plan, rows, prefs);
            Check(m.Connecting && m.OfflineLabel == "连接中", "new device timeout");
            plan = sched.Next(2, RefreshReason.Tick, false, false, false, rows, prefs);
            Check(plan.For(m.Id) == ReadMode.None, "no immediate burst");
            for (int t = 5; t <= 10; t += 5)
            {
                plan = sched.Next(t, RefreshReason.Tick, false, false, false, rows, prefs);
                Check(plan.For(m.Id) == ReadMode.Details && !plan.Empty, "delayed retry");
                Check(plan.For(atk.Id) == ReadMode.None && plan.For(rz.Id,true) == ReadMode.None, "no queries on unrelated mice");
                plan.MarkScyrox(m.Id,true);
                rows[2] = Reader.ScyroxStatus(d, Status(succeeds && t == 10));
                sched.Commit(plan, rows, prefs);
            }
            Check(!rows[2].Connecting && rows[2].Ok == succeeds, "stop at success or limit");
            if (!succeeds) Check(rows[2].OfflineLabel == "未连接", "receiver responded without wireless mouse");
            plan = sched.Next(20, RefreshReason.Tick, false, false, false, rows, prefs);
            Check(plan.For(m.Id) == ReadMode.None, "bounded recovery");
        }

        static void DeferredAndUnplug()
        {
            var scheduler = new DevicePolling();
            var prefs = new RefreshProfiles();
            var d = Reader.ScyroxStatus(Interface(6), null);
            var list = new List<DeviceInfo> { d };
            var plan = scheduler.Next(0, RefreshReason.Tick, false, false, false, list, prefs);
            plan.MarkScyrox(d.Id, false);
            scheduler.Commit(plan, list, prefs);
            Check(plan.DeferredScyrox(d.Id) && !plan.TriedScyrox(d.Id), "skipped read must not count as timeout");
            plan = scheduler.Next(5, RefreshReason.Tick, false, false, false, list, prefs);
            Check(plan.Rescan && plan.For(d.Id) == ReadMode.Details, "re-enumerate incomplete descriptors");
            scheduler.Commit(plan,new List<DeviceInfo>(),prefs);
            Check(scheduler.Next(10,RefreshReason.Tick,false,false,false,list,prefs).Empty,"unplug cancels recovery");

            prefs.Bind(list);
            prefs.Set(d,new PollRule(-1,-1));
            plan = scheduler.Next(20,RefreshReason.Devices,false,false,false,new List<DeviceInfo>(),prefs);
            plan.MarkScyrox(d.Id,true);
            scheduler.Commit(plan,list,prefs);
            Check(!d.Connecting && scheduler.Next(25,RefreshReason.Tick,false,false,false,list,prefs).For(d.Id) == ReadMode.None,
                "user manual-only rule wins");
        }

        public static int Main()
        {
            VerifyState();
            Retry(true);
            Retry(false);
            DeferredAndUnplug();
            Console.WriteLine("Scyrox status checks passed: " + checks);
            return 0;
        }
    }
}
