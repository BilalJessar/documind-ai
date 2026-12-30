import { AlertCircle, LoaderCircle } from 'lucide-react'
import { message } from './api'
import { Button } from '@/components/ui/button'

export function Notice({ error, retry }: { error: unknown, retry?: () => void }) {
  return <div role="alert" className="notice">
    <AlertCircle size={18} className="shrink-0" />
    <span>{message(error)}</span>
    {retry && <Button size="sm" variant="outline" onClick={retry}>Retry</Button>}
  </div>
}

export function Loading({ label }: { label: string }) {
  return <p role="status" className="flex items-center justify-center gap-2 text-sm text-secondary py-10">
    <LoaderCircle className="animate-spin" size={18} />{label}
  </p>
}

export function Brand() {
  return <span className="brand"><img src="/app/mark.svg" alt="" width="36" height="36" />
    DocuMind<span>AI</span></span>
}
