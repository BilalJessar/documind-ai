import { useEffect, useRef, useState } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import { ArrowUp, BookOpen, ChevronDown, Files, MessageSquarePlus, Square } from 'lucide-react'
import { Button, buttonVariants } from '@/components/ui/button'
import { documents, streamChat, type Citation, type Token } from './api'
import { Loading, Notice } from './common'

type Exchange = { question: string, answer: string, source?: Token['answerSource'], citations?: Citation[], stopped?: boolean }

export function Chat() {
  const [params] = useSearchParams()
  const id = params.get('document') || undefined
  return <Conversation key={id || 'all'} id={id} />
}

function Conversation({ id }: { id?: string }) {
  const [history, setHistory] = useState<Exchange[]>([])
  const [draft, setDraft] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>()
  const active = useRef<AbortController | null>(null)
  const log = useRef<HTMLDivElement>(null)
  const follow = useRef(true)
  const current = useQuery({
    queryKey: ['documents', 'selected', id],
    enabled: Boolean(id),
    queryFn: ({ signal }) => documents.one(id!, signal),
  })
  const ready = !id || current.data?.status === 'Completed'

  useEffect(() => () => active.current?.abort(), [])
  useEffect(() => {
    if (log.current && follow.current) log.current.scrollTop = log.current.scrollHeight
  }, [history, error])

  async function send(text: string) {
    const question = text.trim()
    if (!question || active.current || !ready) return
    const controller = new AbortController()
    active.current = controller
    follow.current = true
    setBusy(true)
    setDraft('')
    setError(null)
    const turn: Exchange = { question, answer: '' }
    const publish = () => setHistory([...history, { ...turn }])
    publish()
    try {
      turn.citations = await streamChat(question, id, controller.signal, token => {
        turn.answer += token.text
        turn.source = token.answerSource
        publish()
      })
    } catch (e) {
      turn.stopped = true
      if (!controller.signal.aborted) { setError(e); setDraft(question) }
    } finally {
      publish()
      active.current = null
      setBusy(false)
    }
  }

  return <main className="chat">
    <div className="chat-tools">
      <Files size={19} />
      <strong title={current.data?.fileName}>{id ? current.data?.fileName || 'Selected document' : 'All documents'}</strong>
      <Link to={id ? '/chat' : '/documents'}>{id ? 'Use all files' : 'Choose a file'}</Link>
      <Button variant="outline" size="sm" disabled={busy || !history.length} className="ml-auto"
        aria-label="New chat" onClick={() => { setHistory([]); setError(null); setDraft('') }}>
        <MessageSquarePlus /><span>New chat</span></Button>
    </div>
    <div className="transcript" ref={log} onScroll={e => {
      const panel = e.currentTarget
      follow.current = panel.scrollHeight - panel.scrollTop - panel.clientHeight < 80
    }}>
      {!ready ? current.isLoading ? <Loading label="Opening document…" /> :
        <div className="chat-start"><Notice error={current.error || new Error('This document is not ready for chat.')} />
          <Link to="/documents" className={buttonVariants({ variant: 'outline' })}>View documents</Link></div>
      : !history.length ? <div className="chat-start">
        <img width="62" height="62" src="/app/mark.svg" alt="" />
        <h1>What would you like to know?</h1>
        <p>{id ? 'Ask about this file or start with a summary.' : 'Search across completed documents, or choose a specific file.'}</p>
        {id && <Button variant="outline" onClick={() => send('Summarize this document')}><BookOpen />Summarize this document</Button>}
      </div> : <div role="log" aria-label="Chat messages">
        {history.map((turn, i) => <article key={i}>
          <p className="question" dir="auto">{turn.question}</p>
          <div className="answer">
            <h3><img width="26" height="26" src="/app/mark.svg" alt="" />DocuMind AI
              {turn.source === 'general_ai' && <small>General knowledge</small>}
            </h3>
            <p dir="auto">{turn.answer || (!turn.stopped && 'Looking for an answer…')}</p>
            {turn.stopped && <small>Response stopped.</small>}
            {turn.citations?.map((source, n) => <details key={n}>
              <summary><BookOpen size={16} /><span>{source.fileName} · Page {source.pageNumber}</span><ChevronDown size={16} /></summary>
              <blockquote dir="auto">{source.snippet}</blockquote>
            </details>)}
          </div>
        </article>)}
      </div>}
      {error != null && <Notice error={error} />}
    </div>
    <form className="composer" onSubmit={e => { e.preventDefault(); void send(draft) }}>
      <div><textarea rows={2} maxLength={4000} value={draft} disabled={!ready || busy}
        placeholder="Ask a question…" aria-label="Question" onChange={e => setDraft(e.target.value)}
        onKeyDown={e => {
          if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) {
            e.preventDefault()
            void send(draft)
          }
        }} />
        {busy ? <Button key="stop" type="button" size="icon" aria-label="Stop response"
          onClick={() => active.current?.abort()}><Square /></Button> :
          <Button key="send" size="icon" aria-label="Send question" disabled={!draft.trim() || !ready}><ArrowUp /></Button>}
      </div>
      <p>Each question stands alone. Check the cited pages for details.</p>
    </form>
  </main>
}
