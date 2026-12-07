import type { Candidate } from './release-download'
import type { InstallationTarget } from './update-manifest'

export type NetworkRequest =
  | { id: number; kind: 'manifest'; target: InstallationTarget; current: string }
  | { id: number; kind: 'catalog' | 'resets'; etag?: string }

export type NetworkResponse =
  | { id: number; ok: true; data: Candidate | CatalogResponse | null }
  | { id: number; ok: false; github?: 'unavailable' | 'reachable' }

export interface CatalogResponse { catalog: string; etag?: string }
