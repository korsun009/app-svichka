import { defineRpc } from '@getpaseo/plugin'
import { z } from 'zod'

export const kinds = ['search', 'image', 'audio'] as const
const id = z.string().min(1).max(256)
const file = z.string().min(1).max(1024)
const prompt = z.string().trim().min(1).max(16000)
const limit = z.object({ percentLeft: z.number(), resetAt: z.string().nullable() }).nullable()
const selection = z.object({ search: z.string(), image: z.string(), audio: z.string() })
const profile = z.object({ name: id, search: z.boolean(), image: z.boolean(), audio: z.boolean(), model: z.string() })
const view = z.object({
  profiles: z.array(
    profile.extend({
      displayName: z.string(),
      ready: z.boolean(),
      chatProvider: id,
      fiveHour: limit,
      weekly: limit,
      monthly: limit
    })
  ),
  selection,
  models: z.array(id),
  tools: z.boolean(),
  open: z.boolean(),
  configure: z.boolean(),
  attached: z.array(z.string())
})
export type ViewState = z.infer<typeof view>
export type Profile = ViewState['profiles'][number]
export type Kind = (typeof kinds)[number]
export const agentInput = {
  search: z.object({ prompt }),
  image: z.object({ prompt, file: file.optional() }),
  audio: z.object({ file })
}
export const generated = z.object({ file: z.string().regex(/^svichka-[0-9a-f-]{36}\.png$/), model: id })
export const command = defineRpc({
  name: 'svichka.studio',
  input: z.discriminatedUnion('action', [
    z.object({ action: z.literal('view'), agentId: id.optional() }),
    z.object({ action: z.literal('open') }),
    z.object({ action: z.literal('configure'), change: z.union([profile, z.object({ selection })]) }),
    z.object({ action: z.literal('preview'), file: generated.shape.file, agentId: id }),
    z.object({
      action: z.literal('run'),
      kind: z.enum(kinds),
      agentId: id.optional(),
      expected: id,
      expectedModel: id.optional(),
      prompt: prompt.optional(),
      file: file.optional(),
      recording: z.string().max(11184812).optional()
    })
  ]),
  output: z.object({
    view: view.optional(),
    error: z.string().optional(),
    text: z.string().optional(),
    image: z.string().optional(),
    model: z.string().optional(),
    file: z.string().optional()
  })
})
