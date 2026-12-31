package io.github.v2js.opmibar;

import android.app.Activity;
import android.content.Intent;
import android.net.Uri;
import android.webkit.WebResourceRequest;
import android.webkit.WebView;
import android.webkit.WebViewClient;

/** WebView 客户端：http/https 链接（例如标题旁的 GitHub 图标）交给系统浏览器打开，其余在应用内加载。 */
class LinkWebViewClient extends WebViewClient {
    private final Activity act;

    LinkWebViewClient(Activity act) {
        this.act = act;
    }

    private boolean handle(String url) {
        if (url != null && (url.startsWith("http://") || url.startsWith("https://"))) {
            try {
                act.startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(url)));
            } catch (Exception ignored) {
            }
            return true;
        }
        return false;
    }

    @Override
    public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
        return handle(request.getUrl().toString());
    }

    @SuppressWarnings("deprecation")
    @Override
    public boolean shouldOverrideUrlLoading(WebView view, String url) {
        return handle(url);
    }
}
