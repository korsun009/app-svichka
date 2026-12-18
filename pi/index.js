import { Type, getModels, openAIResponsesApi } from '@earendil-works/pi-ai'
import { createStudio, loadConfig } from '../paseo/server/studio.mjs'
import { install } from './extension.mjs'

export default async function svichka(pi) {
  await install(
    pi,
    createStudio(() => loadConfig('pi')),
    {
      env: process.env,
      models: getModels('openai-codex'),
      stream: openAIResponsesApi().streamSimple,
      schema: (kind) => {
        const field = Type.String({ minLength: 1, maxLength: 16000 })
        if (kind === 'audio') return Type.Object({ file: field })
        if (kind === 'image') return Type.Object({ prompt: field, file: Type.Optional(field) })
        return Type.Object({ prompt: field })
      }
    }
  )
}
