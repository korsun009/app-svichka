import { EventEmitter } from 'node:events'
import { PassThrough } from 'node:stream'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { BackendClient } from '../../src/main/backend-client'

const mocks = vi.hoisted(() => ({ spawn: vi.fn(), existsSync: vi.fn(() => true) }))
vi.mock('node:child_process', () => ({ default: { spawn: mocks.spawn }, spawn: mocks.spawn }))
vi.mock('node:fs', () => ({ default: { existsSync: mocks.existsSync }, existsSync: mocks.existsSync }))
vi.mock('electron', () => ({ app: { isPackaged: false } }))

function fixtureProcess() {
  const child = Object.assign(new EventEmitter(), {
    stdin: new PassThrough(),
    stdout: new PassThrough(),
    stderr: new PassThrough()
  })
  const requests: { id: string; command: string; payload?: unknown }[] = []
  child.stdin.on('data', (line: Buffer) => requests.push(JSON.parse(line.toString('utf8'))))
  return {
    child,
    requests,
    respond(index: number, data: unknown) {
      child.stdout.write(JSON.stringify({ id: requests[index].id, ok: true, data, error: null }) + '\n')
    }
  }
}

let client: BackendClient

beforeEach(() => {
  vi.useFakeTimers()
  mocks.spawn.mockReset()
  client = new BackendClient()
  vi.spyOn(client, 'executable').mockReturnValue('fixture.exe')
})

afterEach(() => {
  client.dispose()
  vi.useRealTimers()
})

it('correlates out-of-order responses and ignores invalid or unrelated bridge output', async () => {
  const fixture = fixtureProcess()
  mocks.spawn.mockReturnValueOnce(fixture.child)
  const first = client.invoke('setTheme', { theme: 'dark' })
  const second = client.invoke('getLimits')
  expect(mocks.spawn).toHaveBeenCalledOnce()
  expect(fixture.requests).toEqual([
    { id: expect.any(String), command: 'setTheme', payload: { theme: 'dark' } },
    { id: expect.any(String), command: 'getLimits' }
  ])
  expect(fixture.requests[0].id).not.toBe(fixture.requests[1].id)

  const firstResolved = vi.fn()
  void first.then(firstResolved)
  fixture.child.stdout.write('broken line\n{"id":"unrelated","ok":true}\n')
  fixture.respond(1, [])
  await expect(second).resolves.toMatchObject({ ok: true, data: [] })
  expect(firstResolved).not.toHaveBeenCalled()
  fixture.respond(0, { theme: 'dark' })
  await expect(first).resolves.toMatchObject({ ok: true, data: { theme: 'dark' } })
})

it('fails outstanding requests after process exit, starts a fresh process, and clears it on disposal', async () => {
  const first = fixtureProcess()
  const second = fixtureProcess()
  mocks.spawn.mockReturnValueOnce(first.child).mockReturnValueOnce(second.child)
  const read = client.invoke('getRuntime')
  const write = client.invoke('setTheme', { theme: 'dark' })
  first.child.emit('exit', 1)
  const error = { ok: false, data: null, error: 'Desktop backend exited unexpectedly.' }
  await expect(read).resolves.toMatchObject(error)
  await expect(write).resolves.toMatchObject(error)

  const retry = client.invoke('getRuntime')
  first.child.emit('error', new Error('stale process'))
  second.respond(0, { state: 'closed' })
  await expect(retry).resolves.toMatchObject({ ok: true, data: { state: 'closed' } })

  const pending = client.invoke('getRuntime')
  client.dispose()
  await expect(pending).resolves.toMatchObject({ ok: false, error: 'Desktop backend stopped.' })
  expect(second.child.stdin.writableEnded).toBe(true)
  await expect(client.invoke('getRuntime')).rejects.toThrow('Desktop backend is disposed.')
  expect(mocks.spawn).toHaveBeenCalledTimes(2)
})

it('stops admitting requests during shutdown and waits for the existing bridge to exit', async () => {
  const fixture = fixtureProcess()
  mocks.spawn.mockReturnValueOnce(fixture.child)
  const accepted = client.invoke('setTheme', { theme: 'dark' })
  client.pause()
  await expect(client.invoke('startProfileSwitch')).rejects.toThrow('The app is closing.')
  expect(fixture.requests).toHaveLength(1)
  fixture.respond(0, { theme: 'dark' })
  await expect(accepted).resolves.toMatchObject({ ok: true })
  const closing = client.shutdown()
  expect(fixture.child.stdin.writableEnded).toBe(true)
  const settled = vi.fn()
  void closing.then(settled)
  await Promise.resolve()
  expect(settled).not.toHaveBeenCalled()
  fixture.child.emit('exit', 0)
  await expect(closing).resolves.toBe(true)
})
