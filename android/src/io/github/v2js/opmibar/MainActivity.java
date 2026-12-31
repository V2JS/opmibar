package io.github.v2js.opmibar;

import android.Manifest;
import android.app.Activity;
import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothDevice;
import android.bluetooth.BluetoothSocket;
import android.content.Intent;
import android.content.Context;
import android.content.IntentFilter;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.os.Build;
import android.os.Bundle;
import android.provider.Settings;
import android.view.Window;
import android.webkit.JavascriptInterface;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.InputStream;
import java.io.OutputStream;
import java.util.Set;
import java.util.UUID;

/**
 * opmibar Android 客户端。
 * UI 与桌面版共用 web/index.html（WebView 加载 assets/www/index.html），
 * 本类只负责蓝牙 RFCOMM 连接与 GAIA 帧收发：
 *   JS -> Java: window.opmibar.{listDevices, connect, disconnect, sendHex, openBluetoothSettings}
 *   Java -> JS: window.OpmibarNative.{onData(hex), onState(state, msg)}
 * 协议详见 docs/PROTOCOL.md。
 */
public class MainActivity extends Activity {
    private static final UUID GAIA_UUID = UUID.fromString("00001107-d102-11e1-9b23-00025b00a5a5");
    private static final int REQ_BT = 100;

    private WebView web;
    private BluetoothSocket socket;
    private OutputStream out;
    private volatile boolean running;
    private DeviceRefreshReceiver devReceiver;
    private volatile boolean uiVisible;          // 界面是否在前台（onStart~onStop）
    private boolean autoReconnectPending;        // 退到后台时断开过，回前台要自动重连
    private final Object connLock = new Object();

    OutputStream getOut() { return out; }

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        Window w = getWindow();
        w.setStatusBarColor(Color.parseColor("#0c0e12"));
        w.setNavigationBarColor(Color.parseColor("#0c0e12"));

        web = new WebView(this);
        web.setBackgroundColor(Color.parseColor("#0c0e12"));
        WebSettings s = web.getSettings();
        s.setJavaScriptEnabled(true);
        s.setDomStorageEnabled(true);
        s.setAllowFileAccess(true);
        web.addJavascriptInterface(new Bridge(this), "opmibar");
        web.setWebViewClient(new LinkWebViewClient(this));
        web.setWebChromeClient(new OpmibarChromeClient());
        setContentView(web);
        web.loadUrl("file:///android_asset/www/index.html");

        // 监听蓝牙配对/开关变化：用户去系统设置配对完音响后，列表会自动刷新，无需重开 App
        devReceiver = new DeviceRefreshReceiver(this);
        IntentFilter filter = new IntentFilter();
        filter.addAction(BluetoothDevice.ACTION_BOND_STATE_CHANGED);
        filter.addAction(BluetoothAdapter.ACTION_STATE_CHANGED);
        filter.addAction(BluetoothDevice.ACTION_NAME_CHANGED);
        try {
            if (Build.VERSION.SDK_INT >= 33) {
                registerReceiver(devReceiver, filter, Context.RECEIVER_NOT_EXPORTED);
            } else {
                registerReceiver(devReceiver, filter);
            }
        } catch (Exception ignored) {
        }

        ensurePermission();
    }

    @Override
    protected void onStart() {
        super.onStart();
        synchronized (connLock) { uiVisible = true; }
    }

    @Override
    protected void onStop() {
        super.onStop();
        // 工具类应用：退到后台不常驻，主动断开 GAIA（蓝牙 RFCOMM 同一时间只允许一个客户端占用，
        // 不断开的话会占住连接，导致电脑端/另一台手机连不上音响）；回到前台会自动重连。
        boolean had;
        synchronized (connLock) {
            uiVisible = false;
            had = (socket != null || running);
            if (had) {
                autoReconnectPending = true;
                closeSocket();
            }
        }
        if (had) emitState("disconnected", "已切到后台，自动断开");
    }

    @Override
    protected void onResume() {
        super.onResume();
        // 从系统蓝牙设置切回本 App 时立即刷新设备列表
        js("window.opmibarReloadDevices && window.opmibarReloadDevices()");
        // 后台期间被主动断开的连接：回到前台自动重连
        boolean reconnect = false;
        synchronized (connLock) {
            if (autoReconnectPending) {
                autoReconnectPending = false;
                reconnect = true;
            }
        }
        if (reconnect) js("window.opmibarAutoReconnect && window.opmibarAutoReconnect()");
    }

    @Override
    protected void onDestroy() {
        if (devReceiver != null) {
            try { unregisterReceiver(devReceiver); } catch (Exception ignored) { }
        }
        closeSocket();
        super.onDestroy();
    }

    boolean hasBtPermission() {
        if (Build.VERSION.SDK_INT >= 31) {
            return checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED;
        }
        return true;
    }

    void ensurePermission() {
        if (Build.VERSION.SDK_INT >= 31 && !hasBtPermission()) {
            requestPermissions(new String[]{Manifest.permission.BLUETOOTH_CONNECT}, REQ_BT);
        }
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        js("window.opmibarReloadDevices && window.opmibarReloadDevices()");
    }

    void js(final String script) {
        runOnUiThread(() -> {
            if (web != null) web.evaluateJavascript(script, null);
        });
    }

    void emitState(final String state, final String msg) {
        js("window.OpmibarNative && window.OpmibarNative.onState(" + JSONObject.quote(state) + "," + JSONObject.quote(msg == null ? "" : msg) + ")");
    }

    void emitData(byte[] buf, int n) {
        StringBuilder sb = new StringBuilder(n * 2);
        for (int i = 0; i < n; i++) sb.append(String.format("%02x", buf[i] & 0xff));
        js("window.OpmibarNative && window.OpmibarNative.onData('" + sb + "')");
    }

    void closeSocket() {
        running = false;
        OutputStream o = out;
        out = null;
        if (o != null) {
            try { o.close(); } catch (Exception ignored) { }
        }
        BluetoothSocket s = socket;
        socket = null;
        if (s != null) {
            try { s.close(); } catch (Exception ignored) { }
        }
    }

    void doConnect(String mac) {
        emitState("connecting", "");
        closeSocket();
        try {
            if (!hasBtPermission()) {
                runOnUiThread(this::ensurePermission);
                emitState("error", "需要蓝牙权限，请在弹窗中允许后重试");
                return;
            }
            BluetoothAdapter adapter = BluetoothAdapter.getDefaultAdapter();
            if (adapter == null) {
                emitState("error", "此设备不支持蓝牙");
                return;
            }
            if (!adapter.isEnabled()) {
                emitState("error", "请先打开手机蓝牙");
                return;
            }
            BluetoothDevice dev = adapter.getRemoteDevice(mac);
            BluetoothSocket s = dev.createRfcommSocketToServiceRecord(GAIA_UUID);
            try { adapter.cancelDiscovery(); } catch (Exception ignored) { }
            s.connect();
            synchronized (connLock) {
                if (!uiVisible) {
                    // 连接过程中已经切到后台：立刻释放，等回前台自动重连
                    try { s.close(); } catch (Exception ignored) { }
                    autoReconnectPending = true;
                    emitState("disconnected", "已切到后台，自动断开");
                    return;
                }
                socket = s;
                out = s.getOutputStream();
                running = true;
            }
            emitState("connected", "");

            new Thread(() -> {
                byte[] buf = new byte[1024];
                try {
                    InputStream in = s.getInputStream();
                    while (running) {
                        int n = in.read(buf);
                        if (n <= 0) break;
                        emitData(buf, n);
                    }
                } catch (Exception ignored) {
                }
                if (running) {
                    running = false;
                    closeSocket();
                    emitState("disconnected", "");
                }
            }, "opmibar-reader").start();
        } catch (SecurityException se) {
            closeSocket();
            emitState("error", "缺少蓝牙权限");
        } catch (Exception e) {
            closeSocket();
            emitState("error", "连接失败：" + e.getMessage() + "（请先在系统蓝牙中与音响配对，并确认音响已开机）");
        }
    }

    static byte[] hexToBytes(String hex) {
        hex = hex.replaceAll("[^0-9a-fA-F]", "");
        byte[] b = new byte[hex.length() / 2];
        for (int i = 0; i < b.length; i++) {
            b[i] = (byte) Integer.parseInt(hex.substring(i * 2, i * 2 + 2), 16);
        }
        return b;
    }
}
