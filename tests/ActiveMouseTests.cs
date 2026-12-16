using System;
using System.Collections.Generic;

namespace mouseTOOLmrpt
{
    // Offline only. Use /main:mouseTOOLmrpt.ActiveMouseTests with mouseTOOLmrpt.cs and ActiveMouse.cs.
    static class ActiveMouseTests
    {
        static int checks;

        static void Check(bool ok, string scenario)
        {
            if (!ok) throw new InvalidOperationException(scenario);
            checks++;
        }

        static DeviceInfo Make(string key, string instance)
        {
            string id = Hid.PhysicalId(@"\\?\hid#vid_" + key.Replace(":", "&pid_") +
                "&mi_01&col02#7&" + instance + "&0&0002#{guid}");
            return new DeviceInfo { Id = id, HwId = key, Kind = "ATK", Ok = true, Level = 50 };
        }

        static RawMice.MouseRef Raw(string id)
        {
            return new RawMice.MouseRef { Id = id, HwId = RawMice.VidPid(id) };
        }

        static void Mapping()
        {
            var first = Make("373b:1278", "111");
            first.HwId = "atk:01361e";
            var second = Make("373b:1278", "222");
            var other = Make("1532:00e6", "333");
            var list = new List<DeviceInfo> { first, second, other };
            var raw = new List<RawMice.MouseRef> { Raw(first.Id), Raw(second.Id), Raw(other.Id) };
            string alt = first.Id.Replace("mi_01", "mi_00");
            Check(ActiveMouse.HasChoice(list), "Multiple battery devices");
            Check(ActiveMouse.Match(first.Id.ToUpperInvariant(), list, raw) == first.Id, "Exact match before model");
            Check(ActiveMouse.Match(second.Id, list, null) == second.Id, "Exact match without cache");
            Check(ActiveMouse.Match(alt, list, raw) == null, "Ambiguous command paths");
            second.Ok = false;
            raw = new List<RawMice.MouseRef> { Raw(alt) };
            Check(ActiveMouse.Match(alt, list, raw) == null, "Sleeping sibling still counts");
            Check(ActiveMouse.Match(second.Id, list, raw) == null, "Sleeping exact match rejected");
            list.Remove(second);
            Check(ActiveMouse.Match(alt, list, raw) == first.Id, "Unique USB IDs despite ATK CID");
            Check(ActiveMouse.Match(alt, list, null) == null, "No fallback without enumeration");
            Check(ActiveMouse.Match(first.Id.Replace("111", "555"), list, raw) == null, "New unlisted device");
            raw.Add(Raw(second.Id));
            Check(ActiveMouse.Match(alt, list, raw) == null, "Ambiguous raw inputs");
            first.Path = "receiver-A";
            second.Path = "receiver-B";
            raw[0].Path = "input-A";
            var receiverA = Guid.NewGuid();
            var receiverB = Guid.NewGuid();
            Func<string, Guid> group = p => p == "input-A" || p == "receiver-A" ? receiverA : receiverB;
            Check(ActiveMouse.Match(alt, list, raw, group) == first.Id, "Group two collections on a physical mouse");
            list.Add(second);
            second.Ok = true;
            Check(ActiveMouse.Match(alt, list, raw, group) == first.Id, "Separately grouped same-model receivers");
            Check(ActiveMouse.Match(alt, list, raw, p => receiverA) == null, "Shared container is ambiguous");
            Check(ActiveMouse.Match(alt, list, raw, p => p == "input-A" ? receiverA : receiverB) == null, "Different containers");
            list.Remove(second);
            Check(ActiveMouse.Match(null, list, raw) == null, "Missing input handle");
            Check(ActiveMouse.Match("373b:1278", list, raw) == null, "VID:PID alone is insufficient");
            first.Unknown = true;
            Check(!ActiveMouse.HasChoice(list) && ActiveMouse.Match(first.Id, list, raw) == null, "Unknown mouse");
            first.Unknown = false;
            first.Charge = 1; first.Link = "有线"; first.Level = 1;
            Check(!ActiveMouse.HasChoice(list) && ActiveMouse.Match(first.Id, list, raw) == null, "No battery");
            first.Level = 80;
            Check(ActiveMouse.HasChoice(list) && ActiveMouse.Match(first.Id, list, raw) == first.Id, "Charging mouse");
            list.Remove(first);
            Check(!ActiveMouse.HasChoice(list) && ActiveMouse.Match(first.Id, list, raw) == null, "Removed mouse");
            list.Add(other.Copy());
            Check(!ActiveMouse.HasChoice(list) && ActiveMouse.Match(other.Id, list, raw) == null, "Duplicate rows");
        }

        static void Registration()
        {
            var log = new List<bool>();
            var probe = new ActiveMouse.Probe(on => { log.Add(on); return true; });
            Check(probe.Open(100) && !probe.Open(110), "No duplicate registration");
            probe.Close(false); probe.Close(false);
            Check(!probe.Active && log.Count == 2 && log[0] && !log[1], "First event or timeout closes once");
            Check(!probe.Open(500) && log.Count == 2, "Ignore repeated updates");
            Check(probe.Open(1100), "Next window");
            probe.Close(true);
            Check(!probe.Active && log.Count == 3, "Measurement owns registration");
            Check(probe.Open(int.MaxValue - 500), "Near clock wrap");
            probe.Close(false);
            Check(!probe.Open(int.MinValue + 20) && probe.Open(int.MinValue + 510), "Clock wrap");
            probe.Close(false);
            int attempts = 0;
            probe = new ActiveMouse.Probe(on => { attempts++; return false; });
            Check(!probe.Open(100) && !probe.Open(200) && attempts == 1, "Failed registration is throttled");
            probe.Close(false);
            Check(attempts == 1, "Failed registration needs no cleanup");
            int removals = 0;
            probe = new ActiveMouse.Probe(on => on || ++removals > 1);
            Check(probe.Open(1) && !probe.Close(false) && !probe.Active, "Stop processing even on removal failure");
            Check(!probe.Open(1200) && probe.Close(false) && removals == 2, "Retry removal before registration");
            Check(probe.Open(1400) && probe.Close(true) && removals == 2, "No release after transfer");
        }

        public static void Main()
        {
            Mapping();
            Registration();
            var list = new List<DeviceInfo> { Make("373b:1278", "111"), Make("1532:00e6", "333") };
            var picker = new ActiveMouse(IntPtr.Zero);
            picker.Update(list, true);
            picker.Update(list, true);
            Check(picker.PreferredId == null, "Paused updates preserve fallback");
            picker.Stop();
            picker.Stop();
            picker.Update(list, false);
            picker.OnInput(IntPtr.Zero);
            Check(picker.PreferredId == null, "Stopped picker cannot restart");
            Console.WriteLine("ActiveMouse: {0} offline checks passed", checks);
        }
    }
}
