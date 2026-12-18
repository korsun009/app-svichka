import { createTranslator, type Translator } from '../renderer/src/locales/i18n'
import { randomUUID } from 'node:crypto'
import { spawn, type ChildProcessWithoutNullStreams } from 'node:child_process'
import { app } from 'electron'
import { existsSync } from 'node:fs'
import { join } from 'node:path'
import { createInterface } from 'node:readline'
import { isBackendCommand, type BackendCommand, type TransferCommand, type BridgeRequest, type BridgeResponse } from '../shared/contracts'
import { backendCommandTimeout } from '../shared/timeouts'
import { WORKER_EXECUTABLE } from '../shared/branding'

type InternalCommand = 'provisionIntegration' | 'getWorkerConfiguration' | 'exportLogs' | 'getDesktopState' | 'prepareDesktopShutdown'
  | 'importResetAnnouncements' | 'importCodexCompatibility' | 'getDismissedRelease' | 'dismissRelease' | 'getReleaseOffer' | 'saveReleaseOffer'

interface PendingRequest {
  resolve: (response: BridgeResponse) => void
  timeout: NodeJS.Timeout
}

export class BackendClient {
  private child: ChildProcessWithoutNullStreams | null = null
  private readonly pending = new Map<string, PendingRequest>()
  private disposed = false
  private paused = false

  constructor(private readonly translate: Translator = createTranslator('en')) {}

  get canAdmitRequests(): boolean {
    return !this.disposed && !this.paused
  }

  pause(): void {
    this.paused = true
  }

  resume(): void {
    this.paused = false
  }

  async prepareShutdown(): Promise<BridgeResponse<{ pendingProfileLogin: boolean }>> {
    return this.request('prepareDesktopShutdown', undefined)
  }

  async shutdown(timeout = 180_000): Promise<boolean> {
    this.pause()
    const child = this.child
    if (!child) return true
    return new Promise(resolve => {
      const finish = (success: boolean) => {
        clearTimeout(deadline)
        child.removeListener('exit', exited)
        child.removeListener('error', failed)
        resolve(success)
      }
      const exited = () => finish(true)
      const failed = () => finish(false)
      const deadline = setTimeout(failed, timeout)
      child.once('exit', exited)
      child.once('error', failed)
      child.stdin.end()
    })
  }

  async invoke<T>(command: BackendCommand | TransferCommand | InternalCommand, payload?: unknown): Promise<BridgeResponse<T>> {
    if (this.disposed) throw new Error(this.translate('backendTransport.disposed'))
    if (this.paused) throw new Error(this.translate('backendTransport.closing'))
    return this.request(command, payload)
  }

  private async request<T>(command: BackendCommand | TransferCommand | InternalCommand, payload: unknown): Promise<BridgeResponse<T>> {
    this.ensureStarted()
    const id = randomUUID()
    const request: Omit<BridgeRequest, 'command'> & { command: typeof command } = { id, command, payload }

    return await new Promise<BridgeResponse<T>>((resolve) => {
      const timeout = setTimeout(() => {
        this.pending.delete(id)
        resolve({ id, ok: false, data: null, error: this.translate('backendTransport.timeout') })
      }, command === 'prepareDesktopShutdown' ? 180_000
        : command === 'exportProfiles' || command === 'importProfiles' ? 120_000
        : isBackendCommand(command) ? backendCommandTimeout(command) : 30_000)

      this.pending.set(id, { resolve: resolve as (response: BridgeResponse) => void, timeout })
      if (this.child?.stdin.writableEnded || this.child?.stdin.destroyed) {
        this.pending.delete(id)
        clearTimeout(timeout)
        resolve({ id, ok: false, data: null, error: this.translate('backendTransport.draining') })
        return
      }
      this.child?.stdin.write(`${JSON.stringify(request)}\n`)
    })
  }

  dispose(): void {
    this.disposed = true
    this.failPending(this.translate('backendTransport.stopped'))
    this.child?.stdin.end()
    this.child = null
  }

  private ensureStarted(): void {
    if (this.disposed) {
      throw new Error(this.translate('backendTransport.disposed'))
    }
    if (this.child && !this.child.killed) {
      return
    }

    const executable = this.executable()
    if (!existsSync(executable)) {
      throw new Error(this.translate('backendTransport.missing'))
    }

    const child = spawn(executable, ['--desktop-bridge'], {
      windowsHide: true,
      stdio: ['pipe', 'pipe', 'pipe']
    })

    this.child = child
    child.stdin.on('error', () => { if (this.child === child) this.failPending(this.translate('backendTransport.inputClosed')) })
    child.stdin.setDefaultEncoding('utf8')
    child.stdout.setEncoding('utf8')
    const lines = createInterface({ input: child.stdout })
    lines.on('line', (line) => this.handleLine(line))
    child.stderr.resume()
    child.once('exit', () => this.handleExit(child))
    child.once('error', () => this.handleExit(child))
  }

  private handleLine(line: string): void {
    if (line.length > 32 * 1024 * 1024) {
      return
    }

    let response: BridgeResponse
    try {
      response = JSON.parse(line) as BridgeResponse
    } catch {
      return
    }

    if (!response || typeof response.id !== 'string' || typeof response.ok !== 'boolean') {
      return
    }

    const pending = this.pending.get(response.id)
    if (!pending) {
      return
    }
    clearTimeout(pending.timeout)
    this.pending.delete(response.id)
    pending.resolve(response)
  }

  private handleExit(child: ChildProcessWithoutNullStreams): void {
    if (this.child !== child) return
    this.child = null
    this.failPending(this.translate('backendTransport.exited'))
  }

  private failPending(error: string): void {
    for (const [id, pending] of this.pending) {
      clearTimeout(pending.timeout)
      pending.resolve({ id, ok: false, data: null, error })
    }
    this.pending.clear()
  }

  executable(): string {
    const override = process.env.CODEX_SWITCHER_BACKEND
    if (!app.isPackaged && override) {
      return override
    }
    return join(process.resourcesPath, 'backend', WORKER_EXECUTABLE)
  }
}
