import type { NetworkRequest, NetworkResponse } from './release-network-contract'
import { compatibilityUrl, resetAnnouncementsUrl, createUpdateRequest, discoverRelease } from './release-download'
import { readBounded } from './update-differential'

const port = process.parentPort
const request = createUpdateRequest()
if (!port) throw new Error('Update checks require an Electron utility process')

port.on('message', ({ data: message }: { data: NetworkRequest }) => {
  void (async () => {
    let response: NetworkResponse
    try {
      const data = message.kind === 'manifest' ?
        await discoverRelease(request, message.target, message.current) : await catalog(message.kind === 'resets' ? resetAnnouncementsUrl : compatibilityUrl, message.etag)
      response = { id: message.id, ok: true, data }
    } catch {
      response = { id: message.id, ok: false }
    }
    port.postMessage(response)
  })()
})

async function catalog(url: string, etag?: string) {
  const response = await request(url, etag && etag.length <= 512 ? { 'if-none-match': etag } : undefined)
  if (response.status === 304 && etag) return null
  if (response.status !== 200) {
    await response.body?.cancel().catch(() => undefined)
    throw new Error('Compatibility catalog could not be read')
  }
  return {
    catalog: new TextDecoder('utf-8', { fatal: true }).decode(await readBounded(response, 65_536)),
    etag: response.headers.get('etag') ?? undefined
  }
}
