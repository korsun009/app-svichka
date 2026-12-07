import { CatalogContentError, GithubUnavailable } from './github-catalog'
import { utilityProcess, type UtilityProcess } from 'electron'
import { fileURLToPath } from 'node:url'
import type { Candidate } from './release-download'
import type { InstallationTarget } from './update-manifest'
import type { CatalogResponse, NetworkRequest, NetworkResponse } from './release-network-contract'

type Query = NetworkRequest extends infer Request ? Request extends { id: number } ? Omit<Request, 'id'> : never : never
interface Pending {
  complete: (response: NetworkResponse) => void
  timer: ReturnType<typeof setTimeout>
}

export class ReleaseNetworkWorker {
  private child: UtilityProcess | undefined
  private serial = 0
  private pending = new Map<number, Pending>()

  constructor(private modulePath = fileURLToPath(new URL('./release-network-worker.js', import.meta.url))) {}

  discover(target: InstallationTarget, current: string): Promise<Candidate | null> {
    return this.query({ kind: 'manifest', target: { kind: target.kind, arch: target.arch }, current })
  }

  readCatalog(etag?: string, kind: 'catalog' | 'resets' = 'catalog'): Promise<CatalogResponse | null> {
    return this.query({ kind, etag })
  }

  private start(): UtilityProcess {
    if (this.child) return this.child
    const worker = utilityProcess.fork(this.modulePath, [], {
      serviceName: 'Svichka release checks', stdio: 'ignore'
    })
    this.child = worker
    worker.on('message', (reply: NetworkResponse) => {
      if (this.child !== worker || !reply || !Number.isSafeInteger(reply.id)) return
      const request = this.pending.get(reply.id)
      if (!request) return
      this.pending.delete(reply.id)
      clearTimeout(request.timer)
      request.complete(reply)
    })
    worker.once('exit', () => { if (this.child === worker) this.reset() })
    return worker
  }

  private async query<T extends Candidate | CatalogResponse>(request: Query): Promise<T | null> {
    const worker = this.start()
    const id = ++this.serial
    return new Promise((resolve, reject) => {
      const complete = (reply: NetworkResponse) => {
        if (reply.ok) resolve(reply.data as T | null)
        else if (reply.github === 'unavailable') reject(new GithubUnavailable('GitHub unavailable'))
        else if (reply.github === 'reachable') reject(new CatalogContentError('GitHub catalog could not be read'))
        else reject(new Error('Update checks unavailable'))
      }
      const timer = setTimeout(() => {
        if (this.child === worker) this.stop()
      }, 100_000)
      this.pending.set(id, { complete, timer })
      try { worker.postMessage({ ...request, id }) }
      catch { this.stop() }
    })
  }

  stop() {
    const old = this.child
    this.reset()
    old?.kill()
  }

  private reset() {
    this.child = undefined
    for (const [id, request] of this.pending) {
      clearTimeout(request.timer)
      request.complete({ id, ok: false })
    }
    this.pending.clear()
  }
}
