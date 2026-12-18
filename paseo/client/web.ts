import { Platform } from 'react-native'

// Browser-only capabilities. React Native hosts never touch DOM globals.
type Stream = { getTracks(): { stop(): void }[] }
type Chunk = { size: number; arrayBuffer(): Promise<ArrayBuffer> }
type Recorder = {
  ondataavailable: (event: { data: Chunk }) => void
  onstop: () => void
  onerror: () => void
  state: string
  start(interval: number): void
  stop(): void
}
type Browser = {
  navigator?: { mediaDevices?: { getUserMedia(options: { audio: true }): Promise<Stream> } }
  MediaRecorder?: { new (s: Stream, options: { mimeType: string }): Recorder; isTypeSupported(mime: string): boolean }
  btoa: (data: string) => string
}
export type Recording = { cancel(): void; stop(): Promise<string> }
const mime = 'audio/webm'
export function supportsRecording() {
  if (Platform.OS !== 'web') return false
  const browser = globalThis as unknown as Browser
  return Boolean(browser.navigator?.mediaDevices?.getUserMedia && browser.MediaRecorder?.isTypeSupported(mime))
}

export async function begin(onError: (key: 'file' | 'mic') => void): Promise<Recording> {
  if (!supportsRecording()) throw new Error('mic')
  const browser = globalThis as unknown as Browser
  const stream = await browser.navigator!.mediaDevices!.getUserMedia({ audio: true })
  const release = () => stream.getTracks().forEach((track) => track.stop())
  try {
    const recorder = new browser.MediaRecorder!(stream, { mimeType: mime })
    const parts: Chunk[] = []
    let size = 0,
      cancelled = false
    const ended = new Promise<void>((resolve) => {
      recorder.onstop = () => {
        release()
        resolve()
      }
    })
    function cancel() {
      cancelled = true
      parts.length = 0
      if (recorder.state !== 'inactive') recorder.stop()
      release()
    }
    recorder.onerror = () => {
      cancel()
      onError('mic')
    }
    recorder.ondataavailable = ({ data }) => {
      if (cancelled) return
      size += data.size
      if (size > 8 * 1024 * 1024) {
        cancel()
        onError('file')
      } else parts.push(data)
    }
    recorder.start(500)
    return {
      cancel,
      async stop() {
        if (recorder.state !== 'inactive') recorder.stop()
        await ended
        if (cancelled || !size) throw new Error('file')
        const chunks: string[] = []
        for (const part of parts) {
          const bytes = new Uint8Array(await part.arrayBuffer())
          for (let i = 0; i < bytes.length; i += 8192) chunks.push(String.fromCharCode(...bytes.subarray(i, i + 8192)))
        }
        parts.length = 0
        return browser.btoa(chunks.join(''))
      }
    }
  } catch {
    release()
    throw new Error('mic')
  }
}
