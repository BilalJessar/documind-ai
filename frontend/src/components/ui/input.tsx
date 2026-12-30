import type { ComponentProps } from 'react'
import { cn } from '@/lib/utils'

export function Input({ className, ...props }: ComponentProps<'input'>) {
  return <input data-slot="input" className={cn(
    'w-full min-w-0 rounded-lg border border-border bg-white px-3 py-3 text-base placeholder:text-slate-400 focus-visible:border-primary focus-visible:ring-3 focus-visible:ring-primary/10 focus-visible:outline-none disabled:opacity-50',
    className,
  )} {...props} />
}
