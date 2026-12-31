#!/usr/bin/env python3
"""
opmibar —— 小米家庭音响控制台（Linux / macOS 桌面版）

用法：
    python3 opmibar.py                     # 启动本地控制台并自动打开浏览器
    python3 opmibar.py --mac 10:48:B1:57:09:EF
    python3 opmibar.py --channel 3         # Linux: 手动指定 RFCOMM 通道（默认自动探测）
    python3 opmibar.py --no-browser --port 8765

原理：
    本脚本在 127.0.0.1 上启动一个小型本地服务，界面复用项目的 web/index.html；
    Python 端负责蓝牙 RFCOMM 连接并转发 GAIA 帧（/api/events 用 SSE 推送收到的数据）。
  - Linux：使用标准库 socket 的 AF_BLUETOOTH / BTPROTO_RFCOMM，无第三方依赖。
           默认依次探测 RFCOMM 通道 1..30，用 0x0304 读版本命令验证哪个通道是 GAIA 服务。
  - macOS：实验性支持。优先尝试 IOBluetooth（需 `pip3 install pyobjc-framework-IOBluetooth`），
           也支持 `--serial /dev/cu.xxx` 指定一个已建立的串口设备文件（若系统为音响创建了 SPP 串口）。
           如果 macOS 连接失败，可在 Android / Windows 电脑上使用同仓库的客户端。

依赖：Python 3.8+，仅标准库（macOS 的 RFCOMM 需要可选的 PyObjC）。
"""
import argparse
import json
import os
import queue
import socket
import struct
import subprocess
import sys
import threading
import time
import webbrowser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

APP_NAME = "opmibar"
VERSION = "1.5.0"
DEFAULT_MAC = "10:48:B1:57:09:EF"
GAIA_UUID = "00001107-d102-11e1-9b23-00025b00a5a5"
WEB_FILE = Path(__file__).resolve().parent.parent / "web" / "index.html"


# ----------------------------------------------------------------------------
# 事件中心（SSE 推送给浏览器）
# ----------------------------------------------------------------------------
class Hub:
    def __init__(self):
        self.lock = threading.Lock()
        self.subs = []

    def subscribe(self):
        q = queue.Queue(maxsize=512)
        with self.lock:
            self.subs.append(q)
        return q

    def unsubscribe(self, q):
        with self.lock:
            if q in self.subs:
                self.subs.remove(q)

    def publish(self, obj):
        msg = json.dumps(obj, ensure_ascii=False)
        with self.lock:
            subs = list(self.subs)
        for q in subs:
            try:
                q.put_nowait(msg)
            except queue.Full:
                pass

    def state(self, st, msg=""):
        self.publish({"type": "state", "state": st, "msg": msg})

    def data(self, raw: bytes):
        self.publish({"type": "data", "hex": raw.hex()})


HUB = Hub()


def log(msg):
    print(f"[{time.strftime('%H:%M:%S')}] {msg}", flush=True)


# ----------------------------------------------------------------------------
# 传输层
# ----------------------------------------------------------------------------
class BaseTransport:
    def __init__(self):
        self.sock = None
        self.running = False
        self.mac = ""
        self._reader = None

    def connect(self, mac: str):
        raise NotImplementedError

    def send(self, data: bytes):
        if self.sock is None:
            raise IOError("未连接")
        self.sock.sendall(data)

    def close(self):
        self.running = False
        s, self.sock = self.sock, None
        if s is not None:
            try:
                s.close()
            except OSError:
                pass
        HUB.state("disconnected")

    def _start_reader(self, sock, read_fn=None):
        self.sock = sock
        self.running = True
        HUB.state("connected")

        def reader():
            log("蓝牙已连接，开始读取数据")
            try:
                while self.running:
                    if read_fn is not None:
                        data = read_fn()
                    else:
                        data = sock.recv(1024)
                    if not data:
                        break
                    HUB.data(bytes(data))
            except Exception as e:  # noqa: BLE001
                if self.running:
                    log(f"读取结束：{e}")
            finally:
                if self.running:
                    self.running = False
                    self.sock = None
                    try:
                        sock.close()
                    except OSError:
                        pass
                    HUB.state("disconnected")

        self._reader = threading.Thread(target=reader, daemon=True)
        self._reader.start()


def gaia_version_frame() -> bytes:
    return bytes([0xFF, 0x01, 0x00, 0x00, 0x00, 0x0A, 0x03, 0x04])


def looks_like_gaia_reply(buf: bytes) -> bool:
    """粗略校验读版本应答：FF 01 .. .. 00 0A 83 04"""
    for i in range(0, max(0, len(buf) - 7)):
        if buf[i] == 0xFF and buf[i + 1] == 0x01 and buf[i + 4] == 0x00 and buf[i + 5] == 0x0A and buf[i + 6] == 0x83 and buf[i + 7] == 0x04:
            return True
    return False


class LinuxRfcommTransport(BaseTransport):
    """Linux BlueZ：AF_BLUETOOTH / SOCK_STREAM / BTPROTO_RFCOMM，通道用版本查询自动探测。"""

    AF_BLUETOOTH = getattr(socket, "AF_BLUETOOTH", 31)
    BTPROTO_RFCOMM = getattr(socket, "BTPROTO_RFCOMM", 3)

    def __init__(self, channel=None):
        super().__init__()
        self.channel = channel

    def connect(self, mac: str):
        self.mac = mac
        HUB.state("connecting")
        channels = [self.channel] if self.channel else list(range(1, 31))
        last_err = "找不到 GAIA 服务通道"
        for ch in channels:
            s = None
            try:
                s = socket.socket(self.AF_BLUETOOTH, socket.SOCK_STREAM, self.BTPROTO_RFCOMM)
                s.settimeout(3.0)
                s.connect((mac, ch))
                # 用读版本命令验证这个通道是不是 GAIA
                s.sendall(gaia_version_frame())
                s.settimeout(1.2)
                buf = b""
                deadline = time.time() + 1.2
                while time.time() < deadline:
                    try:
                        chunk = s.recv(512)
                    except socket.timeout:
                        break
                    if not chunk:
                        break
                    buf += chunk
                    if looks_like_gaia_reply(buf):
                        break
                if not looks_like_gaia_reply(buf):
                    raise IOError("不是 GAIA 通道")
                s.settimeout(None)
                log(f"在 RFCOMM 通道 {ch} 上找到 GAIA 服务")
                self.channel = ch
                self._start_reader(s)
                return
            except Exception as e:  # noqa: BLE001
                last_err = str(e)
                if s is not None:
                    try:
                        s.close()
                    except OSError:
                        pass
                continue
        HUB.state("error", f"连接失败：{last_err}（请确认已与音响配对，并在系统蓝牙中保持连接）")


class MacRfcommTransport(BaseTransport):
    """macOS（实验性）：尝试 IOBluetooth RFCOMM；或使用 --serial 指定的串口文件。"""

    def __init__(self, serial_port=None):
        super().__init__()
        self.serial_port = serial_port

    def connect(self, mac: str):
        self.mac = mac
        HUB.state("connecting")
        if self.serial_port:
            try:
                fd = os.open(self.serial_port, os.O_RDWR | os.O_NOCTTY | os.O_NONBLOCK)
                class FdSock:
                    def __init__(self, fd):
                        self.fd = fd
                        self.alive = True
                    def sendall(self, b):
                        os.write(self.fd, b)
                    def recv(self, n):
                        import select
                        while self.alive:
                            r, _, _ = select.select([self.fd], [], [], 0.5)
                            if r:
                                return os.read(self.fd, n)
                        return b""
                    def close(self):
                        self.alive = False
                        try:
                            os.close(self.fd)
                        except OSError:
                            pass
                self._start_reader(FdSock(fd))
                return
            except Exception as e:  # noqa: BLE001
                HUB.state("error", f"打开串口失败：{e}")
                return

        try:
            from IOBluetooth import IOBluetoothDevice  # type: ignore
        except Exception:  # noqa: BLE001
            HUB.state("error", "macOS 需要 PyObjC：请执行 pip3 install pyobjc-framework-IOBluetooth；也可用 --serial /dev/cu.xxx 指定串口")
            return

        try:
            dev = IOBluetoothDevice.deviceWithAddressString_(mac)
            if dev is None:
                HUB.state("error", "找不到该蓝牙设备，请先在系统设置里配对话")
                return
            last_err = "找不到 GAIA 通道"
            for ch in range(1, 31):
                try:
                    res = dev.openRFCOMMChannelSync_withChannelID_delegate_(None, ch, None)
                    chan = res[1] if isinstance(res, tuple) else res
                    if chan is None:
                        continue
                    # 写版本查询验证
                    frame = gaia_version_frame()
                    try:
                        chan.writeSync_length_(frame, len(frame))
                    except Exception:  # noqa: BLE001
                        try:
                            chan.write_(frame, len(frame))
                        except Exception:  # noqa: BLE001
                            pass
                    time.sleep(0.5)
                    buf = b""
                    try:
                        rd = chan.readSync_(64)
                        if rd is not None:
                            buf = bytes(rd)
                    except Exception:  # noqa: BLE001
                        pass
                    if not looks_like_gaia_reply(buf):
                        continue

                    def read_fn(chan=chan):
                        rd = chan.readSync_(512)
                        if rd is None:
                            raise IOError("通道已关闭")
                        return bytes(rd)

                    self._start_reader(chan, read_fn)
                    return
                except Exception as e:  # noqa: BLE001
                    last_err = str(e)
                    continue
            HUB.state("error", f"macOS RFCOMM 连接失败：{last_err}（可尝试 --serial /dev/cu.xxx）")
        except Exception as e:  # noqa: BLE001
            HUB.state("error", f"macOS 蓝牙连接失败：{e}")


def list_paired_devices():
    """列出系统已配对的蓝牙设备（Linux: bluetoothctl；macOS: IOBluetooth）。"""
    out = []
    try:
        if sys.platform.startswith("linux"):
            for args in (["bluetoothctl", "devices", "Paired"], ["bluetoothctl", "paired-devices"]):
                try:
                    r = subprocess.run(args, capture_output=True, text=True, timeout=4)
                except Exception:  # noqa: BLE001
                    continue
                for line in (r.stdout or "").splitlines():
                    parts = line.strip().split(" ", 2)
                    if len(parts) >= 3 and parts[0] == "Device":
                        mac = parts[1].upper()
                        name = parts[2].strip()
                        if mac not in [d["mac"] for d in out]:
                            out.append({"name": name, "mac": mac})
                if out:
                    break
        elif sys.platform == "darwin":
            try:
                from IOBluetooth import IOBluetoothDevice  # type: ignore
                for d in (IOBluetoothDevice.pairedDevices() or []):
                    name = str(d.name() or "未知设备")
                    addr = str(d.addressString() or "")
                    if addr:
                        out.append({"name": name, "mac": addr.upper()})
            except Exception:  # noqa: BLE001
                pass
    except Exception:  # noqa: BLE001
        pass
    return out


# ----------------------------------------------------------------------------
# HTTP 服务
# ----------------------------------------------------------------------------
TRANSPORT = None
TRANSPORT_LOCK = threading.Lock()
ARGS = None


def make_transport():
    if sys.platform.startswith("linux"):
        return LinuxRfcommTransport(channel=ARGS.channel)
    if sys.platform == "darwin":
        return MacRfcommTransport(serial_port=ARGS.serial)
    # 其它平台（例如 Windows 上跑本脚本）没有标准库蓝牙支持
    return None


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):  # 静音访问日志
        pass

    def _send_json(self, obj, code=200):
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _send_file(self, path: Path):
        try:
            data = path.read_bytes()
        except OSError:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(data)

    def _read_json(self):
        try:
            n = int(self.headers.get("Content-Length", "0"))
            raw = self.rfile.read(n) if n else b"{}"
            return json.loads(raw.decode("utf-8") or "{}")
        except Exception:  # noqa: BLE001
            return {}

    def do_GET(self):
        path = self.path.split("?")[0]
        if path in ("/", "/index.html"):
            self._send_file(WEB_FILE)
        elif path == "/api/devices":
            self._send_json(list_paired_devices())
        elif path == "/api/events":
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream; charset=utf-8")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("X-Accel-Buffering", "no")
            self.send_header("Connection", "keep-alive")
            self.end_headers()
            q = HUB.subscribe()
            try:
                self.wfile.write(b": connected\n\n")
                self.wfile.flush()
                while True:
                    try:
                        msg = q.get(timeout=12)
                        self.wfile.write(f"data: {msg}\n\n".encode("utf-8"))
                    except queue.Empty:
                        self.wfile.write(b": ping\n\n")
                    self.wfile.flush()
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, OSError):
                pass
            finally:
                HUB.unsubscribe(q)
        else:
            self.send_error(404)

    def do_POST(self):
        global TRANSPORT
        path = self.path.split("?")[0]
        body = self._read_json()
        if path == "/api/connect":
            mac = str(body.get("mac", "")).strip().upper()
            with TRANSPORT_LOCK:
                if TRANSPORT is not None:
                    try:
                        TRANSPORT.close()
                    except Exception:  # noqa: BLE001
                        pass
                TRANSPORT = make_transport()
                if TRANSPORT is None:
                    HUB.state("error", "当前操作系统不支持标准库蓝牙，请在 Linux 或 macOS 上运行")
                    self._send_json({"ok": False})
                    return
                t = TRANSPORT
            threading.Thread(target=t.connect, args=(mac,), daemon=True).start()
            self._send_json({"ok": True})
        elif path == "/api/disconnect":
            with TRANSPORT_LOCK:
                if TRANSPORT is not None:
                    try:
                        TRANSPORT.close()
                    except Exception:  # noqa: BLE001
                        pass
            self._send_json({"ok": True})
        elif path == "/api/send":
            hexstr = str(body.get("hex", ""))
            ok = False
            try:
                data = bytes.fromhex(hexstr)
                with TRANSPORT_LOCK:
                    if TRANSPORT is not None and TRANSPORT.sock is not None:
                        TRANSPORT.send(data)
                        ok = True
            except Exception as e:  # noqa: BLE001
                log(f"发送失败：{e}")
            self._send_json({"ok": ok})
        else:
            self.send_error(404)


def main():
    global ARGS
    ap = argparse.ArgumentParser(description="opmibar - 小米家庭音响控制台（Linux / macOS）")
    ap.add_argument("--mac", default=DEFAULT_MAC, help=f"音响蓝牙地址（默认 {DEFAULT_MAC}）")
    ap.add_argument("--channel", type=int, default=None, help="Linux: 手动指定 RFCOMM 通道（默认自动探测 1..30）")
    ap.add_argument("--serial", default=None, help="macOS: 使用指定串口设备文件代替 RFCOMM（如 /dev/cu.xxx）")
    ap.add_argument("--port", type=int, default=8765, help="本地服务端口（默认 8765）")
    ap.add_argument("--no-browser", action="store_true", help="不自动打开浏览器")
    ARGS = ap.parse_args()

    if not WEB_FILE.exists():
        print(f"找不到界面文件：{WEB_FILE}\n请保持仓库目录结构（web/index.html 与本脚本在同一项目内）。", file=sys.stderr)
        sys.exit(1)

    srv = ThreadingHTTPServer(("127.0.0.1", ARGS.port), Handler)
    url = f"http://127.0.0.1:{ARGS.port}/"
    print(f"{APP_NAME} v{VERSION} 桌面控制台已启动：{url}")
    print("按 Ctrl+C 退出。")
    if not ARGS.no_browser:
        threading.Timer(0.6, lambda: webbrowser.open(url)).start()
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        print("\n已退出。")
        with TRANSPORT_LOCK:
            if TRANSPORT is not None:
                try:
                    TRANSPORT.close()
                except Exception:  # noqa: BLE001
                    pass
        srv.shutdown()


if __name__ == "__main__":
    main()
