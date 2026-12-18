import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Archive, Cable, CircleGauge, ExternalLink, FolderOpen, WandSparkles, Settings, UsersRound } from 'lucide-react'
import { setAppTimeZone } from './time-zone'
import { Welcome } from './Welcome'
import { TitleBar } from './TitleBar'
import { LanguageContext } from './VersionStamp'
import type { BootstrapData, ProfileLimits, ProfileSummary, RuntimeSummary } from '../../shared/contracts'
import { StudioPage } from './StudioPage'
import { ApiPage } from './ApiPage'
import { BackupsPage } from './BackupsPage'
import { LimitsPage } from './LimitsPage'
import { ProfilesPage } from './ProfilesPage'
import { SettingsPage } from './SettingsPage'
import { createTranslator, type Translator } from './locales/i18n'
import { ErrorMessage, HelpPopover, PageHeader, Pending, readBridge, useBridgeActions, useBridgeQuery } from './ui'

import { NotificationStack, useNotifications } from './Notifications'
import { useProfileSwitch } from './useProfileSwitch'
import { useResetNotices } from './useResetNotices'
import { useReleaseControls } from './release-controls'

const navigation = [
  { id: 'accounts', label: 'nav.accounts', icon: UsersRound },
  { id: 'limits', label: 'nav.limits', icon: CircleGauge },
  { id: 'studio', label: 'nav.studio', icon: WandSparkles },
  { id: 'api', label: 'nav.api', icon: Cable },
  { id: 'backups', label: 'nav.archive', icon: Archive },
  { id: 'settings', label: 'nav.settings', icon: Settings }
] as const

const closedRuntime: RuntimeSummary = { state: 'closed', version: null, verified: false }
const runtimeLabels = { running: 'runtime.running', closed: 'runtime.closed', updating: 'runtime.updating' } as const

export default function App() {
  const [page, setPage] = useState<(typeof navigation)[number]['id']>('accounts')
  const [data, setData] = useState<BootstrapData | null>(null)
  const [loading, setLoading] = useState(true)
  const [startupError, setStartupError] = useState<string | null>(null)
  const refreshId = useRef(0)
  const startupConfirmed = useRef(false)
  const workspace = useRef<HTMLElement>(null)
  setAppTimeZone(data?.settings.timeZone)
  const language = data?.settings.language ?? 'ru'
  const theme = data?.settings.theme ?? 'system'
  const t = useMemo(() => createTranslator(language), [language])
  const notifications = useNotifications(data?.settings.notificationSeconds)
  const [resetTarget,setResetTarget] = useState<string|null>(null)
  useEffect(()=>window.codexSwitcher.desktopNotices?.onOpenReset(id=>{setPage('limits');setResetTarget(id)}),[])
  useEffect(()=>{if(page==='limits'&&data&&resetTarget){
    window.dispatchEvent(new CustomEvent('svichka:open-reset',{detail:resetTarget}));setResetTarget(null)
  }},[page,data,resetTarget])
  const openReset=useCallback((id:string)=>{setPage('limits');setResetTarget(id)},[])
  useResetNotices(Boolean(data?.diagnostics.codexHome),language,t,notifications.put,notifications.dismiss,openReset)
  const release = useReleaseControls(notifications, t)
  const bridgeActions = useBridgeActions(t, notifications.notify)

  const refresh = useCallback(async () => {
    const id = ++refreshId.current
    try {
      const next = await readBridge<BootstrapData>('bootstrap')
      if (id === refreshId.current) {
        setData(next)
        setStartupError(null)
      }
      return next
    } catch (reason) {
      if (id === refreshId.current) setStartupError(reason instanceof Error ? reason.message : '')
      return null
    } finally {
      if (id === refreshId.current) setLoading(false)
    }
  }, [])

  useEffect(() => {
    void refresh()
    return () => { ++refreshId.current }
  }, [refresh])

  useEffect(() => {
    const confirm = window.codexSwitcher.confirmStartup
    if (!confirm || startupConfirmed.current || loading || startupError !== null || !data) return
    startupConfirmed.current = true
    void confirm().catch(() => {})
  }, [loading, startupError, data])

  const profileSwitch = useProfileSwitch(t, notifications.put, refresh)
  const actions = { ...bridgeActions, busy: bridgeActions.busy || profileSwitch.active }
  const hasHome = Boolean(data?.diagnostics.codexHome)
  const limitsQuery = useBridgeQuery<ProfileLimits[]>('getLimits', 5_000, hasHome ? data?.limits : null)
  const limits = limitsQuery.data ?? data?.limits ?? []
  useEffect(() => {
    if (!hasHome || bridgeActions.busy || profileSwitch.starting) return
    let alive = true
    let checking = false

    async function poll() {
      if (checking) return
      const id = refreshId.current
      checking = true
      try {
        const [runtime, profiles] = await Promise.allSettled([readBridge<RuntimeSummary>('getRuntime'), readBridge<ProfileSummary[]>('listProfiles')])
        if (!alive || id !== refreshId.current) return
        setData(current => {
          if (!current) return current
          return {
            ...current,
            runtime: runtime.status === 'fulfilled' && Object.hasOwn(runtimeLabels, runtime.value.state) ? runtime.value : current.runtime,
            profiles: profiles.status === 'fulfilled' && Array.isArray(profiles.value) ? profiles.value : current.profiles
          }
        })
      } finally {
        checking = false
      }
    }

    const timer = window.setInterval(() => { void poll() }, 4_000)
    return () => { alive = false; window.clearInterval(timer) }
  }, [hasHome, bridgeActions.busy, profileSwitch.starting])

  useEffect(() => {
    const root = document.documentElement
    root.lang = language === 'zh' ? 'zh-CN' : language
    const preference = window.matchMedia?.('(prefers-color-scheme: light)')
    function applyTheme() {
      root.dataset.theme = theme === 'system' ? (preference?.matches ? 'light' : 'dark') : theme
    }
    applyTheme()
    preference?.addEventListener?.('change', applyTheme)
    return () => preference?.removeEventListener?.('change', applyTheme)
  }, [language, theme])

  async function chooseCodexHome() {
    if (data?.settings.pendingProfileLogin) return
    try {
      const path = await window.codexSwitcher.selectCodexHome(t('firstRun.chooseFolder'))
      if (path && await actions.run('setCodexHome', { path }, t('settings.codexHomeUpdated'))) await refresh()
    } catch {
      actions.fail(t('common.operationFailed'))
    }
  }

  const updateSettings = useCallback((values: Partial<BootstrapData['settings']>) => {
    setData(current => current && { ...current, settings: { ...current.settings, ...values } })
  }, [])

  const runtime = data?.runtime ?? (data?.diagnostics.codexShells ? { ...closedRuntime, state: 'running' as const } : closedRuntime)
  const active = data?.profiles.find(profile => profile.active)
  const runtimeReady = Boolean(data)

  return <LanguageContext.Provider value={language}><div className="app-shell">
    <Welcome ready={Boolean(data)} upgrade={Boolean(data?.profiles.length)} t={t}/>
    <TitleBar t={t} />
    <aside className="sidebar">
      <nav aria-label={t('nav.ariaLabel')}>
        {navigation.map(({ id, label, icon: Icon }) => <button key={id}
          aria-current={page === id ? 'page' : undefined} disabled={!hasHome || bridgeActions.busy}
          className={'nav-item' + (page === id ? ' is-active' : '')}
          onClick={() => { actions.reset(); setPage(id); workspace.current?.scrollTo?.(0, 0) }}>
          <Icon size={17} strokeWidth={1.85} /><span>{t(label)}</span>
        </button>)}
      </nav>
      <div className="sidebar__footer">
        <RuntimeCard runtime={runtime} ready={runtimeReady} profile={active?.displayName} t={t} onIssues={async () => {
          try {
            await window.codexSwitcher.openCompatibilityIssues()
          } catch {
            actions.fail(t('common.operationFailed'))
          }
        }} />
      </div>
    </aside>

    <main ref={workspace} className="workspace" aria-busy={loading || actions.busy}>
      <div className="workspace-feedback">
        {startupError !== null && <ErrorMessage t={t} retry={() => void refresh()}>
          {startupError || t('common.backendUnavailable')}
        </ErrorMessage>}
      </div>
      {loading && <Pending>{t('common.loadingBackend')}</Pending>}
      {!loading && data && !hasHome && <section className="page-stack">
        <PageHeader title={t('firstRun.title')} description={t('firstRun.description')}>
          <button className="button button--primary" disabled={actions.busy} onClick={() => void chooseCodexHome()}>
            <FolderOpen size={16} />{t('firstRun.chooseFolder')}
          </button>
        </PageHeader>
      </section>}
      {!loading && data && hasHome && <>
        {page === 'accounts' && <ProfilesPage switchBusy={bridgeActions.busy || profileSwitch.starting} activate={(profile, peerIds) => profileSwitch.activate(profile, runtime, peerIds)} data={data} limits={limits} runtime={runtime} t={t} language={language} actions={actions} refresh={refresh} />}
        {page === 'limits' && <LimitsPage onArchived={id => notifications.dismiss(`reset:${id}`)} profiles={data.profiles} query={limitsQuery} limits={limits} t={t} language={language} actions={actions} />}
        {page === 'studio' && <StudioPage t={t} />}
        {page === 'api' && <ApiPage actions={actions} t={t} language={language} diagnostics={data.diagnostics} />}
        {page === 'backups' && <BackupsPage actions={actions} t={t} language={language} logDays={data.settings.logDays ?? 7} refresh={refresh} />}
        {page === 'settings' && <SettingsPage data={data} runtime={runtime} t={t} actions={actions} refresh={refresh}
          updateSettings={updateSettings} chooseCodexHome={chooseCodexHome} release={release} />}
      </>}
    </main>
    <NotificationStack items={notifications.items} dismiss={notifications.dismiss} t={t} />
  </div></LanguageContext.Provider>
}

function RuntimeCard({ ready, runtime, profile, t, onIssues }: { ready: boolean; runtime: RuntimeSummary; profile?: string; t: Translator; onIssues: () => void }) {
  const unverified = runtime.version !== null && !runtime.verified
  return <div className={'runtime-card runtime-card--' + (ready ? runtime.state : 'pending') + (unverified ? ' runtime-card--unverified' : '')}>
    <div className="runtime-card__head">
      <span className="runtime-card__label">{t(ready ? runtimeLabels[runtime.state] : 'runtime.pending')}</span>
      <HelpPopover label={t('runtime.help')}>
        <strong>{t('runtime.help')}</strong>
        <p>{runtime.version ? t('runtime.version', { version: runtime.version }) : t('runtime.versionUnknown')}</p>
        <p>{t(runtime.version ? runtime.verified ? 'runtime.checked' : 'runtime.unchecked' : 'runtime.compatibilityUnknown')}</p>
        {unverified && <p>{t('runtime.contribute')}</p>}
        <button className="button button--quiet" onClick={onIssues}>{t('runtime.report')} <ExternalLink size={13} /></button>
      </HelpPopover>
    </div>
    <strong className="runtime-profile" title={profile}>{profile ?? t('sidebar.noProfile')}</strong>
  </div>
}
