import type { NetworkRequest, NetworkResponse } from './release-network-contract'
import { compatibilityUrl, resetAnnouncementsUrl, createUpdateRequest, discoverRelease } from './release-download'
import { CatalogContentError, fetchGithubCatalog, GithubUnavailable, githubResponse } from './github-catalog'

const port = process.parentPort
const request = createUpdateRequest()
if (!port) throw new Error('Update checks require an Electron utility process')

port.on('message', ({ data: message }: { data: NetworkRequest }) => {
  void (async () => {
    let response: NetworkResponse
    let releaseReached = false
    try {
      const data = message.kind === 'manifest' ?
        await discoverRelease(async (url, headers) => {
          const result = await githubResponse(request, url, headers)
          releaseReached = true
          return result
        }, message.target, message.current) :
        await fetchGithubCatalog(request, message.kind === 'resets' ? resetAnnouncementsUrl : compatibilityUrl, message.etag)
      response = { id: message.id, ok: true, data }
    } catch (error) {
      response = { id: message.id, ok: false, github: error instanceof GithubUnavailable ? 'unavailable' : releaseReached || error instanceof CatalogContentError ? 'reachable' : undefined }
    }
    port.postMessage(response)
  })()
})
