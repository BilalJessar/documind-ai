import type { ComponentProps } from 'react'
import { cva, type VariantProps } from 'class-variance-authority'
import { cn } from '@/lib/utils'

export const buttonVariants = cva(
  'inline-flex shrink-0 items-center justify-center gap-2 rounded-lg text-sm font-semibold transition-colors disabled:opacity-50 disabled:cursor-not-allowed [&_svg]:size-[18px]',
  {
    variants: {
      variant: {
        default: 'bg-primary text-white shadow-sm hover:bg-primary-dark',
        outline: 'border border-border bg-white text-ink hover:bg-muted',
        ghost: 'text-secondary hover:bg-muted hover:text-ink',
        destructive: 'bg-red-700 text-white hover:bg-red-800',
      },
      size: { default: 'h-10 px-4', icon: 'size-10', sm: 'h-9 px-3 text-[13px]' },
    },
    defaultVariants: { variant: 'default', size: 'default' },
  },
)

export function Button({ className, variant, size, ...props }:
  ComponentProps<'button'> & VariantProps<typeof buttonVariants>) {
  return <button data-slot="button" className={cn(buttonVariants({ variant, size, className }))} {...props} />
}
