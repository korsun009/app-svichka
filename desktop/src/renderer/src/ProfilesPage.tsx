import { useState } from 'react'
import {
  ArrowLeftRight, ArrowRight, BriefcaseBusiness, Building2, CodeXml, FlaskConical, FolderCode,
  Gamepad2, Globe2, GraduationCap, House, KeyRound, Laptop, Palette, Play, Plus, RotateCw,
  Rocket, Settings, ShieldCheck, Terminal, Trash2, TriangleAlert, UserRound, UsersRound
} from 'lucide-react'
import type { BootstrapData, ProfileLimits, ProfileSummary, RuntimeSummary } from '../../shared/contracts'
import { formatDateTime, type Language, type TranslationKey, type Translator } from './locales/i18n'
import { exhausted, UsageMeters } from './UsageMeters'
import { Confirm, Dialog, PageHeader, readBridge, type Actions } from './ui'
import { PeerPicker, type Peer } from './PeersSettings'

const icons = [
  { key: 'user-round', label: 'personal', icon: UserRound },
  { key: 'briefcase-business', label: 'work', icon: BriefcaseBusiness },
  { key: 'laptop', label: 'freelance', icon: Laptop },
  { key: 'code-xml', label: 'development', icon: CodeXml },
  { key: 'terminal', label: 'terminal', icon: Terminal },
  { key: 'graduation-cap', label: 'study', icon: GraduationCap },
  { key: 'building-2', label: 'office', icon: Building2 },
  { key: 'house', label: 'home', icon: House },
  { key: 'flask-conical', label: 'testing', icon: FlaskConical },
  { key: 'palette', label: 'creative', icon: Palette },
  { key: 'globe-2', label: 'web', icon: Globe2 },
  { key: 'gamepad-2', label: 'games', icon: Gamepad2 },
  { key: 'rocket', label: 'project', icon: Rocket },
  { key: 'folder-code', label: 'repository', icon: FolderCode },
  { key: 'users-round', label: 'team', icon: UsersRound },
  { key: 'shield-check', label: 'protected', icon: ShieldCheck }
] as const

const graphemes = new Intl.Segmenter(undefined, { granularity: 'grapheme' })

function isEmoji(value: string): boolean {
  if (value.length > 32 || !/\p{Extended_Pictographic}|\p{Regional_Indicator}|\u20e3/u.test(value)) return false
  return [...graphemes.segment(value)].length === 1
}

export function ProfileIcon({ value, size = 22 }: { value: string | null | undefined; size?: number }) {
  const emoji = value?.startsWith('emoji:') ? value.slice(6) : ''
  const Icon = icons.find(item => 'lucide:' + item.key === value)?.icon ?? UserRound
  return <span className="profile-avatar" aria-hidden="true">
    {isEmoji(emoji) ? <span className="emoji" style={{ fontSize: size }}>{emoji}</span> : <Icon size={size} strokeWidth={1.75} />}
  </span>
}

function IconPicker({ value, change, t }: { value: string | null; change: (value: string | null) => void; t: Translator }) {
  const emoji = value?.startsWith('emoji:') ? value.slice(6) : ''
  const invalid = Boolean(emoji && !isEmoji(emoji))
  return <fieldset className="icon-picker" aria-describedby="emoji-help">
    <legend>{t('profiles.icon')}</legend>
    <div className="icon-grid">
      {icons.map(({ key, icon: Icon, label }, index) => {
        const id = 'lucide:' + key
        const title = t(('profileIcons.' + label) as TranslationKey)
        return <label key={key} className="icon-option" title={title}>
          <input type="radio" name="profile-icon" aria-label={title} checked={value === id || (index === 0 && value === null)} onChange={() => change(id)} />
          <Icon size={18} strokeWidth={1.8} />
        </label>
      })}
    </div>
    <label className="emoji-field">
      <span>{t('profiles.emoji')}</span>
      <input value={emoji} maxLength={32} aria-invalid={invalid} aria-describedby="emoji-help" autoComplete="off"
        placeholder={t('profiles.emojiPlaceholder')}
        onChange={event => change(event.target.value ? 'emoji:' + event.target.value.trim() : null)} />
    </label>
    <p className={invalid ? 'field-error' : 'field-help'} id="emoji-help">
      {invalid ? t('profiles.emojiError') : t('profiles.emojiHelp')}
    </p>
  </fieldset>
}

type Mode = { type: 'create' | 'resume' } | { type: 'edit' | 'delete'; profile: ProfileSummary }
type Refresh = () => Promise<BootstrapData | null>

export function ProfilesPage({ data, limits, language, runtime, actions, refresh, t, activate, switchBusy }: {
  data: BootstrapData; limits: ProfileLimits[]; language: Language; runtime: RuntimeSummary; actions: Actions; refresh: Refresh; t: Translator; activate: (profile: ProfileSummary, peerIds?: string[]) => Promise<void>; switchBusy: boolean
}) {
  const [mode, setMode] = useState<Mode | null>(null)
  const [checking, setChecking] = useState(false)
  const [target, setTarget] = useState<{ profile: ProfileSummary; peers: Peer[] } | null>(null)
  const pending = data.settings.pendingProfileLogin ?? false
  const limitsByProfile = new Map(limits.map(item => [item.name, item]))

  async function chooseComputers(profile: ProfileSummary) {
    setChecking(true)
    try {
      const peers = await readBridge<Peer[]>('listPeers')
      if (peers.length) setTarget({ profile, peers })
      else await activate(profile)
    } catch {
      actions.fail(t('peers.loadError'))
    } finally { setChecking(false) }
  }

  function show(next: Mode) {
    actions.reset()
    setMode(next)
  }

  function close() {
    actions.reset()
    setMode(null)
  }

  return <section className="page-stack profiles-page">
    <PageHeader title={t('accounts.title')}>
      <button className="button button--primary" disabled={actions.busy} onClick={() => show({ type: pending ? 'resume' : 'create' })}>
        {pending ? <KeyRound size={16} /> : <Plus size={17} />}{t(pending ? 'profiles.resume' : 'profiles.create')}
      </button>
    </PageHeader>
    {pending && <div className="inline-callout"><KeyRound size={16} />{t('profiles.pending')}</div>}
    {target && <PeerPicker t={t} peers={target.peers} profile={target.profile.displayName} close={() => setTarget(null)}
      busy={switchBusy || pending || runtime.state === 'updating'} activate={ids => {
        setTarget(null)
        void activate(target.profile, ids)
      }} />}
    {data.profiles.length === 0 ? <div className="empty-state">
      <span className="empty-icon"><UsersRound size={25} strokeWidth={1.65} /></span>
      <h2>{t('accounts.emptyTitle')}</h2><p>{t('profiles.empty')}</p>
    </div> : <div className="profile-grid">
      {data.profiles.map(profile => {
        const action = runtime.state === 'closed' ? 'open' : profile.active ? 'restart' : 'switch'
        const ActionIcon = action === 'open' ? Play : action === 'restart' ? RotateCw : ArrowLeftRight
        const credential = t(('credentials.' + profile.credentialStatus) as TranslationKey)
        const usage = limitsByProfile.get(profile.name)
        return <article key={profile.name} data-exhausted={exhausted(usage)} className={'profile-card' + (profile.active ? ' is-active' : '')}>
          <header className="profile-card__header">
            <span className="profile-card__icon" role="img" aria-label={credential} tabIndex={0}>
              <ProfileIcon value={profile.icon} />
              <span className={'credential-dot credential-dot--' + profile.credentialStatus} />
              <span className="credential-hint" aria-hidden="true">{credential}</span>
            </span>
            <div className="profile-identity">
              <h2 title={profile.displayName}>{profile.displayName}</h2>
              {profile.active && <span className="profile-active-label">{t('accounts.activeProfile')}</span>}
              {(!profile.active || profile.credentialStatus !== 'ready') &&
                <span aria-hidden="true" className={'profile-status profile-status--' + profile.credentialStatus}>{credential}</span>}
            </div>
            <button className="icon-button profile-card__settings" disabled={actions.busy || pending}
              aria-label={t('profiles.editNamed', { name: profile.displayName })} title={t('profiles.edit')}
              onClick={() => show({ type: 'edit', profile })}><Settings size={16} /></button>
          </header>
          {usage && (usage.fiveHour || usage.weekly || usage.monthly || usage.hasUnrecognizedWindows) && <div className="profile-card__limits">
            {!usage.success && <p className="profile-card__limits-warning"
              title={usage.fetchedAt ? t('limits.fetchedAt', { date: formatDateTime(usage.fetchedAt, language) }) : undefined}>
              <TriangleAlert size={13} />{t('limits.stale')}
            </p>}
            <UsageMeters usage={usage} t={t} language={language} compact />
          </div>}
          <footer className="profile-card__actions">
            <button className={'button' + (profile.active ? ' button--tint' : '')} disabled={switchBusy || checking || pending || runtime.state === 'updating' || profile.credentialStatus !== 'ready'}
              onClick={() => void chooseComputers(profile)}><ActionIcon size={15} />{t(action === 'open' ? 'common.open' : action === 'restart' ? 'profiles.restart' : 'accounts.switch')}</button>
            <button className="icon-button icon-button--danger" disabled={actions.busy || pending}
              title={t('accounts.delete')} aria-label={t('profiles.deleteNamed', { name: profile.displayName })}
              onClick={() => show({ type: 'delete', profile })}><Trash2 size={16} /></button>
          </footer>
        </article>
      })}
    </div>}
    {mode?.type === 'delete' && <Confirm title={t('accounts.delete')} description={t('accounts.deleteConfirm', { name: mode.profile.displayName })}
      label={t('common.delete')} onClose={close} actions={actions} t={t}
      onConfirm={async () => {
        if (await actions.run('deleteProfile', { name: mode.profile.name }, t('profiles.deleted'))) {
          setMode(null)
          await refresh()
        }
      }} />}
    {mode && mode.type !== 'delete' && <ProfileEditor
      profile={mode.type === 'edit' ? mode.profile : undefined} resume={mode.type === 'resume'} actions={actions} refresh={refresh}
      onClose={close} onDone={() => setMode(null)} t={t} />}
  </section>
}

type Step = 'details' | 'confirm' | 'waiting' | 'capture'

function ProfileEditor({ profile, resume, actions, refresh, onClose, onDone, t }: {
  profile?: ProfileSummary; resume: boolean; actions: Actions; refresh: Refresh; onClose: () => void; onDone: () => void; t: Translator
}) {
  const [step, setStep] = useState<Step>(resume ? 'waiting' : 'details')
  const [displayName, setDisplayName] = useState(profile?.displayName ?? '')
  const [icon, setIcon] = useState<string | null>(profile?.icon ?? null)
  const trimmedName = displayName.trim()
  const dirty = Boolean(profile && (trimmedName !== profile.displayName || icon !== (profile.icon ?? null)))
  const valid = trimmedName !== '' && (!icon?.startsWith('emoji:') || isEmoji(icon.slice(6)))
  const title = profile ? t('profiles.edit') : t(resume ? 'profiles.resume' : 'profiles.create')
  const busy = actions.busy
  const payload = { name: profile?.name, displayName: trimmedName, icon }

  async function advance() {
    if (!valid || busy) return
    if (!profile) {
      setStep('confirm')
      return
    }
    if (await actions.run('updateProfile', payload, t('profiles.saved'))) {
      onDone()
      await refresh()
    }
  }

  async function begin() {
    const started = await actions.run('beginProfileLogin', profile ? { name: profile.name } : payload, '')
    if (started) setStep('waiting')
    const next = await refresh()
    if (!started && next?.settings.pendingProfileLogin) setStep('waiting')
  }

  async function cancel() {
    if (step === 'waiting') {
      if (!await actions.run('cancelProfileLogin', undefined, t('profiles.loginCancelled'))) {
        // A pending login may already have been resolved by another local client.
        const next = await refresh()
        if (next && !next.settings.pendingProfileLogin) onDone()
        return
      }
      onDone()
      await refresh()
      return
    }
    onClose()
  }

  async function finish() {
    if (await actions.run('finishProfileLogin', undefined, t('profiles.saved'))) {
      onDone()
      await refresh()
    }
  }

  async function capture() {
    const result = profile
      ? await actions.run('captureProfile', { name: profile.name }, t('profiles.saved'))
      : await actions.run('createProfileFromCurrentLogin', { displayName: trimmedName, icon }, t('profiles.saved'))
    if (result) {
      onDone()
      await refresh()
    }
  }

  function go(next: Step) {
    actions.reset()
    setStep(next)
  }

  return <Dialog key={step} title={title} busy={busy} error={actions.error} t={t} onClose={() => void cancel()}>
    {!profile && !resume && step !== 'capture' && <p className="wizard-step">{t('profiles.step', { step: step === 'details' ? 1 : step === 'confirm' ? 2 : 3 })}</p>}
    {step === 'details' && <form className="dialog-form" onSubmit={event => { event.preventDefault(); void advance() }}>
      <label className="field">{t('accounts.nameLabel')}<input data-initial-focus value={displayName} onChange={event => setDisplayName(event.target.value)} maxLength={160} required /></label>
      <IconPicker value={icon} change={setIcon} t={t} />
      {profile && <div className="profile-login-actions">
        <button className="button" type="button" disabled={dirty || busy} onClick={() => go('confirm')}><KeyRound size={15} />{t('profiles.changeLogin')}</button>
        <button className="button" type="button" disabled={dirty || busy} onClick={() => go('capture')}>{t('accounts.capture')}</button>
      </div>}
      {dirty && <p className="field-help">{t('profiles.saveBeforeLogin')}</p>}
      <div className="dialog-actions">
        {!profile && <button className="button button--quiet current-login-button" type="button" disabled={!valid || busy}
          onClick={() => go('capture')}>{t('profiles.captureNew')}</button>}
        <button className="button" type="button" disabled={busy} onClick={onClose}>{t('common.cancel')}</button>
        <button className="button button--primary" disabled={!valid || busy || Boolean(profile && !dirty)} type="submit">{t(profile ? 'common.save' : 'common.next')} {!profile && <ArrowRight size={15} />}</button>
      </div>
    </form>}
    {step === 'confirm' && <>
      <p className="dialog-copy">{t('profiles.loginExplain')}</p>
      <div className="dialog-actions">
        <button className="button" data-initial-focus disabled={busy} onClick={() => go('details')}>{t('common.back')}</button>
        <button className="button button--primary" disabled={busy} onClick={() => void begin()}>{t(busy ? 'profiles.openingLogin' : 'profiles.startLogin')}</button>
      </div>
    </>}
    {step === 'waiting' && <>
      <p className="dialog-copy">{t('profiles.loginWaiting')}</p>
      <div className="dialog-actions">
        <button className="button" disabled={busy} onClick={() => void cancel()}>{t('profiles.cancelLogin')}</button>
        <button className="button button--primary" disabled={busy} onClick={() => void finish()}>{t('profiles.signedIn')}</button>
      </div>
    </>}
    {step === 'capture' && <>
      <p className="dialog-copy">{t(profile ? 'profiles.captureExplain' : 'profiles.captureNewExplain', { name: profile?.displayName ?? trimmedName })}</p>
      <div className="dialog-actions">
        <button className="button" data-initial-focus disabled={busy} onClick={() => go('details')}>{t('common.back')}</button>
        <button className="button button--primary" disabled={busy} onClick={() => void capture()}>{t('accounts.capture')}</button>
      </div>
    </>}
  </Dialog>
}
