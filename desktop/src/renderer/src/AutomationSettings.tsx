import { useState } from 'react'
import { ArrowDown, ArrowUp } from 'lucide-react'
import type { ProfileSummary } from '../../shared/contracts'
import type { Translator } from './locales/i18n'
import { ErrorMessage, Pending, SettingGroup, SettingRow, useBridgeQuery, type Actions } from './ui'
import './automation.css'

type AutomationOptions = {
  enabled: boolean
  order: string[]
  returnOnReset: boolean
  greetOnReset: boolean
  fiveHour: number | null
  weekly: number | null
  monthly: number | null
}

type Props = { profiles: ProfileSummary[]; t: Translator; actions: Actions }
const periods = ['fiveHour', 'weekly', 'monthly'] as const

export function AutomationSettings(props: Props) {
  const { t } = props
  const query = useBridgeQuery<AutomationOptions>('getAutomation')
  if (query.error !== null) return <ErrorMessage t={t} retry={() => void query.reload()}>{t('automation.loadError')}</ErrorMessage>
  if (!query.data) return <Pending>{t('common.loadingBackend')}</Pending>
  return <RulesForm {...props} initial={query.data} />
}

function RulesForm({ profiles, t, actions, initial }: Props & { initial: AutomationOptions }) {
  const [stored, setStored] = useState(initial)
  const [values, set] = useState(initial)
  const { order, enabled } = values
  const valid = periods.every(key => values[key] === null ||
    Number.isInteger(values[key]) && values[key] >= 0 && values[key] < 100)
  const enough = order.length >= 2 && periods.some(key => values[key] !== null)
  const canSave = valid && (!enabled || enough) && !actions.busy && JSON.stringify(values) !== JSON.stringify(stored)

  const toggle = (key: 'enabled' | 'returnOnReset' | 'greetOnReset', label: string) =>
    <label className="switch-control" title={label}>
      <input type="checkbox" role="switch" aria-label={label} checked={values[key]}
        disabled={actions.busy} onChange={event => set({ ...values, [key]: event.target.checked })} />
      <span aria-hidden="true" />
    </label>

  function move(index: number, step: number) {
    const next = [...order]
    next.splice(index + step, 0, ...next.splice(index, 1))
    set({ ...values, order: next })
  }

  async function save() {
    if (canSave && await actions.run('setAutomation', values, t('automation.saved'))) setStored(values)
  }

  const byName = new Map(profiles.map(profile => [profile.name, profile.displayName]))
  const rows = [...order, ...profiles.filter(p => !order.includes(p.name)).map(p => p.name)]

  return <form className="automation-settings" onSubmit={event => { event.preventDefault(); void save() }}>
    <SettingGroup title={t('automation.quota')}>
      <SettingRow title={t('automation.enabled')} description={t('automation.help')}>
        {toggle('enabled', t('automation.enabled'))}
      </SettingRow>
      <div className="automation-thresholds">
        <p>{t('automation.thresholds')}</p>
        {periods.map(key => <label key={key} className="number-unit">{t(`limits.${key}`)}
          <input type="number" min={0} max={99} step={1} placeholder="—" disabled={actions.busy}
            aria-label={t(`limits.${key}`)} value={values[key] ?? ''}
            onChange={event => set({ ...values, [key]: event.target.value === '' ? null : Number(event.target.value) })} />%
        </label>)}
      </div>
      <SettingRow title={t('automation.returnOnReset')} description={t('automation.returnHelp')}>
        {toggle('returnOnReset', t('automation.returnOnReset'))}
      </SettingRow>
    </SettingGroup>
    <SettingGroup title={t('automation.order')}>
      {rows.map((name, index) => {
        const selected = index < order.length
        const title = byName.get(name) ?? name
        return <div key={name} className="setting-row">
          <label className="automation-profile">
            <input type="checkbox" checked={selected} aria-label={t('automation.include', { title })}
              disabled={actions.busy} onChange={() => set({ ...values,
                order: selected ? order.filter(item => item !== name) : [...order, name] })} />
            <span>{selected && <b>{index + 1}.</b>} {title}</span>
          </label>
          {selected && <div className="row-actions">
            <button type="button" className="icon-button" disabled={actions.busy || index === 0}
              aria-label={t('automation.up', { title })} onClick={() => move(index, -1)}><ArrowUp size={16} /></button>
            <button type="button" className="icon-button" disabled={actions.busy || index === order.length - 1}
              aria-label={t('automation.down', { title })} onClick={() => move(index, 1)}><ArrowDown size={16} /></button>
          </div>}
        </div>
      })}
      {(profiles.length < 2 || enabled && !enough || !valid) && <p className="automation-hint">{t('automation.invalid')}</p>}
    </SettingGroup>
    <SettingGroup title={t('automation.afterReset')}>
      <SettingRow title={t('automation.greet')} description={t('automation.greetHelp')}>
        {toggle('greetOnReset', t('automation.greet'))}
      </SettingRow>
      <div className="settings-footer">
        <button type="submit" className="button button--primary" disabled={!canSave}>{t('common.save')}</button>
      </div>
    </SettingGroup>
  </form>
}
