import { kinds, providerId } from '../paseo/server/studio.mjs'
import { strings, remaining, explain } from '../paseo/shared/strings.mjs'

export { providerId }
const sameModel = (a, b) => a?.provider === b?.provider && a?.id === b?.id && a?.baseUrl === b?.baseUrl
const idle = (ctx) => ctx.isIdle() && !ctx.hasPendingMessages()
const fail = (code) => {
  throw new Error(code)
}
const endpoint = (port, name) => 'http://127.0.0.1:' + port + '/v1/pi/' + encodeURIComponent(name)
const allowed = (profile, id) => profile?.ready && (!profile.chatModels?.length || profile.chatModels.includes(id))

// Only this request adapter sees the local API key. Pi stores the provider id and model id.
export function registerChats(pi, studio, profiles, settings, runtime, blocked) {
  for (const profile of profiles) {
    if (!profile.ready || !profile.name || ['.', '..'].includes(profile.name)) continue
    const models = runtime.models
      .filter((m) => allowed(profile, m.id))
      .map(({ id, name, reasoning, input, cost, contextWindow, maxTokens, thinkingLevelMap }) => ({
        id,
        name,
        reasoning,
        input,
        cost,
        contextWindow,
        maxTokens,
        thinkingLevelMap,
        compat: { supportsMaxOutputTokens: false, supportsLongCacheRetention: false }
      }))
    if (!models.length) continue
    const baseUrl = endpoint(settings.port, profile.name)
    pi.registerProvider(providerId(profile.name), {
      name: 'Svichka · ' + profile.displayName,
      api: 'openai-responses',
      baseUrl,
      apiKey: 'svichka-loopback',
      models,
      streamSimple(model, context, options) {
        return runtime.stream({ ...model, baseUrl }, context, {
          ...options,
          apiKey: 'svichka-loopback',
          maxRetries: 0,
          async fetch(input, init) {
            const config = await studio.config()
            const url = typeof input === 'string' ? input : (input.url ?? String(input))
            if (
              blocked() ||
              !config.chat ||
              config.port !== settings.port ||
              url !== baseUrl + '/responses' ||
              init?.method !== 'POST'
            ) {
              throw new Error(strings(config.language).denied)
            }
            const headers = new Headers(init.headers)
            headers.set('Authorization', 'Bearer ' + config.key)
            return fetch(url, { ...init, headers, redirect: 'error' })
          }
        })
      }
    })
  }
}

export async function install(pi, studio, runtime) {
  const settings = await studio.config().catch(() => ({}))
  const t = strings(settings.language)
  let blocked = false
  let switching = false
  if (settings.chat) {
    const state = await studio.catalog().catch(() => null)
    if (state) registerChats(pi, studio, state.profiles, settings, runtime, () => blocked || switching)
  }

  pi.on('input', async (_, ctx) => {
    if (blocked || switching) {
      ctx.ui.notify(blocked ? t.blocked : t.busy, 'error')
      return { action: 'handled' }
    }
    return { action: 'continue' }
  })

  pi.registerCommand('svichka', {
    description: t.profiles,
    async handler(_, ctx) {
      if (!ctx.hasUI) return
      try {
        if (switching || !idle(ctx)) fail('busy')
        const { profiles } = await studio.view()
        if (!profiles.length) return ctx.ui.notify(t.empty, 'info')
        const current = ctx.model
        const options = profiles.map((p, i) =>
          [
            i + 1 + '. ' + (current?.provider === providerId(p.name) ? '✓ ' : '') + p.displayName,
            p.ready ? t.ready : t.missing,
            remaining(p, t)
          ]
            .filter(Boolean)
            .join(' · ')
        )
        const choice = await ctx.ui.select(t.title + ' · ' + t.profiles, options)
        if (!choice) return
        const selected = profiles[options.indexOf(choice)]
        if (!settings.chat) fail('denied')
        if (
          !selected?.ready ||
          !current ||
          !(current.provider === 'openai-codex' || current.provider.startsWith('svichka-'))
        )
          fail('unavailable')
        const target = ctx.modelRegistry.find(providerId(selected.name), current.id)
        const level = pi.getThinkingLevel()
        if (!target || target.thinkingLevelMap?.[level] === null || (!target.reasoning && level !== 'off'))
          fail('unavailable')
        if (!(await ctx.ui.confirm(t.confirm, selected.displayName + ' · ' + target.id + ' · ' + level))) return
        const cfg = await studio.config()
        if (!cfg.chat || target.baseUrl !== endpoint(cfg.port, selected.name)) fail('denied')
        const fresh = (await studio.catalog()).profiles.find((p) => p.name === selected.name)
        if (!allowed(fresh, current.id)) fail('unavailable')
        if (switching || !idle(ctx) || !sameModel(current, ctx.model) || pi.getThinkingLevel() !== level) fail('busy')
        switching = true
        try {
          if (!(await pi.setModel(target)) || !sameModel(ctx.model, target) || level !== pi.getThinkingLevel())
            fail('blocked')
          blocked = false
          ctx.ui.notify(t.chat + ' · ' + selected.displayName, 'info')
        } catch {
          if (!sameModel(ctx.model, current) || pi.getThinkingLevel() !== level) {
            try {
              await pi.setModel(current)
              if (pi.getThinkingLevel() !== level) pi.setThinkingLevel(level)
            } catch {
              /* Verify actual state below. */
            }
          }
          if (!sameModel(ctx.model, current) || pi.getThinkingLevel() !== level) blocked = true
          fail(blocked ? 'blocked' : 'unavailable')
        } finally {
          switching = false
        }
      } catch (error) {
        ctx.ui.notify(explain(error, t), 'error')
      }
    }
  })

  if (!settings.tools || runtime.env.SVICHKA_ATTACHED_BY_PASEO === '1') return
  for (const kind of kinds) {
    pi.registerTool({
      name: 'svichka_' + kind,
      label: t.title + ' · ' + t[kind],
      description: t[kind + 'Tool'],
      parameters: runtime.schema?.(kind),
      async execute(_id, args, signal, _update, ctx) {
        try {
          const { text, image, file, model } = await studio.run(
            kind,
            { file: args.file, prompt: args.prompt },
            ctx.cwd,
            signal
          )
          const content = [{ type: 'text', text: [text, file, model].filter(Boolean).join('\n') }]
          if (image && ctx.model?.input?.includes('image'))
            content.push({ type: 'image', mimeType: 'image/png', data: image })
          return { content, details: { file, model } }
        } catch (error) {
          throw new Error(explain(error, t))
        }
      }
    })
  }
}
