using System;
using System.Collections.Generic;
using System.IO;

namespace mouseTOOLmrpt
{
    internal static class ProfileTests
    {
        static int checks;
        static void Check(bool ok,string message)
        {
            if (!ok) throw new Exception(message);
            checks++;
        }
        static DeviceInfo Mouse(string kind,string model,string id)
        {
            return new DeviceInfo { Kind=kind, Id=id, HwId=model, Ok=true, Level=80, Name=model };
        }
        public static int Main()
        {
            var a = Mouse("ATK","atk:01361e","device-A");
            var b = Mouse("ATK","atk:01361e","device-B");
            var r = Mouse("Razer","1532:00e6","viper");
            var list = new List<DeviceInfo>{a,b,r};
            var prefs = new RefreshProfiles();
            var scheduler = new DevicePolling();
            var first = scheduler.Next(0,RefreshReason.Tick,false,false,false,new List<DeviceInfo>(),prefs);
            scheduler.Commit(first,list,prefs);
            prefs.Set(a,new PollRule(60,30));
            prefs.Set(b,new PollRule(600,-1));
            prefs.Set(r,new PollRule(120,60));
            var plan = scheduler.Next(60,RefreshReason.Tick,false,false,false,list,prefs);
            Check(plan.For(a.Id)==ReadMode.Battery && plan.For(b.Id)==ReadMode.None && plan.For(r.Id,true)==ReadMode.None,"isolated ATK refresh");
            plan=scheduler.Next(90,RefreshReason.Open,false,true,false,list,prefs);
            Check(plan.For(a.Id)==ReadMode.Details && plan.For(b.Id)==ReadMode.None && plan.For(r.Id,true)==ReadMode.Details,"per-device panel");
            plan=scheduler.Next(91,RefreshReason.Open,false,true,false,list,prefs);
            Check(plan.For(a.Id)==ReadMode.None && plan.For(b.Id)==ReadMode.None && plan.For(r.Id,true)==ReadMode.None,"reopen");
            plan=scheduler.Next(210,RefreshReason.Tick,true,false,false,list,prefs);
            Check(plan.PauseRazer && plan.For(r.Id,true)==ReadMode.None && plan.For(a.Id)==ReadMode.None,"full screen");
            plan=scheduler.Next(211,RefreshReason.Tick,false,false,false,list,prefs);
            Check(plan.For(r.Id,true)==ReadMode.Battery && plan.For(a.Id)==ReadMode.Battery,"resume overdue");
            plan=scheduler.Next(600,RefreshReason.Tick,false,false,false,list,prefs);
            Check(plan.For(b.Id)==ReadMode.Battery,"long period cannot be reset by other mouse");
            prefs.Set(r,new PollRule(-1,-1));
            plan=scheduler.Next(1200,RefreshReason.Open,false,true,false,list,prefs);
            Check(plan.For(r.Id,true)==ReadMode.None && plan.For(b.Id)==ReadMode.None,"panel manual only");
            plan=scheduler.Next(1201,RefreshReason.Manual,false,true,false,list,prefs);
            Check(plan.For(a.Id)==ReadMode.Manual && plan.For(b.Id)==ReadMode.Manual && plan.For(r.Id,true)==ReadMode.Manual,"manual always works");
            plan=scheduler.Next(1801,RefreshReason.Devices,false,false,false,list,prefs);
            Check(plan.For(r.Id,true)==ReadMode.None,"device changes respect manual");
            Check(plan.For("new-bridge")==plan.Other,"new device uses discovery");
            var path=Path.Combine(Path.GetTempPath(),"mb-prefs-"+Guid.NewGuid().ToString("N")+".ini");
            try
            {
                prefs.FollowActive=false;
                prefs.Save(path);
                Check(!File.ReadAllText(path).Contains("device-A"),"no raw ID");
                var restored=RefreshProfiles.Load(path);
                list.Reverse();
                restored.Bind(list);
                Check(!restored.FollowActive && restored.Find(a).Background==60 && restored.Find(b).Background==600,"reload in different order");
                var moved=Mouse("Razer",r.HwId,"new computer");
                var twin=Mouse("ATK",a.HwId,"new receiver");
                restored.Bind(new List<DeviceInfo>{moved,twin});
                Check(restored.Find(moved).Panel==-1,"unique model fallback");
                Check(restored.Find(twin)==null,"ambiguous device not guessed");
                restored.Bind(list);
                restored.Set(b,new PollRule());
                restored.Bind(new List<DeviceInfo>{b});
                Check(restored.Find(b)==null || restored.Find(b).Automatic,"sibling unplug does not transfer frequency");
                File.WriteAllText(path,"follow=1\r\n1532:00e6/test=1,2\r\n");
                restored=RefreshProfiles.Load(path);
                restored.Bind(list);
                Check(restored.Find(r)==null && restored.FollowActive,"invalid periods ignored");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
            Console.WriteLine("Profile tests passed: "+checks);
            return 0;
        }
    }
}
