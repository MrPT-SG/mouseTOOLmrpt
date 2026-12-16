using System;
using System.Collections.Generic;

namespace mouseTOOLmrpt
{
    // Compile alongside mouseTOOLmrpt.cs with /main:mouseTOOLmrpt.RefreshTests.
    internal static class RefreshTests
    {
        static int checks;

        static void Check(bool condition, string scenario)
        {
            if (!condition) throw new InvalidOperationException(scenario);
            checks++;
        }

        static void BackgroundPolling()
        {
            var schedule = new RefreshSchedule();
            var plan = schedule.Next(0, RefreshReason.Tick, false, false, false, false);
            Check(plan.Razer == ReadMode.Details && plan.Other == ReadMode.Details, "Initial details");
            plan = schedule.Next(119, RefreshReason.Tick, false, false, false, false);
            Check(plan.Other == ReadMode.None, "Other before 120s");
            plan = schedule.Next(120, RefreshReason.Tick, false, false, false, false);
            Check(plan.Other == ReadMode.Battery && plan.Razer == ReadMode.None, "Other at 120s");
            plan = schedule.Next(240, RefreshReason.Tick, false, false, false, false);
            Check(plan.Other == ReadMode.Battery, "Other at 240s");
            plan = schedule.Next(299, RefreshReason.Tick, false, false, false, false);
            Check(plan.Razer == ReadMode.None, "Razer before 300s");
            plan = schedule.Next(300, RefreshReason.Tick, false, false, false, false);
            Check(plan.Razer == ReadMode.Battery && plan.Other == ReadMode.None, "Razer at 300s");

            schedule = new RefreshSchedule();
            schedule.Next(0, RefreshReason.Tick, false, false, true, false);
            plan = schedule.Next(59, RefreshReason.Tick, false, false, true, false);
            Check(plan.Other == ReadMode.None, "Charging before 60s");
            plan = schedule.Next(60, RefreshReason.Tick, false, false, true, false);
            Check(plan.Other == ReadMode.Battery, "Charging at 60s");
        }

        static void GameAndPanel()
        {
            var schedule = new RefreshSchedule();
            schedule.Next(0, RefreshReason.Tick, false, false, false, false);
            var plan = schedule.Next(300, RefreshReason.Tick, true, false, false, false);
            Check(plan.Razer == ReadMode.None, "Suspend automatic Razer reads in game");
            plan = schedule.Next(301, RefreshReason.Tick, false, false, false, false);
            Check(plan.Razer != ReadMode.None, "Catch up on game exit");
            plan = schedule.Next(302, RefreshReason.Tick, false, false, false, false);
            Check(plan.Razer == ReadMode.None, "Catch up only once");

            schedule = new RefreshSchedule();
            schedule.Next(0, RefreshReason.Open, false, true, false, false);
            plan = schedule.Next(29, RefreshReason.Tick, false, true, false, false);
            Check(plan.Other == ReadMode.None, "Panel before 30s");
            plan = schedule.Next(30, RefreshReason.Tick, false, true, false, false);
            Check(plan.Other != ReadMode.None && plan.Razer == ReadMode.None, "Panel at 30s");
            plan = schedule.Next(59, RefreshReason.Tick, false, true, false, false);
            Check(plan.Razer == ReadMode.None, "Panel before 60s");
            plan = schedule.Next(60, RefreshReason.Tick, false, true, false, false);
            Check(plan.Razer != ReadMode.None && plan.Other != ReadMode.None, "Panel at 60s");

            schedule = new RefreshSchedule();
            schedule.Next(0, RefreshReason.Open, false, true, false, false);
            plan = schedule.Next(1, RefreshReason.Open, false, true, false, false);
            Check(plan.Razer == ReadMode.None, "Immediate reopen");
            plan = schedule.Next(59, RefreshReason.Open, false, true, false, false);
            Check(plan.Razer == ReadMode.None, "Reopen before 60s");
            plan = schedule.Next(59, RefreshReason.Manual, false, true, false, false);
            Check(plan.Razer == ReadMode.Manual && plan.Other == ReadMode.Manual, "Manual override");
            plan = schedule.Next(60, RefreshReason.Devices, false, false, false, false);
            Check(plan.Rescan && plan.Razer == ReadMode.None, "Unrelated USB event keeps Razer cooldown");
            plan = schedule.Next(61, RefreshReason.Open, true, true, false, false);
            Check(plan.PauseRazer && plan.Razer == ReadMode.None, "Opening during full screen");
            plan = schedule.Next(62, RefreshReason.Manual, true, true, false, false);
            Check(!plan.PauseRazer && plan.Razer == ReadMode.Manual, "Manual refresh in full screen");
            plan = schedule.Next(63, RefreshReason.Tick, false, false, false, false);
            Check(plan.Rescan && plan.Razer == ReadMode.None, "No duplicate after manual game refresh");

            schedule = new RefreshSchedule();
            int razerReads = 0, otherReads = 0;
            for (int sec = 0; sec < 3600; sec += 5)
            {
                plan = schedule.Next(sec, RefreshReason.Tick, false, false, true, false);
                if (plan.Razer != ReadMode.None) razerReads++;
                if (plan.Other != ReadMode.None) otherReads++;
            }
            Check(razerReads == 12 && otherReads == 60, "Independent one-hour polling counts");
        }

        static void DeviceEvents()
        {
            var schedule = new RefreshSchedule();
            schedule.Next(0, RefreshReason.Tick, false, false, false, false);
            var plan = schedule.Next(119, RefreshReason.Devices, false, false, false, false);
            Check(plan.Rescan && plan.Other == ReadMode.None && plan.Razer == ReadMode.None, "Rescan alone cannot force mouse I/O");
            plan = schedule.Next(120, RefreshReason.Tick, false, false, false, false);
            Check(plan.Other == ReadMode.Battery, "Unrelated USB event must not defer the next sample");
            plan = schedule.Next(145, RefreshReason.Resume, false, false, false, false);
            Check(plan.Rescan && plan.Other == ReadMode.Details && plan.Razer == ReadMode.None, "Resume keeps Razer cooldown");
            plan = schedule.Next(300, RefreshReason.Devices | RefreshReason.Resume, true, false, false, false);
            Check(plan.PauseRazer && plan.Razer == ReadMode.None, "Resume while fullscreen");
            var atk = new Hid.Dev { Vid = Hid.ATK_VID, Path = "id1", UsagePage = 0xff02, Usage = 2, InLen = 17, OutLen = 17 };
            var before = new List<Hid.Dev> { atk };
            var current = new List<Hid.Dev>(before);
            current.Add(new Hid.Dev { Path = "keyboard", UsagePage = 1, Usage = 6 });
            Check(!Reader.HasNewMouseInterface(before, current), "Keyboard attached");
            current.Add(new Hid.Dev { Vid = Hid.RAZER_VID, Path = "rz", FeatLen = 91 });
            Check(!Reader.HasNewMouseInterface(before, current), "Razer arrival does not request full ATK scan");
            Check(Reader.HasNewMouseInterface(new List<Hid.Dev>(), current), "New ATK command interface");
            Check(!Reader.HasNewMouseInterface(current, new List<Hid.Dev>()), "Unplug only");
            current.Add(new Hid.Dev { Vid = Hid.SCYROX_VID, Path = "sc", UsagePage = 0xff00, OutLen = 64 });
            Check(Reader.HasNewMouseInterface(before, current), "New Scyrox command interface");
        }

        static void AtkDpi()
        {
            byte[] reply = { 8, 8, 0, 0x1b, 6, 4, 0x2b, 3, 0xe7, 3, 0, 0, 0, 0, 0, 0, 0 };
            int sum = 0;
            foreach (byte b in reply) sum += b;
            reply[16] = (byte)((0x55 - sum) & 255);
            int x, y;
            Check(Reader.DecodeAtkDpi(reply, 0x1b06, out x, out y) && x == 812 && y == 1000, "Independent X and Y at stage 2");
            Check(!Reader.DecodeAtkDpi(reply, 0x1b00, out x, out y), "Reject another DPI stage");
            reply[9] ^= 1;
            Check(!Reader.DecodeAtkDpi(reply, 0x1b06, out x, out y), "Reject DPI checksum mismatch");
            Check(!Reader.DecodeAtkDpi(null, 0x1b06, out x, out y), "No response");
        }

        static DeviceInfo Reading(int level, int charge = 0, int step = 1, string id = "A", bool cached = false)
        {
            return new DeviceInfo { Id = id, Level = level, Charge = charge,
                BatteryStep = step, Ok = true, Cached = cached };
        }

        static DeviceInfo Feed(ReadingFilter filter, DeviceInfo reading)
        {
            var list = new List<DeviceInfo> { reading };
            filter.Confirm(list);
            return list[0];
        }

        static void FilterReadings()
        {
            var filter = new ReadingFilter();
            Feed(filter, Reading(80, step: 5));
            Check(Feed(filter, Reading(75, step: 5)).Level == 75, "One 5% step");

            filter = new ReadingFilter();
            Feed(filter, Reading(50));
            var charging = Feed(filter, Reading(51, charge: 1));
            Check(charging.Level == 51 && charging.Charge == 1, "Charging transition");

            filter = new ReadingFilter();
            Feed(filter, Reading(20, 1));
            var held = Feed(filter, Reading(28, 1));
            Check(held.Cached && held.Level == 20, "Pending jump cannot become a history sample");
            Check(Feed(filter, Reading(36, 1)).Level == 36, "Continued fast charging");
            Check(Feed(filter, Reading(100, 1)).Level == 36, "Reject single 100% spike during charging");
            filter.Confirm(new List<DeviceInfo>());
            Check(Feed(filter, Reading(82)).Level == 82, "Unplug clears filter state");

            filter = new ReadingFilter();
            Feed(filter, Reading(60));
            Check(Feed(filter, Reading(100)).Level == 60, "Reject single 100% spike");
            Check(Feed(filter, Reading(59)).Level == 59, "Recover after spike");

            filter = new ReadingFilter();
            Feed(filter, Reading(50));
            Check(Feed(filter, Reading(30)).Level == 50, "Hold large drop");
            Check(Feed(filter, Reading(29)).Level == 29, "Confirm continued drop");

            filter = new ReadingFilter();
            Feed(filter, Reading(60));
            Check(Feed(filter, Reading(20)).Level == 60, "Hold first 20% reading");
            Check(Feed(filter, Reading(20)).Level == 20, "Confirm repeated 20% reading");

            filter = new ReadingFilter();
            Feed(filter, Reading(60));
            Feed(filter, Reading(20));
            Feed(filter, Reading(20, cached: true));
            Check(Feed(filter, Reading(60)).Level == 60, "Cached reading cannot confirm a drop");

            filter = new ReadingFilter();
            filter.Confirm(new List<DeviceInfo> { Reading(80), Reading(30, id: "B") });
            var pair = new List<DeviceInfo> { Reading(29, id: "B"), Reading(30) };
            filter.Confirm(pair);
            Check(pair[0].Level == 29 && pair[1].Level == 80, "Filter by device ID across reorder");
        }

        public static int Main()
        {
            try
            {
                BackgroundPolling();
                GameAndPanel();
                DeviceEvents();
                AtkDpi();
                FilterReadings();
                Console.WriteLine("Refresh tests passed ({0} checks).", checks);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }
    }
}
