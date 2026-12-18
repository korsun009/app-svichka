import {
  defineTranslations,
  type PluginClientContext,
  useAgents,
  useComposer,
  useTranslation
} from '@getpaseo/plugin/client'
import { Action } from '@getpaseo/plugin/client/ui'
import { Image, Text, View } from 'react-native'
import { useEffect, useState } from 'react'
import { Panel } from './client/panel'
import { command, generated } from './shared/rpc'
import { messages } from './shared/strings.mjs'

const translations = defineTranslations({ resources: messages })
const title = translations.message('title')

export default function contribute(client: PluginClientContext) {
  client.addComposerItem({
    id: 'svichka',
    Component: ({ host }) => {
      const composer = useComposer()
      const { t } = useTranslation(translations)
      const agents = useAgents({ hosts: [host.id], where: (a) => a.status !== 'closed' && !a.background })
      return (
        <Action
          title={t('title')}
          icon="SlidersHorizontal"
          onPress={() => {
            const agent =
              composer.context === 'agent'
                ? agents.find((a) => client.composers({ agentId: a.id }).includes(composer))
                : undefined
            client.openScreen({
              screenId: 'studio',
              params: {
                agentId: agent?.id ?? '',
                context: composer.context,
                provider: composer.agent.provider ?? '',
                model: composer.agent.model ?? ''
              }
            })
          }}
        />
      )
    }
  })
  client.addScreen({
    id: 'studio',
    title,
    Component: (props) => <Panel {...props} client={client} key={JSON.stringify([props.host.id, props.params])} />
  })
  client.addSettingsScreen({
    id: 'settings',
    title,
    icon: 'SlidersHorizontal',
    Component: (props) => <Panel {...props} client={client} key={props.host.id} />
  })
  client.addCommandCenterItem({
    id: 'open-windows',
    title: translations.message('open'),
    icon: 'Monitor',
    context: 'global',
    async onSelect({ rpc }) {
      const result = await rpc(command, { action: 'open' })
      if (result.error) throw new Error(client.i18n.t(translations, 'denied'))
    }
  })
  client.addTimelineRenderer({
    kind: 'svichka-image',
    version: 1,
    schema: generated,
    Component: ({ theme, agentId, item }) => {
      const [image, setImage] = useState('')
      useEffect(() => {
        let live = true
        void client
          .rpc(command, { action: 'preview', file: item.data.file, agentId })
          .then((result) => {
            if (live) setImage(result.image ?? '')
          })
          .catch(() => {})
        return () => {
          live = false
        }
      }, [item.data.file, agentId])
      return (
        <View>
          {image ? (
            <Image
              resizeMode="contain"
              style={{ width: '100%', height: 240 }}
              source={{ uri: 'data:image/png;base64,' + image }}
            />
          ) : null}
          <Text selectable style={{ color: theme.colors.foreground, fontSize: theme.fontSize?.sm ?? 12 }}>
            {item.data.file} · {item.data.model}
          </Text>
        </View>
      )
    }
  })
  return () => {}
}
