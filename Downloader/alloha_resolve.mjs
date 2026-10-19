// Chrome CDP Alloha resolver — v4
// Usage: node alloha_resolve.mjs <newDeafUrl> [timeout_ms]
// Outputs: the m3u8 URL to stdout on success, nothing on failure
//
// Strategy:
//  1. Create a fresh temp Chrome profile to avoid lock conflicts.
//  2. Copy Cookies from the real user profile so existing sessions are reused.
//  3. Inject anti-bot overrides before any page script runs.
//  4. Navigate to the NewDeaf page, let the Alloha iframe load.
//  5. Click inside the iframe player to trigger the BNSI POST.
//  6. Intercept the BNSI response body and extract the HLS URL.

import { spawn }                        from 'child_process';
import { createServer }                 from 'net';
import { existsSync, mkdirSync, cpSync, rmSync } from 'fs';
import { join, dirname }                from 'path';

let newDeafUrl = process.argv[2];
const timeoutMs  = parseInt(process.argv[3] || '40000', 10);

if (!newDeafUrl) {
  process.stderr.write('ERROR: No URL provided\n');
  process.exit(1);
}

// Normalize rotating daily NewDeaf subdomains (e.g. 17oct.newdeaf.co -> today's 19oct.newdeaf.co)
try {
  const months = ['jan','feb','mar','apr','may','jun','jul','aug','sep','oct','nov','dec'];
  const now = new Date();
  const todaySub = `${String(now.getUTCDate()).padStart(2, '0')}${months[now.getUTCMonth()]}`;
  newDeafUrl = newDeafUrl.replace(/https?:\/\/(?:[0-9]{1,2}[a-z]{3}\.)?newdeaf\.co/i, `https://${todaySub}.newdeaf.co`);
} catch {}

const chromePath = 'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe';
const realProfile = join(
  process.env.LOCALAPPDATA || join(process.env.USERPROFILE || 'C:\\Users\\Default', 'AppData', 'Local'),
  'Google', 'Chrome', 'User Data'
);
const tempDir = join(process.env.TEMP || 'C:\\Windows\\Temp', `alloha_cdp_${Date.now()}`);

// Anti-bot script injected into every frame before page JS runs
const ANTI_BOT_SCRIPT = `
  try {
    Object.defineProperty(navigator, 'webdriver', { get: () => undefined, configurable: true });
    Object.defineProperty(navigator, 'plugins',   { get: () => [1,2,3,4,5], configurable: true });
    Object.defineProperty(navigator, 'languages', { get: () => ['ru-RU','ru','en-US','en'], configurable: true });
    window.chrome = window.chrome || { runtime: {} };
    // Remove automation-related properties
    delete window.__selenium_unwrapped;
    delete window.__webdriver_script_fn;
    delete window.__driver_evaluate;
    delete window.__webdriver_evaluate;
    delete window.__fxdriver_evaluate;
    delete window.__driver_unwrapped;
  } catch(e) {}
`;

async function sleep(ms) { return new Promise(r => setTimeout(r, ms)); }

async function findFreePort() {
  return new Promise((resolve, reject) => {
    const srv = createServer();
    srv.listen(0, '127.0.0.1', () => { const p = srv.address().port; srv.close(() => resolve(p)); });
    srv.on('error', reject);
  });
}

function extractM3u8(body) {
  let m3u8 = '';
  try {
    const json = JSON.parse(body);
    const hlsSource = json.hlsSource || json.hls_source || (json.data && json.data.hlsSource);
    if (Array.isArray(hlsSource)) {
      for (const src of hlsSource) {
        const q = src.quality || src.src || {};
        const urls = typeof q === 'object' ? Object.values(q) : (typeof q === 'string' ? [q] : []);
        const found = urls.find(u => typeof u === 'string' && u.includes('.m3u8'));
        if (found) { m3u8 = found; break; }
        if (typeof src.src === 'string' && src.src.includes('.m3u8')) { m3u8 = src.src; break; }
      }
    }
    if (!m3u8) {
      const candidates = [json.stream_url, json.url, json.file, json.src, json.source, json.playlist, json.video, json.link];
      for (const c of candidates) {
        if (typeof c === 'string' && c.includes('.m3u8')) { m3u8 = c; break; }
      }
    }
  } catch {}
  if (!m3u8) {
    const match = body.match(/https?:\/\/[^"'\s\\]+\.m3u8(?:[^"'\s\\]*)?/);
    if (match) m3u8 = match[0];
  }
  if (m3u8 && typeof m3u8 === 'string' && m3u8.includes(' or ')) {
    m3u8 = m3u8.split(/\s+or\s+/i)[0].trim();
  }
  return m3u8;
}

function tryCopyCookies() {
  // Copy only the Default/Cookies file (SQLite DB) to avoid profile lock issues.
  // Chrome will use these cookies when navigating.
  try {
    const srcCookies  = join(realProfile, 'Default', 'Cookies');
    const destDefault = join(tempDir, 'Default');
    if (existsSync(srcCookies)) {
      mkdirSync(destDefault, { recursive: true });
      cpSync(srcCookies, join(destDefault, 'Cookies'));
      process.stderr.write(`[alloha_resolve] Copied Cookies from real profile\n`);
    } else {
      process.stderr.write(`[alloha_resolve] No Cookies file found at: ${srcCookies}\n`);
    }
  } catch(e) {
    process.stderr.write(`[alloha_resolve] Cookie copy failed (non-fatal): ${e.message}\n`);
  }
}

async function run() {
  const port = await findFreePort();
  process.stderr.write(`[alloha_resolve] v4  port=${port}  tempDir=${tempDir}\n`);

  // Prepare temp profile with cookies
  mkdirSync(tempDir, { recursive: true });
  tryCopyCookies();

  const chromeArgs = [
    `--remote-debugging-port=${port}`,
    `--user-data-dir=${tempDir}`,
    '--no-first-run',
    '--no-default-browser-check',
    '--disable-gpu',
    '--window-size=1280,720',
    '--autoplay-policy=no-user-gesture-required',
    '--disable-blink-features=AutomationControlled',
    '--disable-infobars',
    '--disable-notifications',
    '--disable-extensions',
    `--user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36`,
  ];

  const chrome = spawn(chromePath, chromeArgs, { detached: false });
  chrome.stderr.on('data', () => {});
  chrome.on('exit', code => {
    process.stderr.write(`[alloha_resolve] Chrome exited code=${code}\n`);
    // Clean up temp dir
    try { rmSync(tempDir, { recursive: true, force: true }); } catch {}
  });

  let done = false;

  const mainTimer = setTimeout(() => {
    if (!done) {
      process.stderr.write('[alloha_resolve] TIMEOUT - no m3u8 found\n');
      chrome.kill();
      process.exit(0);
    }
  }, timeoutMs);

  function finish(url) {
    if (done) return;
    done = true;
    clearTimeout(mainTimer);
    process.stderr.write(`[alloha_resolve] SUCCESS: ${url}\n`);
    process.stdout.write(url + '\n');
    setTimeout(() => { chrome.kill(); process.exit(0); }, 500);
  }

  // Wait for Chrome to be ready
  await sleep(3500);

  // Find page via /json/list with retries
  let page = null;
  for (let attempt = 0; attempt < 12; attempt++) {
    try {
      const listResp = await fetch(`http://127.0.0.1:${port}/json/list`);
      const pages = await listResp.json();
      process.stderr.write(`[alloha_resolve] Pages(${pages.length}): ${pages.map(p => p.url).join(' | ')}\n`);
      page = pages.find(p => p.type === 'page');
      if (page) break;
    } catch(e) { process.stderr.write(`[alloha_resolve] list attempt ${attempt}: ${e.message}\n`); }
    await sleep(1000);
  }

  if (!page) {
    process.stderr.write('[alloha_resolve] No page found - Chrome failed to start\n');
    chrome.kill();
    process.exit(0);
  }
  process.stderr.write(`[alloha_resolve] Connecting WS\n`);

  const ws = new WebSocket(page.webSocketDebuggerUrl);
  let msgId = 1;
  const pending = new Map();
  const iframeSessions = new Set();

  function send(method, params = {}, sessionId) {
    return new Promise((resolve, reject) => {
      const id = msgId++;
      pending.set(id, res => {
        if (res && res.error) reject(new Error(JSON.stringify(res.error)));
        else resolve(res);
      });
      const msg = { id, method, params };
      if (sessionId) msg.sessionId = sessionId;
      ws.send(JSON.stringify(msg));
    });
  }

  async function enableSession(sid) {
    iframeSessions.add(sid);
    try {
      await send('Network.enable', {}, sid);
      await send('Page.enable',   {}, sid);
      await send('Runtime.enable', {}, sid);
      await send('Page.addScriptToEvaluateOnNewDocument', { source: ANTI_BOT_SCRIPT }, sid);
    } catch(e) { process.stderr.write(`[alloha_resolve] enableSession(${sid}) err: ${e.message}\n`); }
  }

  ws.onmessage = async (event) => {
    let data;
    try { data = JSON.parse(event.data); } catch { return; }

    if (data.id && pending.has(data.id)) {
      pending.get(data.id)(data.result || (data.error ? { error: data.error } : {}));
      pending.delete(data.id);
    }

    if (data.method === 'Target.attachedToTarget') {
      const sid  = data.params.sessionId;
      const info = data.params.targetInfo;
      process.stderr.write(`[alloha_resolve] Attached: ${info.type} ${info.url.substring(0,80)}\n`);
      await enableSession(sid);
    }

    if (data.method === 'Network.requestWillBeSent') {
      const req = data.params.request;
      const url = req.url;
      process.stderr.write(`[NET] ${req.method} ${url.substring(0, 110)}\n`);

      if (url.includes('.m3u8') && req.method === 'GET') {
        finish(url.split('?')[0]);
        return;
      }
      if (url.includes('/bnsi/') && req.method === 'POST') {
        process.stderr.write(`[alloha_resolve] BNSI POST: ${url}\nBody: ${req.postData}\n`);
      }
    }

    if (data.method === 'Network.responseReceived') {
      const resp = data.params.response;
      if (resp.url.includes('/bnsi/') && resp.status === 200) {
        process.stderr.write(`[alloha_resolve] BNSI 200 → reading body...\n`);
        await sleep(300);
        try {
          const sid = data.sessionId;
          const bodyResult = await send('Network.getResponseBody', { requestId: data.params.requestId }, sid || undefined);
          const body = bodyResult.body || '';
          process.stderr.write(`[alloha_resolve] BNSI body(${body.length}): ${body.substring(0, 400)}\n`);
          const m3u8 = extractM3u8(body);
          if (m3u8) finish(m3u8);
          else process.stderr.write('[alloha_resolve] No m3u8 in BNSI body\n');
        } catch(e) { process.stderr.write(`[alloha_resolve] BNSI body err: ${e.message}\n`); }
      }
    }
  };

  await new Promise((resolve, reject) => {
    ws.onopen  = resolve;
    ws.onerror = e => reject(new Error(String(e.message || e)));
  });

  process.stderr.write('[alloha_resolve] WS open\n');

  // Enable auto-attach so all iframes/workers are captured
  await send('Target.setAutoAttach', { autoAttach: true, waitForDebuggerOnStart: false, flatten: true });
  await send('Network.enable');
  await send('Page.enable');
  await send('Runtime.enable');
  await send('Page.addScriptToEvaluateOnNewDocument', { source: ANTI_BOT_SCRIPT });

  // Navigate to the NewDeaf movie page
  process.stderr.write(`[alloha_resolve] Navigating to ${newDeafUrl}\n`);
  await send('Page.navigate', { url: newDeafUrl });

  // Wait for page to fully load
  await sleep(7000);

  // Activate lazy iframes (data-src → src)
  try {
    const res = await send('Runtime.evaluate', {
      expression: `(function(){
        var iframes = document.querySelectorAll('iframe[data-src]');
        var count = 0;
        iframes.forEach(function(f){
          if(!f.src && f.getAttribute('data-src')) { f.src = f.getAttribute('data-src'); count++; }
        });
        return 'activated ' + count + ' iframes of ' + iframes.length;
      })()`,
      returnByValue: true
    });
    process.stderr.write(`[alloha_resolve] Iframe activation: ${res?.result?.value}\n`);
  } catch(e) { process.stderr.write(`[alloha_resolve] iframe activation err: ${e.message}\n`); }

  // Wait for Alloha iframe to load
  await sleep(5000);

  // Try clicking player in each attached iframe session
  for (const sid of iframeSessions) {
    try {
      const res = await send('Runtime.evaluate', {
        expression: `(function(){
          var selectors = [
            '.plyr__control--overlaid', '.plyr__controls button',
            '.video-container', '.player-container',
            '.jwplayer', 'video', '.playBtn', '.play-btn',
            '.alloha-player', '[class*="play"]', 'body'
          ];
          for (var i = 0; i < selectors.length; i++) {
            var el = document.querySelector(selectors[i]);
            if (el) {
              try { el.click(); } catch(e) {}
              return 'clicked: ' + selectors[i];
            }
          }
          return 'nothing clicked';
        })()`,
        returnByValue: true
      }, sid);
      process.stderr.write(`[alloha_resolve] click(${sid}): ${res?.result?.value}\n`);
    } catch(e) { process.stderr.write(`[alloha_resolve] click err(${sid}): ${e.message}\n`); }
  }

  // Real mouse click at centre of player area
  try {
    await send('Input.dispatchMouseEvent', { type: 'mousePressed', x: 640, y: 360, button: 'left', clickCount: 1 });
    await sleep(80);
    await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: 640, y: 360, button: 'left', clickCount: 1 });
    process.stderr.write('[alloha_resolve] Mouse click sent at 640,360\n');
  } catch(e) { process.stderr.write(`[alloha_resolve] mouse click err: ${e.message}\n`); }

  // Locate Alloha target and attach directly
  try {
    const targets = await send('Target.getTargets');
    const all = (targets && targets.targetInfos) || [];
    process.stderr.write(`[alloha_resolve] All targets: ${all.map(t => t.url.substring(0,60)).join(' | ')}\n`);
    const allohaTarget = all.find(t =>
      t.url.includes('alloha') || t.url.includes('cdnlbox') || t.url.includes('allo.cdn')
    );
    if (allohaTarget && !iframeSessions.size) {
      process.stderr.write(`[alloha_resolve] Attaching to Alloha target: ${allohaTarget.url}\n`);
      const attached = await send('Target.attachToTarget', { targetId: allohaTarget.targetId, flatten: true });
      const aSid = attached && attached.sessionId;
      if (aSid) {
        await enableSession(aSid);
        await sleep(500);
        const res = await send('Runtime.evaluate', {
          expression: `(function(){
            var el = document.querySelector('video') || document.querySelector('[class*="play"]') || document.body;
            if(el){ try{ el.click(); }catch(e){} return 'clicked'; }
            return 'noop';
          })()`,
          returnByValue: true
        }, aSid);
        process.stderr.write(`[alloha_resolve] Alloha direct click: ${res?.result?.value}\n`);
      }
    }
  } catch(e) { process.stderr.write(`[alloha_resolve] Target API err: ${e.message}\n`); }

  process.stderr.write('[alloha_resolve] Waiting for m3u8 (main timer running)...\n');
  // Timer handles final exit
}

run().catch(e => {
  process.stderr.write('[alloha_resolve] FATAL: ' + e.message + '\n' + (e.stack || '') + '\n');
  process.exit(0);
});
