import { useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ChevronLeft, ChevronRight, FileText, LoaderCircle, MessageSquareText, RefreshCw, RotateCcw, Trash2, UploadCloud } from 'lucide-react'
import { Button, buttonVariants } from '@/components/ui/button'
import { documents, type DocumentInfo } from './api'
import { Loading, Notice } from './common'

function fileSize(bytes: number) {
  if (bytes < 1024) return bytes + ' B'
  if (bytes < 1048576) return Math.ceil(bytes / 1024) + ' KB'
  return (bytes / 1048576).toFixed(1) + ' MB'
}

type Action = { type: 'upload', file: File } | { type: 'delete' | 'retry', item: DocumentInfo }

export function Documents() {
  const input = useRef<HTMLInputElement>(null)
  const dialog = useRef<HTMLDialogElement>(null)
  const [selected, setSelected] = useState<DocumentInfo>()
  const [page, setPage] = useState(1)
  const [dragging, setDragging] = useState(false)
  const [feedback, setFeedback] = useState('')
  const [dropError, setDropError] = useState<Error>()
  const client = useQueryClient()
  const list = useQuery({
    queryKey: ['documents', page],
    queryFn: ({ signal }) => documents.page(page, signal),
    refetchInterval: query => !query.state.error && query.state.data?.items.some(
      d => d.status === 'Pending' || d.status === 'Processing') ? 12000 : false,
  })
  const action = useMutation({
    mutationFn: async (job: Action) => {
      if (job.type === 'upload') await documents.upload(job.file)
      else if (job.type === 'delete') await documents.remove(job.item.id)
      else await documents.reprocess(job.item.id)
    },
    onMutate: () => { setFeedback(''); setDropError(undefined) },
    onSuccess: async (_, job) => {
      const next = job.type === 'upload' ? 1 :
        job.type === 'delete' && list.data?.items.length === 1 ? Math.max(page - 1, 1) : page
      setPage(next)
      setFeedback({ upload: 'File uploaded.', retry: 'Reprocessing requested.', delete: 'Document deleted.' }[job.type])
      await client.invalidateQueries({ queryKey: ['documents'] })
    },
  })
  const upload = (file?: File) => {
    if (file && !action.isPending) action.mutate({ type: 'upload', file })
  }
  const uploading = action.isPending && action.variables?.type === 'upload'
  const data = list.data
  const totalPages = data ? Math.ceil(data.total / data.pageSize) : 0

  return <main className="frame library">
    <div className="heading">
      <div><h1>Documents</h1><p>Upload and manage the files you use in chat.</p></div>
      <Button onClick={() => input.current?.click()} disabled={action.isPending}>
        <UploadCloud />{uploading ? 'Uploading…' : 'Upload file'}
      </Button>
    </div>
    <input type="file" ref={input} aria-label="Choose a document" accept=".pdf,.docx,.txt" hidden
      onChange={event => { upload(event.target.files?.[0]); event.target.value = '' }} />
    <button type="button" disabled={action.isPending} className={'dropzone' + (dragging ? ' dragging' : '')}
      onClick={() => input.current?.click()}
      onDragOver={e => { e.preventDefault(); setDragging(true) }}
      onDragLeave={() => setDragging(false)}
      onDrop={e => {
        e.preventDefault()
        setDragging(false)
        if (e.dataTransfer.files.length !== 1) {
          setFeedback('')
          setDropError(new Error('Drop one file at a time.'))
        } else upload(e.dataTransfer.files[0])
      }}>
      <img src="/app/papers.svg" alt="" />
      <span><strong>{uploading ? 'Uploading your document…' : <>Drop a file here or <u>browse</u></>}</strong>
        <small>PDF, DOCX or TXT · Up to 25 MiB per file</small></span>
    </button>
    {(dropError || action.error) && <Notice error={dropError || action.error} />}
    {feedback && <p role="status" className="feedback">{feedback}</p>}
    <section className="files" aria-label="Document library">
      <div className="list-heading"><h2>All files</h2>
        {data && <span>{data.total}</span>}
        <Button className="ml-auto" variant="ghost" size="sm" disabled={list.isFetching}
          onClick={() => list.refetch()}><RefreshCw className={list.isFetching ? 'animate-spin' : ''} />Refresh</Button>
      </div>
      {list.isPending && <Loading label="Loading documents…" />}
      {list.error && <Notice error={list.error} retry={list.refetch} />}
      {data && data.total === 0 && <div className="empty-files">
        <FileText size={32} /><h3>No documents yet</h3><p>Upload your first file to ask questions about it.</p>
      </div>}
      {data && data.items.length > 0 && <>
        <div className="file-row columns" aria-hidden="true"><span>File name</span><span>Uploaded</span><span>Status</span><span>Actions</span></div>
        <ul>{data.items.map(item => {
          const ext = item.fileName.split('.').pop()?.toLowerCase()
          return <li className="file-row" key={item.id}>
            <div className="file-title">
              <span className={'file-icon ' + ext}><FileText size={21} /></span>
              <div><h3 title={item.fileName}>{item.fileName}</h3>
                <small>{ext?.toUpperCase()} · {fileSize(item.fileSizeBytes)}</small></div>
            </div>
            <time dateTime={item.createdAtUtc}>{new Date(item.createdAtUtc).toLocaleDateString(undefined,
              { month: 'short', day: 'numeric', year: 'numeric' })}</time>
            <span className={'state ' + item.status}>
              {['Pending', 'Processing'].includes(item.status) && <LoaderCircle size={13} className="animate-spin" />}
              {item.status}
            </span>
            <div className="file-actions">
              {item.status === 'Completed' && <Link to={'/chat?document=' + item.id}
                className={buttonVariants({ variant: 'outline', size: 'sm' })} aria-label={'Chat with ' + item.fileName}>
                <MessageSquareText />Chat</Link>}
              {item.status === 'Failed' && <Button variant="outline" size="sm" disabled={action.isPending}
                onClick={() => action.mutate({ type: 'retry', item })}><RotateCcw />Reprocess</Button>}
              <Button variant="ghost" size="icon" className="hover:text-red-700" disabled={action.isPending}
                aria-label={'Delete ' + item.fileName} title="Delete"
                onClick={() => { setSelected(item); dialog.current?.showModal() }}><Trash2 /></Button>
            </div>
            {item.errorMessage && <p className="reason">{item.errorMessage}</p>}
          </li>
        })}</ul>
      </>}
      {totalPages > 1 && <div className="paginator">
        <Button variant="outline" size="icon" aria-label="Previous page" disabled={page === 1} onClick={() => setPage(page - 1)}><ChevronLeft /></Button>
        Page {page} of {totalPages}
        <Button variant="outline" size="icon" aria-label="Next page" disabled={page >= totalPages} onClick={() => setPage(page + 1)}><ChevronRight /></Button>
      </div>}
    </section>
    <dialog ref={dialog} aria-labelledby="delete-title">
      <h2 id="delete-title">Delete document?</h2>
      <p>This permanently removes <strong>{selected?.fileName}</strong> and its summary.</p>
      <div className="flex gap-3 justify-end">
        <Button variant="outline" onClick={() => dialog.current?.close()}>Cancel</Button>
        <Button variant="destructive" onClick={() => {
          dialog.current?.close()
          if (selected) action.mutate({ type: 'delete', item: selected })
        }}>Delete</Button>
      </div>
    </dialog>
  </main>
}
