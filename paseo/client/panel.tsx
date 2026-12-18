import { useEffect, useRef, useState } from 'react'
import { Image, Pressable, Text, TextInput, View } from 'react-native'
import {
  defineTranslations,
  type PluginClientContext,
  type PluginHostProps,
  useAgent,
  useAgents,
  useRpc,
  useTranslation
} from '@getpaseo/plugin/client'
import { ScrollView } from '@getpaseo/plugin/client/ui'
import type { RpcInput, RpcOutput } from '@getpaseo/plugin'
import { command, kinds, type Kind, type Profile, type ViewState } from '../shared/rpc'
import { messages, strings, remaining, explain } from '../shared/strings.mjs'
import { begin, supportsRecording, type Recording } from './web'

const translations = defineTranslations({ resources: messages })
type Props = PluginHostProps & { client: PluginClientContext; params?: Record<string, string> }
type Input = RpcInput<typeof command>
type Output = RpcOutput<typeof command>

// Match Svichka's workspace, surfaces, emphasis and status colors in both host themes.
function palette(base: PluginHostProps['theme']['colors']) {
  const hex = base.surface0.match(/^#([a-f0-9]{6})/i)?.[1]
  if (!hex) return base
  const [r, g, b] = [0, 2, 4].map((i) => Number.parseInt(hex.slice(i, i + 2), 16))
  return r * 0.299 + g * 0.587 + b * 0.114 < 128
    ? {
        surface0: '#18191c',
        surface1: '#202126',
        surface2: '#2b2d34',
        border: '#34363e',
        foreground: '#f3f1ee',
        foregroundMuted: '#b8b8c1',
        accent: '#ffab76',
        accentForeground: '#27170c',
        statusSuccess: '#8bd7a6',
        statusWarning: '#efcb82',
        statusDanger: '#f8a09d'
      }
    : {
        surface0: '#f5f4f2',
        surface1: '#fffefa',
        surface2: '#edeae6',
        border: '#d8d5cf',
        foreground: '#252424',
        foregroundMuted: '#545154',
        accent: '#9d421d',
        accentForeground: '#fff9f6',
        statusSuccess: '#216543',
        statusWarning: '#765419',
        statusDanger: '#a53137'
      }
}

function AgentChoice({ id, select, theme }: { id: string; select: () => void; theme: PluginHostProps['theme'] }) {
  const title = useAgent(id, (a) => a.provider + ' · ' + (a.title ?? a.id) + ' · ' + a.cwd)
  return title ? (
    <Pressable
      accessibilityRole="button"
      onPress={select}
      style={{ padding: 12, backgroundColor: theme.colors.surface1 }}
    >
      <Text style={{ color: theme.colors.foreground, fontSize: theme.fontSize?.base ?? 14 }}>{title}</Text>
    </Pressable>
  ) : null
}

export function Panel({ client, params, host, layout, theme }: Props) {
  const { locale } = useTranslation(translations)
  const t: typeof messages.en = strings(locale)
  const rpc = useRpc(command)
  const [agentId, selectAgent] = useState(params?.agentId || undefined)
  const agents = useAgents({
    hosts: [host.id],
    where: (a) => a.status !== 'closed' && !a.background && (!params?.provider || a.provider === params.provider)
  })
  const agent = useAgent(agentId ?? '')
  const [state, setState] = useState<ViewState>()
  const [kind, pick] = useState<Kind>('search')
  const [prompt, setPrompt] = useState('')
  const [file, setFile] = useState('')
  const [result, setResult] = useState<Output>()
  const [error, setError] = useState('')
  const [pending, setPending] = useState(false)
  const [recording, setRecording] = useState<Recording>()
  const live = useRef(true)
  const mic = useRef<Recording | undefined>(undefined)
  const generation = useRef(0)
  const provider = agent?.provider ?? params?.provider
  const model = agent?.model ?? params?.model
  const colors = palette(theme.colors)
  const linked = agent && agentId && agent.status !== 'closed'
  const chatProfile =
    provider === 'pi' && model ? state?.profiles.find((p) => model.startsWith(p.chatProvider + '/')) : undefined
  const fontSize = theme.fontSize?.base ?? 14
  const text = { color: colors.foreground, fontSize }
  const label = { color: colors.foregroundMuted, fontSize: theme.fontSize?.sm ?? 12 }
  const heading = { ...text, fontSize: theme.fontSize?.lg ?? 16, fontWeight: '600' as const }
  const group = { flexDirection: 'row' as const, flexWrap: 'wrap' as const, gap: 6, alignItems: 'center' as const }
  const card = {
    padding: layout.compact ? 12 : 16,
    borderRadius: 12,
    backgroundColor: colors.surface1,
    borderColor: colors.border,
    borderWidth: 1,
    gap: 10
  }
  const field = {
    ...text,
    padding: 12,
    backgroundColor: colors.surface0,
    borderRadius: 8,
    borderWidth: 1,
    borderColor: colors.border
  }
  const selected = state?.profiles.find((p) => p.name === state.selection[kind])

  const button = (title: string, press: () => void, active = false, disabled = false, key = title) => (
    <Pressable
      key={key}
      accessibilityRole="button"
      accessibilityState={{ selected: active, disabled: disabled || pending }}
      disabled={disabled || pending}
      onPress={press}
      style={({ pressed }) => ({
        paddingVertical: 10,
        paddingHorizontal: 13,
        borderRadius: 9,
        opacity: disabled || pending ? 0.48 : pressed ? 0.77 : 1,
        backgroundColor: active ? colors.accent : colors.surface2
      })}
    >
      <Text style={{ fontSize, color: active ? colors.accentForeground : colors.foreground }}>{title}</Text>
    </Pressable>
  )

  async function send(input: Input) {
    const revision = ++generation.current
    setPending(true)
    setError('')
    if (input.action === 'run') setResult(undefined)
    try {
      let response = await rpc(input)
      if (response.error) throw new Error(response.error)
      if (input.action === 'configure') response = await rpc({ action: 'view', agentId })
      if (response.error) throw new Error(response.error)
      if (!live.current || revision !== generation.current) return
      if (response.view) setState(response.view)
      if (input.action === 'run') setResult(response)
    } catch (e) {
      if (live.current && revision === generation.current) {
        if (input.action === 'view') setState(undefined)
        setError(explain(e, t))
      }
    } finally {
      if (live.current && revision === generation.current) setPending(false)
    }
  }
  useEffect(() => {
    live.current = true
    setResult(undefined)
    void send({ action: 'view', agentId })
    return () => {
      live.current = false
      generation.current++
      mic.current?.cancel()
      mic.current = undefined
    }
  }, [agentId, host.id])

  function configure(p: Profile, changes: Partial<Profile>) {
    void send({
      action: 'configure',
      change: { name: p.name, search: p.search, image: p.image, audio: p.audio, model: p.model, ...changes }
    })
  }
  function insert(value: string) {
    const target = agentId && client.composers({ agentId })[0]
    if (!target || agent?.status === 'closed') return setError(t.changed)
    if (value === '/svichka' && target.prompt) return setError(t.pi)
    target.setPrompt(target.prompt ? target.prompt + '\n' + value : value)
    void target.focus().catch(() => setError(t.changed))
  }
  async function start() {
    const revision = generation.current
    setPending(true)
    setError('')
    try {
      const rec = await begin((reason) => {
        setError(t[reason])
        setRecording(undefined)
        mic.current = undefined
      })
      if (!live.current || revision !== generation.current) return rec.cancel()
      mic.current = rec
      setRecording(rec)
    } catch {
      setError(t.mic)
    } finally {
      if (live.current) setPending(false)
    }
  }
  async function finish() {
    if (!recording || !selected) return
    const revision = generation.current
    setPending(true)
    try {
      const audio = await recording.stop()
      if (live.current && revision === generation.current)
        await send({ action: 'run', expected: selected.name, agentId, kind: 'audio', recording: audio })
    } catch (e) {
      setError(explain(e, t))
    } finally {
      mic.current = undefined
      setRecording(undefined)
      setPending(false)
    }
  }

  return (
    <ScrollView
      style={{ flex: 1, backgroundColor: colors.surface0 }}
      contentContainerStyle={{
        padding: layout.compact ? 12 : 24,
        gap: 14,
        maxWidth: 950,
        width: '100%',
        alignSelf: 'center'
      }}
    >
      <View style={group}>
        <Text style={heading}>
          {t.title} · {host.label}
        </Text>
        {button(t.refresh, () => void send({ action: 'view', agentId }), false, !!recording)}
        {state?.open && button(t.open, () => void send({ action: 'open' }), true, !!recording)}
      </View>
      {error ? (
        <Text accessibilityRole="alert" style={{ ...text, color: colors.statusDanger }}>
          {error}
        </Text>
      ) : null}
      {params && (
        <View style={card}>
          <View style={group}>
            <Text style={{ ...heading, color: linked ? colors.statusSuccess : colors.accent }}>
              {linked
                ? '● ' + t.linked
                : params.context === 'agent'
                  ? t.chooseChat
                  : params.context === 'draft'
                    ? t.draft
                    : t.newWorkspace}
            </Text>
            {linked && <Text style={heading}>{agent.title || agent.id}</Text>}
            {linked && agent.title && (
              <Text selectable style={label}>
                {agent.id.slice(0, 8)}
              </Text>
            )}
          </View>
          <Text style={text}>
            {[provider, chatProfile ? model?.split('/').slice(1).join('/') : model].filter(Boolean).join(' · ')}
          </Text>
          <Text style={label}>
            {t.chatProfile} · {chatProfile?.displayName ?? t.unknown}
          </Text>
          <Text style={text}>{provider === 'codex' ? t.codex : provider === 'pi' ? t.pi : t.other}</Text>
          {agentId && provider === 'pi' && button('/svichka', () => insert('/svichka'), false, !!recording)}
          {agentId && (
            <Text style={label}>
              {t.workspace} · {agent?.cwd ?? t.unknown}
            </Text>
          )}
          {!agentId && params.context === 'agent' && !recording && (
            <>
              <Text style={label}>{t.workspace}</Text>
              {agents.map((a) => (
                <AgentChoice key={a.id} theme={theme} id={a.id} select={() => selectAgent(a.id)} />
              ))}
            </>
          )}
          <Text style={label}>
            {t.agent} · {state?.attached.join(', ') || t.unknown} {t.restart}
          </Text>
        </View>
      )}
      {state && (
        <>
          <Text style={heading}>
            {t.profiles}
            {state.configure ? '' : ' · ' + t.view}
          </Text>
          {!state.profiles.length && <Text style={text}>{t.empty}</Text>}
          {state.profiles.map((p) => (
            <View key={p.name} style={card}>
              <View style={group}>
                <Text style={heading}>{p.displayName}</Text>
                <Text style={{ ...label, color: p.ready ? colors.statusSuccess : colors.statusWarning }}>
                  {p.ready ? t.ready : t.missing}
                </Text>
              </View>
              <Text style={label}>{remaining(p, t) || t.unknown}</Text>
              <View style={{ flexDirection: 'row', gap: 10 }}>
                {[p.fiveHour, p.weekly, p.monthly].map(
                  (w, i) =>
                    w && (
                      <View key={i} style={{ flex: 1, borderRadius: 4, height: 5, backgroundColor: colors.border }}>
                        <View
                          style={{
                            height: 5,
                            borderRadius: 4,
                            width: (Math.max(0, Math.min(100, w.percentLeft)) + '%') as `${number}%`,
                            backgroundColor:
                              w.percentLeft < 10
                                ? colors.statusDanger
                                : w.percentLeft < 30
                                  ? colors.statusWarning
                                  : colors.statusSuccess
                          }}
                        />
                      </View>
                    )
                )}
              </View>
              <View style={group}>
                {kinds.map((k) =>
                  button(
                    (p[k] ? '✓ ' : '') + t[k],
                    () => configure(p, { [k]: !p[k] }),
                    p[k],
                    !state.configure || !!recording,
                    k
                  )
                )}
              </View>
              {p.image && (
                <>
                  <Text style={label}>
                    {t.model} · {p.model}
                  </Text>
                  <View style={group}>
                    {state.models.map((m) =>
                      button(m, () => configure(p, { model: m }), p.model === m, !state.configure || !!recording)
                    )}
                  </View>
                </>
              )}
            </View>
          ))}
          <View style={card}>
            <Text style={heading}>{t.tools}</Text>
            <View style={group}>
              {kinds.map((k) =>
                button(
                  t[k],
                  () => {
                    pick(k)
                    setPrompt('')
                    setFile('')
                    setResult(undefined)
                  },
                  kind === k,
                  !!recording
                )
              )}
            </View>
            <View style={group}>
              {[{ name: '', displayName: t.none }, ...state.profiles.filter((p) => p.ready && p[kind])].map((p) =>
                button(
                  p.displayName,
                  () =>
                    void send({ action: 'configure', change: { selection: { ...state.selection, [kind]: p.name } } }),
                  state.selection[kind] === p.name,
                  !state.configure || !!recording,
                  p.name
                )
              )}
            </View>
            {state.tools && selected?.ready && selected[kind] ? (
              <>
                {kind !== 'audio' && (
                  <TextInput
                    multiline
                    placeholder={kind === 'search' ? t.query : t.prompt}
                    style={field}
                    placeholderTextColor={colors.foregroundMuted}
                    value={prompt}
                    maxLength={16000}
                    onChangeText={setPrompt}
                  />
                )}
                {kind !== 'search' && agentId && (
                  <TextInput
                    style={field}
                    placeholder={kind === 'image' ? t.edit : t.path}
                    placeholderTextColor={colors.foregroundMuted}
                    value={file}
                    onChangeText={setFile}
                    editable={!recording}
                  />
                )}
                <View style={group}>
                  {button(
                    t.manual + ' · ' + selected.displayName,
                    () =>
                      void send({
                        action: 'run',
                        kind,
                        agentId,
                        expected: selected.name,
                        expectedModel: kind === 'image' ? selected.model : undefined,
                        prompt: kind !== 'audio' ? prompt : undefined,
                        file: kind !== 'search' && file ? file : undefined
                      }),
                    true,
                    !!recording || (kind === 'audio' ? !file || !agentId : !prompt.trim())
                  )}
                  {kind === 'audio' &&
                    (recording ? (
                      <>
                        {button(t.stop, () => void finish(), true)}
                        {button(t.cancel, () => {
                          recording.cancel()
                          mic.current = undefined
                          setRecording(undefined)
                        })}
                      </>
                    ) : supportsRecording() ? (
                      button(t.record, () => void start())
                    ) : (
                      <Text style={label}>{t.mic}</Text>
                    ))}
                </View>
              </>
            ) : (
              <Text style={label}>{state.tools ? t.unavailable : t.denied}</Text>
            )}
            {result?.image && (
              <Image
                resizeMode="contain"
                style={{ width: '100%', height: 300 }}
                source={{ uri: 'data:image/png;base64,' + result.image }}
              />
            )}
            {result?.file && (
              <Text selectable style={label}>
                {result.file} · {result.model}
              </Text>
            )}
            {result?.text && (
              <Text selectable style={text}>
                {result.text}
              </Text>
            )}
            {result?.text && agentId && button(t.insert, () => insert(result.text!))}
          </View>
        </>
      )}
    </ScrollView>
  )
}
