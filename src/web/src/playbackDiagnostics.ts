import Hls from 'hls.js'

type Diagnostic = { at: number; event: string; [key: string]: unknown }
declare global {
  interface Window { __lspPlaybackDiagnostics?: Diagnostic[] }
}

// A small in-memory capture for support. Never include media URLs, paths or raw errors.
export function capturePlayback(hls: Hls, video: HTMLVideoElement, mediaFileId: number, session: string) {
  const entries: Diagnostic[] = []
  const pending: Record<string, unknown>[] = []
  let sending = false
  const flush = (keepalive = false) => {
    if (!pending.length || (sending && !keepalive)) return
    const events = pending.splice(0, 30)
    sending = true
    void fetch(`/api/stream/${mediaFileId}/diagnostics?session=${encodeURIComponent(session)}`, {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ events }), keepalive,
    }).catch(() => undefined).finally(() => { sending = false })
  }
  window.__lspPlaybackDiagnostics = entries
  const round = (value: number) => Number.isFinite(value) ? Math.round(value * 1000) / 1000 : null
  const record = (event: string, fields: Record<string, unknown> = {}) => {
    const buffered = Array.from({ length: Math.min(video.buffered.length, 8) }, (_, i) =>
      [round(video.buffered.start(i)), round(video.buffered.end(i))])
    const quality = video.getVideoPlaybackQuality?.()
    entries.push({ at: Date.now(), event, position: round(video.currentTime), paused: video.paused,
      readyState: video.readyState, buffered, droppedFrames: quality?.droppedVideoFrames,
      totalFrames: quality?.totalVideoFrames, ...fields })
    if (entries.length > 120) entries.splice(0, entries.length - 120)
    let bufferAhead = 0
    for (let i = 0; i < video.buffered.length; i++) {
      if (video.buffered.start(i) <= video.currentTime && video.buffered.end(i) > video.currentTime)
        bufferAhead = video.buffered.end(i) - video.currentTime
    }
    const finite = (value: unknown) => typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : undefined
    const signedFinite = (value: unknown) => typeof value === 'number' && Number.isFinite(value) ? value : undefined
    pending.push({ atMs: Date.now(), event, details: fields.details,
      position: finite(video.currentTime) ?? 0, bufferAhead,
      droppedFrames: finite(quality?.droppedVideoFrames), fragment: finite(fields.fragment),
      loadMs: finite(fields.loadMs), fatal: fields.fatal,
      track: fields.track === 'audio' || fields.track === 'video' ? fields.track : undefined,
      start: signedFinite(fields.start), end: signedFinite(fields.end), drift: signedFinite(fields.drift) })
    // Keep the newest batch, so a fatal event is never hidden behind a retry storm.
    if (pending.length > 30) pending.splice(0, pending.length - 30)
    if (fields.fatal) flush(true)
  }
  hls.on(Hls.Events.ERROR, (_, data) => record('hls-error', {
    type: data.type, details: data.details, fatal: data.fatal,
    fragment: data.frag?.sn, status: data.response?.code,
  }))
  hls.on(Hls.Events.FRAG_BUFFERED, (_, { frag, stats }) => record('fragment-buffered', {
    fragment: frag.sn, start: round(frag.start), duration: round(frag.duration),
    firstByteMs: round(stats.loading.first - stats.loading.start),
    loadMs: round(stats.loading.end - stats.loading.start),
    parseMs: round(stats.parsing.end - stats.parsing.start),
    appendMs: round(stats.buffering.end - stats.buffering.start),
  }))
  hls.on(Hls.Events.LEVEL_PTS_UPDATED, (_, data) => record('fragment-pts', {
    fragment: data.frag.sn, track: data.type, start: round(data.start), end: round(data.end),
    drift: round(data.drift),
  }))
  hls.on(Hls.Events.FPS_DROP, (_, data) => record('fps-drop', {
    dropped: data.currentDropped, decoded: data.currentDecoded,
  }))
  const onWaiting = () => record('waiting')
  const onPlaying = () => record('playing')
  const onSeeking = () => record('seeking')
  video.addEventListener('waiting', onWaiting)
  video.addEventListener('playing', onPlaying)
  video.addEventListener('seeking', onSeeking)
  const timer = window.setInterval(() => record('sample'), 10000)
  const flushTimer = window.setInterval(() => flush(), 15000)
  const onPageHide = () => flush(true)
  window.addEventListener('pagehide', onPageHide)
  record('attached', { workerConfigured: !!hls.config.workerPath })
  return () => {
    window.clearInterval(timer)
    window.clearInterval(flushTimer)
    window.removeEventListener('pagehide', onPageHide)
    video.removeEventListener('waiting', onWaiting)
    video.removeEventListener('playing', onPlaying)
    video.removeEventListener('seeking', onSeeking)
    record('detached')
    flush(true)
  }
}
