import { useEffect, useState, type FormEvent } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { Link, Navigate, NavLink, Route, Routes } from 'react-router-dom'
import { ArrowRight, ArrowUpRight, Eye, EyeOff, Files, KeyRound, LogOut, MessageSquareText } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Brand, Loading, Notice } from './common'
import { Documents } from './Documents'
import { Chat } from './Chat'

export type Session = {
  restore(): Promise<boolean>
  login(key: string): Promise<boolean>
  logout(): Promise<void>
}

export function App({ session }: { session: Session }) {
  const [active, setActive] = useState<boolean>()
  const [error, setError] = useState<unknown>()
  const [busy, setBusy] = useState(false)
  const [visible, setVisible] = useState(false)
  const client = useQueryClient()

  useEffect(() => {
    const expired = () => {
      client.clear()
      setActive(false)
      setVisible(false)
      setError(new Error('Your session ended. Sign in again.'))
    }
    window.addEventListener('documind:expired', expired)
    session.restore().then(setActive).catch(e => { setActive(false); setError(e) })
    return () => window.removeEventListener('documind:expired', expired)
  }, [session, client])

  async function signIn(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const input = event.currentTarget.elements.namedItem('key') as HTMLInputElement
    const key = input.value.trim()
    input.value = ''
    setBusy(true)
    setVisible(false)
    setError(null)
    try {
      if (!key || !await session.login(key)) throw new Error('Invalid application key. Check your key and try again.')
      setActive(true)
    } catch (e) { setError(e) }
    finally { setBusy(false) }
  }

  async function signOut() {
    setBusy(true)
    try {
      await session.logout()
      client.clear()
      setActive(false)
    } catch (e) { setError(e) }
    finally { setBusy(false) }
  }

  if (active === undefined) return <Loading label="Checking your session…" />
  if (!active) return <main className="login">
    <section className="hero">
      <Brand />
      <img className="hero-art" src="/app/papers.svg" alt="" />
      <div className="hero-caption">
        <h1>Your documents,<br /><em>in conversation.</em></h1>
        <p>Ask questions across your files and follow every citation back to the page.</p>
      </div>
    </section>
    <div className="access">
      <form onSubmit={signIn}>
        <h2>Welcome back</h2>
        <p>Sign in to your document workspace.</p>
        <label htmlFor="key">Application key</label>
        <div className="keybox">
          <KeyRound size={19} />
          <Input id="key" name="key" type={visible ? 'text' : 'password'} autoComplete="off" required
            className="h-13 px-11 text-[15px]" placeholder="Enter your application key" disabled={busy} />
          <Button variant="ghost" size="icon" type="button" aria-label={visible ? 'Hide key' : 'Show key'}
            onClick={() => setVisible(!visible)}>{visible ? <EyeOff /> : <Eye />}</Button>
        </div>
        {error != null && <Notice error={error} />}
        <Button type="submit" className="w-full h-13 mt-5 text-[15px]" disabled={busy}>
          {busy ? 'Signing in…' : 'Sign in'} <ArrowRight /></Button>
        <div className="key-help">Need an application key? <a href="/developer">Developer dashboard <ArrowUpRight size={15} /></a></div>
      </form>
    </div>
  </main>

  return <>
    <header className="topbar">
      <div className="frame">
        <Link to="/"><Brand /></Link>
        <nav aria-label="Workspace">
          <NavLink to="/documents"><Files />Documents</NavLink>
          <NavLink to="/chat"><MessageSquareText />Chat</NavLink>
        </nav>
        <a href="/developer" className="account" aria-label="Manage API keys" title="Manage API keys">
          <KeyRound /><span>Manage keys</span><ArrowUpRight /></a>
        <Button variant="outline" size="sm" disabled={busy} onClick={signOut}><LogOut />Sign out</Button>
      </div>
    </header>
    {error != null && <div className="frame"><Notice error={error} /></div>}
    <Routes>
      <Route path="/documents" element={<Documents />} />
      <Route path="/chat" element={<Chat />} />
      <Route path="*" element={<Navigate to="/documents" replace />} />
    </Routes>
  </>
}
