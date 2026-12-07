import { EventEmitter } from 'node:events'
import { beforeEach, expect, it, vi } from 'vitest'
import { ReleaseNetworkWorker } from '../../src/main/release-network'
import { utilityProcess } from 'electron'

vi.mock('electron', () => ({ utilityProcess: { fork: vi.fn() } }))

class Probe extends EventEmitter {
  postMessage = vi.fn()
  kill = vi.fn(() => { this.emit('exit') })
}

beforeEach(() => vi.clearAllMocks())

it('pairs independent release and catalog queries through one update process', async () => {
  const child = new Probe()
  vi.mocked(utilityProcess.fork).mockReturnValue(child as never)
  const worker = new ReleaseNetworkWorker('fixture-worker.js')
  const release = worker.discover({ arch: 'ia32', kind: 'msi' }, '3.1.0')
  const catalog = worker.readCatalog('"v1"')
  const releaseId = child.postMessage.mock.calls[0][0].id
  const catalogId = child.postMessage.mock.calls[1][0].id
  const resets = worker.readCatalog('"reset-revision"', 'resets')
  const resetId = child.postMessage.mock.calls[2][0].id
  expect(child.postMessage).toHaveBeenCalledWith({ kind: 'resets', id: resetId, etag: '"reset-revision"' })
  child.emit('message', { id: resetId, ok: true, data: null })
  expect(await resets).toBeNull()
  expect(child.postMessage).toHaveBeenCalledWith({ kind: 'catalog', id: catalogId, etag: '"v1"' })
  child.emit('message', { id: catalogId, ok: true, data: { catalog: '{}', etag: '"v2"' } })
  child.emit('message', { id: releaseId, ok: true, data: null })
  expect(utilityProcess.fork).toHaveBeenCalledOnce()
  expect(await catalog).toEqual({ catalog: '{}', etag: '"v2"' })
  expect(await release).toBeNull()
  worker.stop()
})

it('rejects outstanding operations on stop and opens only a new process after an exit', async () => {
  const first = new Probe()
  const second = new Probe()
  vi.mocked(utilityProcess.fork).mockReturnValueOnce(first as never).mockReturnValueOnce(second as never)
  const worker = new ReleaseNetworkWorker('fixture-worker.js')
  const failed = worker.readCatalog()
  worker.stop()
  await expect(failed).rejects.toThrow()
  expect(first.kill).toHaveBeenCalledOnce()
  const next = worker.readCatalog()
  first.emit('message', { id: 2, ok: true, data: 'expired' })
  second.emit('message', { id: 2, ok: true, data: null })
  expect(await next).toBeNull()
  worker.stop()
  expect(second.kill).toHaveBeenCalledOnce()
})
