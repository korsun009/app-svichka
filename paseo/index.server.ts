import { randomUUID } from 'node:crypto'
import { defineAgentTool, type PluginServerContext } from '@getpaseo/plugin/server'
import { agentInput, command, kinds } from './shared/rpc'
import { explain, strings } from './shared/strings.mjs'
import { attachTools, createStudio, loadConfig } from './server/studio.mjs'

export default function contribute(server: PluginServerContext) {
  const studio = createStudio(() => loadConfig('paseo'))
  const sessions = new Map<string, { cwd: string; tools: string[] }>()

  server.handle(command, async (input) => {
    try {
      if (input.action === 'open') {
        await studio.open()
        return {}
      }
      if (input.action === 'configure') {
        await studio.configure(input.change)
        return {}
      }
      const session = input.agentId ? sessions.get(input.agentId) : undefined
      if (input.action === 'view') return { view: { ...(await studio.view()), attached: session?.tools ?? [] } }
      if (input.action === 'preview') return { image: await studio.preview(session?.cwd, input.file) }
      if (input.agentId && !session) throw new Error('changed')
      return await studio.run(input.kind, input, session?.cwd)
    } catch (error) {
      return { error: error instanceof Error ? error.message : 'rejected' }
    }
  })

  server.addHook('agent.open.before', async ({ request }) => {
    if (request.purpose !== 'interactive') return
    const config = await studio.config().catch(() => null)
    const t = strings(config?.language)
    const tools = config?.tools
      ? kinds.map((kind) =>
          defineAgentTool({
            name: 'svichka_' + kind,
            title: t.title + ' · ' + t[kind],
            description: t[(kind + 'Tool') as keyof typeof t],
            input: agentInput[kind],
            async execute(args, { agent, paseo, signal }) {
              try {
                if (agent.id !== request.agentId || agent.provider !== request.provider || agent.cwd !== request.cwd)
                  throw new Error('denied')
                const result = await studio.run(kind, args, agent.cwd, signal)
                if (result.file && result.model) {
                  // Keep the large image in the workspace. The timeline resolves its preview on demand.
                  await paseo.agents
                    .ref(agent.id)
                    .timeline.append({
                      type: 'plugin',
                      id: randomUUID(),
                      kind: 'svichka-image',
                      version: 1,
                      data: { file: result.file, model: result.model }
                    })
                    .catch(() => {})
                }
                return { text: [result.text, result.file, result.model].filter(Boolean).join('\n') }
              } catch (error) {
                return { text: explain(error, t), isError: true }
              }
            }
          })
        )
      : []
    const opened = attachTools(request, tools)
    sessions.set(request.agentId, { cwd: request.cwd, tools: opened?.tools.map((t: { name: string }) => t.name) ?? [] })
    return opened
  })
  server.addHook('agent.close.after', async ({ agent }) => {
    sessions.delete(agent.id)
  })
  server.addHook('agent.archive.after', async ({ agent }) => {
    sessions.delete(agent.id)
  })
  return () => sessions.clear()
}
