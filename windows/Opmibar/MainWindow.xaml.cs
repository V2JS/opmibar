using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Opmibar;

public partial class MainWindow : Window
{
    const ulong DeviceAddress = 0x1048B15709EFUL;

    // ---------- EQ 预设（与手机 App 一致：5 段增益，单位“格”，1 格 = 60） ----------
    sealed class EqPreset
    {
        public string Key; public string Name; public int[] Gains;
        public EqPreset(string key, string name, params int[] gains) { Key = key; Name = name; Gains = gains; }
    }

    static readonly EqPreset[] Presets =
    {
        new("default", "默认",  0, 0, 0, 0, 0),
        new("movie",   "电影",  8, 0, 5, 4, 2),
        new("tv",      "电视",  0, -5, 3, 2, 3),
        new("pop",     "流行",  0, 2, 2, 2, 2),
        new("rock",    "摇滚",  6, 3, 2, 1, 2),
        new("classic", "古典",  -3, -2, 0, -1, -4),
        new("jazz",    "爵士",  -2, 3, 3, 4, -2),
        new("custom",  "自定义", 0, 0, 0, 0, 0),
    };

    const int BandGainMin = -12, BandGainMax = 12;

    readonly GaiaClient _client = new();
    readonly DispatcherTimer _volTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    readonly DispatcherTimer _wooferTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    readonly DispatcherTimer _bandTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    readonly DispatcherTimer _curveTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    readonly SemaphoreSlim _volWooferLock = new(1, 1);

    Mutex _mutex;
    bool _suppressVol, _suppressWoofer;
    int _lastVol = -1, _lastWoofer = -1;
    bool _initialized;
    bool _refreshing, _closed, _loadedOnce;
    bool _applying;
    int _maxVol = 31;
    int _currentRawEq = -1;
    int[] _customGains = new int[5];
    string _uiKey = "default";
    string _deviceLabel = "读取中…";
    readonly Dictionary<string, Button> _chipButtons = new();
    // 曲线动画
    double[] _curveFrom, _curveTo;
    DateTime _curveStart;

    static readonly Brush ChipIdleBg = new SolidColorBrush(Color.FromRgb(0x1F, 0x26, 0x34));
    static readonly Brush ChipIdleFg = new SolidColorBrush(Color.FromRgb(0xC9, 0xD1, 0xDE));
    static readonly Brush WarnFg = new SolidColorBrush(Color.FromRgb(0xFF, 0xB2, 0x7A));
    static readonly Brush SubFg = new SolidColorBrush(Color.FromRgb(0x8C, 0x95, 0xA6));

    public MainWindow()
    {
        InitializeComponent();

        EqCurve.BandDragging += OnCurveBandDragging;
        EqCurve.BandDragCompleted += OnCurveBandDragDone;

        var appVer = Assembly.GetExecutingAssembly().GetName().Version;
        TxtAppVersion.Text = "v" + (appVer != null ? appVer.ToString(3) : "1.5.1");

        _client.Log += AppendLog;
        _client.ConnectionChanged += OnConnectionChanged;

        _volTimer.Tick += async (_, _) => await ApplyVolumeAsync();
        _wooferTimer.Tick += async (_, _) => await ApplyWooferAsync();
        _bandTimer.Tick += async (_, _) => await OnBandDebounceAsync();
        _curveTimer.Tick += CurveTimer_Tick;

        BuildChips();

        // 窗口/任务栏图标：用显式 pack URI 加载（XAML 相对路径在部分环境下静默失败）
        try
        {
            var iconStream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/opmibar.ico"));
            if (iconStream != null)
                Icon = System.Windows.Media.Imaging.BitmapFrame.Create(iconStream.Stream);
        }
        catch (Exception iconEx) { AppendLog("加载图标失败：" + iconEx.Message); }
    }

    void BtnGithub_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/V2JS/opmibar") { UseShellExecute = true });
        }
        catch (Exception ex) { AppendLog("打开 GitHub 失败：" + ex.Message); }
    }

    // ---------- 启动 ----------

    async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce) return;
        _loadedOnce = true;

        // 调试：--dialog-shot <png> 只渲染一个示例对话框后退出（用于检查样式）
        var dargs = Environment.GetCommandLineArgs();
        int dsi = Array.IndexOf(dargs, "--dialog-shot");
        if (dsi >= 0 && dsi + 1 < dargs.Length)
        {
            var demo = AppDialog.Create(this, "连接音箱失败",
                "没能连上「小米家庭音响」。\n\n" +
                "错误信息：由于目标主机坏了，套接字操作失败。\n\n" +
                "请确认：\n" +
                "· 音响已通电开机，且在电脑旁边；\n" +
                "· 这台电脑已在 Windows「蓝牙和其他设备」里配对并连接「小米家庭音响」；\n" +
                "· 然后点右上角的「重新连接」。",
                DialogKind.Warning);
            demo.Show();
            await Task.Delay(400);
            demo.RenderToPng(dargs[dsi + 1]);
            demo.Close();
            Close();
            Application.Current.Shutdown(0);
            return;
        }

        _mutex = new Mutex(true, "XiaomiOpmibar_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            AppDialog.Show(null, "opmibar 已在运行", "控制台已经打开着了，请切换到已打开的那个窗口。", DialogKind.Info, "好的");
            Application.Current.Shutdown();
            return;
        }

        LoadState();
        _uiKey = "default";
        _deviceLabel = "读取中…";
        UpdateEqUi();

        await ConnectAndRefreshAsync();

        // 调试/自检：--shot <png路径> 渲染整窗截图后退出
        var args = Environment.GetCommandLineArgs();
        int si = Array.IndexOf(args, "--shot");
        if (si >= 0 && si + 1 < args.Length)
        {
            if (Array.IndexOf(args, "--demo-custom") >= 0)
            {
                _customGains = new[] { -4, 0, 2, 5, -2 };
                _uiKey = "custom";
                _deviceLabel = "自定义";
                UpdateEqUi();
                EqStatus("自定义音效：在曲线上拖动圆点调节 5 个频段，松手后自动写入音响（需要音响正在放声音）。");
            }
            Height = 1720;
            await Task.Delay(1000);
            RenderPng(args[si + 1]);
            if (Array.IndexOf(args, "--shot-bottom") >= 0)
            {
                MainScroll.ScrollToEnd();
                await Task.Delay(500);
                RenderPng(Path.ChangeExtension(args[si + 1], null) + "_bottom.png");
            }
            Close();
            Application.Current.Shutdown(0);
        }
        else if (Array.IndexOf(args, "--selftest") >= 0)
        {
            await RunSelfTestAsync();
            Close();
            Application.Current.Shutdown(0);
        }
    }

    void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closed = true;
        try { _mutex?.ReleaseMutex(); } catch { }
        _client.Dispose();
    }

    void RenderPng(string path)
    {
        var rtb = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(this);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    // ---------- 状态持久化 ----------

    sealed class PersistedState
    {
        public string Style { get; set; } = "default";
        public int[] Custom { get; set; } = new int[5];
        public int Vol { get; set; } = -1;
        public int Woofer { get; set; } = -1;
    }

    static string StatePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XiaomiOpmibar", "state.json");

    void LoadState()
    {
        try
        {
            if (File.Exists(StatePath))
            {
                var st = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(StatePath));
                if (st?.Custom != null && st.Custom.Length == 5)
                    _customGains = st.Custom.Select(v => Compat.Clamp(v, BandGainMin, BandGainMax)).ToArray();
                if (st != null) { _lastVol = st.Vol; _lastWoofer = st.Woofer; }
            }
        }
        catch { /* 读不到就用默认 */ }
    }

    void SaveState()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            var st = new PersistedState { Style = _uiKey.StartsWith("builtin") ? "custom" : _uiKey, Custom = _customGains, Vol = _lastVol, Woofer = _lastWoofer };
            File.WriteAllText(StatePath, JsonSerializer.Serialize(st));
        }
        catch { }
    }

    // ---------- 日志 / 连接状态 ----------

    void AppendLog(string s)
    {
        if (_closed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed) return;
            if (TxtLog.Text.Length > 24000) TxtLog.Text = TxtLog.Text.Substring(TxtLog.Text.Length - 8000);
            TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {s}\r\n");
            TxtLog.ScrollToEnd();
        });
    }

    void OnConnectionChanged(bool connected)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatusDot.Fill = connected ? new SolidColorBrush(Color.FromRgb(0x3D, 0xD5, 0x68)) : new SolidColorBrush(Color.FromRgb(0x7A, 0x84, 0x96));
            TxtConn.Text = connected ? "已连接" : "未连接";
            TxtConn.Foreground = connected ? new SolidColorBrush(Color.FromRgb(0xB9, 0xF0, 0xC4)) : new SolidColorBrush(Color.FromRgb(0xC9, 0xD1, 0xDE));
            StatusPill.Background = connected ? new SolidColorBrush(Color.FromRgb(0x14, 0x2A, 0x20)) : new SolidColorBrush(Color.FromRgb(0x1B, 0x22, 0x30));
        });
    }

    async Task ConnectAndRefreshAsync()
    {
        BtnConnect.IsEnabled = false;
        TxtConn.Text = "正在连接…";
        try
        {
            await _client.ConnectAsync(DeviceAddress);
            await RefreshAllAsync();
        }
        catch (Exception ex)
        {
            AppendLog("连接失败：" + ex.Message);
            TxtConn.Text = "连接失败";
            TxtConn.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x8E, 0x86));
            // 截图/自检等无人值守模式不弹窗（否则连不上音响时会一直等用户点确定）
            bool headless = Array.IndexOf(Environment.GetCommandLineArgs(), "--shot") >= 0
                         || Array.IndexOf(Environment.GetCommandLineArgs(), "--selftest") >= 0
                         || Array.IndexOf(Environment.GetCommandLineArgs(), "--dialog-shot") >= 0;
            if (headless) return;
            // 等主界面先渲染出来，避免启动时首次连接失败、弹窗后面是一片白
            await Task.Delay(180);
            AppDialog.Show(this, "连接音箱失败",
                "没能连上「小米家庭音响」。\n\n" +
                "错误信息：" + ex.Message + "\n\n" +
                "请确认：\n" +
                "· 音响已通电开机，且在电脑旁边；\n" +
                "· 这台电脑已在 Windows「蓝牙和其他设备」里配对并连接「小米家庭音响」；\n" +
                "· 然后点右上角的「重新连接」。",
                DialogKind.Warning);
        }
        finally
        {
            BtnConnect.IsEnabled = true;
        }
    }

    async void BtnConnect_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshing) return;
        await ConnectAndRefreshAsync();
    }

    // ---------- 刷新 ----------

    async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (!_client.Connected) { await ConnectAndRefreshAsync(); return; }
        await RefreshAllAsync();
    }

    async Task RefreshAllAsync()
    {
        if (_refreshing || !_client.Connected) return;
        _refreshing = true;
        BtnRefresh.IsEnabled = false;
        try
        {
            // 1) 固件版本 0x0304
            var ver = await _client.RequestAsync(0x0304);
            if (ver != null && ver.Ok && ver.Data.Length >= 8)
            {
                int vendor = (ver.Data[2] << 8) | ver.Data[3];
                int module = (ver.Data[4] << 8) | ver.Data[5];
                int verCode = (ver.Data[6] << 8) | ver.Data[7];
                TxtVersion.Text = $"固件版本 {VerStr(verCode)}";
                TxtModel.Text = $"模组 0x{module:X4}  ·  厂商 0x{vendor:X4}（{(vendor == 0x2717 ? "小米" : "未知")}）  ·  固件编号 0x{verCode:X4}";
            }
            else
            {
                TxtVersion.Text = "固件版本：读取失败";
            }

            // 2) 音量档数 0x080C
            var steps = await _client.RequestAsync(0x080C);
            if (steps != null && steps.Ok && steps.Data.Length >= 1 && steps.Data[0] > 1)
            {
                _maxVol = steps.Data[0] - 1;
                VolumeSlider.Maximum = _maxVol;
                WooferSlider.Maximum = _maxVol;
            }

            // 3) 主音量：原版从 0x0816 系统跟踪信息取（按当前音源 volumeOfSource）；解析失败再退回 0x0806
            var tr = await ReadTrace816Async();
            if (tr.vol != null)
            {
                _lastVol = tr.vol.Value;
                SetVolumeUi(tr.vol.Value);
            }
            else
            {
                var vol = await _client.RequestAsync(0x0806);
                if (vol != null && vol.Ok && vol.Data.Length >= 1)
                {
                    _lastVol = vol.Data[0];
                    SetVolumeUi(vol.Data[0]);
                }
                else
                {
                    string why = vol == null ? "无应答" : GaiaReply.StatusName(vol.Status);
                    AppendLog($"读取主音量失败：{why}。");
                }
            }

            // 4) 低音炮音量：优先用 0x0816 的 Subwoofer 值（空闲也能读到），否则读 0x080D
            int? wooferVal = tr.woofer;
            if (wooferVal == null)
            {
                var woofer = await _client.RequestAsync(0x080D);
                if (woofer != null && woofer.Ok && woofer.Data.Length >= 1 && woofer.Data[0] != 0xFF) wooferVal = woofer.Data[0];
            }
            if (wooferVal != null)
            {
                _lastWoofer = wooferVal.Value;
                SetWooferUi(wooferVal.Value);
            }
            else
            {
                AppendLog("读取低音强度失败（返回 0xFF 或状态不允许）。");
            }

            // 5) 低音炮是否连接 0x0809
            var sub = await _client.RequestAsync(0x0809);
            if (sub != null && sub.Ok && sub.Data.Length >= 1)
            {
                bool conn = sub.Data[0] != 0;
                SetWooferStatus(conn ? "已连接" : "未连接", conn ? 0 : 1);
            }
            else
            {
                SetWooferStatus("状态未知", 1);
            }

            // 6) 音效模式 0x0294（连同自定义频段）
            await ReadEqFromDeviceAsync();

            // 7) 私人模式 0x080A
            var safety = await _client.RequestAsync(0x080A);
            if (safety != null && safety.Ok && safety.Data.Length >= 1) ChkPrivate.IsChecked = safety.Data[0] != 0;

            // 8) 低音炮连接提示音 0x0811（原版语义：返回 mute 标志，1=提示音关闭，0=开启）
            var tone = await _client.RequestAsync(0x0811);
            if (tone != null && tone.Ok && tone.Data.Length >= 1) ChkTone.IsChecked = tone.Data[0] == 0;
        }
        catch (Exception ex)
        {
            AppendLog("刷新出错：" + ex.Message);
        }
        finally
        {
            _refreshing = false;
            _initialized = true;
            BtnRefresh.IsEnabled = true;
        }
    }

    static string VerStr(int code)
    {
        if (code == 0) return "n/a";
        int a = code >> 8;
        int b = (code & 0xF0) >> 4;
        int c = code & 0x0F;
        return $"v{a}.{b}.{c}";
    }

    // 低音状态文字颜色：0=正常(绿) 1=警告(黄) 2=错误(红) 3=普通(灰)
    void SetWooferStatus(string text, int level)
    {
        if (TxtWooferState == null) return;
        TxtWooferState.Text = text;
        TxtWooferState.Foreground = new SolidColorBrush(level switch
        {
            0 => Color.FromRgb(0x4A, 0xDE, 0x80),
            1 => Color.FromRgb(0xFB, 0xBF, 0x24),
            2 => Color.FromRgb(0xF8, 0x71, 0x71),
            _ => Color.FromRgb(0x9F, 0xB0, 0xC7),
        });
    }

    // ---------- 主音量 ----------

    void SetVolumeUi(int v)
    {
        v = Math.Max(0, Math.Min(_maxVol, v));
        _suppressVol = true;
        try { VolumeSlider.Value = v; }
        finally { _suppressVol = false; }
    }

    void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized || _suppressVol) return;
        _volTimer.Stop();
        _volTimer.Start();
    }

    // ---------- 0x0816 系统跟踪信息（原版 TraceInfo0x816） ----------

    sealed class Trace816
    {
        public int AudioSource = -1;
        public bool HasRouting, HasSubwoofer, HasSoundBar;
        public int[] SysVol = new int[4];    // 顺序：0=spdif 1=主蓝牙 2=副蓝牙 3=模拟(aux)
        public int[] WooferVol = new int[4];
        public bool Complete => HasRouting && HasSubwoofer && HasSoundBar;
    }

    static Trace816 ParseTrace816(byte[] d)
    {
        var t = new Trace816();
        if (d == null || d.Length < 4 || d[0] != 1) return t;   // 首字节：版本号(1)
        int i = 1;
        while (i + 3 < d.Length)
        {
            int id = d[i] & 0x0F;      // 低 4 位 = 块 ID，高 4 位 = size，随后 2 字节时间戳
            i += 3;
            if (id == 0 && i + 10 <= d.Length)       // AudioRouting（10 字节）
            {
                t.AudioSource = d[i] & 0x0F;
                t.HasRouting = true;
                i += 10;
            }
            else if (id == 1 && i + 7 <= d.Length)   // Subwoofer（7 字节）
            {
                t.WooferVol[0] = d[i + 2]; t.WooferVol[1] = d[i + 3];
                t.WooferVol[2] = d[i + 4]; t.WooferVol[3] = d[i + 5];
                t.HasSubwoofer = true;
                i += 7;
            }
            else if (id == 2 && i + 14 <= d.Length)  // SoundBar（14 字节）
            {
                t.SysVol[0] = d[i]; t.SysVol[1] = d[i + 1];
                t.SysVol[2] = d[i + 2]; t.SysVol[3] = d[i + 3];
                t.HasSoundBar = true;
                i += 14;
            }
            else break;
        }
        return t;
    }

    // 原版 volumeOfSource：audio_source 2=模拟(aux) 3=SPDIF 5=AG1(主蓝牙) 6=AG2(副蓝牙) → 数组下标
    static int TraceSourceIndex(int source) => source switch { 2 => 3, 3 => 0, 5 => 1, 6 => 2, _ => -1 };

    async Task<(int? vol, int? woofer, int source)> ReadTrace816Async()
    {
        try
        {
            var r = await _client.RequestAsync(0x0816);
            if (r == null || !r.Ok || r.Data.Length < 20) return (null, null, -1);
            var t = ParseTrace816(r.Data);
            if (!t.Complete) return (null, null, -1);
            int idx = TraceSourceIndex(t.AudioSource);
            // 原版对 audio_source=0（空闲无音源）返回 -1 不更新；这里退回主蓝牙通道，空闲也能读到当前音量
            if (idx < 0) idx = 1;
            int? vol = t.SysVol[idx] >= 0 && t.SysVol[idx] <= _maxVol ? t.SysVol[idx] : (int?)null;
            int? wo = t.WooferVol[idx] >= 0 && t.WooferVol[idx] <= _maxVol ? t.WooferVol[idx] : (int?)null;
            return (vol, wo, t.AudioSource);
        }
        catch { return (null, null, -1); }
    }

    // 读当前主音量 / 低音炮档位：优先 0x0816（空闲也能读到），失败再退回 0x0806 / 0x080D
    async Task<int> ReadVolAnyAsync()
    {
        var t = await ReadTrace816Async();
        int? v = t.vol ?? await ReadByteAsync(0x0806);
        return v ?? -1;
    }

    async Task<int> ReadWooferAnyAsync()
    {
        var t = await ReadTrace816Async();
        int? w = t.woofer ?? await ReadByteAsync(0x080D, 0xFF);
        return w ?? -1;
    }

    async Task<int?> ReadByteAsync(int cmd, int invalid = -1)
    {
        try
        {
            var r = await _client.RequestAsync(cmd);
            if (r != null && r.Ok && r.Data.Length >= 1 && r.Data[0] != invalid) return r.Data[0];
        }
        catch { }
        return null;
    }

    async Task ApplyVolumeAsync()
    {
        _volTimer.Stop();
        await _volWooferLock.WaitAsync();
        try { await ApplyVolumeCoreAsync(); }
        finally { _volWooferLock.Release(); }
    }

    async Task ApplyVolumeCoreAsync()
    {
        if (!_client.Connected) return;
        int target = Math.Max(0, Math.Min(_maxVol, (int)Math.Round(VolumeSlider.Value)));
        try
        {
            // 原版逻辑：这台固件的"设主音量"命令(0x0808)只回成功不生效，
            // 真正有效的是相对步进命令 0x0201（00=加大一档，01=减小一档），一格一格调到目标值。
            var tr = await ReadTrace816Async();
            int? probe = tr.vol ?? await ReadByteAsync(0x0806);
            int curDev = probe ?? _lastVol;
            if (curDev < 0)
            {
                AppendLog("调主音量：读不到当前主音量，跳过本次调节。");
                return;
            }
            curDev = Math.Max(0, Math.Min(_maxVol, curDev));

            // 原版固件行为：调主音量时低音炮档位会跟着同增同减（差值不变）。
            // 这里不做任何补偿，调完读回把低音滑块同步成实际值。
            int delta = target - curDev;
            int steps = Math.Abs(delta);
            if (steps > 0)
            {
                byte step = (byte)(delta > 0 ? 0x00 : 0x01); // 00=加大，01=减小
                bool allOk = true;
                for (int i = 0; i < steps; i++)
                {
                    var r = await _client.RequestAsync(0x0201, new[] { step });
                    if (r == null || !r.Ok) { allOk = false; break; }
                }
                if (!allOk)
                {
                    AppendLog("调主音量：音响中途没有响应，已停在当前值。");
                    await SyncVolWooferUiAsync();
                    return;
                }
            }

            await Task.Delay(120);
            var trAfter = await ReadTrace816Async();
            int? after = trAfter.vol ?? await ReadByteAsync(0x0806);
            bool noEffect = steps > 0 && after != null && after.Value == curDev;
            int shown = after ?? Math.Max(0, Math.Min(_maxVol, curDev + delta));
            _lastVol = shown;
            SetVolumeUi(shown);
            await SyncVolWooferUiAsync(skipVolRead: true);
            SaveState();
            int diff = _lastWoofer >= 0 ? _lastWoofer - shown : 0;
            if (noEffect)
                AppendLog($"主音量步进已发送，但音响数值没有变化（当前没有音源/未在放音时固件会忽略音量步进，放点声音再试）：{shown}（低音炮 {_lastWoofer}）");
            else
                AppendLog($"主音量 → {shown}（低音炮随动 → {_lastWoofer}，差值 {diff:+0;-0;0}）");
        }
        catch (Exception ex) { AppendLog("设置音量出错：" + ex.Message); }
    }

    // 读回主音量和低音强度并更新界面
    async Task SyncVolWooferUiAsync(bool skipVolRead = false)
    {
        var tr = await ReadTrace816Async();
        if (!skipVolRead)
        {
            int? v = tr.vol ?? await ReadByteAsync(0x0806);
            if (v != null) { _lastVol = v.Value; SetVolumeUi(v.Value); }
        }
        int? w = tr.woofer ?? await ReadByteAsync(0x080D, 0xFF);
        if (w != null) { _lastWoofer = w.Value; SetWooferUi(w.Value); }
    }

    // ---------- 低音强度 ----------

    void SetWooferUi(int v)
    {
        v = Math.Max(0, Math.Min(_maxVol, v));
        _suppressWoofer = true;
        try { WooferSlider.Value = v; }
        finally { _suppressWoofer = false; }
    }

    void WooferSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized || _suppressWoofer) return;
        _wooferTimer.Stop();
        _wooferTimer.Start();
    }

    async Task ApplyWooferAsync()
    {
        _wooferTimer.Stop();
        await _volWooferLock.WaitAsync();
        try { await ApplyWooferCoreAsync(); }
        finally { _volWooferLock.Release(); }
    }

    async Task ApplyWooferCoreAsync()
    {
        if (!_client.Connected) return;
        int target = Math.Max(0, Math.Min(_maxVol, (int)Math.Round(WooferSlider.Value)));
        try
        {
            // 低音炮音量也一样：0x080E 的负载不是目标值，而是 01=加一档、00=减一档（其余值无效）
            var trW = await ReadTrace816Async();
            int? probe = trW.woofer ?? await ReadByteAsync(0x080D, 0xFF);
            int curDev = probe ?? _lastWoofer;
            if (curDev < 0)
            {
                AppendLog("调低音强度：读不到当前低音强度，跳过本次调节（先放点声音再刷新）。");
                return;
            }
            curDev = Math.Max(0, Math.Min(_maxVol, curDev));
            int delta = target - curDev;
            int steps = Math.Abs(delta);
            if (steps > 0)
            {
                byte step = (byte)(delta > 0 ? 0x01 : 0x00); // 01=加大，00=减小
                bool allOk = true;
                for (int i = 0; i < steps; i++)
                {
                    var r = await _client.RequestAsync(0x080E, new[] { step });
                    if (r == null || !r.Ok) { allOk = false; break; }
                }
                if (!allOk)
                {
                    AppendLog("调低音强度：音响中途没有响应，已停在当前值。");
                    await SyncVolWooferUiAsync();
                    return;
                }
            }

            await Task.Delay(120);
            var trW2 = await ReadTrace816Async();
            int? after = trW2.woofer ?? await ReadByteAsync(0x080D, 0xFF);
            bool noEffect = steps > 0 && after != null && after.Value == curDev;
            int shown = after ?? Math.Max(0, Math.Min(_maxVol, curDev + delta));
            _lastWoofer = shown;
            SetWooferUi(shown);
            SaveState();
            if (noEffect)
                AppendLog($"低音步进已发送，但音响数值没有变化（当前没有音源/未在放音时固件会忽略步进，放点声音再试）：{shown}");
            else
                AppendLog($"低音强度 → {shown}（差值 {shown - _lastVol:+0;-0;0}）");
        }
        catch (Exception ex) { AppendLog("设置低音出错：" + ex.Message); }
    }

    async void BtnReconnectWoofer_Click(object sender, RoutedEventArgs e)
    {
        if (!_client.Connected) return;
        BtnReconnectWoofer.IsEnabled = false;
        try
        {
            SetWooferStatus("正在重连…", 1);
            var r = await _client.RequestAsync(0x0815, new byte[] { 0x01 });
            if (r == null || !r.Ok)
            {
                SetWooferStatus("重连失败", 2);
                AppendLog("重连低音炮失败：" + (r == null ? "音箱无应答" : GaiaReply.StatusName(r.Status)));
                return;
            }
            // 低音炮重连要一点时间，稍后连续查两次连接状态
            bool conn = false;
            for (int i = 0; i < 2; i++)
            {
                await Task.Delay(i == 0 ? 1200 : 2000);
                var chk = await ReadByteAsync(0x0809);
                conn = chk != null && chk.Value != 0;
                if (conn) break;
            }
            SetWooferStatus(conn ? "已连接" : "未连接", conn ? 0 : 1);
            AppendLog(conn ? "低音炮重连成功：已连接。" : "已发送重连指令，但低音炮还没连上。");
        }
        catch (Exception ex)
        {
            SetWooferStatus("重连失败", 2);
            AppendLog("重连低音炮出错：" + ex.Message);
        }
        finally { BtnReconnectWoofer.IsEnabled = true; }
    }

    // ---------- 音效风格 / EQ ----------

    void BuildChips()
    {
        foreach (var p in Presets)
        {
            var b = new Button { Content = p.Name, Tag = p.Key, Style = (Style)FindResource("ChipButton") };
            b.Click += EqChip_Click;
            EqChips.Children.Add(b);
            _chipButtons[p.Key] = b;
        }
    }

    static int[] PresetGains(string key)
    {
        var p = Presets.FirstOrDefault(x => x.Key == key);
        return p?.Gains ?? new int[5];
    }

    static string PresetName(string key) => Presets.FirstOrDefault(x => x.Key == key)?.Name ?? key;

    int[] CurrentUiGains()
    {
        if (_uiKey == "custom") return _customGains;
        if (_uiKey.StartsWith("builtin"))
        {
            // 设备处于 3/4/5 内置模式时，曲线上做近似展示
            return _uiKey switch
            {
                "builtin3" => PresetGains("rock"),
                "builtin4" => PresetGains("movie"),
                _ => PresetGains("tv"),
            };
        }
        return PresetGains(_uiKey);
    }

    string DeviceLabelFor(int raw) => raw switch
    {
        1 => "自定义",
        2 => "默认",
        3 => "摇滚 · 内置",
        4 => "清亮 · 内置",
        5 => "柔和 · 内置",
        _ => "未知",
    };

    void UpdateEqHeader()
    {
        foreach (var kv in _chipButtons)
        {
            bool on = kv.Key == _uiKey;
            var b = kv.Value;
            b.Background = on ? (Brush)FindResource("AccentGrad") : ChipIdleBg;
            b.Foreground = on ? Brushes.White : ChipIdleFg;
            b.FontWeight = on ? FontWeights.Bold : FontWeights.Normal;
        }
    }

    void UpdateEqUi()
    {
        UpdateEqHeader();
        AnimateCurveTo(CurrentUiGains());
    }

    // 平时不显示提示；只有出错/警告时才在图表下方浮出提示条
    void EqStatus(string text, bool warn = false)
    {
        if (TxtEqStatus == null) return;
        if (warn)
        {
            TxtEqStatus.Text = text;
            TxtEqStatus.Foreground = WarnFg;
            EqMsgBanner.Visibility = Visibility.Visible;
        }
        else
        {
            TxtEqStatus.Text = "";
            EqMsgBanner.Visibility = Visibility.Collapsed;
        }
    }

    // ----- 曲线动画 -----

    void AnimateCurveTo(int[] target)
    {
        var from = EqCurve.Gains ?? Enumerable.Repeat(0.0, 5).ToArray();
        _curveFrom = (double[])from.Clone();
        _curveTo = target.Select(v => (double)Compat.Clamp(v, BandGainMin, BandGainMax)).ToArray();
        _curveStart = DateTime.UtcNow;
        _curveTimer.Stop();
        _curveTimer.Start();
    }

    void CurveTimer_Tick(object? sender, EventArgs e)
    {
        double t = (DateTime.UtcNow - _curveStart).TotalMilliseconds / 200.0;
        if (t >= 1.0)
        {
            _curveTimer.Stop();
            EqCurve.Gains = _curveTo;
            return;
        }
        double k = 1 - Math.Pow(1 - t, 3);
        var cur = new double[5];
        for (int i = 0; i < 5; i++) cur[i] = _curveFrom[i] + (_curveTo[i] - _curveFrom[i]) * k;
        EqCurve.Gains = cur;
    }

    // ----- 在图表上拖动调节（自定义） -----

    static readonly string[] BandNames = { "60Hz", "200Hz", "800Hz", "3kHz", "10kHz" };

    static string FmtDb(int db) => db > 0 ? $"+{db} dB" : $"{db} dB";

    // 在曲线上开始/继续拖动某个频段：如果当前不是自定义，则从当前风格参数出发，只改被拖的频段，并跳到自定义
    void OnCurveBandDragging(int band, int gain)
    {
        if (band < 0 || band > 4) return;
        if (_uiKey != "custom")
        {
            var baseG = CurrentUiGains();
            var copy = new int[5];
            for (int i = 0; i < 5; i++) copy[i] = Compat.Clamp(baseG[i], BandGainMin, BandGainMax);
            _customGains = copy;
            _uiKey = "custom";
            _deviceLabel = "自定义";
        }
        _customGains[band] = Compat.Clamp(gain, BandGainMin, BandGainMax);

        _curveTimer.Stop();
        EqCurve.Gains = _customGains.Select(v => (double)v).ToArray();
        UpdateEqHeader();
        EqStatus($"正在调节「{BandNames[band]}」：{FmtDb(_customGains[band])}（松手后自动写入音响）");

        _bandTimer.Stop();
        _bandTimer.Start();
    }

    async void OnCurveBandDragDone(int band, int gain)
    {
        if (band < 0 || band > 4) return;
        _bandTimer.Stop();
        EqStatus($"「{BandNames[band]}」调为 {FmtDb(_customGains[band])}，正在写入音响…");
        await ApplyCustomNowAsync();
    }

    async Task OnBandDebounceAsync()
    {
        _bandTimer.Stop();
        if (_uiKey != "custom") return;
        await ApplyCustomNowAsync();
    }

    // 写入自定义音效；如果上一次写入还没结束，稍等它完成后再写最新值
    async Task ApplyCustomNowAsync()
    {
        for (int i = 0; i < 60 && _applying; i++) await Task.Delay(60);
        await ApplyStyleAsync("custom");
    }

    async void EqChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string key) return;
        if (key == "custom")
        {
            // 切到自定义曲线（本机保存的曲线）；在曲线上拖动圆点才会写入音响
            _uiKey = "custom";
            _deviceLabel = "自定义";
            UpdateEqUi();
            EqStatus("自定义音效：在曲线上拖动圆点调节 5 个频段，松手后自动写入音响（需要音响正在放声音）。");
            return;
        }
        await ApplyStyleAsync(key);
    }

    // ----- 真正下发 EQ -----

    Task<GaiaReply> WriteBandAsync(int band, int gain)
    {
        short val = (short)(gain * 60);
        byte[] payload =
        {
            0x01,                                   // bank = 1
            (byte)(((band & 0x0F) << 4) | 0x02),    // 频段(1..5) + 参数 2
            (byte)((val >> 8) & 0xFF),              // 值 高字节
            (byte)(val & 0xFF),                     // 值 低字节
            0x01,                                   // 固定字节
        };
        return _client.RequestAsync(0x021A, payload, 1800);
    }

    async Task<bool> ApplyStyleAsync(string key)
    {
        if (_applying || !_client.Connected) return false;
        _applying = true;
        try
        {
            if (key == "default")
            {
                var r = await _client.RequestAsync(0x0214, new byte[] { 2 });
                if (r == null || !r.Ok)
                {
                    EqStatus("切换失败：" + (r == null ? "音响无应答" : GaiaReply.StatusName(r.Status)), true);
                    return false;
                }
                _currentRawEq = 2;
                _uiKey = "default";
                _deviceLabel = "默认";
                SaveState();
                UpdateEqUi();
                EqStatus("已切换到「默认」音效。");
                return true;
            }

            int[] gains = key == "custom" ? (int[])_customGains.Clone() : (int[])PresetGains(key).Clone();

            // 1) 先切到自定义模式（1）
            if (_currentRawEq != 1)
            {
                var r0 = await _client.RequestAsync(0x0214, new byte[] { 1 });
                if (r0 == null || !r0.Ok)
                {
                    EqStatus("切换失败：" + (r0 == null ? "音响无应答" : GaiaReply.StatusName(r0.Status)), true);
                    return false;
                }
                _currentRawEq = 1;
            }

            // 2) 逐个写 5 个频段
            for (int i = 0; i < 5; i++)
            {
                var rep = await WriteBandAsync(i + 1, gains[i]);
                if (rep == null || !rep.Ok)
                {
                    _deviceLabel = DeviceLabelFor(_currentRawEq);
                    if (rep != null && rep.Status == 6)
                    {
                        _uiKey = "custom";
                        UpdateEqUi();
                        EqStatus("没有生效：音响现在没在放声音。固件要求「正在播放声音时」才能修改自定义音效——请先在电脑上播放一点声音（电脑的声音输出要选小米家庭音响），然后再点一次。", true);
                    }
                    else
                    {
                        EqStatus("写入频段失败：" + (rep == null ? "音响无应答" : GaiaReply.StatusName(rep.Status)), true);
                    }
                    return false;
                }
            }

            _uiKey = key;
            _deviceLabel = PresetName(key);
            SaveState();
            UpdateEqUi();
            EqStatus(key == "custom" ? "自定义音效已生效。" : $"已切换到「{PresetName(key)}」音效。");
            return true;
        }
        catch (Exception ex)
        {
            AppendLog("设置音效出错：" + ex.Message);
            EqStatus("设置音效出错：" + ex.Message, true);
            return false;
        }
        finally { _applying = false; }
    }

    async Task ReadEqFromDeviceAsync()
    {
        var eq = await _client.RequestAsync(0x0294);
        if (eq == null || !eq.Ok || eq.Data.Length < 1) return;
        _currentRawEq = eq.Data[0];

        if (_currentRawEq == 2)
        {
            _uiKey = "default";
            _deviceLabel = "默认";
            UpdateEqUi();
            EqStatus("点一下风格就能切换。除“默认”外的风格都是 5 段自定义曲线（与手机 App 相同）。");
            return;
        }

        if (_currentRawEq == 1)
        {
            // 自定义模式：尝试读 5 个频段（只有正在放声音时固件才允许）
            var gains = new int[5];
            bool allOk = true;
            for (int b = 0; b < 5; b++)
            {
                var r = await _client.RequestAsync(0x029A, new byte[] { 0x01, (byte)(((b + 1) << 4) | 0x02) }, 1500);
                if (r != null && r.Ok && r.Data.Length >= 4)
                {
                    short val = (short)((r.Data[2] << 8) | r.Data[3]);
                    gains[b] = Compat.Clamp((int)Math.Round(val / 60.0), BandGainMin, BandGainMax);
                }
                else { allOk = false; break; }
            }

            if (allOk)
            {
                _customGains = gains;
                // 和某个预设完全一致时，直接显示为该预设
                var match = Presets.FirstOrDefault(p => p.Key != "default" && p.Key != "custom" && p.Gains.SequenceEqual(gains));
                if (match != null)
                {
                    _uiKey = match.Key;
                    _deviceLabel = match.Name;
                    EqStatus($"已从音响读取到当前音效：「{match.Name}」。");
                }
                else
                {
                    _uiKey = "custom";
                    _deviceLabel = "自定义";
                    EqStatus("已从音响读取到当前自定义曲线。拖动下方滑块可继续调整。");
                }
            }
            else
            {
                _uiKey = "custom";
                _deviceLabel = "自定义";
                EqStatus("当前是自定义音效，但音响没在放声音，读不到各频段（显示的是本机上次保存的曲线）。");
            }
            UpdateEqUi();
            return;
        }

        _uiKey = "builtin" + _currentRawEq;
        _deviceLabel = DeviceLabelFor(_currentRawEq);
        UpdateEqUi();
        EqStatus($"当前为音响内置音效（模式 {_currentRawEq}）。");
    }

    // ---------- 开关 ----------

    async void ChkPrivate_Click(object sender, RoutedEventArgs e)
    {
        if (!_client.Connected) { ChkPrivate.IsChecked = !ChkPrivate.IsChecked; return; }
        bool on = ChkPrivate.IsChecked == true;
        try
        {
            var r = await _client.RequestAsync(0x080B, new[] { (byte)(on ? 1 : 0) });
            if (r == null || !r.Ok)
            {
                ChkPrivate.IsChecked = !on;
                AppDialog.Show(this, "设置私人模式失败",
                    "音响没有接受这次修改。" + (r == null ? "（音箱无应答，请确认连接正常）" : "（" + GaiaReply.StatusName(r.Status) + "）"),
                    DialogKind.Error);
                return;
            }
            var chk = await _client.RequestAsync(0x080A);
            if (chk != null && chk.Ok && chk.Data.Length >= 1) ChkPrivate.IsChecked = chk.Data[0] != 0;
        }
        catch (Exception ex) { AppendLog("设置私人模式出错：" + ex.Message); }
    }

    async void ChkTone_Click(object sender, RoutedEventArgs e)
    {
        if (!_client.Connected) { ChkTone.IsChecked = !ChkTone.IsChecked; return; }
        bool on = ChkTone.IsChecked == true;
        try
        {
            var r = await _client.RequestAsync(0x0810, new[] { (byte)(on ? 0 : 1) });
            if (r == null || !r.Ok)
            {
                ChkTone.IsChecked = !on;
                AppDialog.Show(this, "设置提示音失败",
                    "音响没有接受这次修改。" + (r == null ? "（音箱无应答，请确认连接正常）" : "（" + GaiaReply.StatusName(r.Status) + "）"),
                    DialogKind.Error);
                return;
            }
            var chk = await _client.RequestAsync(0x0811);
            if (chk != null && chk.Ok && chk.Data.Length >= 1) ChkTone.IsChecked = chk.Data[0] == 0;
        }
        catch (Exception ex) { AppendLog("设置提示音出错：" + ex.Message); }
    }

    // ---------- 恢复出厂 ----------

    async void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        if (!_client.Connected)
        {
            AppDialog.Show(this, "还没有连接音箱", "请先在右上角连接「小米家庭音响」，再执行恢复出厂设置。", DialogKind.Warning);
            return;
        }
        bool confirmed = AppDialog.Show(this, "恢复出厂设置",
            "确定要让音响恢复出厂设置吗？\n\n" +
            "· 音响会清除所有蓝牙配对记录（包括这台电脑），之后需要重新配对；\n" +
            "· 音效、音量、低音等设置都会回到出厂状态；\n" +
            "· 私人模式也会被关闭。\n\n" +
            "只是想关闭私人模式的话，不用重置：把「私人模式」开关关掉就行，\n" +
            "或者在音箱上同时按住「播放/暂停 + 下一曲」。",
            DialogKind.Danger, "确定恢复出厂", "取消");
        if (!confirmed) return;

        try
        {
            var r = await _client.RequestAsync(0x080F, new byte[] { 0x01 });
            if (r != null && r.Ok)
            {
                AppDialog.Show(this, "已发送恢复出厂指令",
                    "音响会清除所有蓝牙配对，并自动断开连接。\n之后这台电脑需要在 Windows 蓝牙设置里重新配对「小米家庭音响」。",
                    DialogKind.Success);
                _client.Disconnect();
            }
            else
            {
                AppDialog.Show(this, "恢复出厂设置失败",
                    r == null ? "音箱无应答，请确认连接正常后再试。" : "音响返回：" + GaiaReply.StatusName(r.Status),
                    DialogKind.Error);
            }
        }
        catch (Exception ex) { AppendLog("恢复出厂出错：" + ex.Message); }
    }

    void BtnClearLog_Click(object sender, RoutedEventArgs e) => TxtLog.Clear();

    // ---------- 自检（调试用） ----------

    async Task RunSelfTestAsync()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"version={TxtVersion.Text}");
        sb.AppendLine($"model={TxtModel.Text}");
        sb.AppendLine($"eq_badge={_deviceLabel} uiKey={_uiKey} rawEq={_currentRawEq}");
        sb.AppendLine($"customGains={string.Join(",", _customGains)}");
        sb.AppendLine($"vol={_lastVol} sliderVol={VolumeSlider.Value} woofer={_lastWoofer} sliderWoofer={WooferSlider.Value} sub={TxtWooferState.Text}");
        sb.AppendLine($"private={ChkPrivate.IsChecked} tone={ChkTone.IsChecked}");

        // 1) 切到 摇滚 预设（写 5 段）
        bool r1 = await ApplyStyleAsync("rock");
        sb.AppendLine($"apply_rock={r1} badge={_deviceLabel} uiKey={_uiKey}");
        // 2) 读回
        await ReadEqFromDeviceAsync();
        sb.AppendLine($"after_readback badge={_deviceLabel} uiKey={_uiKey} customGains={string.Join(",", _customGains)}");
        // 2b) 模拟在图表上拖动：从「摇滚」出发拖第 3 段到 +5，应跳到自定义且其余 4 段保持摇滚的值
        OnCurveBandDragging(2, 5);
        _bandTimer.Stop();
        bool chipJumped = _uiKey == "custom" && _chipButtons["custom"].Background == (Brush)FindResource("AccentGrad");
        sb.AppendLine($"drag_from_rock uiKey={_uiKey} chipJumped={chipJumped} gains={string.Join(",", _customGains)}");
        await ApplyCustomNowAsync();
        await ReadEqFromDeviceAsync();
        sb.AppendLine($"drag_readback uiKey={_uiKey} gains={string.Join(",", _customGains)}");

        // 3) 自定义增益 + 应用
        _customGains = new[] { -4, 0, 2, 5, -2 };
        _uiKey = "custom";
        UpdateEqUi();
        bool r2 = await ApplyStyleAsync("custom");
        sb.AppendLine($"apply_custom={r2} badge={_deviceLabel}");
        await ReadEqFromDeviceAsync();
        sb.AppendLine($"after_custom_readback badge={_deviceLabel} uiKey={_uiKey} customGains={string.Join(",", _customGains)}");
        // 4) 恢复默认
        bool r3 = await ApplyStyleAsync("default");
        sb.AppendLine($"apply_default={r3} badge={_deviceLabel} rawEq={_currentRawEq}");
        sb.AppendLine($"status_line={TxtEqStatus.Text}");

        // 5) 0x0816 解析 + 原版联动回归：主音量 -2 档时低音炮应同步 -2（差值保持）；恢复后差值保持
        var tr0 = await ReadTrace816Async();
        int v0 = tr0.vol ?? (await ReadByteAsync(0x0806)) ?? -1;
        int w0 = tr0.woofer ?? (await ReadByteAsync(0x080D, 0xFF)) ?? -1;
        sb.AppendLine($"trace816_vol={tr0.vol} trace816_woofer={tr0.woofer} trace816_source={tr0.source}");
        sb.AppendLine($"vol_before={v0} woofer_before={w0} diff={w0 - v0}");
        if (v0 >= 2)
        {
            SetVolumeUi(v0 - 2);
            await ApplyVolumeAsync();
            int v1 = await ReadVolAnyAsync();
            int wAfterVolDown = await ReadWooferAnyAsync();
            SetVolumeUi(v0);
            await ApplyVolumeAsync();
            int v2 = await ReadVolAnyAsync();
            int wAfterVolBack = await ReadWooferAnyAsync();
            sb.AppendLine($"vol_target={v0 - 2} vol_after_set={v1} woofer_after_vol_down={wAfterVolDown}");
            sb.AppendLine($"vol_restored={v2} woofer_after_vol_back={wAfterVolBack}");
            sb.AppendLine($"link_follows={(wAfterVolDown == w0 - 2)} diff_kept={(wAfterVolBack - v2) == (w0 - v0)}");
        }
        // 6) 低音步进回归：低音 -2 档再恢复，只改差值，主音量不变
        int wbase = await ReadWooferAnyAsync();
        int vBeforeWoofer = await ReadVolAnyAsync();
        if (wbase >= 2)
        {
            SetWooferUi(wbase - 2);
            await ApplyWooferAsync();
            int w2 = await ReadWooferAnyAsync();
            SetWooferUi(wbase);
            await ApplyWooferAsync();
            int w3 = await ReadWooferAnyAsync();
            int vAfterWoofer = await ReadVolAnyAsync();
            sb.AppendLine($"woofer_target={wbase - 2} woofer_after_set={w2} woofer_restored={w3} vol_unchanged={(vBeforeWoofer == vAfterWoofer)}");
        }
        var trEnd = await ReadTrace816Async();
        sb.AppendLine($"vol_after_all={await ReadVolAnyAsync()} woofer_after_all={await ReadWooferAnyAsync()} trace816_vol={trEnd.vol} trace816_woofer={trEnd.woofer}");
        sb.AppendLine("log:");
        sb.Append(TxtLog.Text);
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "selftest.log"), sb.ToString());
    }
}
