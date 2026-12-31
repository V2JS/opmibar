package io.github.v2js.opmibar;

import android.util.Log;
import android.webkit.ConsoleMessage;
import android.webkit.WebChromeClient;

/** 把页面 console.log 输出到 logcat（tag: opmibar-js），方便排查 WebView 里的问题。 */
class OpmibarChromeClient extends WebChromeClient {
    @Override
    public boolean onConsoleMessage(ConsoleMessage m) {
        if (m != null) Log.i("opmibar-js", m.message() + " @" + m.lineNumber());
        return true;
    }
}
