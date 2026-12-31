package io.github.v2js.opmibar;

import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothDevice;
import android.content.Intent;
import android.provider.Settings;
import android.webkit.JavascriptInterface;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.OutputStream;
import java.util.Set;

/** WebView 的 JavaScript 桥：window.opmibar.*（独立顶层类，避免 d8 解析内部类注解时崩溃）。 */
class Bridge {
    private final MainActivity act;

    Bridge(MainActivity act) {
        this.act = act;
    }

    @JavascriptInterface
    public String listDevices() {
        JSONArray arr = new JSONArray();
        try {
            if (!act.hasBtPermission()) {
                act.runOnUiThread(act::ensurePermission);
                return "[]";
            }
            BluetoothAdapter adapter = BluetoothAdapter.getDefaultAdapter();
            if (adapter == null) return "[]";
            Set<BluetoothDevice> bonded = adapter.getBondedDevices();
            if (bonded != null) {
                for (BluetoothDevice d : bonded) {
                    JSONObject o = new JSONObject();
                    String name;
                    try { name = d.getName(); } catch (Exception e) { name = null; }
                    o.put("name", name == null || name.isEmpty() ? "未知设备" : name);
                    o.put("mac", d.getAddress());
                    arr.put(o);
                }
            }
        } catch (Exception ignored) {
        }
        return arr.toString();
    }

    @JavascriptInterface
    public void connect(final String mac) {
        new Thread(() -> act.doConnect(mac), "opmibar-connect").start();
    }

    @JavascriptInterface
    public void disconnect() {
        act.closeSocket();
        act.emitState("disconnected", "");
    }

    @JavascriptInterface
    public boolean sendHex(String hex) {
        try {
            OutputStream o = act.getOut();
            if (o == null) return false;
            byte[] data = MainActivity.hexToBytes(hex);
            o.write(data);
            o.flush();
            return true;
        } catch (Exception e) {
            return false;
        }
    }

    @JavascriptInterface
    public void openBluetoothSettings() {
        try {
            act.startActivity(new Intent(Settings.ACTION_BLUETOOTH_SETTINGS));
        } catch (Exception ignored) {
        }
    }
}
