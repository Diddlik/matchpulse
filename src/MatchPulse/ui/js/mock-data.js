/* MatchPulse UI – Demo-Daten.
   Wird nur benutzt, wenn die Seite NICHT in WebView2 läuft (z. B. direkt im Browser geöffnet).
   Die Form entspricht genau der Nachricht "snapshot" aus README.md. */
(function () {
  const now = Date.now();
  const ago = (min, sec) => new Date(now - (min * 60 + (sec || 0)) * 1000).toISOString();
  const A = 'a3c0e117-58d2-4b6e-8f10-2c9d4e7a1b03';
  const B = '91fdb6ce-4f2a-4e0b-9c1d-7a3e52b8f0aa';

  // The steady light of a WLED or Hue device: the defaults of SteadyLight.cs with what the demo device changes.
  const steady = (change) => Object.assign({ mode: 'off',
    behavior: 'continuous', displaySeconds: 3, flashOnChange: false, flashEffect: 'blink', flashSeconds: 1,
    spectrum: ['#0F5C24', '#178A36', '#22C55E', '#7A5C00', '#B38F00', '#EAB308', '#7A1010', '#B81C1C', '#FF3030'],
    health: ['#22C55E', '#EAB308', '#FF3030'], plateColor: '#A020F0', deadColor: '#FFFFFF', deadBrightness: 40, sectors: [] }, change);

  window.MP_MOCK = {
    appState: 'match',
    match: { matchId: B, startedAt: ago(13, 28) },
    hostProblems: [],
    events: [
      { type: 'kill', matchId: null, sequence: 1, occurredAt: ago(58, 18), data: {} },
      { type: 'match_started', matchId: A, sequence: 1, occurredAt: ago(47, 20), data: { mode: 'RAPID ROYALE – TRIOS', map: 'MIRAK-TAL: FLUSSUFER', game: 'redsec' } },
      { type: 'kill', matchId: A, sequence: 2, occurredAt: ago(40, 57), data: { kills: '1' } },
      { type: 'match_ended', matchId: A, sequence: 3, occurredAt: ago(30, 28), data: { result: 'defeat', reason: 'end_screen', kills: '1', game: 'redsec' } },
      { type: 'match_started', matchId: B, sequence: 1, occurredAt: ago(13, 28), data: { mode: 'RAPID ROYALE – TRIOS', map: 'MIRAK-TAL: FLUSSUFER', game: 'redsec' } },
      { type: 'kill', matchId: B, sequence: 2, occurredAt: ago(9, 50), data: { kills: '1' } },
      { type: 'plates_one', matchId: B, sequence: 3, occurredAt: ago(8, 12), data: { plates: '1' } },
      { type: 'kill', matchId: B, sequence: 4, occurredAt: ago(7, 23), data: { kills: '2' } },
      { type: 'knockdown', matchId: B, sequence: 5, occurredAt: ago(1, 35), data: {} },
      { type: 'kill', matchId: B, sequence: 6, occurredAt: ago(1, 35), data: { kills: '3' } }
    ],
    sinks: [
      { id: 's1', kind: 'webhook', target: 'http://localhost:8080/matchpulse', lastSuccessAt: ago(1, 35), lastFailureAt: null, lastError: null },
      { id: 's2', kind: 'webhook', target: 'https://stats.example.net/hooks/bf', lastSuccessAt: ago(13, 28), lastFailureAt: ago(1, 34), lastError: { code: 'timeout', message: 'No response (timeout)' } },
      { id: 's3', kind: 'script', target: 'C:\\Tools\\MatchPulse\\clip-kill.cmd --obs', lastSuccessAt: ago(1, 35), lastFailureAt: null, lastError: null }
    ],
    plugins: [
      { id: 'obs', enabled: true, status: 'connected',
        config: { host: 'localhost', port: 4455, password: 'matchpulse', highlightReel: true, clipSeconds: 10, reelFolder: 'Highlights/{date}', deleteReplaysAfterExport: false, deletePermanently: false,
          recordMatches: true, recordGames: 'both', killThreshold: 5, killThresholdRedsec: 5, killThresholdMultiplayer: 8, victorySeconds: 15, victorySecondsRedsec: 15, victorySecondsMultiplayer: 15,
          modeOutcomes: [
            { condition: 'victory', game: 'redsec', recording: { action: 'move', folder: 'Victory' } },
            { condition: 'kills', game: 'redsec' },
            { condition: 'otherwise', game: 'redsec', recording: { action: 'delete' } },
            { condition: 'no_end', game: 'redsec' },
            { condition: 'kills', game: 'multiplayer' },
            { condition: 'otherwise', game: 'multiplayer' },
            { condition: 'no_end', game: 'multiplayer' }] },
        rules: [
          { id: 'r1', event: 'match_started', action: 'start_recording', param: '' },
          { id: 'r2', event: 'kill', action: 'save_replay', param: '' },
          { id: 'r3', event: 'match_ended', action: 'stop_recording', param: '' }
        ] },
      { id: 'mqtt', enabled: true, status: 'connected', lastError: null,
        config: { host: 'homeassistant.local', port: 1883, useTls: false, username: 'matchpulse', password: 'secret', topicPrefix: 'matchpulse', qos: 1 },
        rules: [] },
      { id: 'homeassistant', enabled: true, status: 'connected', lastError: null,
        config: { discoveryPrefix: 'homeassistant', topicPrefix: 'matchpulse', mqttEnabled: true }, rules: [] },
      { id: 'wled', enabled: true, status: 'connected', lastError: null, config: {}, rules: [],
        devices: [
          { id: 'd1', name: 'Desk', host: '192.168.1.50', status: 'connected', lastError: null,
            connection: 'websocket', protocol: 'websocket', lastContactAt: ago(0, 8), testProtocol: 'websocket',
            ledCount: 60, maxSegments: 16,
            presets: { '1': 'Warm White', '3': 'Rainbow Pulse' },
            steady: steady({ mode: 'sectors', sectors: [ { id: 'health', role: 'health', from: 1, to: 30, lights: [] },
              { id: 'plate1', role: 'plate1', from: 31, to: 45, lights: [] }, { id: 'plate2', role: 'plate2', from: 46, to: 60, lights: [] } ] }),
            rules: [ { id: 'w1', event: 'kill', action: 'flash', color: '#FF0000', effect: 'blink', durationSeconds: 1.5, preset: 1, target: 'health' },
                     { id: 'w2', event: 'match_ended', action: 'preset', color: '#FF0000', effect: 'solid', durationSeconds: 1.5, preset: 3, target: '' } ] },
          { id: 'd2', name: 'Shelf', host: '192.168.1.51', status: 'connected', lastError: null, steady: steady({}),
            connection: 'http', protocol: 'http', lastContactAt: ago(0, 42), testProtocol: 'http',
            ledCount: 120, maxSegments: 16,
            presets: { '1': 'Ambient Blue' },
            rules: [ { id: 'w3', event: 'death', action: 'color', color: '#0000FF', effect: 'solid', durationSeconds: 1.5, preset: 1, target: '' } ] } ] },
      { id: 'hue', enabled: true, status: 'connected', lastError: null, config: {}, rules: [],
        devices: [
          { id: 'h1', name: 'Hue Bridge', host: '192.168.1.60', paired: true, status: 'connected', lastError: null,
            rooms: [{ id: '0', name: '*' }, { id: '1', name: 'Office' }, { id: '2', name: 'Living room' }],
            lights: [{ id: '1', name: 'Desk left' }, { id: '2', name: 'Desk right' }, { id: '3', name: 'Floor lamp' }, { id: '4', name: 'Ceiling light' }],
            steady: steady({ mode: 'spectrum' }), steadyGroup: '1',
            scenes: [{ id: 'abc', name: 'Office · Concentrate' }, { id: 'def', name: 'Living room · Relax' }],
            rules: [ { id: 'h1r', event: 'kill', action: 'flash', group: '1', color: '#FF0000', effect: 'blink', durationSeconds: 1.5, scene: '', target: '' },
                     { id: 'h2r', event: 'match_ended', action: 'scene', group: '0', color: '#FF0000', effect: 'solid', durationSeconds: 1.5, scene: 'abc', target: '' } ] } ] },
      { id: 'sound', enabled: true, status: 'ready', lastError: null, config: {},
        rules: [ { id: 's1', event: 'kill', sound: 'ding', volume: 70 }, { id: 's2', event: 'death', sound: 'low', volume: 60 } ] },
      { id: 'overlay', enabled: true, status: 'ready', lastError: null, config: { port: 4466, url: 'http://localhost:4466/' } },
      { id: 'matchnote', enabled: false, status: 'disconnected', lastError: null, config: { monitor: 'auto', width: 280, fontSize: 14, opacity: 0.9 },
        monitors: [ { id: '\\\\.\\DISPLAY1', number: 1, width: 2560, height: 1440, primary: true }, { id: '\\\\.\\DISPLAY2', number: 2, width: 1920, height: 1080, primary: false } ] }

    ],
    settings: {
      gameLanguage: 'de', uiLanguage: 'de', theme: 'system', killMarkerColor: '#FF3030',
      checksPerSecond: 10, captureSource: 'windows', autoSwitchToObsCamera: false, matchEndWithoutHudSeconds: 120, active: true, toggleHotkey: 'Ctrl+Alt+M', diagnosticMode: true, notifyOnProblems: true, liveMonitor: false,
      checkForUpdates: true, autoInstallUpdates: false,
      matchNames: ['RAPID ROYALE – TRIOS', 'MIRAK-TAL: FLUSSUFER']
    },
    // Kill-Highlights für den Live-Monitor. imageUrl = null zeigt den Platzhalter.
    highlights: [
      { matchId: B, sequence: 2, capturedAt: ago(9, 50), imageUrl: null },
      { matchId: B, sequence: 3, capturedAt: ago(7, 23), imageUrl: null },
      { matchId: B, sequence: 4, capturedAt: ago(1, 35), imageUrl: null }
    ],
    diagnostics: [
      { id: 'd1', capturedAt: ago(7, 21), kind: 'marker_without_skull', imageUrl: null },
      { id: 'd2', capturedAt: ago(15, 46), kind: 'skull_without_marker', imageUrl: null },
      { id: 'd3', capturedAt: ago(36, 12), kind: 'skull_without_marker', imageUrl: null },
      { id: 'd4', capturedAt: ago(40, 59), kind: 'marker_without_skull', imageUrl: null }
    ],
    log: [
      { at: ago(58, 32), level: 'INFO', message: 'bf6.exe detected, screen capture started (10 checks/s)' },
      { at: ago(58, 18), level: 'EVENT', message: 'kill  matchId=null' },
      { at: ago(47, 20), level: 'EVENT', message: 'match_started  matchId=a3c0e117  seq=1' },
      { at: ago(40, 57), level: 'EVENT', message: 'kill  matchId=a3c0e117  seq=2' },
      { at: ago(36, 12), level: 'INFO', message: 'Diagnostic image saved: skull without kill marker' },
      { at: ago(30, 28), level: 'EVENT', message: 'match_ended  matchId=a3c0e117  seq=3  result=defeat  reason=end_screen' },
      { at: ago(24, 49), level: 'WARN', message: 'Screen capture failed, retrying' },
      { at: ago(24, 48), level: 'INFO', message: 'Screen capture recovered' },
      { at: ago(13, 28), level: 'EVENT', message: 'match_started  matchId=91fdb6ce  seq=1' },
      { at: ago(9, 50), level: 'EVENT', message: 'kill  matchId=91fdb6ce  seq=2' },
      { at: ago(9, 45), level: 'WARN', message: 'Webhook https://stats.example.net/hooks/bf: no response (timeout)' },
      { at: ago(7, 23), level: 'EVENT', message: 'kill  matchId=91fdb6ce  seq=3' },
      { at: ago(7, 21), level: 'INFO', message: 'Diagnostic image saved: kill marker without skull' },
      { at: ago(1, 35), level: 'EVENT', message: 'kill  matchId=91fdb6ce  seq=4' },
      { at: ago(1, 34), level: 'WARN', message: 'Webhook https://stats.example.net/hooks/bf: no response (timeout)' }
    ]
  };
})();
