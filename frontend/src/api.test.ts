import { afterEach, expect, test, vi } from 'vitest'
import { documents, readEvents, streamChat } from './api'

afterEach(() => vi.unstubAllGlobals())

function stream(data: string, split: boolean) {
  const bytes = new TextEncoder().encode(data)
  return new ReadableStream<Uint8Array>({
    start(controller) {
      if (split) for (const b of bytes) controller.enqueue(Uint8Array.of(b))
      else controller.enqueue(bytes)
      controller.close()
    },
  })
}

test.each([true, false])('reads tokens and citations across network boundaries (split %s)', async split => {
  const body = stream(': ping\r\n\r\nevent: token\r\ndata: {"text":"دن","answerSource":"document"}\r\n\r\n' +
    'event: token\ndata: {"text":" 45","answerSource":"document"}\n\n' +
    'event: [CITATIONS]\ndata: [{"fileName":"policy.pdf","pageNumber":2}]\n\n', split)
  const parts: string[] = []
  const citations = await readEvents(body, token => parts.push(token.text))
  expect(parts.join('')).toBe('دن 45')
  expect(citations).toEqual([{ fileName: 'policy.pdf', pageNumber: 2 }])
})

test('a truncated stream is not treated as a completed answer', async () => {
  await expect(readEvents(stream('event: token\ndata: {"text":"partial"}\n\n', false), vi.fn()))
    .rejects.toThrow('interrupted')
})

test('posts scoped chat through the cookie session and retains the general AI label', async () => {
  const body = stream('event: token\ndata: {"text":"General AI","answerSource":"general_ai"}\n\n' +
    'event: [CITATIONS]\ndata: []\n\n', false)
  const fetch = vi.fn().mockResolvedValue({ ok: true, body })
  vi.stubGlobal('fetch', fetch)
  const token = vi.fn()
  const { signal } = new AbortController()
  expect(await streamChat('Why?', 'abc', signal, token)).toEqual([])
  const [path, options] = fetch.mock.calls[0]
  expect(path).toBe('/api/v1/chat/stream')
  expect(options).toMatchObject({ method: 'POST', credentials: 'same-origin', signal,
    headers: { 'X-DocuMind-Session': 'application' } })
  expect(options.headers).not.toHaveProperty('Authorization')
  expect(JSON.parse(options.body)).toEqual({ question: 'Why?', documentId: 'abc' })
  expect(token).toHaveBeenCalledWith({ text: 'General AI', answerSource: 'general_ai' })
})

test('handles proxy throttling and API errors without retrying writes', async () => {
  const fetch = vi.fn().mockResolvedValueOnce(new Response('Too many', { status: 429, headers: { 'Retry-After': '10' } }))
    .mockResolvedValueOnce(Response.json({ title: 'Workspace storage limit exceeded.' }, { status: 409 }))
  vi.stubGlobal('fetch', fetch)
  await expect(documents.reprocess('abc')).rejects.toThrow('10 seconds')
  await expect(documents.upload(new File(['a'], 'a.txt'))).rejects.toThrow('storage limit')
  expect(fetch).toHaveBeenCalledTimes(2)
})

test('rejects empty and unsupported files before upload', async () => {
  const fetch = vi.fn()
  vi.stubGlobal('fetch', fetch)
  await expect(documents.upload(new File([], 'empty.txt'))).rejects.toThrow('non-empty')
  await expect(documents.upload(new File(['raw'], 'data.bin'))).rejects.toThrow('non-empty')
  expect(fetch).not.toHaveBeenCalled()
})
