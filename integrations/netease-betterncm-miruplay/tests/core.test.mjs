import test from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
const core = require('../main.js');

test('protocol and verified exports are stable', () => {
  assert.equal(core.PROTOCOL, 1);
  assert.equal(core.VERSION, '0.3.1');
  assert.equal(core.VERIFIED_APP, '3.1.41.205564');
  assert.deepEqual({ ...core.VERIFIED_EXPORTS }, { search: 'Y', daily: 'hi', playlists: 'jh', playlistDetail: 'mi', songDetail: 'ji' });
});

test('normalizes hydrated album-style tracks and drops unknown values', () => {
  const track = core.normalizeTrack({ id: 42, name: 'Title', artists: [{ id: 7, name: 'Singer' }, { id: 8, name: 'Guest' }], album: { id: 9, name: 'Record', picUrl: 'https://p1.music.126.net/cover.jpg' }, duration: 234500.6 });
  assert.deepEqual(track, { id: '42', name: 'Title', artists: [{ id: '7', name: 'Singer' }, { id: '8', name: 'Guest' }], artistLine: 'Singer / Guest', album: { id: '9', name: 'Record', coverUrl: 'https://p1.music.126.net/cover.jpg' }, durationMs: 234501, coverUrl: 'https://p1.music.126.net/cover.jpg' });
  assert.equal(core.normalizeTrack(null), null);
  assert.equal(core.normalizeTrack({ name: 'missing id' }), null);
});

test('normalizes raw search tracks and sanitizes cover scheme', () => {
  const track = core.normalizeTrack({ id: '99', title: 'Raw title', ar: [{ id: 1, name: 'A' }], al: { id: 2, name: 'B', picUrl: 'http://p1.music.126.net/x.jpg' }, dt: 1000 });
  assert.equal(track.name, 'Raw title');
  assert.equal(track.artistLine, 'A');
  assert.equal(track.coverUrl, 'https://p1.music.126.net/x.jpg');
  assert.equal(track.album.coverUrl, track.coverUrl);
  assert.equal(track.durationMs, 1000);
  const fallback = core.normalizeTrack({ id: '3', artist: 'Legacy', picUrl: 'data:text/plain,no', dt: -2 });
  assert.equal(fallback.name, '未知歌曲');
  assert.deepEqual(fallback.artists, [{ id: '', name: 'Legacy' }]);
  assert.equal(fallback.artistLine, 'Legacy');
  assert.equal(fallback.coverUrl, '');
  assert.equal(fallback.durationMs, 0);
});

test('normalizes only allow-listed playlist summary fields', () => {
  const playlist = core.normalizePlaylist({ id: 12, name: 'List', coverImgUrl: 'http://p2.music.126.net/c.jpg', creator: { nickname: 'Creator', avatarUrl: 'https://private.invalid/avatar' }, trackCount: 9.9, subscribed: 1, description: 'not forwarded', tracks: [{ secret: true }] });
  assert.deepEqual(playlist, { id: '12', name: 'List', coverUrl: 'https://p2.music.126.net/c.jpg', creator: 'Creator', trackCount: 9, subscribed: true });
  assert.deepEqual(core.normalizePlaylist({}), { id: '', name: '未命名歌单', coverUrl: '', creator: '', trackCount: 0, subscribed: false });
});

test('projects native playback state into semantic phases', () => {
  const noTrack = { playingState: 2 };
  const paused = { playingState: 1, curTrack: { id: 1 }, playId: 'p1' };
  const playing = { playingState: 2, curTrack: { id: 1 }, playId: 'p2' };
  assert.equal(core.normalizePhase(2, null), 'idle');
  assert.equal(core.normalizePhase(2, noTrack), 'idle');
  assert.equal(core.normalizePhase(1, paused), 'paused');
  assert.equal(core.normalizePhase(2, playing), 'playing');
  assert.equal(core.normalizePhase(2, { ...playing, playId: '' }), 'buffering');
  assert.equal(core.normalizePhase(2, { ...playing, isLoadingFirst: true }), 'buffering');
  assert.equal(core.normalizePhase(0, paused), 'idle');
  assert.equal(core.normalizePhase(3, paused), 'unknown');
});

test('builds a normalized snapshot with queue position, progress anchor and opaque context', () => {
  const state = {
    playing: { playingState: 2, playId: 'play-2', curTrack: { id: 20, name: 'Two', artists: [{ id: 1, name: 'Artist' }], album: { id: 1, name: 'Album', picUrl: 'https://p3.music.126.net/a.jpg' }, duration: 180000 }, curPlaying: { resourceId: '20' }, playingMode: 1 },
    playingList: { curPlayingList: [{ id: '10', resourceId: '10' }, { id: '20', resourceId: '20' }, { id: '30', resourceId: '30' }] },
  };
  const progress = new Map([['play-2', { playId: 'play-2', positionMs: 12345.6, sampledAt: 999 }]]);
  const snapshot = core.makeSnapshot(state, progress, 8, { id: 'daily', title: '每日推荐' }, 1000);
  assert.equal(snapshot.revision, 8);
  assert.equal(snapshot.observedAt, 1000);
  assert.equal(snapshot.phase, 'playing');
  assert.equal(snapshot.playId, 'play-2');
  assert.equal(snapshot.track.id, '20');
  assert.deepEqual(snapshot.progress, { positionMs: 12346, sampledAt: 999 });
  assert.deepEqual(snapshot.queue, { index: 1, total: 3, canGoNext: true, canGoPrevious: true });
  assert.equal(snapshot.mode, '1');
  assert.deepEqual(snapshot.context, { id: 'daily', title: '每日推荐' });
  const paused = structuredClone(state); paused.playing.playingState = 1; delete paused.playing.playingMode;
  const frozen = core.makeSnapshot(paused, progress, 9, null, 2000);
  assert.equal(frozen.phase, 'paused');
  assert.deepEqual(frozen.progress, snapshot.progress, 'progress anchor stays fixed while paused');
  assert.equal(frozen.mode, null);
  assert.equal(frozen.context, null);
});

test('bounds queue index when the queue does not contain the current resource', () => {
  const state = { playing: { playingState: 1, playId: 'p', curTrack: { id: 7, name: 'External' } }, playingList: { curPlayingList: [] } };
  const snapshot = core.makeSnapshot(state, new Map(), 1, null, 1);
  assert.equal(snapshot.track.id, '7');
  assert.deepEqual(snapshot.queue, { index: -1, total: 0, canGoNext: false, canGoPrevious: false });
  assert.equal(snapshot.progress, null);
});

test('normalizes only the four verified listening modes and cycles without inventing one', () => {
  for (const mode of ['playCycle', 'playOneCycle', 'playRandom', 'playOrder']) assert.equal(core.normalizeMode(mode), mode);
  assert.equal(core.normalizeMode('playAi'), '');
  assert.equal(core.normalizeMode(null), '');
  assert.equal(core.nextPlaybackMode('playCycle'), 'playOneCycle');
  assert.equal(core.nextPlaybackMode('playOrder'), 'playCycle');
  assert.equal(core.nextPlaybackMode('playFm'), 'playCycle');
});

test('reads authoritative like and app volume without fabricating availability', () => {
  const state = {
    playing: { playingState: 1, curTrack: { id: 20 }, curPlaying: { resourceId: '20' }, playingVolume: 0.8, playingMode: 'playRandom' },
    playingList: { curPlayingList: [] },
    'async:hostResource': { likeTracksMap: { '20': true, '30': false } },
  };
  const snapshot = core.makeSnapshot(state, new Map(), 1, null, 100);
  assert.equal(snapshot.liked, true);
  assert.equal(snapshot.volume, 0.8);
  assert.equal(snapshot.mode, 'playRandom');
  state['async:hostResource'] = {}; delete state.playing.playingVolume;
  const unknown = core.makeSnapshot(state, new Map(), 2, null, 200);
  assert.equal(unknown.liked, null);
  assert.equal(unknown.volume, null);
});

test('projects private roam as a playable mode with real FM history boundaries', () => {
  const state = { playing: { playingState: 2, playId: 'fm-2', playingMode: 'playFm', curTrack: { id: 'fm-track', name: 'Roam Song', artists: [{ id: '1', name: 'Artist' }] }, curPlaying: { resourceId: 'fm-track' } }, playingList: { curPlayingList: [{ id: 'fm-track', resourceId: 'fm-track' }] }, fmPlaying: { privateFm: { currentIndex: 0, fmTracks: [{ id: 'fm-track' }, { id: 'next' }, { id: 'later' }] } } };
  const progress = new Map([['fm-2', { playId: 'fm-2', positionMs: 4200, sampledAt: 900 }]]);
  const start = core.makeSnapshot(state, progress, 3, { id: 'stale', title: 'Stale' }, 1000);
  assert.equal(start.mode, 'playFm');
  assert.equal(start.phase, 'playing');
  assert.deepEqual(start.queue, { index: 0, total: 3, canGoNext: true, canGoPrevious: false });
  assert.deepEqual(start.context, { id: 'roam', title: '私人漫游' });
  assert.deepEqual(start.progress, { positionMs: 4200, sampledAt: 900 });
  state.fmPlaying.privateFm.currentIndex = 1; state.playing.playingState = 1;
  const later = core.makeSnapshot(state, progress, 4, null, 1100);
  assert.equal(later.phase, 'paused');
  assert.deepEqual(later.queue, { index: 1, total: 3, canGoNext: true, canGoPrevious: true });
  assert.equal(later.mode, 'playFm');
});

test('normalizes timed lyrics, paired translation, and pure-music placeholder', () => {
  const raw = { resourceTrackId: '7', displayType: 'lrc', lyricLines: [{ time: 5000, lyric: 'Second' }, { time: 0, lyric: 'First' }, { time: 9000, lyric: '   ' }], tlyricLines: [{ time: 0, lyric: '第一' }] };
  assert.deepEqual(core.normalizeLyrics(raw, '7'), { trackId: '7', instrumental: false, lines: [{ timeMs: 0, text: 'First', translation: '第一' }, { timeMs: 5000, text: 'Second', translation: '' }] });
  assert.equal(core.normalizeLyrics(raw, '8'), null, 'stale track lyrics must never be attached to a new song');
  const pure = core.normalizeLyrics({ resourceTrackId: '9', displayType: 'pure', lyricLines: [{ time: 5, lyric: '纯音乐，请欣赏' }] }, '9');
  assert.equal(pure.instrumental, true);
  assert.equal(pure.lines[0].text, '纯音乐，请欣赏');
  const missing = core.normalizeLyrics({ resourceTrackId: '10', lyricLines: [], isLyricFetchFailed: true }, '10');
  assert.equal(missing.instrumental, false, 'a failed fetch is not reported as an instrumental track');
  assert.deepEqual(missing.lines, []);
  const empty = core.normalizeLyrics({ resourceTrackId: '11', displayType: 'none', lyricLines: [] }, '11');
  assert.equal(empty.instrumental, false, 'an empty successful fetch is not proof of an instrumental track');
  assert.deepEqual(empty.lines, []);
});

test('normalizes native fractional-second lyric clocks and integer-second lyrics to milliseconds', () => {
  const native = core.normalizeLyrics({ resourceTrackId: '12', displayType: 'lrc', lyricLines: [{ time: 13.5, lyric: 'Line A' }, { time: 0, lyric: 'Intro' }, { time: 59.48, lyric: 'Line B' }], tlyricLines: [{ time: 13.5, lyric: '译文 A' }, { time: 59.48, lyric: '译文 B' }] }, '12');
  assert.deepEqual(native.lines, [{ timeMs: 0, text: 'Intro', translation: '' }, { timeMs: 13500, text: 'Line A', translation: '译文 A' }, { timeMs: 59480, text: 'Line B', translation: '译文 B' }]);
  const wholeSeconds = core.normalizeLyrics({ resourceTrackId: '13', lyricLines: [{ time: 12, lyric: 'Second line' }, { time: 0, lyric: 'First line' }] }, '13');
  assert.deepEqual(wholeSeconds.lines.map(line => line.timeMs), [0, 12000]);
});

test('errors expose only stable codes and safe messages', () => {
  assert.deepEqual(core.normalizeError(new core.BridgeError('NOOP', '可重试', true)), { code: 'NOOP', message: '可重试', retryable: true });
  const generic = core.normalizeError(new Error('private upstream detail'));
  assert.deepEqual(generic, { code: 'INTERNAL', message: '桥接操作失败，请查看网易云和 MiruPlay 的状态', retryable: true });
  assert.equal(JSON.stringify(generic).includes('private'), false);
});
