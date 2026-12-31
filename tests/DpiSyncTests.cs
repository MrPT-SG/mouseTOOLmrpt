using System;
using System.Collections.Generic;
using System.Linq;

namespace mouseTOOLmrpt
{
    // 仅使用模拟的接口和位移，不注册输入、不打开硬件。
    internal static class DpiSyncTests
    {
        static int count;

        static void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException(name);
            count++;
        }

        static DeviceInfo Device(string vidpid, string mi, string instance, string hw)
        {
            string path = @"\\?\hid#vid_" + vidpid.Replace(":", "&pid_") + "&mi_" + mi +
                "&col02#7&" + instance + "&0&0002#{guid}";
            return new DeviceInfo { Path = path, Id = Hid.PhysicalId(path), Ok = true, Dpi = 812,
                Kind = hw.StartsWith("atk:") ? "ATK" : "Razer", HwId = hw };
        }

        static RawMice.MouseRef Mouse(string vidpid, string mi, string instance)
        {
            var d = Device(vidpid, mi, instance, vidpid);
            return new RawMice.MouseRef { Path = d.Path, Id = d.Id, HwId = vidpid };
        }

        static RawMice.Track Move(string id, double dpi, int axis)
        {
            var track = new RawMice.Track { Id = id };
            for (int i = 0; i <= 250; i++)
            {
                double p = i * dpi / 60.0;
                track.Points.Add(new RawMice.Point { T = 700 + i * 4, X = axis == 2 ? 0 : p, Y = axis == 2 ? -p : 0 });
                track.Packets++;
            }
            return track;
        }

        public static int Main()
        {
            var viper = Device("1532:00e6", "03", "controlR", "1532:00e6");
            var a9 = Device("373b:1278", "01", "controlA", "atk:01361e");
            var list = new List<DeviceInfo> { viper, a9 };
            var inputs = new List<RawMice.MouseRef> {
                Mouse("1532:00e6", "00", "motionR"), Mouse("1532:00e6", "01", "buttonsR"),
                Mouse("373b:1278", "00", "motionA"), Mouse("373b:1278", "01", "controlA")
            };
            Guid r = Guid.NewGuid(), a = Guid.NewGuid(), b = Guid.NewGuid();
            Func<string, Guid> group = p => p.Contains("second") ? b : p.Contains("1532") ? r : a;
            var left = RawMice.Sources(viper, list, inputs, group);
            var right = RawMice.Sources(a9, list, inputs, group);
            Check(left.Count == 2 && right.Count == 2, "both MI interfaces of both mice");
            Check(right.Contains(inputs[2].Id), "ATK movement MI differs from command MI and model CID");
            Check(!left.Intersect(right).Any(), "no shared stream");
            var tracks = new Dictionary<string, RawMice.Track>();
            foreach (int axis in new[] { 0, 1, 2 })
            {
                tracks.Clear();
                tracks[inputs[0].Id] = Move(inputs[0].Id, 800, axis);
                var reference = RawMice.SelectTrack(left, tracks, axis, 500);
                Check(reference != null && RawMice.SelectTrack(right, tracks, axis, 500) == null, "single input remains independent");
                var noise = Move(inputs[3].Id, 1, axis);
                tracks[noise.Id] = noise;
                tracks[inputs[2].Id] = Move(inputs[2].Id, 812, axis);
                var target = RawMice.SelectTrack(right, tracks, axis, 500);
                Check(target.Id == inputs[2].Id, "motion wins over small movement on command collection");
                SensMatch.Result result;
                Check(SensMatch.Analyze(reference.Points, target.Points, 700, 1700, 812, axis, out result) == SensMatch.Fail.None &&
                    result.Dpi == 800, "target A9, axis " + axis);
                Check(SensMatch.Analyze(target.Points, reference.Points, 700, 1700, 800, axis, out result) == SensMatch.Fail.None &&
                    result.Dpi == 812, "reference A9, axis " + axis);
                Check(SensMatch.DirectionConsistency(reference.Points, 700, axis) > 0.99,
                    "straight path direction, axis " + axis);
            }
            SensMatch.Result sequential;
            Check(SensMatch.AnalyzeSequential(800, 1600, 1600, out sequential) == SensMatch.Fail.None &&
                sequential.Dpi == 800 && sequential.Sequential && Math.Abs(sequential.Scale - 0.5) < 0.0001,
                "sequential calibration lowers target DPI when its counts are higher");
            Check(SensMatch.AnalyzeSequential(1600, 800, 800, out sequential) == SensMatch.Fail.None &&
                sequential.Dpi == 1600, "sequential calibration raises target DPI when reference counts are higher");
            Check(SensMatch.AnalyzeSequential(399, 1600, 1600, out sequential) == SensMatch.Fail.InsufficientPackets,
                "sequential calibration rejects short paths");
            Check(SensMatch.AnalyzeSequential(800, 1600, 50000, out sequential) == SensMatch.Fail.InvalidInput,
                "sequential calibration rejects out-of-range DPI");
            var backtrack = new List<RawMice.Point> {
                new RawMice.Point { T = 1, X = 0, Y = 0 },
                new RawMice.Point { T = 2, X = 100, Y = 0 },
                new RawMice.Point { T = 3, X = 20, Y = 0 },
                new RawMice.Point { T = 4, X = 100, Y = 0 }
            };
            Check(SensMatch.DirectionConsistency(backtrack, 1, 1) < 0.40,
                "sequential calibration flags repeated backtracking");
            var other = Device("373b:1278", "01", "secondCmd", "atk:01361e");
            list.Add(other);
            inputs.Add(Mouse("373b:1278", "00", "secondRaw"));
            var extra = RawMice.Sources(other, list, inputs, group);
            Check(extra.Count == 1 && !extra.Intersect(right).Any(), "two A9 receivers");
            Check(RawMice.SelectTrack(extra, tracks, 1, 500) == null, "stationary same-model device does not inherit motion");
            Check(RawMice.Sources(other, list, inputs, p => Guid.Empty).Count == 0, "ambiguous fallback rejected");
            viper.Unknown = true;
            viper.Ok = false;
            Check(RawMice.Sources(viper, list, inputs, group).Count == 2, "unreadable battery does not preclude reference");
            Check(ActiveMouse.Match(inputs[0].Id, list, inputs, group) == null, "tray still ignores unrecognized reference");
            Console.WriteLine("DPI sync checks passed: " + count);
            return 0;
        }
    }
}
