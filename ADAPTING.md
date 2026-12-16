# 新鼠标型号适配指南

> 先确认鼠标型号和接口，再验证读取结果。只有确认协议后才考虑写入。
> 先读 [README.md](README.md) 了解项目结构。

---

## 0. 三条红线

1. **先识别、再只读、最后写入**。没有确认读数前，不写任何东西。
2. **禁止盲扫写入命令**。本项目曾因遍历 `class 0x00–0x0F × cmd 0x80–0xFF` 把一只雷蛇板载曲线写坏。不要重做这类扫描。
3. **每次写入必须：备份原值 → 写入 → 回读比对 → 失败回滚**。没有回读的写入一律视为未完成。

另外：保持 **C# 5 语法，使用 .NET Framework 自带的库**；不要复制 AGPL 项目的代码。

---

## 1. 先判断能不能“零代码”接入

| 情况 | 做法 |
|---|---|
| 同厂商、同协议（Razer `1532`、ATK `373B`、达摩鲨 `1915`） | 只改 `models.ini`：名称、头像、`write=` 能力，通常直接可用 |
| 同厂商但协议版本不同 | 先只读验证，再按第 3 节加分支 |
| 新 VID | 需要加代码：枚举白名单 + 读取函数 |

`models.ini` 示例：

```ini
[1b1c:1b5e]
name=海盗船 Katar Pro
color=#F0B429
write=none          ; 先只读；确认写入流程后再改成 rate 等
```

- 键：`vid:pid`（四位小写十六进制）
- ATK 接收器共用 VID/PID 时用型号指纹键 `[atk:xxxxxx]`
- `write=` 不写时：已知 ATK 型号按内置能力，Razer 默认允许回报率，其它只读
- 改完存盘即生效，不用重新编译

---

## 2. 第 0 步：收集信息（不改代码）

需要拿到：

- 型号、连接方式（有线 / 2.4G / 蓝牙）、是否经过接收器
- VID / PID
- 命令接口的 `UsagePage / Usage`
- Feature Report / Output Report 长度
- 官方驱动（Synapse、ATK Hub、厂商网页驱动）能读/能写哪些项

推荐工具：

- **UsbTreeView**：看 VID/PID、接口、UsagePage、报告长度
- **Wireshark + USBPcap**：抓官方驱动的一次“读电量 / 读 DPI”，作为协议依据
- 项目自带的 `Hid.Enumerate(true)`（枚举全部 HID，不做读写）可以作为程序内的信息源

把枚举结果整理成一张表再动手，例如：

> 插上新鼠标后，面板会出现一行「我的鼠标」，信息行显示 VID:PID；先用它确认设备已被系统枚举。

```
Path        \\?\hid#vid_1b1c&pid_1b5e&mi_01&col02#...
VID/PID     1b1c:1b5e
UsagePage   0xFF00   Usage 0x0001
In/Out/Feat 64 / 64 / 0
Product     Corsair Katar Pro Wireless
```

---

## 3. 第 1 步：只读电量（必须）

代码位置（`mouseTOOLmrpt.cs`）：

1. **加入枚举白名单**
   - `Hid` 顶部常量区新增 `public const ushort XXX_VID = 0x1B1C;`
   - `Hid.IsTargetPath`加入新 VID；否则枚举阶段会直接跳过，一条命令都不会发
2. **新增读取函数**（仿照 `Reader.ReadDarmo`，约 1338 行）

```csharp
// 新厂商：只读电量。长度不符时一条命令都不发（门禁）
static List<DeviceInfo> ReadXxx(List<Hid.Dev> devs)
{
    var result = new List<DeviceInfo>();
    var seen = new HashSet<string>();
    foreach (var d in devs)
    {
        if (TimeUp) break;
        if (d.Vid != Hid.XXX_VID) continue;
        if (d.UsagePage != 0xFF00) continue;            // 换成实际命令接口
        if (d.OutLen < 64 && d.FeatLen < 64) continue;  // 门禁

        var info = new DeviceInfo { Kind = "Xxx" };
        using (var c = new Hid.Chan(d.Path))
        {
            if (!c.Ok) continue;
            byte[] r;
            try { r = c.Feature(BuildBatteryFrame(), 800); } catch { continue; }
            if (r == null || r.Length < 8 || r[1] != 0x8E) continue;  // 回显/校验通过才算数

            info.Ok = true;
            info.Level = Math.Max(0, Math.Min(100, r[7]));
            info.Charge = r[6];
            info.Path = d.Path;
            info.Id = Hid.PhysicalId(d.Path);
            info.HwId = d.Vid.ToString("x4") + ":" + d.Pid.ToString("x4");
            info.Name = string.IsNullOrEmpty(d.Product) ? "Xxx 鼠标" : d.Product;
            info.Link = "无线";
        }
        if (info.Ok && seen.Add(info.Id)) result.Add(info);
    }
    return result;
}
```

3. **接入 `Reader.ReadAll`**

```csharp
sw.Restart(); try { list.AddRange(ReadXxx(all)); } catch { } MsXxx = sw.ElapsedMilliseconds;
```

4. **`models.ini` 登记名称/颜色**

验收（只读）：

- 用 `mouseTOOLmrpt.exe --cli` 读取一次，并和官方驱动核对电量
- 插拔接收器、鼠标休眠/唤醒后能恢复
- 不影响其它 HID（音频、键盘、触控板）
- 面板与任务栏小条显示正常；CPU/GDI 无明显增长

---

## 4. 第 2 步：扩展只读信息（可选）

DPI、回报率、固件、休眠等，只在**抓包确认读命令**后添加：

- 用 USBPcap 抓官方软件点一次“读取”，记录完整报文与应答
- 只回放**读**命令；写命令一律不碰
- 在 `DeviceInfo` 里填 `Dpi / DpiY / Rate / Slot / Firmware / SensorMode / SleepSec`
- 字节偏移和缩放写进注释，注明来源（抓包/官方软件版本）

> 没有抓包依据时，宁可只显示电量，也不要猜。

---

## 5. 第 3 步：写入（可选，风险最高）

前提：读命令 100% 确认、官方软件确实能改、知道原值编码。

模板参考 `Reader.SetSleep`：备份 → 写入 → `Thread.Sleep` → 回读 → 不一致回写原值。

> DPI 不提供写入：本工具只读 DPI，界面上不暴露任何改 DPI 的入口。

```csharp
public static bool WriteXxxSetting(DeviceInfo info, int value, out string msg)
{
    msg = null;
    if (info == null || info.Kind != "Xxx") { msg = "不支持写入"; return false; }

    // 1) 读原始值/原始块并保存
    // 2) 组帧、计算校验
    // 3) 写入，检查应答
    // 4) 等待设备生效（100–200ms）
    // 5) 回读，等于目标值才算成功
    // 6) 不等则用原始值回写，并返回失败
    return true;
}
```

同时在 `models.ini` 用 `write=` 声明能力；未声明默认只读。UI 侧的门禁在 `Reader.CanWriteRate` / `CanWriteSensorMode` / `CanWriteSleep`。

写入验收：

- 以**原值**写一次 → 回读一致（不改变设备状态）
- 改成新值 → 回读一致 → 再改回原值
- 写入过程中拔掉设备：应报失败，原值不丢
- 重启、插拔、休眠唤醒后设置仍正确
- 官方驱动同时运行时，确认不会被回写覆盖

---

## 6. 第 4 步：接入界面（按需要）

| 功能 | 需要做什么 |
|---|---|
| 面板显示 | `DeviceInfo` 填好即可；名称/头像走 `models.ini` / `avatar.ini` |
| 回报率/传感器/休眠可点 | 实现写入函数，并让 `CanWriteRate` 等返回 true |
| DPI 只读显示 | 填好 `DeviceInfo.Dpi / DpiY` 即可；写入入口已全部移除 |

---

## 7. 第 5 步：回归清单

- [ ] 编译通过，`--cli` 读数与官方驱动一致
- [ ] 插拔、休眠、唤醒、换 USB 口正常
- [ ] 面板、托盘、任务栏小条显示正常
- [ ] 已有品牌（Razer / ATK / 达摩鲨 / Scyrox）行为未变
- [ ] 写入：原值写回、改值、回滚、拔线演练全部通过
- [ ] 连续运行 10 分钟，CPU 接近 0%，GDI 不持续增长

---

## 8. 把适配结果交回项目

请附：

1. 鼠标型号、连接方式、VID/PID、接口信息
2. `mouseTOOLmrpt.exe --cli` 输出
3. 代码 diff（或改好的 `mouseTOOLmrpt.cs`）
4. 协议依据（抓包截图/报文）与验证结果
5. 已知限制（哪些能写、哪些只读）

有了这些，维护者可以把型号直接并入 `models.ini` 和正式版本。
