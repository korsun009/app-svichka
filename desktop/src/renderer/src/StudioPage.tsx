import { useEffect, useRef, useState } from 'react'
import { Download, FileUp, Globe, Image, Mic, Paperclip, Square, Unplug, X } from 'lucide-react'
import type { BackendCommand } from '../../shared/contracts'
import { Dropdown } from './Dropdown'
import { PageHeader, useBridgeQuery } from './ui'
import { translateServiceMessage, type Translator } from './locales/i18n'
import './studio.css'

const kinds = ['search','image','audio'] as const
type Kind = typeof kinds[number]
type ToolProfile = Record<Kind, boolean> & { name: string; displayName: string; model: string; ready: boolean }
type Studio = { profiles: ToolProfile[]; models: string[]; selection: Record<Kind,string> }
type Result = { text: string; image?: string; model?: string }
const allowed = { image: 'image/png,image/jpeg,image/webp', audio: 'audio/wav,audio/x-wav,audio/mpeg,audio/mp3,audio/mp4,audio/x-m4a,audio/webm,audio/ogg' }
const maxBytes = 8 * 1024 * 1024
const tabs = { search: Globe, image: Image, audio: Mic }

function modelTitle(id: string) {
  return id.replace('gpt-image-2','GPT Image 2').replace(/-(\w)/g, (_, c: string) => ' ' + c.toUpperCase()).replace(/^GPT Image 2$/, 'GPT Image 2.0')
}

async function attachment(file: File) {
  const mime = file.type.split(';')[0]
  if (file.size > maxBytes) throw new Error('studio.size')
  const data = await new Promise<string>((resolve,reject) => {
    const reader = new FileReader()
    reader.onerror = () => reject(new Error('studio.invalid'))
    reader.onload = () => resolve(String(reader.result).split(',')[1])
    reader.readAsDataURL(file)
  })
  return { file: data, mime }
}

async function invoke<T>(command: BackendCommand, payload: object) {
  const response = await window.codexSwitcher.invoke<T>(command, payload)
  if (!response.ok || response.data == null) throw new Error(response.error ?? 'studio.failed')
  return response.data
}

export function StudioPage({ t }: {t: Translator}) {
  const {data, reload, error: loadError} = useBridgeQuery<Studio>('getStudio')
  const [kind, setKind] = useState<Kind>('search')
  const [chosen, setChosen] = useState<Partial<Record<Kind,string>>>({})
  const [busy, setBusy] = useState(false)
  const [error,setError] = useState('')
  const [prompt,setPrompt] = useState('')
  const [file,setFile] = useState<File>()
  const [result,setResult] = useState<Result>()
  const [recording,setRecording] = useState(false)
  const [connecting,setConnecting] = useState(false)
  const [chat,setChat] = useState(false)
  const [configure,setConfigure] = useState(false)
  const [notice,setNotice] = useState('')
  const recorder = useRef<MediaRecorder | null>(null)
  const mounted = useRef(true)
  const profiles = data?.profiles ?? []
  const selected = chosen[kind] ?? data?.selection?.[kind]
  const profile = selected ? profiles.find(p=>p.name===selected) : profiles[0]
  const locked = busy || recording || connecting
  const enabled = !!profile?.[kind] && profile.ready
  const agentUses = !!profile && data?.selection?.[kind] === profile.name
  useEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
      cancel()
    }
  }, [])

  async function perform(action: () => Promise<void>) {
    setBusy(true); setError(''); setNotice('')
    try { await action() }
    catch (e) {
      const key = e instanceof Error && /^studio\.[a-zA-Z]+$/.test(e.message) ? e.message : 'studio.failed'
      setError(translateServiceMessage(key,t))
    } finally { setBusy(false) }
  }
  function change(next:Kind) {
    setKind(next); setPrompt(''); setFile(undefined); setResult(undefined); setError(''); setNotice('')
  }
  function configureProfile(patch: Partial<ToolProfile>) {
    if (!profile) return
    const {name, search, audio, image, model} = {...profile,...patch}
    void perform(async () => {
      await invoke('configureStudio',{name,search,audio,image,model})
      await reload()
    })
  }
  function configureSelection(value:string) {
    if (!data || !profile) return
    void perform(async () => {
      await invoke('configureStudio',{selection:{...data.selection,[kind]:value}})
      await reload()
    })
  }
  function attach(files: FileList | null) {
    if (kind==='search' || locked || !files?.length) return
    const next = files[0]
    setFile(undefined); setResult(undefined)
    if (next.size>maxBytes) setError(t('studio.size'))
    else if (files.length!==1 || !next.size || !allowed[kind].split(',').includes(next.type)) setError(t('studio.invalid'))
    else {setError(''); setFile(next)}
  }
  function run() {
    if (!profile || !enabled) return
    void perform(async () => {
      setResult(undefined)
      const media = file ? await attachment(file) : {}
      const response = await invoke<Result>('runStudio',{name:profile.name,kind,...media,
        ...(kind==='audio'?{}:{prompt}), ...(kind==='image'?{model:profile.model}:{})})
      setResult(response)
    })
  }
  function cancel() {
    const current = recorder.current
    recorder.current = null
    if (current) {
      current.onstop = null
      current.stream.getTracks().forEach(track=>track.stop())
      if (current.state !== 'inactive') current.stop()
    }
  }
  async function record() {
    setError(''); setConnecting(true)
    let stream: MediaStream | undefined
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio:true })
      if (!mounted.current) { stream.getTracks().forEach(track=>track.stop()); return }
      const current = new MediaRecorder(stream,{mimeType:'audio/webm'})
      recorder.current = current
      const chunks: Blob[] = []
      let size = 0
      current.ondataavailable = e => {
        if (recorder.current !== current) return
        size += e.data.size
        if (size > maxBytes) { cancel(); setRecording(false); setError(t('studio.size')); return }
        chunks.push(e.data)
      }
      current.onerror = () => { if(recorder.current!==current) return; cancel(); setRecording(false); setError(t('studio.micError')) }
      current.onstop = () => {
        if (recorder.current !== current) return
        current.stream.getTracks().forEach(track=>track.stop())
        recorder.current = null
        setRecording(false)
        setFile(new File(chunks,'voice.webm',{type:'audio/webm'}))
      }
      current.start(1000)
      setRecording(true); setResult(undefined); setFile(undefined)
    } catch {
      stream?.getTracks().forEach(track=>track.stop())
      setError(t('studio.micError'))
    } finally { setConnecting(false) }
  }

  return <section className="page-stack" onPaste={event=>{
    if (kind==='search'||!event.clipboardData.files?.length) return
    event.preventDefault()
    attach(event.clipboardData.files)
  }}>
    <PageHeader title={t('studio.title')} tabs={<div className="segmented" role="group" aria-label={t('studio.title')}>
      {kinds.map(k => { const Icon=tabs[k]; return <button key={k} aria-pressed={kind===k} disabled={locked}
        onClick={()=>change(k)}><Icon size={15}/>{t(`studio.${k}`)}</button> })}
    </div>} />
    {loadError && <p role="alert" className="field-error">{t('studio.failed')}</p>}
    {data && !profiles.length && <div className="panel setting-row">{t('studio.empty')}</div>}
    {profile && data && <div className="panel studio">
      <div className="studio-fields">
        <div className="field">{t('studio.profile')}
          <Dropdown label={t('studio.profile')} value={profile.name} disabled={locked}
            options={profiles.map(p=>({value:p.name,label:p.displayName}))} onChange={value=>{
              setChosen({...chosen,[kind]:value}); setResult(undefined); setError(''); setFile(undefined)
            }}/>
        </div>
        {kind==='image' && <div className="field">{t('studio.model')}
          <Dropdown label={t('studio.model')} value={profile.model} disabled={locked}
            options={data.models.map(value=>({value,label:modelTitle(value)}))}
            onChange={model=>configureProfile({model})}/></div>}
      </div>
      <div className="studio-actions">
        <label className="check-row"><input type="checkbox" checked={profile[kind]} disabled={locked}
          onChange={event=>configureProfile({[kind]:event.currentTarget.checked})}/>{t(`studio.allow.${kind}`)}</label>
        <label className="check-row"><input type="checkbox" checked={agentUses} disabled={locked || !profile[kind]}
          onChange={event=>configureSelection(event.currentTarget.checked?profile.name:'')}/>{t('studio.agent')}</label>
      </div>
      {!profile.ready && <div className="field-error">{t('studio.login')}</div>}
      {kind==='image' && <span className="field-help">{t('studio.modelHint')}</span>}
      {kind!=='audio' && <label className="field">{t('studio.prompt')}
        <textarea value={prompt} maxLength={16000} disabled={locked} onChange={e=>setPrompt(e.target.value)}
          placeholder={t(kind==='image'?'studio.describe':'studio.find')} rows={3}/></label>}
      <div className="studio-actions">
        {kind!=='search' && <>
          <label className="button studio-file"><FileUp size={15}/>{t(kind==='image'?'studio.editFile':'studio.file')}
            <input type="file" disabled={locked} accept={allowed[kind]} onChange={e=>{
              attach(e.currentTarget.files)
              e.currentTarget.value=''
            }}/>
          </label>
          {kind==='audio' && (recording ? <>
            <button className="button" onClick={()=>{if(recorder.current?.state==='recording') recorder.current.stop()}}><Square size={14}/>{t('studio.stop')}</button>
            <button className="button" onClick={()=>{cancel();setRecording(false)}}>{t('studio.cancel')}</button></> :
            <button className="button" disabled={locked || !enabled} onClick={()=>void record()}><Mic size={15}/>{t('studio.record')}</button>)}
          {file && <button className="button studio-chip" title={file.name} disabled={locked} onClick={()=>setFile(undefined)}>
            <Paperclip size={14}/><span>{file.name}</span><X size={14}/></button>}
        </>}
        <button className="button button--primary studio-submit" onClick={run}
          disabled={!enabled||locked||(kind==='audio'?!file:!prompt.trim())}>
          {busy?t('studio.wait'):t(kind==='image'&&file?'studio.edit':`studio.run.${kind}`)}</button>
      </div>
      {kind==='audio' && <span className="field-help">{t('studio.audioHint')}</span>}
      {result?.image && <><img src={'data:image/png;base64,'+result.image} alt={t('studio.result')}/>
        <a className="button" href={'data:image/png;base64,'+result.image} download="Svichka.png">
          <Download size={15}/>{t('studio.save')} · {modelTitle(result.model??profile.model)}</a></>}
      {result && kind==='search' && <div className="studio-text">{result.text}</div>}
      {result && kind==='audio' && <label className="field">{t('studio.transcript')}
        <textarea rows={5} value={result.text} onChange={e=>setResult({text:e.target.value})}/></label>}
    </div>}
    {error && <div role="alert" className="field-error">{error}</div>}
    <details className="panel studio-integrations">
      <summary>{t('studio.integrations')}</summary>
      <p className="field-help">{t('studio.permissions')}</p>
      <label className="check-row"><input type="checkbox" checked={configure} onChange={e=>setConfigure(e.target.checked)}/>{t('studio.configure')}</label>
      <label className="check-row"><input type="checkbox" checked={chat} onChange={e=>setChat(e.target.checked)}/>{t('studio.chat')}</label>
      {(['paseo','pi'] as const).map(target=><div className="studio-actions" key={target}>
        <strong>{target==='pi'?'Pi':'Paseo'}</strong>
        {(['install','remove'] as const).map(action=><button key={action} disabled={locked} className="button" onClick={()=>void perform(async()=>{
          await invoke('manageIntegration',{target,action,configure,chat:target==='pi'&&chat})
          setNotice(t(action==='install'?'studio.restart':'studio.removed'))
        })}>{action==='remove'&&<Unplug size={15}/>}{t(`studio.${action}`)}</button>)}
      </div>)}
      {notice && <p role="status">{notice}</p>}
    </details>
  </section>
}
