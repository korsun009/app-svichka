import { expect, it, vi } from 'vitest'
import { CatalogContentError, fetchGithubCatalog, GithubUnavailable } from '../../src/main/github-catalog'

it('revalidates cached catalogs and accepts an unchanged response', async () => {
  const request = vi.fn(async () => new Response(null, { status: 304 }))
  await expect(fetchGithubCatalog(request, 'endpoint', '"version"')).resolves.toBeNull()
  expect(request).toHaveBeenCalledWith('endpoint', { 'if-none-match': '"version"' })
})

it('classifies connection failures, service errors and throttling as unavailable', async () => {
  for (const status of [429, 502, 503]) {
    await expect(fetchGithubCatalog(async () => new Response(null, {status}), 'endpoint')).rejects.toBeInstanceOf(GithubUnavailable)
  }
  await expect(fetchGithubCatalog(async () => { throw Error('DNS') }, 'endpoint')).rejects.toBeInstanceOf(GithubUnavailable)
})

it('rejects a 304 when no valid ETag was sent', async () => {
  const request = vi.fn(async () => new Response(null, {status: 304}))
  await expect(fetchGithubCatalog(request, 'endpoint', 'a'.repeat(513))).rejects.toBeInstanceOf(CatalogContentError)
  expect(request).toHaveBeenCalledWith('endpoint', undefined)
})

it('reports an interrupted body stream even after receiving the headers', async () => {
  const broken = new ReadableStream({ start(controller) { controller.error(new TypeError('terminated')) } })
  await expect(fetchGithubCatalog(async () => new Response(broken), 'endpoint')).rejects.toBeInstanceOf(GithubUnavailable)
})

it('distinguishes a missing or malformed catalog from an outage', async () => {
  for (const response of [new Response(null, {status: 404}), new Response(new Uint8Array([0xff]))]) {
    await expect(fetchGithubCatalog(async () => response, 'endpoint')).rejects.not.toBeInstanceOf(GithubUnavailable)
  }
})
