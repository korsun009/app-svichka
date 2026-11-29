import { spawn, type ChildProcess } from 'node:child_process'
import { existsSync } from 'node:fs'
import type { BackendClient } from './backend-client'

type WorkerMode = 'runtime' | 'chat' | 'usage' | 'logs' | 'managed-api'
interface WorkerConfiguration { realtimeChats: boolean; hasApiKeys: boolean }

export class Workers {
  private readonly children = new Map<WorkerMode, ChildProcess>()
  private readonly recentExit = new Map<WorkerMode, number>()
  private timer: NodeJS.Timeout | undefined
  private refreshing = false
  private disposed = false

  constructor(private readonly backend: BackendClient, private readonly fixtures: boolean) {}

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
    this.timer = setInterval(() => void this.reconcile(), 4_000)
    void this.reconcile()
  }

  async reconcile(): Promise<void> {
    if (this.disposed || this.refreshing) return
    this.refreshing = true
    try {
      this.ensure('runtime')
      this.ensure('logs')
      // The E2E test installation uses synthetic credentials and no actual network.
      if (!this.fixtures) this.ensure('usage')
      const response = await this.backend.invoke<WorkerConfiguration>('getWorkerConfiguration')
      if (this.disposed || !response.ok || !response.data) return
      if (response.data.realtimeChats && !this.fixtures) this.ensure('chat')
      else this.stop('chat')
      if (response.data.hasApiKeys) this.ensure('managed-api')
      else this.stop('managed-api')
    } catch {
      // Retry after a transient backend/startup failure.
    } finally {
      this.refreshing = false
    }
  }

  dispose(): void {
    this.disposed = true
    clearInterval(this.timer)
    for (const mode of this.children.keys()) this.stop(mode)
  }

  private ensure(mode: WorkerMode): void {
    if (this.children.has(mode) || Date.now() - (this.recentExit.get(mode) ?? 0) < 8_000) return
    const child = spawn(this.backend.executable(), ['--worker', mode], {
      windowsHide: true,
      stdio: ['pipe', 'ignore', 'ignore']
    })
    this.children.set(mode, child)
    child.stdin?.on('error', () => {})
    const exited = (): void => {
      if (this.children.get(mode) !== child) return
      const expected = child.stdin?.writableEnded
      this.children.delete(mode)
      if (expected) this.recentExit.delete(mode)
      else this.recentExit.set(mode, Date.now())
    }
    child.once('error', exited)
    child.once('exit', exited)
  }

  private stop(mode: WorkerMode): void {
    this.children.get(mode)?.stdin?.end()
  }
}
