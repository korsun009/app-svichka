import { createHash } from 'node:crypto'
import { createReadStream } from 'node:fs'
import { lstat, open, readFile } from 'node:fs/promises'
import { gunzipSync } from 'node:zlib'
import { MAX_MAP, type Asset, type UpdateAsset } from './update-manifest'

export const MAX_RANGE = 4 * 1024 ** 2
export const MAX_REQUESTS = 128
const MAX_BLOCKS = 65_536

interface Block { offset: number; size: number; checksum: string }
interface Operation { offset: number; size: number; source?: number }
export interface TransferProgress { mode: 'differential' | 'full'; written: number; total: number; network: number; reused: number }
export interface Baseline { installer: string; map: string; artifact: UpdateAsset }
export type UpdateRequest = (url: string, headers?: HeadersInit) => Promise<Response>

export function decodeBlockMap(bytes: Buffer, size: number): Block[] {
  if (bytes.length > MAX_MAP) throw new Error('Invalid block map size')
  const map = JSON.parse(gunzipSync(bytes, { maxOutputLength: 16 * 1024 ** 2 }).toString('utf8'))
  if (map?.version !== '2' || !Array.isArray(map.files) || map.files.length !== 1) throw new Error('Invalid block map')
  const file = map.files[0]
  if (file?.name !== 'file' || file.offset !== 0 || !Array.isArray(file.sizes) || !Array.isArray(file.checksums) ||
    !file.sizes.length || file.sizes.length > MAX_BLOCKS || file.sizes.length !== file.checksums.length) throw new Error('Invalid block map')
  let offset = 0
  const blocks = file.sizes.map((length: unknown, index: number): Block => {
    const checksum: unknown = file.checksums[index]
    if (typeof length !== 'number' || !Number.isSafeInteger(length) || length < 1 || length > MAX_RANGE ||
      typeof checksum !== 'string' || !/^[A-Za-z0-9+/]{20,88}={0,2}$/.test(checksum) || offset + length > size) {
      throw new Error('Invalid block bounds')
    }
    const block = { offset, size: length, checksum }
    offset += length
    return block
  })
  if (offset !== size) throw new Error('Block map does not cover the artifact')
  return blocks
}

export async function verifyFile(path: string, asset: Asset): Promise<void> {
  const stat = await lstat(path)
  if (!stat.isFile() || stat.isSymbolicLink() || stat.size !== asset.size) throw new Error('Update file size mismatch')
  const digest = createHash('sha256')
  for await (const chunk of createReadStream(path, { highWaterMark: 2 * 1024 ** 2 })) digest.update(chunk)
  if (digest.digest('hex') !== asset.sha256) throw new Error('Update file hash mismatch')
}

export async function readBlockMap(path: string, asset: Asset, size: number): Promise<Block[]> {
  if (asset.size > MAX_MAP) throw new Error('Invalid block map size')
  await verifyFile(path, asset)
  return decodeBlockMap(await readFile(path), size)
}

export function createBlockPlan(oldBlocks: Block[], newBlocks: Block[], enforceRangeCap = true) {
  const key = ({ size, checksum }: Block) => `${size}:${checksum}`
  const sources = new Map<string, number>()
  for (const block of oldBlocks) if (!sources.has(key(block))) sources.set(key(block), block.offset)
  const operations: Operation[] = []
  let downloaded = 0
  let reused = 0
  for (const block of newBlocks) {
    const source = sources.get(key(block))
    if (source === undefined) downloaded += block.size
    else reused += block.size
    const last = operations.at(-1)
    const contiguous = last?.source === undefined ? source === undefined : source === last.source + last.size
    if (last && contiguous && last.offset + last.size === block.offset && last.size + block.size <= MAX_RANGE) last.size += block.size
    else operations.push({ offset: block.offset, size: block.size, source })
  }
  const ranges = operations.filter(operation => operation.source === undefined).length
  if (!reused || downloaded >= 0.8 * (downloaded + reused) || (enforceRangeCap && ranges > MAX_REQUESTS)) {
    throw new Error('Differential update gives insufficient savings')
  }
  return { operations, downloaded, reused, ranges }
}

export async function readBounded(response: Response, max: number, onBytes?: (length: number) => void): Promise<Buffer> {
  if (!response.body) throw new Error('Update response has no body')
  const reader = response.body.getReader()
  const chunks: Uint8Array[] = []
  let size = 0
  try {
    for (;;) {
      const { value, done } = await reader.read()
      if (done) return Buffer.concat(chunks, size)
      onBytes?.(value.length)
      size += value.length
      if (size > max) throw new Error('Oversized update response')
      chunks.push(value)
    }
  } finally {
    await reader.cancel().catch(() => undefined)
    reader.releaseLock()
  }
}

export async function downloadRange(request: UpdateRequest, url: string, start: number, end: number, total: number, onBytes?: (length: number) => void): Promise<Buffer> {
  const size = end - start + 1
  if (![start, end, total].every(Number.isSafeInteger) || start < 0 || size < 1 || size > MAX_RANGE || end >= total) throw new Error('Invalid range')
  const response = await request(url, { range: `bytes=${start}-${end}`, 'accept-encoding': 'identity' })
  const encoding = response.headers.get('content-encoding')
  const length = response.headers.get('content-length')
  if (response.status !== 206 || response.headers.get('content-range') !== `bytes ${start}-${end}/${total}` ||
    (encoding !== null && encoding !== 'identity') || (length !== null && length !== String(size))) {
    await response.body?.cancel().catch(() => undefined)
    throw new Error('Invalid range response')
  }
  const bytes = await readBounded(response, size, onBytes)
  if (bytes.length !== size) throw new Error('Truncated range')
  return bytes
}

export async function reconstruct(
  request: UpdateRequest, url: string, baseline: Baseline, artifact: UpdateAsset, map: string,
  destination: string, progress: (progress: TransferProgress) => void, observeNetwork?: (length: number) => void
): Promise<void> {
  if (!baseline.artifact.blockMap || !artifact.blockMap) throw new Error('Missing differential base')
  await verifyFile(baseline.installer, baseline.artifact)
  const plan = createBlockPlan(
    await readBlockMap(baseline.map, baseline.artifact.blockMap, baseline.artifact.size),
    await readBlockMap(map, artifact.blockMap, artifact.size)
  )
  const source = await open(baseline.installer, 'r')
  const started = Date.now()
  try {
    const output = await open(destination, 'wx')
    let written = 0
    let network = 0
    let reused = 0
    try {
      const report = () => progress({ mode: 'differential', written, network, reused, total: artifact.size })
      report()
      for (const op of plan.operations) {
        if (Date.now() - started > 600_000) throw new Error('Differential download timed out')
        let bytes: Buffer
        if (op.source === undefined) {
          bytes = await downloadRange(request, url, op.offset, op.offset + op.size - 1, artifact.size, observeNetwork)
          network += bytes.length
        } else {
          bytes = Buffer.alloc(op.size)
          if ((await source.read(bytes, 0, bytes.length, op.source)).bytesRead !== bytes.length) throw new Error('Truncated update base')
          reused += bytes.length
        }
        let offset = 0
        while (offset < bytes.length) {
          const { bytesWritten } = await output.write(bytes, offset, bytes.length - offset, op.offset + offset)
          if (!bytesWritten) throw new Error('Update write stalled')
          offset += bytesWritten
        }
        written += bytes.length
        report()
      }
      await output.sync()
    } finally { await output.close() }
  } finally { await source.close() }
  await verifyFile(destination, artifact)
}
