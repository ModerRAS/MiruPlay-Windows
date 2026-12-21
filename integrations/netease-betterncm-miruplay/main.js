/** MiruPlay Bridge for BetterNCM II. Runs in NetEase Cloud Music's renderer. */
(function () {
  'use strict';
  const PROTOCOL = 1;
  const VERSION = '0.3.1';
  const DEFAULT_ENDPOINT = 'ws://127.0.0.1:9979/netease';
  const VERIFIED_APP = '3.1.41.205564';
  const VERIFIED_EXPORTS = Object.freeze({ search: 'Y', daily: 'hi', playlists: 'jh', playlistDetail: 'mi', songDetail: 'ji' });
  const MAX_CONTEXT_TRACKS = 2500;
  const SONG_CHUNK = 100;

  class BridgeError extends Error { constructor(code, message, retryable = false) { super(message); this.code = code; this.retryable = retryable; } }
  const asString = (v) => v == null ? '' : String(v);
  const clampInt = (v, lo, hi, fallback) => { const n = Number(v); return Number.isFinite(n) ? Math.max(lo, Math.min(hi, Math.trunc(n))) : fallback; };
  const httpsUrl = (v) => { const s = asString(v).trim(); if (!/^https?:\/\//i.test(s)) return ''; return s.replace(/^http:\/\//i, 'https://'); };

  /** Pure conversion used by both the bridge and host-side fixtures. Raw search uses ar/al/dt; normalized detail uses artists/album/duration. */
  function normalizeTrack(raw) {
    if (!raw || raw.id == null) return null;
    const artistsRaw = Array.isArray(raw.artists) ? raw.artists : Array.isArray(raw.ar) ? raw.ar : [];
    const artists = artistsRaw.map(a => ({ id: a && a.id != null ? asString(a.id) : '', name: asString(a && (a.name || a.nickname)) })).filter(a => a.name);
    const albumRaw = (raw.album && typeof raw.album === 'object' ? raw.album : null) || (raw.al && typeof raw.al === 'object' ? raw.al : null) || {};
    const artistFallback = asString(raw.artist || raw.artistsText);
    if (!artists.length && artistFallback) artists.push({ id: '', name: artistFallback });
    const duration = Number(raw.duration != null ? raw.duration : raw.dt);
    const cover = httpsUrl(raw.coverUrl || raw.picUrl || albumRaw.picUrl || raw.pic);
    return { id: asString(raw.id), name: asString(raw.name || raw.title) || '未知歌曲', artists, artistLine: artists.map(a => a.name).join(' / ') || '未知歌手', album: { id: asString(albumRaw.id || ''), name: asString(albumRaw.name || raw.albumName || ''), coverUrl: cover }, durationMs: Number.isFinite(duration) && duration > 0 ? Math.round(duration) : 0, coverUrl: cover };
  }
  function normalizePlaylist(raw) { return { id: asString(raw && raw.id), name: asString(raw && raw.name) || '未命名歌单', coverUrl: httpsUrl(raw && (raw.coverImgUrl || raw.coverUrl)), creator: asString(raw && raw.creator && (raw.creator.nickname || raw.creator.name)), trackCount: clampInt(raw && raw.trackCount, 0, 1000000, 0), subscribed: !!(raw && raw.subscribed) }; }
  /** Safe progressive-enhancement readout. Unknown shapes stay null instead of pretending a default. */
  function readControls(storeState, curId) {
    const p = (storeState && storeState.playing) || {}; const host = (storeState && storeState['async:hostResource']) || {}; const likeMap = host.likeTracksMap;
    const rawVolume = Number(p.playingVolume);
    return { liked: curId && likeMap && typeof likeMap === 'object' ? !!likeMap[curId] : null, volume: p.playingVolume != null && Number.isFinite(rawVolume) ? Math.min(1, Math.max(0, rawVolume)) : null };
  }
  function normalizeMode(mode) { const value = asString(mode); return ['playCycle','playOneCycle','playRandom','playOrder'].includes(value) ? value : ''; }
  function nextPlaybackMode(mode) { const sequence = ['playCycle','playOneCycle','playRandom','playOrder']; const i = sequence.indexOf(asString(mode)); return i < 0 ? sequence[0] : sequence[(i + 1) % sequence.length]; }
  function lyricClockScale(raw) {
    // The desktop store reports lyric clocks as seconds (13.5, 59.48, …), while the
    // recorded/millisecond producers use large integral values. Keep both shapes
    // normalized to milliseconds so progress comparisons happen on one clock.
    const values = [...(Array.isArray(raw.lyricLines) ? raw.lyricLines : []), ...(Array.isArray(raw.tlyricLines) ? raw.tlyricLines : [])].map(item => Number(item && item.time)).filter(time => Number.isFinite(time) && time > 0);
    if (!values.length) return 1;
    const max = Math.max(...values);
    return max <= 3600 || (max < 60000 && values.some(time => !Number.isInteger(time))) ? 1000 : 1;
  }
  function normalizeLyrics(raw, trackId) {
    if (!raw || asString(raw.resourceTrackId) !== asString(trackId)) return null;
    const source = Array.isArray(raw.lyricLines) ? raw.lyricLines : [];
    const scale = lyricClockScale(raw); const toMs = item => { const time = Number(item && item.time); return Number.isFinite(time) ? Math.max(0, Math.round(time * scale)) : 0; };
    const trans = new Map((Array.isArray(raw.tlyricLines) ? raw.tlyricLines : []).map(item => [toMs(item), asString(item && (item.lyric != null ? item.lyric : item.text))]));
    const lines = source.map(item => { const timeMs = toMs(item); return { timeMs, text: asString(item && (item.lyric != null ? item.lyric : item.text)), translation: trans.get(timeMs) || '' }; }).filter(item => item.text.trim()).sort((a, b) => a.timeMs - b.timeMs);
    if (!lines.length) return { trackId: asString(trackId), lines: [], instrumental: false };
    const instrumental = raw.displayType === 'pure' || (lines.length === 1 && /纯音乐|純音樂|请欣赏|請欣賞/.test(lines[0].text));
    return { trackId: asString(trackId), lines, instrumental };
  }
  function normalizePhase(state, playing) {
    if (!playing) return 'idle';
    const hasTrack = !!(playing.curTrack || playing.resourceName || (playing.curPlaying && (playing.curPlaying.resourceId || playing.curPlaying.id)));
    if (!hasTrack && (state == null || state === 0)) return 'idle';
    if (!hasTrack) return 'idle';
    if (state === 2) return playing.isLoadingFirst || !playing.playId ? 'buffering' : 'playing';
    if (state === 1) return 'paused';
    if (state === 0) return 'idle';
    return 'unknown';
  }
  function makeSnapshot(storeState, progressByPlayId, revision, context, now = Date.now()) {
    const p = (storeState && storeState.playing) || {};
    const list = (storeState && storeState.playingList) || {};
    const q = Array.isArray(list.curPlayingList) ? list.curPlayingList : [];
    const curId = asString((p.curPlaying && (p.curPlaying.resourceId || p.curPlaying.id)) || (p.curTrack && p.curTrack.id));
    let index = q.findIndex(item => item && (asString(item.resourceId) === curId || asString(item.id) === curId));
    if (index < 0 && curId && p.curTrack) index = -1;
    const track = normalizeTrack(p.curTrack || null) || (index >= 0 ? normalizeTrack(q[index] && q[index].track) : null);
    const phase = normalizePhase(p.playingState, p);
    const playId = asString(p.playId);
    const progress = playId && progressByPlayId && progressByPlayId.get(playId);
    const positionMs = progress && progress.playId === playId ? Math.max(0, Math.round(progress.positionMs)) : null;
    const controls = readControls(storeState, curId);
    const mode = asString(p.playingMode);
    const roaming = mode === 'playFm';
    const privateFm = (storeState && storeState.fmPlaying && storeState.fmPlaying.privateFm) || {};
    const roamIndex = Math.max(0, Math.trunc(Number(privateFm.currentIndex) || 0));
    const roamTotal = Math.max(roamIndex + 1, Array.isArray(privateFm.fmTracks) ? privateFm.fmTracks.length : 0);
    const queue = roaming ? { index: roamIndex, total: roamTotal, canGoNext: true, canGoPrevious: roamIndex > 0 }
      : { index, total: q.length, canGoNext: index >= 0 && index + 1 < q.length, canGoPrevious: index > 0 };
    const effectiveContext = roaming ? { id: 'roam', title: '私人漫游' } : context;
    return { revision, observedAt: now, phase, track, playId: playId || null, progress: positionMs == null ? null : { positionMs, sampledAt: progress.sampledAt }, queue, mode: mode || null, context: effectiveContext && track ? { id: effectiveContext.id, title: effectiveContext.title } : null, liked: controls.liked, volume: controls.volume };
  }
  function normalizeError(error) { if (error instanceof BridgeError) return { code: error.code, message: error.message, retryable: error.retryable }; return { code: 'INTERNAL', message: '桥接操作失败，请查看网易云和 MiruPlay 的状态', retryable: true }; }

  const core = { PROTOCOL, VERSION, VERIFIED_APP, VERIFIED_EXPORTS, BridgeError, normalizeTrack, normalizePlaylist, normalizeMode, nextPlaybackMode, normalizeLyrics, normalizePhase, makeSnapshot, normalizeError };
  if (typeof module !== 'undefined' && module.exports) module.exports = core;
  if (typeof window === 'undefined' || typeof document === 'undefined') return;

  // ---------------- Renderer runtime discovery ----------------
  const runtime = { ready: false, r: null, app: null, api: null, progressModule: null, selector: null, progressSubs: [], adapter: 'ncm3-2026.12', version: '', error: null };
  let socket = null, reconnectTimer = null, reconnectDelay = 600, heartbeat = null, progressTimer = null;
  let revision = 0, lastFingerprint = '', lastSnapshot = null, storeUnsubscribe = null;
  let publishPending = false, lastPublishError = null, lastPublishedPhase = null, lastSendOk = null, lastEventBytes = null;
  const progressByPlayId = new Map();
  const catalogTracks = new Map();
  const playlistCache = new Map();
  const recentCommands = new Map();
  let context = null;
  let commandChain = Promise.resolve();
  const endpoint = (() => { try { return window.localStorage && window.localStorage.getItem('miruplay.bridge.endpoint') || DEFAULT_ENDPOINT; } catch (_) { return DEFAULT_ENDPOINT; } })();

  function captureWebpack() {
    if (runtime.r) return runtime.r;
    const list = window.webpackJsonp; if (!Array.isArray(list)) return null;
    if (window.__miruPlayBridgeRequire) { runtime.r = window.__miruPlayBridgeRequire; return runtime.r; }
    const id = '__miru_play_bridge_' + Date.now();
    try { list.push([[id], { [id]: function (_module, _exports, req) { window.__miruPlayBridgeRequire = req; } }, [[id]]]); } catch (_) { return null; }
    runtime.r = window.__miruPlayBridgeRequire || null; return runtime.r;
  }
  function findContextModule(r) {
    if (typeof r.c === 'object') for (const key of Object.keys(r.c)) { try { const ex = r.c[key] && r.c[key].exports; if (ex && typeof ex.getAppContext === 'function') return ex; } catch (_) {} }
    return null;
  }
  function findApiModule(r) {
    for (const key of Object.keys(r.m || {})) { try { const factory = String(r.m[key]); if (!factory.includes('/api/cloudsearch/pc') || !factory.includes('/api/v3/discovery/recommend/songs') || !factory.includes('/api/v6/playlist/detail')) continue; const ex = r.c && r.c[key] && r.c[key].exports ? r.c[key].exports : r(Number(key)); if (ex && typeof ex[VERIFIED_EXPORTS.search] === 'function' && typeof ex[VERIFIED_EXPORTS.daily] === 'function' && typeof ex[VERIFIED_EXPORTS.playlists] === 'function' && typeof ex[VERIFIED_EXPORTS.playlistDetail] === 'function' && typeof ex[VERIFIED_EXPORTS.songDetail] === 'function') return ex; } catch (_) {} }
    return null;
  }
  function findProgressModule(r) {
    for (const key of Object.keys(r.c || {})) { try { const ex = r.c[key] && r.c[key].exports; if (ex && ex.audioPlayerPlayProgress$ && typeof ex.audioPlayerPlayProgress$.subscribe === 'function') return ex; } catch (_) {} }
    try { const ex = r(1194); if (ex && ex.audioPlayerPlayProgress$ && typeof ex.audioPlayerPlayProgress$.subscribe === 'function') return ex; } catch (_) {}
    return null;
  }
  function bindProgress() {
    if (runtime.progressModule) return; const m = findProgressModule(runtime.r); if (!m) return; runtime.progressModule = m;
    try {
      const playSub = m.audioPlayerPlayProgress$.subscribe(v => { if (!Array.isArray(v) || !v[0] || !Number.isFinite(Number(v[1]))) return; const playId = asString(v[0]); progressByPlayId.set(playId, { playId, positionMs: Math.max(0, Number(v[1]) * 1000), sampledAt: Date.now() }); if (progressByPlayId.size > 8) progressByPlayId.delete(progressByPlayId.keys().next().value); });
      runtime.progressSubs.push(playSub);
      if (m.audioPlayerLiteralPlayState$) runtime.progressSubs.push(m.audioPlayerLiteralPlayState$.subscribe(() => schedulePublish()));
    } catch (_) {}
  }
  function attachRuntime() {
    if (runtime.ready) return true;
    if (runtime.error) return false;
    try {
      const r = captureWebpack(); if (!r) return false; const ctxModule = findContextModule(r); if (!ctxModule) return false;
      const ctx = ctxModule.getAppContext(); const app = ctx && ctx._currentValue && ctx._currentValue.app;
      if (!app || !app._store || typeof app._store.getState !== 'function') return false;
      const api = findApiModule(r);
      runtime.r = r; runtime.app = app; runtime.api = api; runtime.version = (() => { const m = /NetEaseMusicDesktop\/([0-9.]+)/.exec(navigator.userAgent || ''); return m ? m[1] : ''; })();
      runtime.selector = { getState: () => app._store.getState(), dispatch: (action) => app._store.dispatch(action), subscribe: (fn) => app._store.subscribe(fn) };
      attachSelectors();
      storeUnsubscribe = runtime.selector.subscribe(schedulePublish);
      bindProgress();
      if (!api) { runtime.error = 'API_BINDING_MISSING'; return false; }
      runtime.ready = true; runtime.error = null;
      progressTimer = setInterval(() => { if (lastSnapshot && (lastSnapshot.phase === 'playing' || lastSnapshot.phase === 'buffering' || lastSnapshot.phase === 'loading')) schedulePublish(true); }, 1000);
      if (runtime.api) { try { connect(); } catch (_) {} }
      return true;
    } catch (error) { runtime.error = 'BIND_FAILED: ' + asString(error && error.name); return false; }
  }
  function attachSelectors() {}
  function publishView() { lastSnapshot = makeSnapshot(runtime.selector.getState(), progressByPlayId, ++revision, context); return lastSnapshot; }
  function schedulePublish(progressOnly) {
    if (!runtime.ready || !runtime.selector) return;
    if (progressOnly) { progressOnly = true; }
    if (publishPending) return; publishPending = true;
    setTimeout(() => { publishPending = false; try { const snap = publishView(); const f = JSON.stringify(Object.assign({}, snap, { revision: 0, observedAt: 0, progress: snap.progress ? { positionMs: snap.progress.positionMs } : null })); if (!progressOnly && f === lastFingerprint) return; if (progressOnly && lastFingerprint && f === lastFingerprint) return; lastFingerprint = f; const payloadText = JSON.stringify({ v: PROTOCOL, type: 'event', event: 'playback', data: snap }); lastSendOk = !!(socket && socket.readyState === 1 && (socket.send(payloadText) || true)); lastEventBytes = payloadText.length; lastPublishedPhase = snap.phase; lastPublishError = null; } catch (error) { lastPublishError = asString(error && error.message || error); } }, progressOnly ? 100 : 45);
  }

  // ---------------- Loopback WebSocket (no pairing on the same machine) ----------------
  function send(message) { if (socket && socket.readyState === 1) { try { socket.send(JSON.stringify(message)); return true; } catch (_) {} } return false; }
  function scheduleReconnect() { if (reconnectTimer) return; reconnectTimer = setTimeout(() => { reconnectTimer = null; connect(); }, reconnectDelay); reconnectDelay = Math.min(8000, Math.round(reconnectDelay * 1.6)); }
  function connect() {
    if (!runtime.ready || !runtime.api) return; if (socket && (socket.readyState === 0 || socket.readyState === 1)) return;
    if (typeof WebSocket === 'undefined') { runtime.error = 'WEBSOCKET_UNAVAILABLE'; return; }
    try { socket = new WebSocket(endpoint); } catch (_) { socket = null; scheduleReconnect(); return; }
    socket.onopen = () => { reconnectDelay = 600; send({ v: PROTOCOL, type: 'hello', role: 'netease-betterncm', pluginVersion: VERSION, runtime: { adapter: runtime.adapter, appVersion: runtime.version, verifiedBuild: runtime.version === VERIFIED_APP }, capabilities: ['playback.setPaused', 'playback.next', 'playback.previous', 'playback.playRoam', 'playback.playCollection', 'playback.playInQueue', 'playback.setMode', 'playback.seek', 'playback.setVolume', 'playback.setLiked', 'lyrics.get', 'queue.page', 'catalog.home', 'catalog.liked', 'catalog.daily', 'catalog.playlists', 'catalog.playlistTracks', 'catalog.search'] }); lastFingerprint = ''; schedulePublish(true); };
    socket.onmessage = (event) => { let message; try { message = JSON.parse(String(event.data)); } catch (_) { return; } onMessage(message); };
    socket.onclose = () => { socket = null; scheduleReconnect(); };
    socket.onerror = () => { try { socket && socket.close(); } catch (_) {} };
  }
  function reply(id, ok, resultOrError) { if (ok) send({ v: PROTOCOL, type: 'response', id, ok: true, result: resultOrError }); else send({ v: PROTOCOL, type: 'response', id, ok: false, error: normalizeError(resultOrError) }); }
  function onMessage(message) {
    if (!message || message.v !== PROTOCOL || message.type !== 'request' || typeof message.id !== 'string' || typeof message.method !== 'string') return;
    const id = message.id, method = message.method, params = message.params && typeof message.params === 'object' ? message.params : {};
    if (recentCommands.has(id)) { recentCommands.get(id).then(r => reply(id, true, r), e => reply(id, false, e)); return; }
    const run = async () => {
      await waitForAuthOperations(method, params);
      switch (method) {
        case 'playback.setPaused': return commandSetPaused(params.paused === true);
        case 'playback.next': return commandJump(1);
        case 'playback.previous': return commandJump(-1);
        case 'playback.playRoam': return commandPlayRoam();
        case 'playback.setMode': return commandSetMode(params);
        case 'playback.seek': return commandSeek(params);
        case 'playback.setVolume': return commandSetVolume(params);
        case 'playback.setLiked': return commandSetLiked(params);
        case 'lyrics.get': return commandLyrics();
        case 'playback.playCollection': return commandPlayCollection(params);
        case 'playback.playInQueue': return commandPlayInQueue(params);
        case 'queue.page': return commandQueuePage(params);
        case 'catalog.daily': return commandDaily();
        case 'catalog.home': return commandHome();
        case 'catalog.liked': return commandLiked(params);
        case 'catalog.playlists': return commandPlaylists(params);
        case 'catalog.playlistTracks': return commandPlaylistTracks(params);
        case 'catalog.search': return commandSearch(params);
        default: throw new BridgeError('UNSUPPORTED_METHOD', '当前桥接插件不支持此操作');
      }
    };
    const promise = commandChain.then(run, run); commandChain = promise.then(() => undefined, () => undefined);
    recentCommands.set(id, promise); if (recentCommands.size > 80) recentCommands.delete(recentCommands.keys().next().value);
    promise.then(r => reply(id, true, r), e => reply(id, false, e));
  }
  async function waitForAuthOperations() { if (!runtime.selector) throw new BridgeError('RUNTIME_NOT_READY', '网易云尚未加载完成', true); }
  const sleep = (ms) => new Promise(resolve => setTimeout(resolve, ms));
  const currentState = () => runtime.selector.getState();
  const describePlayback = () => publishView();
  function requireTrackAndApi() { const s = currentState().playing || {}; if (!s.curTrack && !s.curPlaying && !s.resourceName) throw new BridgeError('NOT_PLAYING', '网易云当前没有可控制的歌曲'); }

  async function commandSetPaused(paused) {
    const before = currentState().playing || {}; const wasPlaying = before.playingState === 2; const hasTrack = !!(before.curTrack || before.curPlaying || before.resourceName);
    if (paused && before.playingState === 1) return describePlayback();
    if (!paused && wasPlaying) return describePlayback();
    if (!paused && !hasTrack) throw new BridgeError('NOT_PLAYING', '网易云当前没有可继续播放的歌曲');
    if (!paused && before.playingState !== 1) throw new BridgeError('NOT_PAUSED', '网易云当前不处于暂停状态');
    runtime.selector.dispatch({ type: 'playing/switchResumeOrPause', payload: { triggerScene: 'search' } });
    const deadline = Date.now() + 2400; while (Date.now() < deadline) { await sleep(45); const s = currentState().playing || {}; if (paused ? s.playingState === 1 : s.playingState === 2) { await sleep(80); return describePlayback(); } }
    throw new BridgeError('TIMEOUT', paused ? '网易云未在预期时间内暂停' : '网易云未在预期时间内继续播放', true);
  }
  async function commandJump(flag) {
    requireTrackAndApi(); const before = currentState(); const prev = before.playing.playId || ''; const prevId = asString(before.playing.curPlaying && before.playing.curPlaying.resourceId);
    if (asString(before.playing.playingMode) === 'playFm') {
      const fm = (before.fmPlaying && before.fmPlaying.privateFm) || {};
      if (flag < 0 && !(Number(fm.currentIndex) > 0)) throw new BridgeError('QUEUE_BOUNDARY', '已经是私人漫游的上一首边界', false);
      runtime.selector.dispatch({ type: flag > 0 ? 'fmPlaying/playNext' : 'fmPlaying/playPre', payload: {} });
      const deadline = Date.now() + 3400; while (Date.now() < deadline) { await sleep(70); const s = currentState(); const p = s.playing || {}; const id = asString(p.curPlaying && p.curPlaying.resourceId); const nextFm = (s.fmPlaying && s.fmPlaying.privateFm) || {}; if ((p.playId && p.playId !== prev) || (id && id !== prevId) || Number(nextFm.currentIndex) !== Number(fm.currentIndex)) { await sleep(120); return describePlayback(); } }
      throw new BridgeError('TIMEOUT', '私人漫游未能切换歌曲，请稍后重试', true);
    }
    runtime.selector.dispatch({ type: 'playingList/jump2Track', payload: { flag, type: 'call', triggerScene: 'miniBar' } });
    const deadline = Date.now() + 2600; while (Date.now() < deadline) { await sleep(70); const s = currentState().playing || {}; const id = asString(s.curPlaying && s.curPlaying.resourceId); if ((s.playId && s.playId !== prev) || (id && id !== prevId)) { await sleep(80); return describePlayback(); } }
    throw new BridgeError('QUEUE_BOUNDARY', flag > 0 ? '已经是播放队列的最后一首' : '已经是播放队列的第一首', false);
  }
  async function commandSetMode(params) {
    const mode = normalizeMode(params.mode); if (!mode) throw new BridgeError('INVALID_ARGUMENT', '无效的播放模式');
    if (asString((currentState().playing || {}).playingMode) === 'playFm') throw new BridgeError('NOT_AVAILABLE', '私人漫游播放中暂不支持切换循环模式', false);
    const before = currentState().playing || {}; if (before.playingMode === mode) return describePlayback();
    runtime.selector.dispatch({ type: 'playing/switchPlayingMode', payload: { playingMode: mode, triggerScene: 'miniBar', HeartBeatFlage: false } });
    const deadline = Date.now() + 2200; while (Date.now() < deadline) { await sleep(55); const s = currentState().playing || {}; if (s.playingMode === mode) { await sleep(90); return describePlayback(); } }
    throw new BridgeError('TIMEOUT', '网易云未在预期时间内切换播放模式', true);
  }
  async function commandSeek(params) {
    requireTrackAndApi(); const value = Number(params.positionMs); if (!Number.isFinite(value)) throw new BridgeError('INVALID_ARGUMENT', '无效的播放位置');
    const before = currentState().playing || {}; const playId = asString(before.playId); const duration = Number(before.curTrack && before.curTrack.duration); if (!playId || !(duration > 0)) throw new BridgeError('NOT_READY', '网易云尚未准备好定位此歌曲', true);
    const target = Math.min(Math.max(0, Math.round(value)), Math.max(0, Math.round(duration) - 300));
    runtime.selector.dispatch({ type: 'playing/setPlayingPosition', payload: { duration: target / 1000 } });
    const deadline = Date.now() + 2200; while (Date.now() < deadline) { await sleep(50); const s = currentState().playing || {}; const observed = progressByPlayId.get(playId); if (asString(s.playId) === playId && observed && Math.abs(observed.positionMs - target) <= 1400) { await sleep(80); return describePlayback(); } }
    throw new BridgeError('SEEK_NOT_CONFIRMED', '网易云没有确认跳转，请检查当前歌曲或稍后重试', true);
  }
  async function commandSetVolume(params) {
    const value = Number(params.volume); if (params.volume === null || params.volume === '' || !Number.isFinite(value) || value < 0 || value > 1) throw new BridgeError('INVALID_ARGUMENT', '音量必须在 0 到 1 之间');
    const before = currentState().playing || {}; if (Number.isFinite(Number(before.playingVolume)) && Math.abs(Number(before.playingVolume) - value) < 0.006) return describePlayback();
    runtime.selector.dispatch({ type: 'playing/setVolume', payload: { volume: value } });
    const deadline = Date.now() + 2000; while (Date.now() < deadline) { await sleep(50); const s = currentState().playing || {}; if (Math.abs(Number(s.playingVolume) - value) < 0.02) { await sleep(80); return describePlayback(); } }
    throw new BridgeError('TIMEOUT', '网易云未确认音量调整', true);
  }
  async function commandSetLiked(params) {
    requireTrackAndApi(); if (typeof params.liked !== 'boolean') throw new BridgeError('INVALID_ARGUMENT', '缺少喜欢状态'); const desired = params.liked; const before = currentState(); const host = before.host || {}; if (host.isAnonymous) throw new BridgeError('AUTH_REQUIRED', '请先在网易云音乐登录后再收藏歌曲'); const p = before.playing || {}; const resource = p.curPlaying || p.curTrack; const id = asString(resource && (resource.resourceId || resource.id || resource.trackId)); if (!resource || !id) throw new BridgeError('NOT_PLAYING', '网易云当前没有可收藏的歌曲'); const had = !!(before['async:hostResource'] && before['async:hostResource'].likeTracksMap && before['async:hostResource'].likeTracksMap[id]); if (had === desired) return describePlayback();
    runtime.selector.dispatch({ type: 'async:hostResource/setLikeTrack', payload: { isLike: desired, resource, resourceType: 'track' } });
    const deadline = Date.now() + 4500; while (Date.now() < deadline) { await sleep(100); const s = currentState(); const map = (s['async:hostResource'] && s['async:hostResource'].likeTracksMap) || {}; if (!!map[id] === desired) { await sleep(100); return describePlayback(); } }
    throw new BridgeError('LIKE_NOT_CONFIRMED', desired ? '网易云没有确认喜欢，请检查登录状态或稍后重试' : '网易云没有确认取消喜欢，请稍后重试', true);
  }
  async function commandLyrics() {
    const s = currentState(); const p = s.playing || {}; const id = asString((p.curTrack && p.curTrack.id) || p.resourceTrackId); if (!id) throw new BridgeError('NOT_PLAYING', '网易云当前没有可显示歌词的歌曲');
    let raw = s['async:lyric'] || {}; const ready = () => { const l = currentState()['async:lyric'] || {}; return asString(l.resourceTrackId) === id && !l.isLoading; };
    if (!ready() || !Array.isArray(raw.lyricLines) || !raw.lyricLines.length) { runtime.selector.dispatch({ type: 'async:lyric/fetchLyric', payload: { force: true } }); const deadline = Date.now() + 6000; while (Date.now() < deadline) { await sleep(90); if (ready()) break; } }
    raw = currentState()['async:lyric'] || {}; const result = normalizeLyrics(raw, id); if (!result) throw new BridgeError('LYRICS_UNAVAILABLE', '歌词暂未返回，请稍后重试', true); if (!result.lines.length && raw.isLyricFetchFailed) throw new BridgeError('LYRICS_UNAVAILABLE', '此歌曲的歌词未取到，请稍后重试', true); return result;
  }

  function cacheTracks(handle, nativeTracks) { catalogTracks.set(handle, { tracks: nativeTracks.slice(), savedAt: Date.now() }); if (catalogTracks.size > 60) { const first = catalogTracks.keys().next().value; catalogTracks.delete(first); } }
  function asNativeArray(result, key) { if (!Array.isArray(result)) return null; return result; }
  async function apiCall(label, fn) { try { return await fn(); } catch (error) { if (error instanceof BridgeError) throw error; throw new BridgeError('UPSTREAM_UNAVAILABLE', label + '请求失败，请检查网络或稍后重试', true); } }
  function guardCode(response, label) { if (!response || typeof response !== 'object') throw new BridgeError('UPSTREAM_ERROR', label + '返回了无法识别的数据'); const code = response.code; if (code != null && Number(code) !== 200) { if (Number(code) === 301) throw new BridgeError('AUTH_REQUIRED', '请先在网易云音乐中登录'); throw new BridgeError('UPSTREAM_REJECTED', label + '未成功（' + asString(code) + '）', true); } return response; }
  async function songDetails(ids) { const api = runtime.api; const out = []; for (let i = 0; i < ids.length; i += SONG_CHUNK) { const slice = ids.slice(i, i + SONG_CHUNK); const chunk = await apiCall('歌曲详情', () => api[VERIFIED_EXPORTS.songDetail]({ c: JSON.stringify(slice.map(id => ({ id: String(id) }))) }, {})); const arr = asNativeArray(chunk); if (!arr) throw new BridgeError('UPSTREAM_ERROR', '歌曲详情返回了无法识别的数据'); out.push(...arr); } return out; }
  async function commandPlayRoam() {
    const before = currentState(); const fm = (before.fmPlaying && before.fmPlaying.privateFm) || {};
    const current = fm.current || (Array.isArray(fm.fmTracks) ? fm.fmTracks[Number(fm.currentIndex) || 0] : null);
    if (!current || current.id == null) throw new BridgeError('ROAM_UNAVAILABLE', '私人漫游暂时没有可播放的推荐，请稍后重试', true);
    runtime.selector.dispatch({ type: 'async:action/doAction', payload: { actionId: 'playFm', data: { resource: current, resourceType: 'fmTrack', from: { scene: 'fm', action: 'play', needOpenVinylPage: false } } } });
    const deadline = Date.now() + 5200; while (Date.now() < deadline) { await sleep(90); const s = currentState().playing || {}; if (s.playingMode === 'playFm' && s.curTrack && s.playingState === 2) { context = { id: 'roam', title: '私人漫游' }; await sleep(100); schedulePublish(true); return describePlayback(); } }
    throw new BridgeError('PLAYBACK_NOT_STARTED', '私人漫游没有开始播放，请稍后重试', true);
  }
  async function commandHome() {
    let st = currentState(); let hr = st['async:hostResource'] || {}; let home = st['page:homePage'] || {};
    for (let i = 0; i < 12 && (!Array.isArray(hr.createPlaylist) || !Array.isArray(hr.favPlaylist)); i++) { await sleep(140); st = currentState(); hr = st['async:hostResource'] || {}; }
    if (!Array.isArray(hr.createPlaylist) || !Array.isArray(hr.favPlaylist)) throw new BridgeError('UPSTREAM_UNAVAILABLE', '网易云主页数据尚未加载，请稍后重试', true);
    const createdRaw = hr.createPlaylist, subscribedRaw = hr.favPlaylist;
    const created = createdRaw.filter(x => x && !x.subscribed && Number(x.specialType) !== 5).map(normalizePlaylist).filter(x => x.id);
    const subscribed = subscribedRaw.filter(x => x && x.subscribed === true).map(normalizePlaylist).filter(x => x.id);
    const likedRaw = createdRaw.find(x => x && Number(x.specialType) === 5);
    const radarRaw = home.radarBlock && Array.isArray(home.radarBlock.playlists) ? home.radarBlock.playlists : [];
    const radar = radarRaw.map(normalizePlaylist).filter(x => x.id);
    const feature = Array.isArray(home.featureRecommendResources) ? home.featureRecommendResources.find(x => x && x.moduleType === 'radar' && /^\d+$/.test(asString(x.resourceId))) : null;
    const primaryRadarId = feature ? asString(feature.resourceId) : (radar[0] ? radar[0].id : '');
    if (primaryRadarId) { const at = radar.findIndex(x => x.id === primaryRadarId); if (at > 0) radar.unshift(radar.splice(at, 1)[0]); }
    const likeIds = Array.isArray(hr.likeTrackIds) ? hr.likeTrackIds : [];
    return { radarTitle: '私人雷达', radarPlaylists: radar, primaryRadarId, likedCount: likeIds.length, likedCoverUrl: httpsUrl(likedRaw && (likedRaw.coverImgUrl || likedRaw.coverUrl)), createdPlaylists: created, subscribedPlaylists: subscribed };
  }
  async function commandLiked(params) {
    const hr = currentState()['async:hostResource'] || {}; const ids = (Array.isArray(hr.likeTrackIds) ? hr.likeTrackIds : []).map(asString).filter(id => /^\d+$/.test(id));
    const offset = clampInt(params.offset, 0, 1000000, 0), limit = clampInt(params.limit, 1, 50, 50); const pageIds = ids.slice(offset, offset + limit);
    const native = pageIds.length ? (await songDetails(pageIds)).filter(x => x && x.id != null) : [];
    const existing = catalogTracks.get('liked');
    if (offset === 0) cacheTracks('liked', native); else if (existing && existing.tracks.length === offset) existing.tracks.push(...native); else cacheTracks('liked', native);
    return { handle: 'liked', title: '我喜欢的音乐', tracks: native.map(normalizeTrack).filter(Boolean), offset, nextOffset: offset + pageIds.length, total: ids.length, hasMore: offset + pageIds.length < ids.length };
  }
  async function commandDaily() { const api = runtime.api; const r = await apiCall('每日推荐', () => api[VERIFIED_EXPORTS.daily]({}, { uid: currentState().host.uid })); if (!r || !Array.isArray(r.recommend)) { guardCode(r, '每日推荐'); throw new BridgeError('UPSTREAM_ERROR', '没有取得每日推荐内容'); } const native = r.recommend.filter(x => x && x.id != null); cacheTracks('daily', native); return { handle: 'daily', title: '每日推荐', tracks: native.map(normalizeTrack).filter(Boolean), total: native.length }; }
  async function commandPlaylists(params) { const api = runtime.api; const offset = clampInt(params.offset, 0, 1000000, 0), limit = clampInt(params.limit, 1, 100, 50); const r = await apiCall('歌单列表', () => api[VERIFIED_EXPORTS.playlists]({ uid: currentState().host.uid, limit, offset, includeVideo: true }, {})); guardCode(r, '歌单列表'); const raw = Array.isArray(r.playlist) ? r.playlist : []; const items = raw.map(normalizePlaylist).filter(x => x.id); return { items, offset, nextOffset: offset + raw.length, hasMore: r.more === true && raw.length > 0 }; }
  async function loadPlaylistMeta(id) { if (playlistCache.has(id)) return playlistCache.get(id); const api = runtime.api; const r = await apiCall('歌单详情', () => api[VERIFIED_EXPORTS.playlistDetail]({ id }, { uid: currentState().host.uid })); guardCode(r, '歌单详情'); const p = r.playlist; if (!p || !Array.isArray(p.trackIds)) throw new BridgeError('PLAYLIST_UNAVAILABLE', '此歌单暂时无法读取曲目'); const entry = { id, meta: normalizePlaylist(Object.assign({}, p, { id: p.id || id })), ids: p.trackIds.map(x => asString(x && x.id != null ? x.id : x)).filter(Boolean) }; playlistCache.set(id, entry); if (playlistCache.size > 24) playlistCache.delete(playlistCache.keys().next().value); return entry; }
  async function commandPlaylistTracks(params) { const id = asString(params.playlistId); if (!/^\d+$/.test(id)) throw new BridgeError('INVALID_ARGUMENT', '歌单编号无效'); const offset = clampInt(params.offset, 0, 1000000, 0), limit = clampInt(params.limit, 1, 100, 50); const entry = await loadPlaylistMeta(id); const pageIds = entry.ids.slice(offset, offset + limit); const native = pageIds.length ? await songDetails(pageIds) : []; const dtos = native.map(normalizeTrack).filter(Boolean); const handle = 'playlist:' + id; if (offset === 0) cacheTracks(handle, []); const cache = catalogTracks.get(handle); if (cache && offset === cache.tracks.length) cache.tracks.push(...native); return { handle, playlist: entry.meta, tracks: dtos, offset, nextOffset: offset + pageIds.length, total: entry.ids.length, hasMore: offset + pageIds.length < entry.ids.length }; }
  async function commandSearch(params) { const query = asString(params.query).trim(); if (!query) throw new BridgeError('INVALID_ARGUMENT', '搜索关键词不能为空'); if (query.length > 100) throw new BridgeError('INVALID_ARGUMENT', '搜索关键词过长'); const offset = clampInt(params.offset, 0, 100000, 0), limit = clampInt(params.limit, 1, 50, 30); const api = runtime.api; const r = await apiCall('搜索', () => api[VERIFIED_EXPORTS.search]({ s: query, type: 1, limit, offset }, {})); guardCode(r, '搜索'); const raw = r.result && Array.isArray(r.result.songs) ? r.result.songs : []; const ids = raw.map(x => asString(x && x.id)).filter(Boolean); const native = ids.length ? await songDetails(ids) : []; let hash = 2166136261; for (let i = 0; i < query.length; i++) hash = Math.imul(hash ^ query.charCodeAt(i), 16777619); const handle = 'search:' + (hash >>> 0).toString(36); if (offset === 0 || !catalogTracks.has(handle)) cacheTracks(handle, []); const cache = catalogTracks.get(handle); if (offset === cache.tracks.length && cache.tracks.length + native.length <= MAX_CONTEXT_TRACKS) cache.tracks.push(...native); const total = clampInt(r.result && r.result.songCount, 0, 10000000, raw.length); return { handle, query, tracks: native.map(normalizeTrack).filter(Boolean), offset, nextOffset: offset + raw.length, total, hasMore: raw.length > 0 && offset + raw.length < total }; }
  async function ensureFullPlaylist(entry) { const handle = 'playlist:' + entry.id; const cached = catalogTracks.get(handle); if (cached && cached.tracks.length >= entry.ids.length) return cached.tracks; const target = entry.ids.slice(0, MAX_CONTEXT_TRACKS); const native = await songDetails(target); cacheTracks(handle, native); return native; }
  async function commandPlayCollection(params) { const handle = asString(params.handle); const startId = asString(params.startTrackId); if (!startId) throw new BridgeError('INVALID_ARGUMENT', '缺少起始歌曲'); let native = null; let contextLabel = '网易云播放队列';
    if (handle === 'daily') { contextLabel = '每日推荐'; if (!catalogTracks.has('daily')) await commandDaily(); native = catalogTracks.get('daily') && catalogTracks.get('daily').tracks; if (!native || !native.length) { await commandDaily(); native = catalogTracks.get('daily') && catalogTracks.get('daily').tracks; } }
    else if (handle === 'liked') { const entry = catalogTracks.get('liked'); if (!entry || !entry.tracks.length) throw new BridgeError('COLLECTION_EXPIRED', '喜欢的歌曲已刷新，请重新打开后重试'); contextLabel = '我喜欢的音乐'; native = entry.tracks; }
    else if (handle.startsWith('playlist:')) { const id = handle.slice('playlist:'.length); if (!/^\d+$/.test(id)) throw new BridgeError('INVALID_ARGUMENT', '歌单编号无效'); const entry = await loadPlaylistMeta(id); contextLabel = entry.meta.name; native = await ensureFullPlaylist(entry); }
    else if (handle.startsWith('search:')) { const c = catalogTracks.get(handle); if (!c) throw new BridgeError('COLLECTION_EXPIRED', '搜索结果已过期，请重新搜索'); contextLabel = '搜索结果'; native = c.tracks; }
    else throw new BridgeError('COLLECTION_EXPIRED', '播放内容不可用，请刷新后重试');
    native = native.filter(x => x && x.id != null); if (!native.length) throw new BridgeError('NOT_PLAYABLE', '此内容没有可播放的歌曲');
    let startIndex = native.findIndex(x => asString(x.id) === startId); if (startIndex < 0) throw new BridgeError('TRACK_NOT_FOUND', '该歌曲不在当前内容中'); if (native.length > MAX_CONTEXT_TRACKS) startIndex = Math.min(startIndex, MAX_CONTEXT_TRACKS - 1); let tracks = native.slice(0, MAX_CONTEXT_TRACKS); tracks = tracks.slice(startIndex).concat(tracks.slice(0, startIndex));
    const targetId = asString(tracks[0].id); runtime.selector.dispatch({ type: 'playing/play', payload: { tracks, from: { resourceType: 'track', scene: 'search', fromInfo: { originalResourceType: 'track', computeSourceResourceType: 'track', sourceData: {} }, text: 'MiruPlay', href: '' }, options: { clear: true, play: true, offset: 0, playId: targetId }, triggerScene: 'search' } });
    const deadline = Date.now() + 5000; while (Date.now() < deadline) { await sleep(100); const s = currentState().playing || {}; const id = asString(s.curPlaying && (s.curPlaying.resourceId || s.curPlaying.id)); if (id === targetId) { context = { id: handle, title: contextLabel }; await sleep(120); schedulePublish(true); return { snapshot: describePlayback(), startedTrackId: id }; } }
    throw new BridgeError('PLAYBACK_NOT_STARTED', '网易云没有开始播放所选歌曲，可能受版权或会员限制', false);
  }
  async function commandPlayInQueue(params) { const id = asString(params.trackId); if (!/^\d+$/.test(id)) throw new BridgeError('INVALID_ARGUMENT', '歌曲编号无效'); const before = currentState(); const found = (before.playingList.curPlayingList || []).find(x => asString(x.resourceId || x.id) === id); if (!found) throw new BridgeError('TRACK_NOT_FOUND', '该歌曲不在网易云当前队列中'); runtime.selector.dispatch({ type: 'playing/playOneTrackInPlayingList', payload: { item: id, flag: 0, switchType: 'call', triggerScene: 'search' } }); const deadline = Date.now() + 3200; while (Date.now() < deadline) { await sleep(90); const s = currentState().playing || {}; if (asString(s.curPlaying && (s.curPlaying.resourceId || s.curPlaying.id)) === id) { await sleep(100); return describePlayback(); } } throw new BridgeError('TRACK_NOT_STARTED', '网易云没有切换到所选队列歌曲'); }
  async function commandQueuePage(params) { const offset = clampInt(params.offset, 0, 1000000, 0), limit = clampInt(params.limit, 1, 100, 40); const s = currentState(); const list = s.playingList.curPlayingList || []; const slice = list.slice(offset, offset + limit).map((wrapper, i) => { const t = normalizeTrack(wrapper && (wrapper.track || wrapper)); return t ? Object.assign({ queueIndex: offset + i }, t) : null; }).filter(Boolean); const curId = asString(s.playing.curPlaying && (s.playing.curPlaying.resourceId || s.playing.curPlaying.id)); return { tracks: slice, offset, nextOffset: offset + slice.length, total: list.length, currentIndex: list.findIndex(x => x && asString(x.resourceId || x.id) === curId) }; }

  const timer = setInterval(() => { if (!runtime.ready && !attachRuntime() && runtime.r && !runtime.error) runtime.error = 'APP_NOT_READY'; }, 350);
  attachRuntime();
  window.addEventListener('beforeunload', () => { clearInterval(progressTimer); clearInterval(timer); clearTimeout(reconnectTimer); try { storeUnsubscribe && storeUnsubscribe(); } catch (_) {} runtime.progressSubs.forEach(s => { try { s.unsubscribe(); } catch (_) {} }); try { socket && socket.close(); } catch (_) {} });
  // Diagnostic surface only contains bridge state, never account data.
  try { Object.defineProperty(window, 'miruplayBridge', { value: { version: VERSION, status: () => ({ ready: runtime.ready, adapter: runtime.adapter, error: runtime.error, connected: !!(socket && socket.readyState === 1) }) }, configurable: false }); } catch (_) {}
})();
