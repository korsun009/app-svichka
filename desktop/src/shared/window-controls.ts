export const windowControlChannel = 'switcher:window-control'
export const windowStateChannel = 'switcher:window-maximized'

export type WindowAction = 'minimize' | 'toggleMaximize' | 'close' | 'state'
export interface WindowControls {
  minimize(): Promise<void>
  toggleMaximize(): Promise<boolean>
  close(): Promise<void>
  isMaximized(): Promise<boolean>
  onMaximized(change: (maximized: boolean) => void): () => void
}
