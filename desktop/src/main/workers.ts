import { spawn, type ChildProcess } from 'node:child_process'
import { existsSync } from 'node:fs'
import type { BackendClient } from './backend-client'

type WorkerMode = 'runtime' | 'chat' | 'usage' | 'managed-api'
interface WorkerConfiguration { openStudio?: boolean; realtimeChats: boolean; apiWorkerEnabled: boolean }
interface WorkerChild { process: ChildProcess; done: Promise<void>; stopping: boolean }

export class Workers {
  private readonly children = new Map<WorkerMode, WorkerChild>()
  private readonly nextAttempt = new Map<WorkerMode, number>()
  private readonly failures = new Map<WorkerMode, number>()
  private timer: NodeJS.Timeout | undefined
  private reconciliation: Promise<void> | undefined
  private reconcileAgain = false
  private paused = false

  constructor(private readonly backend: BackendClient, private readonly fixtures: boolean, private readonly openStudio?: () => void) {}

  async migrate(): Promise<void> {
    const executable = this.backend.executable()
    if (!existsSync(executable)) throw new Error('Desktop backend is missing.')
    await new Promise<void>((resolve, reject) => {
      const child = spawn(executable, ['--migrate-data'], { windowsHide: true, stdio: 'ignore' })
      const timer = setTimeout(() => {
        child.kill()
        reject(new Error('Data migration timed out.'))
      }, 120_000)
      child.once('error', (error) => { clearTimeout(timer); reject(error) })
      child.once('exit', (code) => {
        clearTimeout(timer)
        if (code === 0) resolve()
        else reject(new Error('The previous data could not be migrated.'))
      })
    })
  }

  start(): void {
    if (this.timer) return
    this.paused = false
    this.timer = setInterval(() => void this.reconcile(), 4_000)
    void this.reconcile()
  }

  reconcile(): Promise<void> {
    if (this.paused) return Promise.resolve()
    if (this.reconciliation) {
      this.reconcileAgain = true
      return this.reconciliation
    }
    this.reconciliation = this.refresh().finally(() => {
      this.reconciliation = undefined
      if (!this.paused && this.reconcileAgain) {
        this.reconcileAgain = false
        void this.reconcile()
      }
    })
    return this.reconciliation
  }

  private async refresh(): Promise<void> {
    try {
      this.ensure('runtime')
      // The E2E test installation uses synthetic credentials and no actual network.
      if (!this.fixtures) this.ensure('usage')
      const response = await this.backend.invoke<WorkerConfiguration>('getWorkerConfiguration')
      if (this.paused || !response.ok || !response.data) return
      if (response.data.openStudio) this.openStudio?.()
      if (response.data.realtimeChats && !this.fixtures) this.ensure('chat')
      else this.stopChild('chat')
      if (response.data.apiWorkerEnabled) this.ensure('managed-api')
      else this.stopChild('managed-api')
    } catch {
      // Retry after a transient backend/startup failure.
    }
  }

  async stop(timeout = 120_000): Promise<boolean> {
    this.dispose()
    const pending = [...this.children.values()].map(child => child.done)
    if (pending.length === 0) return true
    return new Promise(resolve => {
      const timer = setTimeout(() => resolve(false), timeout)
      void Promise.all(pending).then(() => { clearTimeout(timer); resolve(true) })
    })
  }

  dispose(): void {
    this.paused = true
    this.reconcileAgain = false
    clearInterval(this.timer)
    this.timer = undefined
    for (const mode of this.children.keys()) this.stopChild(mode)
  }

  private ensure(mode: WorkerMode): void {
    if (this.children.has(mode) || Date.now() < (this.nextAttempt.get(mode) ?? 0)) return
    const child = spawn(this.backend.executable(), ['--worker', mode], {
      windowsHide: true,
      stdio: ['pipe', 'ignore', 'ignore']
    })
    const started = Date.now()
    let exit!: () => void
    const worker: WorkerChild = {
      process: child,
      done: new Promise(resolve => { exit = resolve }),
      stopping: false
    }
    this.children.set(mode, worker)
    child.stdin?.on('error', () => {})
    const exited = (): void => {
      if (this.children.get(mode) !== worker) return
      this.children.delete(mode)
      if (worker.stopping) {
        this.failures.delete(mode)
        this.nextAttempt.delete(mode)
      } else {
        const failures = Date.now() - started >= 60_000 ? 1 : (this.failures.get(mode) ?? 0) + 1
        this.failures.set(mode, failures)
        this.nextAttempt.set(mode, Date.now() + Math.min(8_000 * 2 ** (failures - 1), 60_000))
      }
      exit()
    }
    child.once('error', exited)
    child.once('exit', exited)
  }

  private stopChild(mode: WorkerMode): void {
    const worker = this.children.get(mode)
    if (!worker || worker.stopping) return
    worker.stopping = true
    // EOF requests cooperative cancellation. Keep ownership until actual exit.
    worker.process.stdin?.end()
  }
}
