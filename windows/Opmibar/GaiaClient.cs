using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;

namespace Opmibar;

/// <summary>一条 GAIA 应答。</summary>
public sealed class GaiaReply
{
    public int Command;          // 原始命令号（含 0x8000 应答位）
    public int BaseCommand;      // 去掉 0x8000 后的命令号
    public byte Flags;
    public byte Status;
    public byte[] Data = Array.Empty<byte>(); // 去掉状态字节后的数据
    public byte[] Raw = Array.Empty<byte>();

    public bool Ok => Status == 0;

    public static string StatusName(int s) => s switch
    {
        0 => "成功",
        1 => "不支持该命令(NO_SUPPORTED)",
        2 => "未认证(NOT_AUTHENTICATED)",
        3 => "资源不足(INSUFFICIENT_RESOURCES)",
        4 => "认证中(AUTHENTICATING)",
        5 => "参数无效(INVALID_PARAMETER)",
        6 => "当前状态不允许(INCORRECT_STATE)",
        _ => $"状态 {s}",
    };
}

/// <summary>
/// 通过 Windows 蓝牙 RFCOMM 连接小米家庭音响的 CSR GAIA 控制通道。
/// 帧格式：FF 01 flags len vendorHi vendorLo cmdHi cmdLo payload...
/// 请求命令号用 0x000A 作为 vendor，应答命令号 = 请求号 | 0x8000，payload[0] 为状态字节。
/// </summary>
public sealed class GaiaClient : IDisposable
{
    public const int Vendor = 0x000A;
    static readonly Guid GaiaUuid = new("00001107-d102-11e1-9b23-00025b00a5a5");

    StreamSocket _sock;
    Stream _in;
    Stream _out;
    CancellationTokenSource _cts;
    readonly SemaphoreSlim _writeLock = new(1, 1);
    readonly ConcurrentDictionary<int, TaskCompletionSource<GaiaReply>> _pending = new();

    public bool Connected { get; private set; }
    public bool Busy { get; private set; }

    public event Action<string> Log;
    public event Action<bool> ConnectionChanged;

    void Emit(string s) => Log?.Invoke(s);

    public async Task ConnectAsync(ulong address)
    {
        Disconnect();

        var dev = await BluetoothDevice.FromBluetoothAddressAsync(address);
        if (dev == null)
            throw new InvalidOperationException("找不到这个蓝牙设备，请确认它已在 Windows 中配对过。");

        var services = await dev.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
        RfcommDeviceService svc = null;
        foreach (var s in services.Services)
        {
            if (s.ServiceId.Uuid == GaiaUuid) { svc = s; break; }
        }
        if (svc == null)
            throw new InvalidOperationException("设备没有提供 GAIA 控制服务（00001107-d102-11e1-9b23-00025b00a5a5）。");

        _sock = new StreamSocket();
        await _sock.ConnectAsync(svc.ConnectionHostName, svc.ConnectionServiceName);
        _in = WindowsRuntimeStreamExtensions.AsStreamForRead(_sock.InputStream);
        _out = WindowsRuntimeStreamExtensions.AsStreamForWrite(_sock.OutputStream);

        Connected = true;
        _cts = new CancellationTokenSource();
        ConnectionChanged?.Invoke(true);
        _ = Task.Run(() => ReadLoopAsync(_cts.Token));
        Emit($"已连接 {dev.Name}（{svc.ConnectionServiceName}）");
    }

    public void Disconnect()
    {
        if (!Connected && _sock == null) return;
        Connected = false;
        try { _cts?.Cancel(); } catch { }
        try { _sock?.Dispose(); } catch { }
        _sock = null; _in = null; _out = null;
        foreach (var kv in _pending) kv.Value.TrySetException(new IOException("连接已断开"));
        _pending.Clear();
        ConnectionChanged?.Invoke(false);
    }

    public void Dispose() => Disconnect();

    static byte[] BuildFrame(int cmd, byte[] payload)
    {
        payload ??= Array.Empty<byte>();
        if (payload.Length > 0xFE) throw new ArgumentException("负载过长");
        var f = new byte[8 + payload.Length];
        f[0] = 0xFF; f[1] = 0x01; f[2] = 0x00; f[3] = (byte)payload.Length;
        f[4] = (byte)(Vendor >> 8); f[5] = (byte)Vendor;
        f[6] = (byte)(cmd >> 8); f[7] = (byte)cmd;
        Array.Copy(payload, 0, f, 8, payload.Length);
        return f;
    }

    public static string Hex(byte[] d) => d == null || d.Length == 0 ? "(空)" : BitConverter.ToString(d);

    /// <summary>发送一条命令并等待对应应答；超时返回 null。</summary>
    public async Task<GaiaReply> RequestAsync(int cmd, byte[] payload = null, int timeoutMs = 2500)
    {
        if (!Connected) throw new InvalidOperationException("尚未连接音箱");

        var tcs = new TaskCompletionSource<GaiaReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[cmd & 0x7FFF] = tcs;

        Busy = true;
        try
        {
            var frame = BuildFrame(cmd, payload);
            Emit($"→ {cmd:X4}  {Hex(payload)}");
            await _writeLock.WaitAsync();
            try
            {
                await _out.WriteAsync(frame, 0, frame.Length);
                await _out.FlushAsync();
            }
            finally { _writeLock.Release(); }

            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            if (done == tcs.Task)
            {
                var rep = await tcs.Task;
                Emit($"← {rep.Command:X4}  status={rep.Status}({GaiaReply.StatusName(rep.Status)})  data={Hex(rep.Data)}");
                return rep;
            }
            Emit($"← {cmd:X4}  超时（{timeoutMs}ms 无应答）");
            return null;
        }
        finally
        {
            Busy = false;
            _pending.TryRemove(cmd & 0x7FFF, out _);
        }
    }

    async Task ReadLoopAsync(CancellationToken ct)
    {
        var pending = new List<byte>(512);
        var tmp = new byte[1024];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await _in.ReadAsync(tmp.AsMemory(0, tmp.Length), ct);
                if (n <= 0) break;
                for (int i = 0; i < n; i++) pending.Add(tmp[i]);

                while (pending.Count >= 8)
                {
                    int flags = pending[2];
                    int len = pending[3];
                    int total = 8 + len + ((flags & 1) != 0 ? 1 : 0);
                    if (pending.Count < total) break;

                    var frame = pending.GetRange(0, total).ToArray();
                    pending.RemoveRange(0, total);
                    Dispatch(frame);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Emit("读取线程结束：" + ex.Message);
        }
        finally
        {
            if (Connected)
            {
                Connected = false;
                ConnectionChanged?.Invoke(false);
                Emit("与音箱的连接已断开");
                foreach (var kv in _pending) kv.Value.TrySetException(new IOException("连接已断开"));
                _pending.Clear();
            }
        }
    }

    void Dispatch(byte[] frame)
    {
        int len = frame[3];
        int cmdWord = (frame[6] << 8) | frame[7];
        int baseCmd = cmdWord & 0x7FFF;
        byte status = len >= 1 ? frame[8] : (byte)0;
        var data = len > 1 ? frame.Skip(9).Take(len - 1).ToArray() : Array.Empty<byte>();

        var reply = new GaiaReply
        {
            Command = cmdWord,
            BaseCommand = baseCmd,
            Flags = frame[2],
            Status = status,
            Data = data,
            Raw = frame,
        };

        if ((cmdWord & 0x8000) != 0 && _pending.TryGetValue(baseCmd, out var tcs))
        {
            tcs.TrySetResult(reply);
        }
        else
        {
            Emit($"（收到未请求的帧 {cmdWord:X4} {Hex(frame)}）");
        }
    }
}
