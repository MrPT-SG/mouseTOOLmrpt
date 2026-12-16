using System;
using System.Collections.Generic;
using System.Linq;

namespace mouseTOOLmrpt
{
    // Offline only. Compile with mouseTOOLmrpt.cs and /main:mouseTOOLmrpt.AtkMotionTests.
    static class AtkMotionTests
    {
        const string A9 = "atk:01361e", X1 = "atk:013d17", F1 = "atk:014014";
        static readonly byte[] Sample = {
            0x08, 0x08, 0, 0, 0xA9, 0x0A, 0x02, 0x53, 0x01, 0x54,
            0x1E, 0x37, 0, 0x55, 0, 0x55, 0xE9
        };
        static int cases;

        static byte[] Seal(byte[] frame)
        {
            int sum = 0;
            for (int i = 0; i < 16; i++) sum += frame[i];
            frame[16] = (byte)((0x55 - sum) & 255);
            return frame;
        }

        static byte[] Identity(string id)
        {
            var reply = new byte[17];
            reply[0] = 8; reply[1] = 0x10; reply[5] = 3;
            for (int i = 0; i < 3; i++)
                reply[6 + i] = Convert.ToByte(id.Substring(4 + 2 * i, 2), 16);
            return Seal(reply);
        }

        static byte[] State(int value)
        {
            byte[] frame = (byte[])Sample.Clone();
            frame[8] = (byte)value;
            frame[9] = (byte)(0x55 - value);
            return Seal(frame);
        }

        static byte[] ReadRequest()
        {
            var frame = new byte[17];
            frame[0] = 8; frame[1] = 8; frame[4] = 0xA9; frame[5] = 10;
            return Seal(frame);
        }

        static byte[] WriteRequest(byte[] before, int value)
        {
            var frame = (byte[])before.Clone();
            frame[1] = 7;
            frame[8] = (byte)value;
            frame[9] = (byte)(0x55 - value);
            return Seal(frame);
        }

        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        // Save a copy before returning each reply. Assertions run outside the delegate,
        // so a catch in the production code cannot hide an unexpected extra transfer.
        static void Run(string name, string id, int on, bool expected, params byte[][] replies)
        {
            var sent = new List<byte[]>();
            bool result = Reader.TrySetAtkMotion(id, on, delegate(byte[] frame)
            {
                int i = sent.Count;
                sent.Add(frame == null ? null : (byte[])frame.Clone());
                return i >= replies.Length || replies[i] == null ? null : (byte[])replies[i].Clone();
            });
            Check(sent.Count == replies.Length, name + " transfer count " + sent.Count + " vs " + replies.Length);
            for (int i = 0; i < sent.Count; i++)
            {
                byte[] frame = sent[i];
                string step = name + " transfer " + (i + 1);
                Check(frame != null && frame.Length == 17, step + " size");
                Check((frame.Sum(b => (int)b) & 255) == 0x55, step + " checksum");
                if (i == 0)
                    Check(frame[0] == 8 && frame[1] == 0x10 && frame[2] == 0, step + " identity request");
                else
                {
                    byte[] want = i == 2 ? WriteRequest(replies[1], on) : ReadRequest();
                    Check(frame.SequenceEqual(want), step + " unexpected bytes " + BitConverter.ToString(frame));
                }
            }
            Check(result == expected, name + " returned " + result);
            cases++;
        }

        static void RejectRead(string name, byte[] frame)
        {
            Run(name, A9, 0, false, Identity(A9), frame);
        }

        static int Main()
        {
            Check(Sample.SequenceEqual(State(1)), "A9 sample checksum");
            foreach (string id in new[] { A9, X1, F1 })
            {
                foreach (int on in new[] { 0, 1 })
                {
                    var before = on == 0 ? Sample : State(0);
                    string label = id + " -> " + on;
                    Run(label, id, on, true, Identity(id), before, WriteRequest(before, on), State(on));
                    Run(label + " unchanged", id, on, true, Identity(id), State(on));
                }
            }

            Run("unknown", "atk:ffff00", 1, false);
            Run("missing", null, 1, false);
            Run("invalid option", A9, 2, false);
            Run("negative option", X1, -1, false);
            Run("different supported model", A9, 0, false, Identity(X1));
            var cid = Identity(A9);
            cid[16] ^= 1;
            Run("identity checksum", A9, 0, false, cid);

            RejectRead("missing reply", null);
            RejectRead("short reply", Sample.Take(16).ToArray());
            RejectRead("oversize reply", Sample.Concat(new byte[] { 0 }).ToArray());
            RejectRead("invalid state", State(2));
            var corrupt = (byte[])Sample.Clone();
            corrupt[16] ^= 1;
            RejectRead("bad checksum", corrupt);
            // Corrupt one field at a time, preserving the outer frame checksum.
            foreach (int index in new[] { 0, 1, 2, 3, 4, 5, 7, 9, 11, 13, 15 })
            {
                byte[] frame = (byte[])Sample.Clone();
                frame[index] ^= 1;
                RejectRead("invalid field " + index, Seal(frame));
            }

            var write = WriteRequest(Sample, 0);
            Run("readback unchanged", A9, 0, false, Identity(A9), Sample, write, Sample);
            Run("readback timeout", A9, 0, false, Identity(A9), Sample, write, null);
            var badReadback = State(0);
            badReadback[16] ^= 1;
            Run("readback checksum", A9, 0, false, Identity(A9), Sample, write, badReadback);
            var changed = State(0);
            changed[6] = 1;
            changed[7] = 0x54;
            Run("neighbour changed", A9, 0, false, Identity(A9), Sample, write, Seal(changed));
            Run("missing acknowledgement", A9, 0, false, Identity(A9), Sample, null, State(0));
            var mouse = new DeviceInfo { Kind = "ATK", HwId = A9, MotionSync = 1,
                AtkMotionInterface = true, Ok = true, WriteCaps = "rate,sensor,sleep,motion" };
            Check(Reader.CanWriteAtkMotion(mouse), "supported online mouse");
            mouse.WriteCaps = "none";
            Check(!Reader.CanWriteAtkMotion(mouse), "read-only configuration");
            mouse.WriteCaps = "motion";
            mouse.Ok = false;
            Check(!Reader.CanWriteAtkMotion(mouse), "sleeping mouse");
            mouse.Ok = true;
            mouse.AtkMotionInterface = false;
            Check(!Reader.CanWriteAtkMotion(mouse), "different protocol");
            mouse.AtkMotionInterface = true;
            mouse.MotionSync = -1;
            Check(!Reader.CanWriteAtkMotion(mouse), "unknown state");
            cases += 5;
            Console.WriteLine("ATK Motion Sync offline tests passed: " + cases);
            return 0;
        }
    }
}
