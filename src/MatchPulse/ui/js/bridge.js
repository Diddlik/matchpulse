/* MatchPulse UI – Verbindung zum Programm (Host).
 *
 * In WebView2 laufen alle Nachrichten über window.chrome.webview:
 *   Host → UI:  CoreWebView2.PostWebMessageAsJson(json)
 *   UI → Host:  window.chrome.webview.postMessage(obj)  → WebMessageReceived
 * Außerhalb von WebView2 (Datei im Browser geöffnet) antwortet ein Mock mit
 * den Demo-Daten aus mock-data.js. Alle Nachrichten: siehe README.md.
 */
(function () {
  const listeners = [];
  const emit = (msg) => listeners.forEach((fn) => fn(msg));
  const wv = window.chrome && window.chrome.webview;

  if (wv) {
    wv.addEventListener('message', (e) => emit(typeof e.data === 'string' ? JSON.parse(e.data) : e.data));
    window.MP_BRIDGE = {
      isMock: false,
      onMessage: (fn) => listeners.push(fn),
      send: (type, payload) => wv.postMessage({ type, payload: payload === undefined ? null : payload })
    };
    return;
  }

  // ---------- Mock ----------
  // Wie in WebView2 werden Nachrichten kopiert, nicht als Referenz geteilt.
  const copy = (v) => (v === undefined ? v : JSON.parse(JSON.stringify(v)));
  const emitCopy = (msg) => emit(copy(msg));
  const db = JSON.parse(JSON.stringify(window.MP_MOCK || {}));
  const nowIso = () => new Date().toISOString();
  const later = (fn, ms) => setTimeout(fn, ms || 250);
  const log = (level, message) => emitCopy({ type: 'log', payload: [{ at: nowIso(), level, message }] });

  // The same address rule as WledHttpClient.BaseUrl in the host: scheme, path and upper/lower case do not count.
  const wledAddress = (host) => (host || '').trim().replace(/^https?:\/\//i, '').split('/')[0].toLowerCase();

  const handlers = {
    ready: () => later(() => emitCopy({ type: 'snapshot', payload: JSON.parse(JSON.stringify(db)) }), 0),
    saveSettings: (s) => { db.settings = Object.assign({}, db.settings, s); log('INFO', 'Settings saved'); },
    saveSinks: (sinks) => { db.sinks = sinks; emitCopy({ type: 'sinks', payload: sinks }); log('INFO', 'Targets saved (' + sinks.length + ')'); },
    sendTestEvent: ({ sinkIds }) => later(() => {
      db.sinks = db.sinks.map((k) => {
        if (sinkIds.indexOf(k.id) < 0) return k;
        if (k.id === 's2') { log('WARN', 'Webhook ' + k.target + ': no response (timeout)'); return Object.assign({}, k, { lastFailureAt: nowIso(), lastError: { code: 'timeout', message: 'No response (timeout)' } }); }
        log('INFO', 'Test event delivered to ' + k.target);
        return Object.assign({}, k, { lastSuccessAt: nowIso(), lastError: null });
      });
      emitCopy({ type: 'sinks', payload: db.sinks });
    }, 400),
    // The UI sends patches (only the changed keys), like the host does: merge them into the saved plugin.
    // Outcomes merge by condition, and in each outcome every medium's action and folder separately.
    mergePlugin: (base, p) => {
      const out = Object.assign({}, base);
      if (p.enabled !== undefined) out.enabled = p.enabled;
      if (p.rules !== undefined) out.rules = p.rules;
      if (p.devices !== undefined) out.devices = p.devices;
      if (p.config) {
        const config = Object.assign({}, base.config);
        Object.keys(p.config).forEach((k) => {
          if ((k === 'outcomes' || k === 'modeOutcomes') && Array.isArray(base.config[k])) {
            const same = (a, b) => a.condition === b.condition && (k === 'outcomes' || a.game === b.game);
            const merged = base.config[k].map((o) => {
              const n = p.config[k].find((x) => same(x, o));
              if (!n) return o;
              const m = Object.assign({}, o, n);
              ['recording', 'replays', 'highlight'].forEach((medium) => { if (n[medium]) m[medium] = Object.assign({}, o[medium], n[medium]); });
              return m;
            });
            p.config[k].forEach((n) => { if (!base.config[k].some((o) => same(o, n))) merged.push(n); });
            config.outcomes = merged;
          } else config[k] = p.config[k];
        });
        out.config = config;
      }
      return out;
    },
    savePlugin: (p) => {
      const was = db.plugins.find((x) => x.id === p.id);
      const patch = { id: p.id };
      ['enabled', 'rules', 'config', 'devices'].forEach((k) => { if (p[k] !== undefined) patch[k] = p[k]; }); // editLegacyObs/legacyBase stay on the host side
      db.plugins = db.plugins.map((x) => (x.id === p.id ? (was ? handlers.mergePlugin(was, patch) : patch) : x));
      const now = db.plugins.find((x) => x.id === p.id);
      if (p.id === 'obs' && now && now.config.highlightReel && !(was && was.config.highlightReel)) handlers.checkFfmpeg();
      if (p.id === 'wled' && was && now) handlers.resetWledTests(was, now);
    },
    // Like the host: only a really different address drops the test result; another spelling of the same one sends nothing.
    resetWledTests: (was, now) => {
      const devices = {};
      (now.devices || []).forEach((d) => {
        const old = (was.devices || []).find((x) => x.id === d.id);
        if (!old || wledAddress(old.host) === wledAddress(d.host)) return;
        d.testProtocol = null;
        devices[d.id] = { connection: d.connection || null, protocol: d.protocol || null, lastContactAt: d.lastContactAt || null, testProtocol: null };
      });
      if (Object.keys(devices).length) emitCopy({ type: 'wledConnection', payload: { devices } });
    },
    // Demo: ffmpeg is missing until "Install ffmpeg" was clicked.
    checkFfmpeg: () => later(() => emitCopy({ type: 'ffmpeg', payload: { found: !!db.ffmpegFound, winget: true, installing: !!db.ffInstalling, error: null } })),
    installFfmpeg: () => {
      if (db.ffInstalling) return;
      db.ffInstalling = true; handlers.checkFfmpeg();
      later(() => { db.ffmpegFound = true; db.ffInstalling = false; handlers.checkFfmpeg(); }, 2000);
    },
    openFfmpegDownload: () => log('INFO', 'ffmpeg download page requested'),
    testPlugin: ({ id, device }) => {
      const startPlug = db.plugins.find((x) => x.id === id);
      const pendingWled = id === 'wled' && startPlug
        ? (startPlug.devices || []).filter((d) => !device || d.id === device).map((d) => ({ id: d.id, host: wledAddress(d.host) }))
        : null;
      later(() => {
      const p = db.plugins.find((x) => x.id === id); if (!p) return;
      if (id === 'wled') {
        const statusDevices = {};
        const connDevices = {};
        const now = nowIso();
        let anySent = false;
        (pendingWled || []).forEach(({ id: devId, host: testedHost }) => {
          const d = (p.devices || []).find((x) => x.id === devId);
          if (!d || wledAddress(d.host) !== testedHost) return;
          anySent = true;
          const ok = !!testedHost;
          const proto = !ok ? null : (d.protocol || 'websocket');
          d.status = ok ? 'connected' : 'error';
          d.lastError = ok ? null : 'The WLED controller is not reachable.';
          d.testProtocol = proto;
          if (ok) d.lastContactAt = now;
          log(ok ? 'INFO' : 'WARN', ok ? 'WLED ' + d.name + ' reached at ' + d.host + ' (' + (proto === 'websocket' ? 'WebSocket' : 'HTTP') + ')' : 'WLED test failed (' + (d.host || d.name) + ')');
          statusDevices[d.id] = { status: d.status, lastError: d.lastError };
          connDevices[d.id] = { connection: d.connection || null, protocol: d.protocol || null, lastContactAt: d.lastContactAt || null, testProtocol: proto };
        });
        if (!anySent) return;
        const anyErr = (p.devices || []).some((d) => d.status === 'error');
        p.status = anyErr ? 'error' : 'connected';
        emitCopy({ type: 'pluginStatus', payload: { id: 'wled', status: p.status, lastError: null, devices: statusDevices } });
        emitCopy({ type: 'wledConnection', payload: { devices: connDevices } });
        return;
      }
      const ok = id !== 'obs' || (p.config.host && p.config.port > 0 && p.config.port < 65536);
      p.status = ok ? (id === 'obs' ? 'connected' : 'ready') : 'error';
      log(ok ? 'INFO' : 'WARN', id === 'obs' ? 'OBS WebSocket ' + (ok ? 'connected' : 'connection failed') + ' (' + p.config.host + ':' + p.config.port + ')' : 'Audio control ready');
      emitCopy({ type: 'pluginStatus', payload: { id, status: p.status } });
    }, 500); },
    testRule: ({ id, ruleId }) => later(() => emitCopy({ type: 'testResult', payload: { id, ruleId, kind: 'rule', ok: true, error: null } }), 300),
    testSteady: ({ id, device }) => later(() => emitCopy({ type: 'testResult', payload: { id, device, kind: 'steady', ok: true, error: null } }), 300),
    setLiveMonitor: ({ enabled }) => { db.settings.liveMonitor = enabled; log('INFO', enabled ? 'Live monitor on: kill images are captured' : 'Live monitor off'); },
    openLiveWindow: () => log('INFO', 'Live monitor window requested'),
    askLivePreview: () => {},
    openDiagnosticsFolder: () => log('INFO', 'Open diagnostics folder requested'),
    clearDiagnostics: () => { db.diagnostics = []; emitCopy({ type: 'diagnostics', payload: [] }); log('INFO', 'Diagnostics folder cleared'); },
    openMainWindow: () => {}
  };

  window.MP_BRIDGE = {
    isMock: true,
    onMessage: (fn) => listeners.push(fn),
    send: (type, payload) => { const h = handlers[type]; if (h) h(copy(payload) || {}); else console.warn('[MP mock] unbekannte Nachricht', type, payload); },
    // Nur für Tests im Browser: MP_BRIDGE.simulateWledConnection({ d1: { connection: 'reconnecting', protocol: null, lastContactAt: ... } })
    simulateWledConnection: (devices) => emitCopy({ type: 'wledConnection', payload: { devices } }),
    // Nur für Tests im Browser: MP_BRIDGE.simulateKill() in der Konsole.
    simulateKill: () => {
      const m = db.match; const seq = db.events.filter((e) => m && e.matchId === m.matchId).length + 1;
      const ev = { type: 'kill', matchId: m ? m.matchId : null, sequence: seq, occurredAt: nowIso(), data: {} };
      db.events.push(ev); emitCopy({ type: 'gameEvent', payload: ev });
      log('EVENT', 'kill  matchId=' + (m ? m.matchId.slice(0, 8) : 'null') + '  seq=' + seq);
      if (db.settings.liveMonitor) emitCopy({ type: 'killHighlight', payload: { matchId: ev.matchId, sequence: seq, capturedAt: ev.occurredAt, imageUrl: null } });
    }
  };
})();
