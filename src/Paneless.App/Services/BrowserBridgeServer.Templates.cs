using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Paneless.App.Localization;
using Paneless.App.ViewModels;
using Paneless.Core;

namespace Paneless.App.Services;

public sealed partial class BrowserBridgeServer
{
    string BuildCsp(string nonce) =>
        $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'; img-src 'self' data: blob:; connect-src 'self' ws://127.0.0.1:{_port} ws://localhost:{_port}; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    (string Html, string Csp) BuildHubHtml()
    {
        var appCards = new StringBuilder();
        foreach (var app in _s.RemoteApps.All)
        {
            var dev = _main.DeviceNameFor(app);
            var url = ConnectionExporters.BuildBrowserUrl(BaseUrl, ExportEntryKind.RemoteApp, app.Id);
            appCards.Append($"""
                <a class="card" href="{WebUtility.HtmlEncode(url)}">
                  <img src="/icon/app/{Uri.EscapeDataString(app.Id)}.png" alt="" />
                  <div class="meta">
                    <div class="title">{WebUtility.HtmlEncode(app.Name)}</div>
                    <div class="sub">{WebUtility.HtmlEncode(dev)}</div>
                  </div>
                </a>
                """);
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var deviceCards = new StringBuilder();
        foreach (var item in _main.Items.OfType<DeviceItemViewModel>())
        {
            var r = item.Row;
            if (!seenIds.Add(r.GroupId)) continue;
            var mUrl = ConnectionExporters.BuildBrowserUrl(BaseUrl, ExportEntryKind.Mirror, r.GroupId);
            var sUrl = ConnectionExporters.BuildBrowserUrl(BaseUrl, ExportEntryKind.Screen, r.GroupId);
            deviceCards.Append($"""
                <div class="card dev">
                  <div class="meta">
                    <div class="title">{WebUtility.HtmlEncode(r.Name)}</div>
                    <div class="sub">{WebUtility.HtmlEncode(r.Model)} · {WebUtility.HtmlEncode(Theme.Look(r.State).Text)}</div>
                  </div>
                  <div class="links">
                    <a class="btn primary" href="{WebUtility.HtmlEncode(mUrl)}">{WebUtility.HtmlEncode(Loc.T("Mirror"))}</a>
                    <a class="btn" href="{WebUtility.HtmlEncode(sUrl)}">{WebUtility.HtmlEncode(Loc.T("Second screen"))}</a>
                  </div>
                </div>
                """);
        }

        var appsHtml = appCards.Length > 0
            ? appCards.ToString()
            : $"<p class=\"empty\">{WebUtility.HtmlEncode(Loc.T("No remote apps yet"))}</p>";
        var devsHtml = deviceCards.Length > 0
            ? deviceCards.ToString()
            : $"<p class=\"empty\">{WebUtility.HtmlEncode(Loc.T("No devices found yet"))}</p>";

        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var html = $$"""
            <!doctype html>
            <html lang="{{WebUtility.HtmlEncode(Loc.Language)}}">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width,initial-scale=1" />
              <title>Paneless</title>
              <link rel="icon" href="/icon/paneless.png" />
              <style>
                :root { color-scheme: dark light; --bg:#121318; --card:#1b1d24; --line:#2d303c; --text:#eef0f6; --dim:#989ca8; --acc:#4f8cff; }
                @media (prefers-color-scheme: light) { :root { --bg:#f4f5f8; --card:#ffffff; --line:#d9dde6; --text:#181a20; --dim:#5d6370; --acc:#2563eb; } }
                * { box-sizing:border-box; }
                body { margin:0; font:14px/1.45 system-ui,-apple-system,Segoe UI,sans-serif; background:var(--bg); color:var(--text); }
                .wrap { max-width:960px; margin:0 auto; padding:28px 20px; }
                header { display:flex; align-items:center; gap:12px; margin-bottom:26px; }
                header img { width:34px; height:34px; border-radius:8px; }
                header h1 { margin:0; font-size:20px; }
                header span { color:var(--dim); font-size:13px; }
                h2 { font-size:13px; text-transform:uppercase; letter-spacing:.06em; color:var(--dim); margin:24px 0 12px; }
                .grid { display:grid; grid-template-columns:repeat(auto-fill,minmax(240px,1fr)); gap:12px; }
                .card { display:flex; align-items:center; gap:12px; padding:12px 14px; background:var(--card); border:1px solid var(--line); border-radius:10px; text-decoration:none; color:inherit; }
                .card:hover { border-color:var(--acc); }
                .card img { width:40px; height:40px; border-radius:9px; flex:none; }
                .meta { min-width:0; flex:1; }
                .title { font-weight:600; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
                .sub { color:var(--dim); font-size:12px; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
                .dev { flex-direction:column; align-items:stretch; gap:10px; }
                .links { display:flex; gap:8px; }
                .btn { flex:1; text-align:center; padding:6px 10px; border-radius:7px; border:1px solid var(--line); text-decoration:none; color:var(--text); font-size:12.5px; font-weight:500; }
                .btn:hover { border-color:var(--acc); }
                .btn.primary { background:var(--acc); border-color:var(--acc); color:#fff; }
                .empty { color:var(--dim); }
              </style>
            </head>
            <body>
              <div class="wrap">
                <header>
                  <img src="/icon/paneless.png" alt="" />
                  <div>
                    <h1>Paneless</h1>
                    <span>{{WebUtility.HtmlEncode(Loc.T("Bookmark any app or device below to open it directly in a browser tab."))}}</span>
                  </div>
                </header>
                <h2>{{WebUtility.HtmlEncode(Loc.T("Remote apps"))}}</h2>
                <div class="grid">{{appsHtml}}</div>
                <h2>{{WebUtility.HtmlEncode(Loc.T("Devices"))}}</h2>
                <div class="grid">{{devsHtml}}</div>
              </div>
            </body>
            </html>
            """;
        return (html, BuildCsp(nonce));
    }

    (string Html, string Csp) BuildPlayerHtml(ExportEntryKind kind, string targetId)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var (title, _, _, resizable) = DescribeTarget(kind, targetId);
        var kindParam = kind switch
        {
            ExportEntryKind.RemoteApp => "app",
            ExportEntryKind.Screen => "screen",
            _ => "mirror",
        };
        var favicon = kind == ExportEntryKind.RemoteApp
            ? $"/icon/app/{Uri.EscapeDataString(targetId)}.png"
            : "/icon/paneless.png";

        var tJson = JsonSerializer.Serialize(new
        {
            kind = kindParam,
            id = targetId,
            token = _wsToken,
            title,
            resizable,
            connecting = Loc.T("Connecting…"),
            live = Loc.T("Live"),
            reconnecting = Loc.T("Reconnecting…"),
            disconnected = Loc.T("Disconnected"),
            noWebCodecs = Loc.T("This browser does not support WebCodecs video decoding."),
            back = Loc.T("Back"),
            home = Loc.T("Home"),
            recents = Loc.T("Recents"),
            audio = Loc.T("Sound"),
            screenshot = Loc.T("Screenshot"),
            scrollShot = Loc.T("Scrolling screenshot"),
            scrollShotStop = Loc.T("Stop scrolling screenshot"),
            scrollShotProgress = Loc.T("Capturing scrolling screenshot (page {0})…"),
            scrollShotDone = Loc.T("Scrolling screenshot saved ({0} pages)."),
            screenshotSaved = Loc.T("Screenshot saved."),
            fit = Loc.T("Fit window"),
            reconnect = Loc.T("Reconnect"),
            fullscreen = Loc.T("Fullscreen"),
            hub = Loc.T("All apps"),
        });

        var html = $$"""
            <!doctype html>
            <html lang="{{WebUtility.HtmlEncode(Loc.Language)}}">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width,initial-scale=1" />
              <title>{{WebUtility.HtmlEncode(title)}}</title>
              <link rel="icon" href="{{WebUtility.HtmlEncode(favicon)}}" />
              <style>
                * { box-sizing:border-box; user-select:none; -webkit-user-select:none; }
                html, body { margin:0; width:100%; height:100%; background:#0b0c10; color:#eef0f6; font:13px/1.35 system-ui,-apple-system,Segoe UI,sans-serif; overflow:hidden; }
                body { display:flex; flex-direction:column; }
                .bar { display:flex; align-items:center; justify-content:space-between; gap:8px; padding:6px 12px; background:#14161d; border-bottom:1px solid #262936; flex:none; }
                .group { display:flex; align-items:center; gap:6px; min-width:0; }
                .dot { width:8px; height:8px; border-radius:50%; background:#9a9ca6; flex:none; }
                .dot.live { background:#35c47a; }
                .dot.err { background:#f06565; }
                .name { font-weight:600; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; max-width:34vw; }
                .status { color:#9a9ca6; font-size:12px; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
                button, a.btn { background:#1e212b; color:#eef0f6; border:1px solid #2f3342; border-radius:6px; padding:5px 9px; cursor:pointer; font:inherit; text-decoration:none; white-space:nowrap; }
                button:hover, a.btn:hover { background:#2a2e3c; border-color:#4f8cff; }
                button.on { background:#223557; border-color:#4f8cff; color:#a8c7ff; }
                .stage { position:relative; flex:1; display:flex; align-items:center; justify-content:center; padding:8px; min-height:0; outline:none; }
                canvas { max-width:100%; max-height:100%; border-radius:8px; background:#000; box-shadow:0 12px 40px rgba(0,0,0,.55); touch-action:none; cursor:default; }
                .overlay { position:absolute; inset:0; display:flex; flex-direction:column; align-items:center; justify-content:center; gap:10px; background:rgba(11,12,16,.72); text-align:center; padding:24px; pointer-events:none; }
                .overlay.hidden { display:none; }
                .overlay .msg { font-size:15px; font-weight:500; max-width:420px; }
              </style>
            </head>
            <body>
              <div class="bar">
                <div class="group">
                  <span id="dot" class="dot"></span>
                  <span class="name">{{WebUtility.HtmlEncode(title)}}</span>
                  <span id="status" class="status"></span>
                </div>
                <div class="group">
                  <button id="btnBack" title="Alt+Left">←</button>
                  <button id="btnHome" title="Home">⌂</button>
                  <button id="btnRecents">▢</button>
                  <button id="btnAudio" class="on">🔊</button>
                  <button id="btnShot">📷</button>
                  <button id="btnScrollShot">↕</button>
                  <button id="btnFit" style="display:none">↔</button>
                  <button id="btnReconnect">↻</button>
                  <button id="btnFull">⛶</button>
                  <a class="btn" href="/">⊞</a>
                </div>
              </div>
              <div id="stage" class="stage" tabindex="0">
                <canvas id="screen" width="540" height="960"></canvas>
                <div id="overlay" class="overlay"><div id="overlayMsg" class="msg"></div></div>
              </div>
              <script nonce="{{nonce}}">
                (() => {
                  const cfg = {{tJson}};
                  const canvas = document.getElementById('screen');
                  const ctx = canvas.getContext('2d');
                  const stage = document.getElementById('stage');
                  const dot = document.getElementById('dot');
                  const statusEl = document.getElementById('status');
                  const overlay = document.getElementById('overlay');
                  const overlayMsg = document.getElementById('overlayMsg');
                  const btnBack = document.getElementById('btnBack');
                  const btnHome = document.getElementById('btnHome');
                  const btnRecents = document.getElementById('btnRecents');
                  const btnAudio = document.getElementById('btnAudio');
                  const btnShot = document.getElementById('btnShot');
                  const btnScrollShot = document.getElementById('btnScrollShot');
                  const btnFit = document.getElementById('btnFit');
                  const btnReconnect = document.getElementById('btnReconnect');
                  const btnFull = document.getElementById('btnFull');

                  btnBack.title = cfg.back;
                  btnHome.title = cfg.home;
                  btnRecents.title = cfg.recents;
                  btnAudio.title = cfg.audio;
                  btnShot.title = cfg.screenshot;
                  btnScrollShot.title = cfg.scrollShot;
                  btnFit.title = cfg.fit;
                  btnReconnect.title = cfg.reconnect;
                  btnFull.title = cfg.fullscreen;
                  if (cfg.resizable) btnFit.style.display = '';

                  let ws = null;
                  let screenW = 1080, screenH = 1920;
                  let vdec = null, adec = null, audioCtx = null;
                  let lastConfig = null, configuredCodec = null, gotKeyFrame = false;
                  let pendingFrame = null, rafScheduled = false;
                  let nextAudioTime = 0, audioMuted = false, closedByUser = false;
                  let retryTimer = null, retryDelay = 2000, lastErrorMsg = '';
                  let lastResetReq = 0, demoTick = 0, demoTimer = null;

                  function setStatus(text, mode) {
                    statusEl.textContent = text || '';
                    dot.className = 'dot' + (mode === 'live' ? ' live' : mode === 'err' ? ' err' : '');
                  }
                  function showOverlay(text) {
                    if (!text) { overlay.classList.add('hidden'); return; }
                    overlayMsg.textContent = text;
                    overlay.classList.remove('hidden');
                  }
                  function send(obj) {
                    if (ws && ws.readyState === 1) ws.send(JSON.stringify(obj));
                  }
                  function requestVideoReset() {
                    const now = Date.now();
                    if (now - lastResetReq < 500) return;
                    lastResetReq = now;
                    gotKeyFrame = false;
                    send({ type: 'reset_video' });
                  }

                  function ensureAudioCtx() {
                    if (audioMuted) return;
                    if (!audioCtx && (window.AudioContext || window.webkitAudioContext)) {
                      audioCtx = new (window.AudioContext || window.webkitAudioContext)({ sampleRate: 48000 });
                    }
                    if (audioCtx && audioCtx.state === 'suspended') audioCtx.resume().catch(() => {});
                  }

                  function parseAvcCodec(annexb) {
                    for (let i = 0; i + 4 < annexb.length; i++) {
                      const start4 = annexb[i] === 0 && annexb[i+1] === 0 && annexb[i+2] === 0 && annexb[i+3] === 1;
                      const start3 = !start4 && annexb[i] === 0 && annexb[i+1] === 0 && annexb[i+2] === 1;
                      if (!start4 && !start3) continue;
                      const off = start4 ? i + 4 : i + 3;
                      if (off + 3 < annexb.length && (annexb[off] & 0x1f) === 7) {
                        const h = n => n.toString(16).padStart(2, '0').toUpperCase();
                        return `avc1.${h(annexb[off+1])}${h(annexb[off+2])}${h(annexb[off+3])}`;
                      }
                    }
                    return 'avc1.42E01F';
                  }

                  function scheduleFrame(frame) {
                    if (pendingFrame) pendingFrame.close();
                    pendingFrame = frame;
                    if (rafScheduled) return;
                    rafScheduled = true;
                    requestAnimationFrame(() => {
                      rafScheduled = false;
                      const f = pendingFrame;
                      pendingFrame = null;
                      if (!f) return;
                      if (canvas.width !== f.displayWidth || canvas.height !== f.displayHeight) {
                        canvas.width = f.displayWidth;
                        canvas.height = f.displayHeight;
                      }
                      ctx.drawImage(f, 0, 0, canvas.width, canvas.height);
                      f.close();
                      showOverlay('');
                    });
                  }

                  function ensureVideoDecoder(codec) {
                    if (typeof VideoDecoder === 'undefined') {
                      showOverlay(cfg.noWebCodecs);
                      return false;
                    }
                    if (vdec && configuredCodec === codec && vdec.state === 'configured') return true;
                    try { if (vdec && vdec.state !== 'closed') vdec.close(); } catch {}
                    configuredCodec = codec;
                    gotKeyFrame = false;
                    vdec = new VideoDecoder({
                      output: scheduleFrame,
                      error: () => { configuredCodec = null; requestVideoReset(); }
                    });
                    vdec.configure({ codec, optimizeForLatency: true, hardwareAcceleration: 'prefer-hardware' });
                    return true;
                  }

                  function ensureAudioDecoder() {
                    if (audioMuted || typeof AudioDecoder === 'undefined') return null;
                    if (adec && adec.state === 'configured') return adec;
                    try { if (adec && adec.state !== 'closed') adec.close(); } catch {}
                    adec = new AudioDecoder({
                      output: data => {
                        if (!audioCtx || audioCtx.state !== 'running' || audioMuted) { data.close(); return; }
                        const ch = data.numberOfChannels, frames = data.numberOfFrames, sr = data.sampleRate;
                        const ab = audioCtx.createBuffer(ch, frames, sr);
                        for (let c = 0; c < ch; c++) {
                          const plane = new Float32Array(frames);
                          data.copyTo(plane, { planeIndex: c, format: 'f32-planar' });
                          ab.copyToChannel(plane, c);
                        }
                        data.close();
                        const src = audioCtx.createBufferSource();
                        src.buffer = ab;
                        src.connect(audioCtx.destination);
                        const now = audioCtx.currentTime;
                        if (nextAudioTime < now || nextAudioTime > now + 0.18) nextAudioTime = now + 0.025;
                        src.start(nextAudioTime);
                        nextAudioTime += ab.duration;
                      },
                      error: () => { adec = null; }
                    });
                    adec.configure({ codec: 'opus', sampleRate: 48000, numberOfChannels: 2 });
                    return adec;
                  }

                  function handleBinary(buf) {
                    const view = new DataView(buf);
                    const tag = view.getUint8(0);
                    const ptsLo = view.getUint32(1, true);
                    const ptsHi = view.getInt32(5, true);
                    const pts = ptsHi * 4294967296 + ptsLo;
                    const payload = new Uint8Array(buf, 9);

                    if (tag === 0x01) {
                      lastConfig = payload.slice();
                      ensureVideoDecoder(parseAvcCodec(lastConfig));
                      return;
                    }
                    if (tag === 0x02 || tag === 0x03) {
                      const isKey = tag === 0x02;
                      if (!vdec || vdec.state !== 'configured') {
                        if (!lastConfig) return;
                        ensureVideoDecoder(parseAvcCodec(lastConfig));
                      }
                      if (!isKey && !gotKeyFrame) return;
                      let data = payload;
                      if (isKey && lastConfig) {
                        data = new Uint8Array(lastConfig.length + payload.length);
                        data.set(lastConfig, 0);
                        data.set(payload, lastConfig.length);
                      }
                      if (isKey) gotKeyFrame = true;
                      try {
                        vdec.decode(new EncodedVideoChunk({ type: isKey ? 'key' : 'delta', timestamp: pts, data }));
                      } catch {
                        configuredCodec = null;
                        requestVideoReset();
                      }
                      return;
                    }
                    if (tag === 0x11 || tag === 0x12) {
                      if (audioMuted) return;
                      const dec = ensureAudioDecoder();
                      if (dec && tag === 0x12) {
                        try {
                          dec.decode(new EncodedAudioChunk({ type: 'key', timestamp: pts, data: payload }));
                        } catch {
                          adec = null;
                        }
                      }
                    }
                  }

                  function drawDemo() {
                    if (canvas.width !== screenW || canvas.height !== screenH) {
                      canvas.width = screenW;
                      canvas.height = screenH;
                    }
                    demoTick++;
                    const g = ctx.createLinearGradient(0, 0, canvas.width, canvas.height);
                    g.addColorStop(0, '#16213e');
                    g.addColorStop(1, '#1d3557');
                    ctx.fillStyle = g;
                    ctx.fillRect(0, 0, canvas.width, canvas.height);
                    ctx.fillStyle = '#ffffff';
                    ctx.font = '600 32px system-ui, sans-serif';
                    ctx.textAlign = 'center';
                    ctx.fillText(document.title, canvas.width / 2, canvas.height / 2 - 20);
                    ctx.fillStyle = '#a8c7ff';
                    ctx.font = '18px system-ui, sans-serif';
                    ctx.fillText(`${screenW} × ${screenH} · Demo Mode (${demoTick})`, canvas.width / 2, canvas.height / 2 + 24);
                    showOverlay('');
                  }

                  function connect() {
                    clearTimeout(retryTimer);
                    clearInterval(demoTimer);
                    if (document.hidden && !closedByUser) {
                      retryTimer = setTimeout(connect, 1000);
                      return;
                    }
                    lastConfig = null; configuredCodec = null; gotKeyFrame = false; lastErrorMsg = '';
                    setStatus(cfg.connecting, '');
                    showOverlay(cfg.connecting);

                    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
                    const sock = new WebSocket(`${proto}//${location.host}/ws/session?kind=${encodeURIComponent(cfg.kind)}&id=${encodeURIComponent(cfg.id)}&token=${encodeURIComponent(cfg.token)}`);
                    ws = sock;
                    sock.binaryType = 'arraybuffer';

                    sock.onmessage = ev => {
                      if (ws !== sock) return;
                      if (typeof ev.data === 'string') {
                        const m = JSON.parse(ev.data);
                        if (m.type === 'meta') {
                          if (m.width > 0 && m.height > 0) { screenW = m.width; screenH = m.height; }
                          btnAudio.style.display = m.audio ? '' : 'none';
                          if (m.demo) {
                            retryDelay = 2000;
                            setStatus(cfg.live, 'live');
                            drawDemo();
                            demoTimer = setInterval(drawDemo, 1000);
                          }
                        } else if (m.type === 'status') {
                          if (m.state === 'live') retryDelay = 2000;
                          setStatus(m.message, m.state === 'live' ? 'live' : '');
                          if (m.state !== 'live' && m.state !== 'demo') showOverlay(m.message);
                        } else if (m.type === 'error' || m.type === 'disconnected') {
                          lastErrorMsg = m.message || '';
                          setStatus(lastErrorMsg, 'err');
                          showOverlay(lastErrorMsg);
                        } else if (m.type === 'clipboard' && m.text && navigator.clipboard?.writeText) {
                          navigator.clipboard.writeText(m.text).catch(() => {});
                        }
                      } else {
                        handleBinary(ev.data);
                      }
                    };

                    sock.onclose = () => {
                      if (ws !== sock) return;
                      clearInterval(demoTimer);
                      if (closedByUser) return;
                      setStatus(cfg.reconnecting, 'err');
                      if (!lastErrorMsg) showOverlay(cfg.reconnecting);
                      const wait = retryDelay;
                      retryDelay = Math.min(8000, retryDelay * 2);
                      retryTimer = setTimeout(connect, wait);
                    };
                  }

                  document.addEventListener('visibilitychange', () => {
                    if (document.hidden) return;
                    if (ws && ws.readyState === 1) requestVideoReset();
                    else if (!closedByUser && (!ws || ws.readyState > 1)) {
                      retryDelay = 2000;
                      connect();
                    }
                  });

                  function toDevicePos(e) {
                    const rect = canvas.getBoundingClientRect();
                    const x = Math.round(Math.max(0, Math.min(1, (e.clientX - rect.left) / Math.max(1, rect.width))) * screenW);
                    const y = Math.round(Math.max(0, Math.min(1, (e.clientY - rect.top) / Math.max(1, rect.height))) * screenH);
                    return { x, y };
                  }

                  const BUTTON_PRIMARY = 1;
                  canvas.addEventListener('contextmenu', e => e.preventDefault());
                  canvas.addEventListener('pointerdown', e => {
                    stage.focus();
                    ensureAudioCtx();
                    if (e.button === 2) { send({ type: 'back' }); return; }
                    if (e.button === 1) { e.preventDefault(); send({ type: 'home' }); return; }
                    if (e.button !== 0) return;
                    canvas.setPointerCapture(e.pointerId);
                    const p = toDevicePos(e);
                    send({ type: 'touch', action: 0, pointerId: e.pointerId, x: p.x, y: p.y, w: screenW, h: screenH, actionButton: BUTTON_PRIMARY, buttons: BUTTON_PRIMARY });
                  });
                  canvas.addEventListener('pointermove', e => {
                    if (e.buttons !== 1 && e.pointerType === 'mouse') return;
                    const p = toDevicePos(e);
                    send({ type: 'touch', action: 2, pointerId: e.pointerId, x: p.x, y: p.y, w: screenW, h: screenH, actionButton: 0, buttons: e.buttons ? BUTTON_PRIMARY : 0 });
                  });
                  function pointerUp(e) {
                    if (e.button !== 0 && e.pointerType === 'mouse') return;
                    try { canvas.releasePointerCapture(e.pointerId); } catch {}
                    const p = toDevicePos(e);
                    send({ type: 'touch', action: 1, pointerId: e.pointerId, x: p.x, y: p.y, w: screenW, h: screenH, actionButton: BUTTON_PRIMARY, buttons: 0 });
                  }
                  canvas.addEventListener('pointerup', pointerUp);
                  canvas.addEventListener('pointercancel', pointerUp);
                  canvas.addEventListener('wheel', e => {
                    e.preventDefault();
                    const p = toDevicePos(e);
                    const hs = Math.max(-1, Math.min(1, -e.deltaX / 120));
                    const vs = Math.max(-1, Math.min(1, -e.deltaY / 120));
                    send({ type: 'scroll', x: p.x, y: p.y, w: screenW, h: screenH, hScroll: hs, vScroll: vs, buttons: e.buttons });
                  }, { passive: false });

                  const KEYMAP = {
                    Enter: 66, NumpadEnter: 66, Backspace: 67, Tab: 61, Space: 62, Escape: 111, Delete: 112,
                    ArrowUp: 19, ArrowDown: 20, ArrowLeft: 21, ArrowRight: 22, Home: 122, End: 123,
                    PageUp: 92, PageDown: 93, Insert: 124,
                    ShiftLeft: 59, ShiftRight: 60, ControlLeft: 113, ControlRight: 114, AltLeft: 57, AltRight: 58,
                    Minus: 69, Equal: 70, BracketLeft: 71, BracketRight: 72, Backslash: 73, Semicolon: 74,
                    Quote: 75, Slash: 76, Comma: 55, Period: 56, Backquote: 68
                  };
                  for (let i = 0; i < 26; i++) KEYMAP['Key' + String.fromCharCode(65 + i)] = 29 + i;
                  for (let i = 0; i < 10; i++) KEYMAP['Digit' + i] = 7 + i;

                  function metaFlags(e) {
                    let m = 0;
                    if (e.shiftKey) m |= 0x01;
                    if (e.altKey) m |= 0x02;
                    if (e.ctrlKey) m |= 0x1000;
                    return m;
                  }

                  stage.addEventListener('keydown', async e => {
                    ensureAudioCtx();
                    if ((e.ctrlKey || e.metaKey) && e.code === 'KeyV' && navigator.clipboard?.readText) {
                      e.preventDefault();
                      try {
                        const text = await navigator.clipboard.readText();
                        if (text) send({ type: 'clipboard', text, paste: true });
                      } catch {}
                      return;
                    }
                    if (!e.ctrlKey && !e.altKey && !e.metaKey && e.key && e.key.length === 1 && e.code !== 'Space') {
                      e.preventDefault();
                      send({ type: 'text', text: e.key });
                      return;
                    }
                    const kc = KEYMAP[e.code];
                    if (kc) {
                      e.preventDefault();
                      send({ type: 'key', action: 0, keycode: kc, repeat: e.repeat ? 1 : 0, meta: metaFlags(e) });
                    }
                  });
                  stage.addEventListener('keyup', e => {
                    const kc = KEYMAP[e.code];
                    if (kc) {
                      e.preventDefault();
                      send({ type: 'key', action: 1, keycode: kc, repeat: 0, meta: metaFlags(e) });
                    }
                  });

                  btnBack.onclick = () => send({ type: 'back' });
                  btnHome.onclick = () => send({ type: 'home' });
                  btnRecents.onclick = () => send({ type: 'recents' });
                  btnAudio.onclick = () => {
                    audioMuted = !audioMuted;
                    btnAudio.textContent = audioMuted ? '🔇' : '🔊';
                    btnAudio.className = audioMuted ? '' : 'on';
                    if (!audioMuted) ensureAudioCtx();
                  };
                  function safePngName(scrolling) {
                    const d = new Date();
                    const p = n => String(n).padStart(2, '0');
                    const stamp = `${d.getFullYear()}${p(d.getMonth() + 1)}${p(d.getDate())}-${p(d.getHours())}${p(d.getMinutes())}${p(d.getSeconds())}`;
                    const clean = (cfg.title || 'paneless').replace(/[^a-zA-Z0-9]+/g, '-').replace(/^-|-$/g, '') || 'paneless';
                    return `${clean}${scrolling ? '-scroll' : ''}-${stamp}.png`;
                  }
                  function downloadCanvas(c, name) {
                    c.toBlob(blob => {
                      if (!blob) return;
                      const url = URL.createObjectURL(blob);
                      const a = document.createElement('a');
                      a.href = url;
                      a.download = name;
                      document.body.appendChild(a);
                      a.click();
                      a.remove();
                      setTimeout(() => URL.revokeObjectURL(url), 4000);
                    }, 'image/png');
                  }
                  btnShot.onclick = () => {
                    if (canvas.width < 16 || canvas.height < 16) return;
                    downloadCanvas(canvas, safePngName(false));
                    setStatus(cfg.screenshotSaved, 'live');
                  };

                  let scrollActive = false, scrollCancel = false;
                  const sleep = ms => new Promise(r => setTimeout(r, ms));
                  function rowSignatures(img) {
                    const cols = 36, w = img.width, h = img.height, d = img.data;
                    const xStart = Math.max(0, Math.round(w * 0.03));
                    const xEnd = Math.max(xStart + 1, Math.round(w * 0.95));
                    const span = Math.max(1, xEnd - xStart);
                    const xs = new Int32Array(cols);
                    for (let i = 0; i < cols; i++) xs[i] = Math.min(w - 1, xStart + Math.floor(i * span / (cols - 1)));
                    const sig = new Uint8Array(h * cols * 3);
                    for (let y = 0; y < h; y++) {
                      const rb = y * w * 4, sb = y * cols * 3;
                      for (let i = 0; i < cols; i++) {
                        const px = rb + xs[i] * 4, s = sb + i * 3;
                        sig[s] = d[px]; sig[s + 1] = d[px + 1]; sig[s + 2] = d[px + 2];
                      }
                    }
                    return sig;
                  }
                  function rowMad(a, ra, b, rb) {
                    const rw = 108, ao = ra * rw, bo = rb * rw;
                    let sum = 0;
                    for (let i = 0; i < rw; i++) sum += Math.abs(a[ao + i] - b[bo + i]);
                    return sum / rw;
                  }
                  function bandMad(a, sa, b, sb, h, samples) {
                    if (h <= 0) return 999;
                    const n = Math.min(h, samples);
                    let tot = 0;
                    for (let i = 0; i < n; i++) {
                      const off = n === 1 ? 0 : Math.floor(i * (h - 1) / (n - 1));
                      tot += rowMad(a, sa + off, b, sb + off);
                    }
                    return tot / n;
                  }
                  async function slowDragUp() {
                    const pid = 1001, x = Math.floor(screenW / 2);
                    const y1 = Math.floor(screenH * 0.76), y2 = Math.floor(screenH * 0.28);
                    let ly = y1;
                    send({ type: 'touch', action: 0, pointerId: pid, x, y: y1, w: screenW, h: screenH, actionButton: 0, buttons: 0 });
                    try {
                      const steps = 18, stepMs = 30;
                      for (let i = 1; i <= steps; i++) {
                        if (scrollCancel) break;
                        await sleep(stepMs);
                        const eased = 1 - Math.pow(1 - i / steps, 1.6);
                        ly = Math.round(y1 + (y2 - y1) * eased);
                        send({ type: 'touch', action: 2, pointerId: pid, x, y: ly, w: screenW, h: screenH, actionButton: 0, buttons: 0 });
                      }
                      await sleep(80);
                    } finally {
                      send({ type: 'touch', action: 1, pointerId: pid, x, y: ly, w: screenW, h: screenH, actionButton: 0, buttons: 0 });
                    }
                  }
                  btnScrollShot.onclick = async () => {
                    if (scrollActive) { scrollCancel = true; return; }
                    if (canvas.width < 16 || canvas.height < 16) return;
                    scrollActive = true;
                    scrollCancel = false;
                    btnScrollShot.className = 'on';
                    btnScrollShot.title = cfg.scrollShotStop;
                    try {
                      const w = canvas.width, h = canvas.height, maxH = 24000;
                      const slices = [{ img: ctx.getImageData(0, 0, w, h), srcY: 0, height: h }];
                      let prevSig = rowSignatures(slices[0].img), totalH = h, pages = 1;
                      setStatus(cfg.scrollShotProgress.replace('{0}', pages), 'live');
                      for (let step = 1; step <= 25 && !scrollCancel && totalH < maxH; step++) {
                        await slowDragUp();
                        if (scrollCancel) break;
                        await sleep(400);
                        if (canvas.width !== w || canvas.height !== h) break;
                        const currImg = ctx.getImageData(0, 0, w, h);
                        const currSig = rowSignatures(currImg);
                        let stTop = 0, stBot = 0;
                        while (stTop < Math.floor(h * 0.35) && rowMad(prevSig, stTop, currSig, stTop) <= 2.5) stTop++;
                        while (stBot < Math.floor(h * 0.30) && rowMad(prevSig, h - 1 - stBot, currSig, h - 1 - stBot) <= 2.5) stBot++;
                        let bTop = stTop, bBot = h - stBot, bH = bBot - bTop;
                        if (bH < Math.max(64, Math.floor(h / 5))) { stTop = 0; stBot = 0; bTop = 0; bBot = h; bH = h; }
                        if (bandMad(prevSig, bTop, currSig, bTop, bH, 28) <= 2.0) break;
                        const minDy = Math.max(8, Math.floor(bH / 40)), maxDy = bH - Math.max(32, Math.floor(bH / 6));
                        if (maxDy < minDy) break;
                        const cands = [];
                        for (let dy = minDy; dy <= maxDy; dy += 2) {
                          const m = bandMad(prevSig, bTop + dy, currSig, bTop, bH - dy, 24);
                          if (cands.length < 8) cands.push({ dy, m });
                          else {
                            let wi = 0;
                            for (let k = 1; k < 8; k++) if (cands[k].m > cands[wi].m) wi = k;
                            if (m < cands[wi].m) cands[wi] = { dy, m };
                          }
                        }
                        let bestDy = -1, bestMad = 999;
                        const seen = new Set(), refined = [];
                        for (const c of cands) {
                          for (let d = -3; d <= 3; d++) {
                            const dy = Math.max(minDy, Math.min(maxDy, c.dy + d));
                            if (seen.has(dy)) continue;
                            seen.add(dy);
                            let tot = 0, cnt = 0;
                            for (let r = 0; r < bH - dy; r += 2) { tot += rowMad(prevSig, bTop + dy + r, currSig, bTop + r); cnt++; }
                            const m = cnt ? tot / cnt : 999;
                            refined.push({ dy, m });
                            if (m < bestMad) { bestMad = m; bestDy = dy; }
                          }
                        }
                        if (bestDy < 0 || bestMad > 15.0) break;
                        for (const r of refined) if (r.m <= bestMad + 0.5 && r.dy < bestDy) bestDy = r.dy;
                        const fTrim = h - bBot;
                        if (fTrim > 0 && slices.length) {
                          const last = slices[slices.length - 1];
                          const trim = Math.min(fTrim, last.height);
                          if (trim === last.height) slices.pop(); else last.height -= trim;
                          totalH -= trim;
                        }
                        const srcY = bBot - bestDy;
                        const addH = Math.min(h - srcY, maxH - totalH);
                        if (addH <= 0) break;
                        slices.push({ img: currImg, srcY, height: addH });
                        totalH += addH;
                        prevSig = currSig;
                        pages++;
                        setStatus(cfg.scrollShotProgress.replace('{0}', pages), 'live');
                      }
                      const out = document.createElement('canvas');
                      out.width = w; out.height = totalH;
                      const octx = out.getContext('2d');
                      const tmp = document.createElement('canvas');
                      tmp.width = w; tmp.height = h;
                      const tctx = tmp.getContext('2d');
                      let dstY = 0;
                      for (const s of slices) {
                        tctx.putImageData(s.img, 0, 0);
                        octx.drawImage(tmp, 0, s.srcY, w, s.height, 0, dstY, w, s.height);
                        dstY += s.height;
                      }
                      downloadCanvas(out, safePngName(true));
                      setStatus(cfg.scrollShotDone.replace('{0}', pages), 'live');
                    } finally {
                      scrollActive = false;
                      scrollCancel = false;
                      btnScrollShot.className = '';
                      btnScrollShot.title = cfg.scrollShot;
                    }
                  };
                  btnFit.onclick = () => {
                    const rw = Math.max(320, Math.min(3840, Math.round(stage.clientWidth - 16) & ~15));
                    const rh = Math.max(320, Math.min(3840, Math.round(stage.clientHeight - 16) & ~15));
                    send({ type: 'resize', width: rw, height: rh });
                  };
                  btnReconnect.onclick = () => {
                    closedByUser = false;
                    try { ws?.close(); } catch {}
                    connect();
                  };
                  btnFull.onclick = () => {
                    if (!document.fullscreenElement) document.documentElement.requestFullscreen?.();
                    else document.exitFullscreen?.();
                  };

                  window.addEventListener('beforeunload', () => {
                    closedByUser = true;
                    try { ws?.close(); } catch {}
                  });
                  connect();
                })();
              </script>
            </body>
            </html>
            """;
        return (html, BuildCsp(nonce));
    }
}
