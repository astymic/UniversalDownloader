const NATIVE_HOST = "com.universaldownloader.native_host";

// Create context menus on installation
chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.create({
    id: "ud-download-link",
    title: "Download with Universal Downloader",
    contexts: ["link", "video", "audio", "image"]
  });

  chrome.contextMenus.create({
    id: "ud-download-page",
    title: "Download Page Media with Universal Downloader",
    contexts: ["page"]
  });
});

// Handle context menu clicks
chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  let targetUrl = info.linkUrl || info.srcUrl || info.pageUrl;
  if (!targetUrl) return;

  sendToUniversalDownloader(targetUrl, tab ? tab.url : null);
});

// Intercept browser downloads
chrome.downloads.onCreated.addListener(async (downloadItem) => {
  if (!downloadItem || !downloadItem.url || downloadItem.url.startsWith("blob:") || downloadItem.url.startsWith("data:")) {
    return;
  }

  // Check storage setting for auto-interception
  chrome.storage.local.get({ interceptDownloads: true }, async (settings) => {
    if (!settings.interceptDownloads) return;

    try {
      // Cancel browser download
      chrome.downloads.cancel(downloadItem.id, () => {
        chrome.downloads.erase({ id: downloadItem.id });
      });

      sendToUniversalDownloader(downloadItem.url, downloadItem.referrer, downloadItem.filename);
    } catch (err) {
      console.warn("Failed to intercept download:", err);
    }
  });
});

// Communication with Native Messaging Host
function sendToUniversalDownloader(url, referer, filename) {
  // Retrieve cookies for URL to preserve session auth
  chrome.cookies.getAll({ url: url }, (cookies) => {
    let cookieStr = "";
    if (cookies && cookies.length > 0) {
      cookieStr = cookies.map(c => `${c.name}=${c.value}`).join("; ");
    }

    const payload = {
      url: url,
      referer: referer || "",
      filename: filename || "",
      cookies: cookieStr,
      userAgent: navigator.userAgent
    };

    chrome.runtime.sendNativeMessage(NATIVE_HOST, payload, (response) => {
      if (chrome.runtime.lastError) {
        console.warn("Native messaging error:", chrome.runtime.lastError.message);
      } else {
        console.log("Native host response:", response);
      }
    });
  });
}
