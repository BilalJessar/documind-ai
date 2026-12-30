import { afterEach, expect, test, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { App } from './App'

afterEach(() => { cleanup(); vi.unstubAllGlobals() })

function mount(active: boolean, path = '/documents') {
  const session = {
    restore: vi.fn(async () => active), login: vi.fn(async () => true), logout: vi.fn(async () => {}),
  }
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[path]}>
    <App session={session} />
  </MemoryRouter></QueryClientProvider>)
  return session
}

const empty = { page: 1, pageSize: 10, total: 0, items: [] }

test('signs in without saving the key, displays the empty library and signs out', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => Response.json(empty)))
  const session = mount(false)
  const key = await screen.findByLabelText('Application key')
  fireEvent.change(key, { target: { value: 'sample-key' } })
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }))
  await screen.findByText('No documents yet')
  expect(session.login).toHaveBeenCalledWith('sample-key')
  expect(localStorage.length + sessionStorage.length).toBe(0)
  fireEvent.click(screen.getByText('Sign out'))
  await screen.findByLabelText('Application key')
  expect(session.logout).toHaveBeenCalledOnce()
})

test('restores a login, reprocesses a failure and clears the workspace on session expiry', async () => {
  const item = { id: '123', fileName: 'notes.txt', status: 'Failed', fileSizeBytes: 12,
    createdAtUtc: '2026-01-01', errorMessage: 'Processing failed' }
  const fetch = vi.fn().mockResolvedValueOnce(Response.json({ ...empty, total: 1, items: [item] }))
    .mockResolvedValueOnce(new Response(null, { status: 202 }))
    .mockResolvedValueOnce(new Response(null, { status: 401 }))
  vi.stubGlobal('fetch', fetch)
  const session = mount(true)
  fireEvent.click(await screen.findByText('Reprocess'))
  await waitFor(() => expect(fetch).toHaveBeenCalledWith('/api/v1/documents/123/reprocess',
    expect.objectContaining({ method: 'POST' })))
  await screen.findByText('Your session ended. Sign in again.')
  expect(screen.queryByText('notes.txt')).toBeNull()
  expect(session.login).not.toHaveBeenCalled()
})

test('renders a streamed answer with the page and expandable excerpt', async () => {
  const body = 'event: token\ndata: {"text":"45 days","answerSource":"document"}\n\n' +
    'event: [CITATIONS]\ndata: [{"fileName":"terms.pdf","pageNumber":2,"snippet":"Pay the invoice within 45 days."}]\n\n'
  vi.stubGlobal('fetch', vi.fn(async () => new Response(body)))
  mount(true, '/chat')
  const question = await screen.findByLabelText('Question')
  fireEvent.change(question, { target: { value: 'When is payment due?' } })
  fireEvent.click(screen.getByLabelText('Send question'))
  await screen.findByText('45 days')
  fireEvent.click(await screen.findByText('terms.pdf · Page 2'))
  expect(screen.getByText('Pay the invoice within 45 days.').closest('details')?.open).toBe(true)
})

test('retains the draft and displays the retry delay after a 429', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response('', { status: 429, headers: { 'Retry-After': '30' } })))
  mount(true, '/chat')
  const question = await screen.findByLabelText('Question')
  fireEvent.change(question, { target: { value: 'Explain the fees' } })
  fireEvent.click(screen.getByLabelText('Send question'))
  expect((await screen.findByRole('alert')).textContent).toContain('30 seconds')
  expect(screen.getByDisplayValue('Explain the fees')).toBe(question)
})
