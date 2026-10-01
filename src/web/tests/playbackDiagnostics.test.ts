import assert from 'node:assert/strict'
import test from 'node:test'
import Hls from 'hls.js'
import { capturePlayback } from '../src/playbackDiagnostics.ts'

test('diagnostics bound storage, capture real buffer and send only safe finite fields', async () => {
  const callbacks = new Map<string, Function>()
  const timers: Function[] = []
  const requests: any[] = []
  const listeners = new Map<string, Function>()
  const originalFetch = globalThis.fetch
  const originalWindow = globalThis.window
  globalThis.window = {
    setInterval: (callback: Function) => { timers.push(callback); return timers.length },
    clearInterval: () => {}, addEventListener: () => {}, removeEventListener: () => {},
  } as any
  globalThis.fetch = (async (_url: unknown, options: any) => {
    requests.push(JSON.parse(options.body)); return {} as Response
  }) as typeof fetch
  const video = {
    currentTime: 12, paused: false, readyState: 3,
    buffered: { length: 2, start: (i: number) => [0, 10][i], end: (i: number) => [5, 20][i] },
    getVideoPlaybackQuality: () => ({ droppedVideoFrames: 4, totalVideoFrames: 100 }),
    addEventListener: (event: string, callback: Function) => listeners.set(event, callback),
    removeEventListener: (event: string) => listeners.delete(event),
  } as unknown as HTMLVideoElement
  const hls = { config: { workerPath: '/assets/worker.js' },
    on: (event: string, callback: Function) => callbacks.set(event, callback) } as unknown as Hls
  try {
    const dispose = capturePlayback(hls, video, 1, 'session')
    for (let i = 0; i < 150; i++) callbacks.get(Hls.Events.ERROR)!('', {
      type: 'mediaError', details: 'bufferStalledError', fatal: false,
      frag: { sn: i, url: 'secret' }, error: new Error('secret'), response: { code: 500, url: 'secret' },
    })
    assert.equal(window.__lspPlaybackDiagnostics?.length, 120)
    timers[1]()
    assert.equal(requests[0].events.length, 30)
    assert.equal(requests[0].events[0].bufferAhead, 8)
    assert.equal(requests[0].events[0].droppedFrames, 4)
    assert.ok(!JSON.stringify(requests).includes('secret'))
    await Promise.resolve()
    callbacks.get(Hls.Events.LEVEL_PTS_UPDATED)!('', {
      frag: { sn: 20 }, type: 'audio', start: -0.021, end: 5, drift: -0.064,
    })
    callbacks.get(Hls.Events.LEVEL_PTS_UPDATED)!('', {
      frag: { sn: 20 }, type: 'video', start: 0, end: 5, drift: Number.NaN,
    })
    dispose()
    assert.equal(listeners.size, 0)
    assert.ok(requests.length >= 2)
    const timings = requests.at(-1).events.filter((e: any) => e.event === 'fragment-pts')
    assert.equal(timings.length, 2)
    assert.equal(timings[0].track, 'audio')
    assert.equal(timings[0].start, -0.021)
    assert.equal(timings[0].drift, -0.064)
    assert.equal(timings[1].track, 'video')
    assert.equal(timings[1].drift, undefined)
  } finally {
    globalThis.fetch = originalFetch
    globalThis.window = originalWindow
  }
})
