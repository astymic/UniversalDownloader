document.addEventListener('DOMContentLoaded', () => {
  const toggle = document.getElementById('interceptToggle');
  const btn = document.getElementById('downloadCurrentBtn');
  const statusDot = document.getElementById('statusDot');
  const statusText = document.getElementById('statusText');

  // Load saved setting
  chrome.storage.local.get({ interceptDownloads: true }, (items) => {
    toggle.checked = items.interceptDownloads;
  });

  toggle.addEventListener('change', () => {
    chrome.storage.local.set({ interceptDownloads: toggle.checked });
  });

  // Check connection to native host
  chrome.runtime.sendNativeMessage("com.universaldownloader.native_host", { ping: true }, (response) => {
    if (chrome.runtime.lastError) {
      statusDot.style.background = "#ef4444";
      statusText.textContent = "App Not Running";
    } else {
      statusDot.style.background = "#22c55e";
      statusText.textContent = "Host Connected";
    }
  });

  btn.addEventListener('click', () => {
    chrome.tabs.query({ active: true, currentWindow: true }, (tabs) => {
      if (tabs[0] && tabs[0].url) {
        chrome.runtime.sendMessage({ action: "downloadUrl", url: tabs[0].url });
      }
    });
  });
});
