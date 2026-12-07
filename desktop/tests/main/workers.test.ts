import { EventEmitter } from 'node:events'
import { PassThrough } from 'node:stream'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { BackendClient } from '../../src/main/backend-client'
import { Workers } from '../../src/main/workers'

const processMock = vi.hoisted(() => ({ spawn: vi.fn() }))
vi.mock('node:child_process', () => ({ default: processMock, ...processMock }))

function setup(fixtures = false) {
  const children = new Map<string, { child: EventEmitter; stdin: PassThrough }>()
  processMock.spawn.mockImplementation((_executable, args: [string, string]) => {
    const stdin = new PassThrough()
    const child = Object.assign(new EventEmitter(), { stdin })
    children.set(args[1], { child, stdin })
    return child
  })
  const configuration = { realtimeChats: true, apiWorkerEnabled: true }
  const invoke = vi.fn(async () => ({ ok: true, data: { ...configuration } }))
  const backend = { executable: () => 'fixture.exe', invoke } as unknown as BackendClient
  return { workers: new Workers(backend, fixtures), children, configuration, invoke }
}

function spawnedModes() {
  return processMock.spawn.mock.calls.map(([, args]) => args[1])
}

beforeEach(() => {
  vi.useFakeTimers()
  processMock.spawn.mockReset()
})

afterEach(() => vi.useRealTimers())

it('restarts a crashed worker after its backoff without duplicating other workers', async () => {
  const { workers, children } = setup()
  workers.start()
  try {
    await vi.advanceTimersByTimeAsync(0)
    expect(spawnedModes()).toEqual(['runtime', 'usage', 'chat', 'managed-api'])

    children.get('chat')!.child.emit('error', new Error('fixture crash'))
    await vi.advanceTimersByTimeAsync(4_000)
    expect(spawnedModes()).toHaveLength(4)
    await vi.advanceTimersByTimeAsync(4_000)
    expect(spawnedModes()).toEqual(['runtime', 'usage', 'chat', 'managed-api', 'chat'])
  } finally {
    workers.dispose()
  }
  expect([...children.values()].every(({ stdin }) => stdin.writableEnded)).toBe(true)
})

it('stops optional workers on configuration changes and can re-enable them immediately after exit', async () => {
  const { workers, children, configuration } = setup()
  await workers.reconcile()
  configuration.realtimeChats = false
  configuration.apiWorkerEnabled = false
  await workers.reconcile()

  expect(children.get('chat')!.stdin.writableEnded).toBe(true)
  expect(children.get('managed-api')!.stdin.writableEnded).toBe(true)
  expect(children.get('runtime')!.stdin.writableEnded).toBe(false)
  children.get('chat')!.child.emit('exit', 0)
  children.get('managed-api')!.child.emit('exit', 0)
  configuration.realtimeChats = true
  configuration.apiWorkerEnabled = true
  await workers.reconcile()
  expect(spawnedModes()).toEqual(['runtime', 'usage', 'chat', 'managed-api', 'chat', 'managed-api'])
  workers.dispose()
})

it('suppresses network workers in fixtures and ignores configuration received after disposal', async () => {
  const { workers, children, invoke } = setup(true)
  let deliverConfiguration!: () => void
  invoke.mockImplementationOnce(() => new Promise(resolve => {
    deliverConfiguration = () => resolve({ ok: true, data: { realtimeChats: true, apiWorkerEnabled: true } })
  }))
  workers.start()
  expect(spawnedModes()).toEqual(['runtime'])

  workers.dispose()
  deliverConfiguration()
  await vi.advanceTimersByTimeAsync(20_000)
  expect(spawnedModes()).toEqual(['runtime'])
  expect(invoke).toHaveBeenCalledTimes(1)
  expect([...children.values()].every(({ stdin }) => stdin.writableEnded)).toBe(true)
})

it('does not start usage or chat workers even when fixture configuration enables them', async () => {
  const { workers } = setup(true)
  await workers.reconcile()
  expect(spawnedModes()).toEqual(['runtime', 'managed-api'])
  workers.dispose()
})

it('keeps one schedule and awaits the real worker exits at shutdown', async () => {
  const { workers, children, invoke } = setup()
  workers.start()
  workers.start()
  await vi.advanceTimersByTimeAsync(8_000)
  expect(invoke).toHaveBeenCalledTimes(3)
  expect(spawnedModes()).toEqual(['runtime', 'usage', 'chat', 'managed-api'])
  const stopped = workers.stop(1000)
  const completed = vi.fn()
  void stopped.then(completed)
  await vi.advanceTimersByTimeAsync(0)
  expect(completed).not.toHaveBeenCalled()
  for (const { child, stdin } of children.values()) {
    expect(stdin.writableEnded).toBe(true)
    child.emit('exit', 0)
  }
  await expect(stopped).resolves.toBe(true)
  await vi.advanceTimersByTimeAsync(20_000)
  expect(invoke).toHaveBeenCalledTimes(3)
})
