export const noticeKinds = ['updates', 'switches', 'resets'] as const
export type NoticeKind = (typeof noticeKinds)[number]
export type NoticePreferences = Record<NoticeKind, boolean>
export const defaultNoticePreferences: NoticePreferences = { updates: true, switches: true, resets: true }
export interface NoticeSettingsApi {
  get(): Promise<NoticePreferences>
  set(kind: NoticeKind, enabled: boolean): Promise<NoticePreferences>
  onOpenReset(callback: (id: string) => void): () => void
}
