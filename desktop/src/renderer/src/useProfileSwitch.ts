import { switchNotice } from '../../shared/switch-notice'
import { useEffect, useRef, useState } from 'react'
import type { ProfileSummary, RuntimeSummary, SwitchStatus } from '../../shared/contracts'
import type { NoticeContent } from './Notifications'
import { translateServiceMessage, type Translator } from './locales/i18n'
import type { PeerOutcome } from './PeersSettings'

export function useProfileSwitch(t: Translator, put: (id: string, content: NoticeContent) => void, refresh: () => Promise<unknown>) {
  const [active, setActive] = useState(false)
  const [starting, setStarting] = useState(false)
  const lock = useRef<string | null>(null)
  const pending = useRef(new Map<string, number | undefined>())
  const blocking = useRef(new Set<string>())
  const mounted = useRef(false)
  const translator = useRef(t)
  useEffect(() => { translator.current = t }, [t])

  useEffect(() => {
    mounted.current = true
    const operations = pending.current
    return () => {
      mounted.current = false
      for (const timer of operations.values()) window.clearTimeout(timer)
      operations.clear()
    }
  }, [])

  function watchPeers(operationId: string, name: string) {
    const timerId = 'peers:' + operationId
    const seen = new Map<string, PeerOutcome>()
    let failures = 0
    pending.current.set(timerId, undefined)
    async function poll() {
      try {
        const result = await window.codexSwitcher.invoke<{ id: string; label: string; outcome: PeerOutcome }[]>(
          'getPeerSwitchStatus', { operationId })
        if (!pending.current.has(timerId)) return
        if (!result.ok || !result.data?.length) throw new Error()
        failures = 0
        for (const row of result.data) {
          if (seen.get(row.id) === row.outcome) continue
          seen.set(row.id, row.outcome)
          const waiting = row.outcome === 'waiting'
          put(timerId + row.id, {
            message: row.label + ' · ' + translator.current(`peers.${row.outcome}`, { name }),
            tone: waiting ? 'working' : row.outcome === 'done' ? 'success' : row.outcome === 'uncertain' ? 'warning' : 'error',
            pinned: waiting
          })
        }
        if (result.data.every(row => row.outcome !== 'waiting')) {
          pending.current.delete(timerId)
          return
        }
      } catch {
        if (!pending.current.has(timerId)) return
        if (++failures >= 3) {
          const warning = { message: translator.current('peers.uncertain', { name }), tone: 'warning' as const }
          if (!seen.size) put(timerId, warning)
          for (const [id, outcome] of seen) if (outcome === 'waiting') put(timerId + id, warning)
          pending.current.delete(timerId)
          return
        }
      }
      pending.current.set(timerId, window.setTimeout(() => void poll(), 1000))
    }
    void poll()
  }

  async function activate(profile: ProfileSummary, runtime: RuntimeSummary, peerIds?: string[]) {
    if (lock.current !== null) return
    const id = crypto.randomUUID()
    lock.current = id
    pending.current.set(id, undefined)
    blocking.current.add(id)
    setStarting(true)
    setActive(true)
    const name = profile.displayName
    const resultKey = runtime.state === 'closed' ? 'profiles.opened' : profile.active ? 'profiles.restarted' : 'profiles.switched'

    function unlockStart() {
      if (lock.current !== id) return
      lock.current = null
      setStarting(false)
    }

    let firstReload: Promise<unknown> | undefined
    function syncProfile(final = false) {
      unlockStart()
      if (!firstReload) {
        firstReload = refresh().catch(() => null)
      }
      if (final) {
        void firstReload.then(result => {
          if (result === null && mounted.current) return refresh().catch(() => null)
        })
      }
    }
    function finish(content: NoticeContent) {
      pending.current.delete(id)
      blocking.current.delete(id)
      setActive(blocking.current.size > 0)
      put(id, content)
      syncProfile(true)
    }

    let recovering = false
    function renderStatus(status: SwitchStatus) {
      const content = switchNotice(status, name, resultKey, recovering, translator.current)
      if (!content.pinned) { finish(content); return }
      if (status.phase === 'observing' && blocking.current.delete(id)) setActive(blocking.current.size > 0)
      put(id, content)
      if (status.phase !== 'starting') {
        recovering = true
        syncProfile()
      }
    }

    put(id, { message: t('notifications.starting', { name }), tone: 'working', pinned: true })
    try {
      const result = await window.codexSwitcher.invoke<{ operationId: string }>('startProfileSwitch',
        peerIds?.length ? { name: profile.name, peerIds } : { name: profile.name })
      if (!pending.current.has(id)) return
      const operationId = result.data?.operationId
      if (!result.ok || !operationId) {
        finish({ message: result.error === 'switch.starting' ? t('notifications.startBusy') :
          [t('notifications.failed', { name }), translateServiceMessage(result.error ?? '', t)].filter(Boolean).join(' '), tone: 'error' })
        return
      }
      if (peerIds?.length) watchPeers(operationId, name)

      let failures = 0
      let previous = ''
      let previousTranslator = translator.current
      let detached = false
      async function poll() {
        try {
          const result = await window.codexSwitcher.invoke<SwitchStatus>('getSwitchStatus', { operationId })
          if (!pending.current.has(id)) return
          if (result.error === 'switch.unknownOperation') {
            finish({ message: translator.current('notifications.unknown', { name }), tone: 'warning' })
            return
          }
          if (!result.ok || !result.data) throw new Error()
          const signature = JSON.stringify(result.data)
          detached ||= result.data.phase === 'observing'
          if (signature !== previous || previousTranslator !== translator.current) renderStatus(result.data)
          previousTranslator = translator.current
          previous = signature
          failures = 0
        } catch {
          if (!pending.current.has(id)) return
          failures++
          if (failures === 3) {
            put(id, { message: translator.current('notifications.disconnected', { name }), tone: 'warning', pinned: true })
            previous = ''
            unlockStart()
          }
        }
        if (pending.current.has(id)) pending.current.set(id, window.setTimeout(() => void poll(), detached ? 5000 : failures >= 3 ? 2500 : 500))
      }
      await poll()
    } catch {
      if (pending.current.has(id)) finish({ message: t('notifications.failed', { name }), tone: 'error' })
    }
  }

  return { activate, starting, active }
}
