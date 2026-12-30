export type DocumentInfo = {
  id: string
  fileName: string
  fileSizeBytes: number
  createdAtUtc: string
  status: 'Pending' | 'Processing' | 'Completed' | 'Failed'
  errorMessage: string | null
}
export type Page = { items: DocumentInfo[], total: number, page: number, pageSize: number }
export type Citation = { documentId: string, fileName: string, pageNumber: number, snippet: string }
export type Token = { text: string, answerSource: 'document' | 'general_ai' }

export class ApiError extends Error {
  readonly status: number
  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

export function message(error: unknown) {
  return error instanceof Error && !(error instanceof TypeError)
    ? error.message : 'Connection interrupted. Check your network and try again.'
}

async function request(path: string, init: RequestInit = {}) {
  const response = await fetch('/api/v1/' + path, {
    ...init, credentials: 'same-origin', cache: 'no-store', redirect: 'error',
    headers: { ...init.headers, 'X-DocuMind-Session': 'application' },
  })
  if (response.ok) return response
  const { status } = response
  if (status === 401 || status === 403) {
    window.dispatchEvent(new Event('documind:expired'))
    throw new ApiError(status, 'Your session ended. Sign in again.')
  }
  const problem = await response.json().catch(() => null)
  if (status === 429) {
    const delay = Number(response.headers.get('Retry-After'))
    const retry = delay > 0 && delay < 3600 ? ' Try again in ' + delay + ' seconds.' : ''
    throw new ApiError(status, (problem?.title || 'Too many requests. Please wait a moment.') + retry)
  }
  throw new ApiError(status, problem?.detail || problem?.title ||
    (status === 413 ? 'Choose a file up to 25 MiB.' : 'Request failed. Please try again.'))
}

export const documents = {
  async page(page: number, signal: AbortSignal): Promise<Page> {
    return (await request('documents?pageSize=10&page=' + page, { signal })).json()
  },
  async one(id: string, signal: AbortSignal): Promise<DocumentInfo> {
    if (!/^[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(id))
      throw new Error('Invalid document link.')
    return (await request('documents/' + encodeURIComponent(id), { signal })).json()
  },
  async upload(file: File): Promise<DocumentInfo> {
    if (!file.size || file.size > 25 * 1024 * 1024 || !/\.(pdf|docx|txt)$/i.test(file.name))
      throw new Error('Choose a non-empty PDF, DOCX or TXT file up to 25 MiB.')
    const body = new FormData()
    body.append('file', file)
    return (await request('documents', { method: 'POST', body })).json()
  },
  remove: (id: string) => request('documents/' + id, { method: 'DELETE' }),
  reprocess: (id: string) => request('documents/' + id + '/reprocess', { method: 'POST' }),
}

export async function streamChat(question: string, documentId: string | undefined,
  signal: AbortSignal, onToken: (token: Token) => void) {
  const response = await request('chat/stream', {
    method: 'POST', signal, headers: { 'Content-Type': 'application/json', Accept: 'text/event-stream' },
    body: JSON.stringify({ question, documentId }),
  })
  if (!response.body) throw new Error('The server returned an empty response.')
  return readEvents(response.body, onToken)
}

// Network chunks may split a UTF-8 character, a field name or the blank line between events.
export async function readEvents(body: ReadableStream<Uint8Array>, onToken: (token: Token) => void): Promise<Citation[]> {
  const reader = body.getReader()
  const decoder = new TextDecoder()
  let buffer = ''
  let citations: Citation[] | undefined
  try {
    while (true) {
      const { value, done } = await reader.read()
      if (done) {
        if (citations) return citations
        throw new Error('The answer was interrupted before sources arrived. Try again.')
      }
      buffer += decoder.decode(value, { stream: true })
      for (let end; (end = /\r?\n\r?\n/.exec(buffer));) {
        const lines = buffer.slice(0, end.index).split(/\r?\n/)
        buffer = buffer.slice(end.index + end[0].length)
        const event = lines.find(l => l.startsWith('event:'))?.slice(6).trim()
        if (event !== 'token' && event !== '[CITATIONS]') continue
        const data = lines.filter(l => l.startsWith('data:')).map(l => l.slice(5).trimStart()).join('\n')
        const payload = JSON.parse(data)
        if (event === '[CITATIONS]' && Array.isArray(payload)) {
          citations = payload
          continue
        }
        if (event !== 'token' || typeof payload?.text !== 'string') throw new Error('Invalid chat response.')
        onToken(payload)
      }
    }
  } catch (error) {
    await reader.cancel().catch(() => {})
    throw error
  } finally {
    reader.releaseLock()
  }
}
