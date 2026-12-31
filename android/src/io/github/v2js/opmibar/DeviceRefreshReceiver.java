package io.github.v2js.opmibar;

import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothDevice;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;

/** 监听蓝牙配对/开关状态变化，通知页面立刻刷新已配对设备列表。 */
class DeviceRefreshReceiver extends BroadcastReceiver {
    private final MainActivity act;

    DeviceRefreshReceiver(MainActivity act) {
        this.act = act;
    }

    @Override
    public void onReceive(Context context, Intent intent) {
        if (intent == null) return;
        String a = intent.getAction();
        if (BluetoothDevice.ACTION_BOND_STATE_CHANGED.equals(a)
                || BluetoothAdapter.ACTION_STATE_CHANGED.equals(a)
                || BluetoothDevice.ACTION_NAME_CHANGED.equals(a)) {
            act.js("window.opmibarReloadDevices && window.opmibarReloadDevices()");
        }
    }
}
