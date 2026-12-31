# opmibar

<img src="icons/opmibar-256.png" width="96" align="right" alt="opmibar icon">

**opmibar** 是一个开源的「小米家庭音响」控制台（第三方客户端）。
它通过蓝牙 **CSR GAIA** 协议直接与音响通信，不依赖小米服务器，也不依赖原版手机 App。

支持 **Windows / Android / Linux / macOS** 四个平台，全部功能已逆向并**在真机（固件 v5.1.2）上逐条实测**：
主音量、低音强度（低音炮）独立调节、5 段 EQ（含曲线图上拖动自定义）、8 种音效风格、私人模式开关、低音炮连接提示音、低音炮重连、固件版本读取、恢复出厂设置。

> 全新图标：黑底 + 金黄色双波浪曲线（原版 App 图标的现代风格版）。
> 协议细节完整公开在 [docs/PROTOCOL.md](docs/PROTOCOL.md)，欢迎用任何语言重新实现。

---

## 适用设备与搜索关键词

本项目针对 **小米电视 2 配套的「小米家庭音响」**（也常叫 **小米音响 / MiBar / mibar 音箱**）编写并真机实测，对应原版 Android App 信息如下：

| 项目 | 原版信息 |
|---|---|
| 应用名 | 小米音响 / 小米家庭音响 |
| **包名** | **`com.xiaomi.mitv.soundbarapp`** |
| 原版版本 | **v1.1.1**（targetSdk 20，Android 4.4W 时代；在 Android 17 等新系统上已很难正常使用/配对） |
| 适用硬件 | 小米电视 2 配套的条形音箱「小米家庭音响」（系统蓝牙里通常显示为「小米家庭音响」或「小米音响」） |
| **参考型号** | **`MDZ-13-DA`**（机身铭牌 / 包装盒上的型号） |
| 实测固件 | v5.1.2（厂商 ID `0x2717`，模组 `0x336C`，设备 MAC 示例 `10:48:B1:57:09:EF`） |
| 通信协议 | 蓝牙经典 RFCOMM · CSR GAIA（服务 UUID `00001107-d102-11e1-9b23-00025b00a5a5`，厂商号 `0x000A`） |

> 判断方法：如果你的音响是小米电视 2 附带的条形音箱，旧手机 App 包名是 `com.xiaomi.mitv.soundbarapp`（版本 1.1.1 或相近版本），这台就是本项目的目标设备，opmibar 可直接替代原版 App。
> 其它小米/小爱音箱型号不一定使用同一套 GAIA 命令，本项目未对其它型号做适配（协议命令集见 [docs/PROTOCOL.md](docs/PROTOCOL.md)，可自行尝试）。

**搜索关键词**（方便找到本项目）：
`com.xiaomi.mitv.soundbarapp` ｜ 小米音响 v1.1.1 ｜ 小米家庭音响 ｜ MDZ-13-DA ｜ 小米电视2 音箱 / 小米电视 2 配套音响 ｜ MiBar / mibar 音箱 ｜ 小米条形音箱 ｜ 小米家庭音响控制台 ｜ 小米音响旧版 App 替代 / 安卓 17 适配 ｜ 小米音响 调音量 低音炮 均衡器 EQ 音效 ｜ 私人模式 / 私密模式 ｜ CSR GAIA 蓝牙控制 ｜ 电脑控制小米音响 ｜ opmibar

---

## 界面截图

**Windows 原生客户端**

![Windows 客户端](docs/images/screenshot-windows.png)

**Android 真机实测（小米手机，Android 17）**

<img src="docs/images/screenshot-android.png" width="300" alt="opmibar Android 真机">

**Linux / macOS 共用界面（Web UI，下图以演示模式渲染）**

<img src="docs/images/screenshot-mobile.png" width="420" alt="opmibar web UI">

---

## 客户端一览

| 平台 | 目录 | 技术栈 | 状态 |
|---|---|---|---|
| **Windows** | `windows/Opmibar/` | C# / .NET Framework 4.8 / WPF，WinRT 蓝牙 RFCOMM | ✅ 已真机验证（截图即真实设备） |
| **Android** | `android/` | 原生 Java + WebView（复用 `web/index.html`），`BluetoothSocket` RFCOMM | ✅ 已在真机（小米手机 / Android 17，固件 v5.1.2 音响）安装实测：连接、读取状态、拖动滑块与 EQ 曲线写入均正常（见截图） |
| **Linux** | `linux-macos/opmibar.py` | Python 3 标准库（`AF_BLUETOOTH` RFCOMM）+ 浏览器界面 | ⚠️ 代码已写好，开发机为 Windows，**尚未在 Linux 实机验证** |
| **macOS** | `linux-macos/opmibar.py` | 同上，蓝牙走 PyObjC IOBluetooth（或 `--serial` 串口） | ⚠️ 实验性，尚未在 macOS 实机验证 |
| **共用界面** | `web/index.html` | 原生 HTML/CSS/JS（单文件，无依赖） | 已用 Edge 无头渲染 + 模拟设备测试（`?mock=1`） |

> 说明：本项目的逆向、协议验证和 Windows 客户端都是在一台 Windows 电脑 + 真实小米家庭音响（MAC `10:48:B1:57:09:EF`，固件 5.1.2）上完成的。
> Android 客户端已在小米手机（Android 17）上连接真实音响实测通过；Linux / macOS 因开发机是 Windows，尚未实机验证。
> 如果你在对应平台发现问题，欢迎提 Issue / PR。

---

## 功能特性

- **主音量**：0~31 档滑块，松手自动写入并读回确认。
- **低音强度（低音炮音量）**：0~31 档滑块；标题右侧小字实时显示低音炮状态（绿=已连接，黄=警告/重连中/未连接，红=错误），右上角「重连」按钮一键重连低音炮。
- **音量 / 低音（按原版逻辑）**：固件模型是「低音炮档位 = 主音量 + 低音差值」；调主音量时低音炮同向 ±1（差值不变，音色平衡不变），调低音只改差值。主音量读取用原版同款 `0x0816` 系统跟踪信息（空闲无音源时回退主蓝牙通道），不再出现空闲读不到主音量的问题。
- **音效风格（带可拖动 EQ 曲线）**：
  默认 / 电影 / 电视 / 流行 / 摇滚 / 古典 / 爵士 / 自定义。
  曲线图纵轴 -12~+12 dB（每 2 dB 标注），5 个频段圆点（60Hz / 200Hz / 800Hz / 3kHz / 10kHz）可直接用鼠标或手指上下拖动。
- **自定义音效**：在任意风格下拖动圆点，都会以当前风格参数为起点只修改被拖的频段，并自动切换到「自定义」；松手自动写入。
  > 固件要求**音响正在播放声音**时才允许修改自定义 EQ（否则返回状态 6），界面会提示。
- **私人模式**（私密模式）、**低音炮连接提示音**开关。
- **设备信息**：固件版本、模组/厂商 ID。
- **恢复出厂设置**（有二次确认）。
- **通信日志**：完整显示 GAIA 指令收发，便于调试。
- **固件升级**：未实现（需要专用 `.dfu` 文件，刷写有变砖风险）。

---

## 下载与使用

### Windows

1. 从本仓库的 [Releases](../../releases) 下载 `opmibar-v1.5.1-windows-x64.zip`，解压后双击 **`opmibar.exe`**。
2. 无需安装任何组件——程序基于 Windows 10/11 系统自带的 .NET Framework 4.8 构建（Win10 19041 及以上）。
3. 先在 Windows「蓝牙和其他设备」里配对并连接「小米家庭音响」，再打开 opmibar；右上角显示绿色「已连接」即可使用。

> 提示：原版手机 App 里开启「私密模式」后，未配对的设备搜不到音响；在 opmibar 里关掉「私人模式」即可让手机重新搜到。

### Android

1. 从 [Releases](../../releases) 下载 `opmibar-v1.5.1-android.apk` 安装（或按下方说明自行构建）。
2. 先在手机系统蓝牙设置里与「小米家庭音响」配对（若搜不到，先在电脑端 opmibar 里关闭私人模式）。
3. 打开 opmibar，首次启动会请求「附近设备 / 蓝牙」权限，允许后点设备卡片选择已配对的音响，点「连接」。
   设备列表会**自动刷新**：在系统蓝牙里新配对音响后无需重开 App（配对完成广播、切回 App 以及未连接时的定时轮询都会更新列表并自动选中「小米家庭音响」）。
   **退到后台自动断开、回到前台自动重连**：`onStop` 时会释放 GAIA 蓝牙连接（工具型应用不在后台常驻，也避免占住控制通道导致电脑端连不上），`onResume` 时自动重连上次的音响。

### Linux

```bash
# 需要：已用 BlueZ 与音响配对（bluetoothctl 里能看到设备），Python 3.8+
python3 linux-macos/opmibar.py
# 自动打开浏览器 http://127.0.0.1:8765/ ；无桌面环境可加 --no-browser
```

- 使用标准库 `AF_BLUETOOTH` 直连 RFCOMM，自动探测 RFCOMM 通道（通过发送 `0x0304` 读版本验证）。
  若探测较慢或失败，可手动指定：`python3 opmibar.py --channel 3`。
- 设备列表来自 `bluetoothctl devices Paired`；也可在界面里直接填 MAC 地址。

### macOS

```bash
pip3 install pyobjc-framework-IOBluetooth   # 可选；用于 IOBluetooth RFCOMM
python3 linux-macos/opmibar.py
```

- macOS 的蓝牙实现目前是**实验性**的；也支持 `--serial /dev/cu.xxx`（如果系统为音响创建了串口）。
- 若连接失败，建议先使用 Windows 或 Android 客户端。

---

## 从源码构建

### Windows（WPF）

```powershell
cd windows/Opmibar
dotnet build -c Release            # 或 dotnet publish -c Release -o publish
# 输出：bin/Release/ 下的 opmibar.exe（目标框架为系统自带的 .NET Framework 4.8）
```

调试参数：`opmibar.exe --shot out.png` 渲染整窗截图；`opmibar.exe --selftest` 在真机上跑完整读写自检并输出 `selftest.log`。

### Android（无需 Gradle）

```bash
export ANDROID_HOME=~/Android/Sdk       # 需 build-tools;34.0.0 与 platforms;android-34
export JAVA_HOME=/path/to/jdk
cd android && bash build_apk.sh         # 输出 build/opmibar.apk
```

脚本流程：`aapt2 compile/link → javac(--release 8) → d8 → zip classes.dex → zipalign → apksigner`。
首次构建会自动生成 `keystore/opmibar.jks`（不提交到仓库）；正式发布请换成你自己的签名。

### Linux / macOS 客户端

纯 Python 标准库，无需构建。直接运行 `linux-macos/opmibar.py`（它负责提供本地 HTTP 服务和蓝牙传输，界面来自 `web/index.html`）。

### 图标

```bash
python3 tools/gen_icon.py   # 纯标准库光栅化，生成 icons/opmibar-*.png 与 opmibar.ico
```

### 不连真实音响预览界面

浏览器直接打开 `web/index.html?mock=1`（或 `?mock=1&auto=1`）即可用内置的模拟设备体验完整交互，无需蓝牙。

---

## 项目结构

```
opmibar/
├─ icons/                 图标源文件（SVG / 多尺寸 PNG / ICO）
├─ docs/
│  ├─ PROTOCOL.md          ★ 音箱 GAIA 协议接口完整文档（所有命令/参数/示例）
│  └─ images/              README 截图
├─ web/index.html          Android 与 Linux/macOS 共用的控制台界面（单文件 HTML/CSS/JS）
├─ windows/Opmibar/        Windows 原生 WPF 客户端源码
├─ android/                Android 客户端（Java + WebView）与 APK 构建脚本
├─ linux-macos/opmibar.py  Linux / macOS 客户端（本地服务 + 蓝牙传输）
└─ tools/gen_icon.py       图标生成脚本
```

---

## 协议

所有命令与参数的详细说明（帧格式、状态码、读写示例、预设曲线、固件怪癖）见：

**👉 [docs/PROTOCOL.md](docs/PROTOCOL.md)**

几个最容易踩的坑：

- 设置主音量绝对值 `0x0808` 在 v5.1.2 上是**空操作**，实际要用 `0x0201` 一档一档调；低音用 `0x080E` 的 `00/01` 步进。
- 调主音量会让低音炮档位跟着 ±1（固件模型：低音炮档位 = 主音量 + 差值，差值不变，原版行为）；主音量读取用 `0x0816`（详见 3.2.1）。
- 自定义 EQ（`0x021A` / `0x029A`）要求音响**正在播放声音**，否则返回 `status=06`。
- 空闲（无活动音源）时 `0x0806` 可能返回 `status=06`、`0x080D` 返回 `FF`，而 `0x0816` 的字段仍有值（opmibar 优先用它，空闲也能读到音量）；空闲时音量步进会被固件忽略（返回成功但数值不变），放音后正常。

---

## 免责声明

- 本项目是个人学习/折腾作品，与小米公司（Xiaomi Inc.）**没有任何关系**，未获其授权或认可。
- 协议信息来自对原版 App 的逆向分析与对自有设备的实测；固件升级、恢复出厂等操作有风险，请自行评估。
- 「小米」「小米家庭音响」等商标归其权利人所有。

## 开源协议

[MIT License](LICENSE) © 2026 V2JS and opmibar contributors
