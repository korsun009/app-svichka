import type { UpdateRequest } from './update-differential'
import { readBounded } from './update-differential'

export class GithubUnavailable extends Error {}
export class CatalogContentError extends Error {}

export async function githubResponse(request: UpdateRequest, url: string, headers?: HeadersInit): Promise<Response> {
  let response: Response
  try {
    response = await request(url, headers)
  } catch {
    throw new GithubUnavailable('GitHub did not respond')
  }
  if (response.status >= 500 || response.status === 429) {
    await response.body?.cancel().catch(() => undefined)
    throw new GithubUnavailable('GitHub temporarily unavailable')
  }
  return response
}

export async function fetchGithubCatalog(request: UpdateRequest, url: string, etag?: string) {
  const validator = etag && etag.length <= 512 ? etag : undefined
  const response = await githubResponse(request, url, validator ? { 'if-none-match': validator } : undefined)
  if (response.status === 304 && validator) return null
  if (response.status !== 200) {
    await response.body?.cancel().catch(() => undefined)
    throw new CatalogContentError('GitHub catalog returned ' + response.status)
  }
  let bytes: Buffer
  try {
    bytes = await readBounded(response, 65_536)
  } catch (error) {
    if (error instanceof TypeError || (error instanceof Error && ['AbortError', 'TimeoutError'].includes(error.name))) {
      throw new GithubUnavailable('GitHub download was interrupted')
    }
    throw new CatalogContentError('Invalid GitHub catalog length')
  }
  try {
    return { catalog: new TextDecoder('utf-8', { fatal: true }).decode(bytes), etag: response.headers.get('etag') ?? undefined }
  } catch {
    throw new CatalogContentError('Invalid UTF-8 in GitHub catalog')
  }
}
