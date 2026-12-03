export type ResetKind = 'full' | 'banked' | 'other'
export interface ResetAnnouncement {
  id: string
  scheduledUtc: string
  probability: 'low' | 'medium' | 'high'
  kind: ResetKind
  messages: Record<string, Array<{ text: string; href?: string | null }>>
  execution: 'pending' | 'reported' | 'unconfirmed'
  placement: 'current' | 'history'
}
export interface ResetCard {
  announcement: ResetAnnouncement
  accounts: Array<{ name: string; displayName: string; state: 'received' | 'waiting' | 'ineligible' | 'unavailable'; observedAt: string | null }>
  archivedAt: string | null
  forced: boolean
}
export interface ResetBoard { current: ResetCard[]; history: ResetCard[] }

