import { createRoot } from 'react-dom/client'
import { BrowserRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import '@fontsource-variable/inter'
import './styles.css'
import { App } from './App'

// Served by the API at /developer/session.js, also used by Swagger.
declare function browserSession(role: 'application'): import('./App').Session

const client = new QueryClient({
  defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false, staleTime: 10_000 } },
})

createRoot(document.getElementById('root')!).render(
  <QueryClientProvider client={client}>
    <BrowserRouter basename="/app"><App session={browserSession('application')} /></BrowserRouter>
  </QueryClientProvider>,
)
