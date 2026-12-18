import { useMemo, useState } from 'react'

import { cn } from '@/lib/utils'
import { resolveChannelLogo } from './channel-logos'

type ChannelLogoProps = {
  name: string
  fallbackSrc?: string | null
  className?: string
  imgClassName?: string
  fallbackClassName?: string
}

type LogoCandidate = {
  key: string
  dark: string
  light: string
}

const getFallbackMark = (name: string) => {
  const trimmed = name.trim()
  const cctvMatch = trimmed.match(/^CCTV[\s-]*(\d{1,2}[K+＋]?)(?![a-z\d])/i)
  return cctvMatch?.[1] ?? trimmed.charAt(0) ?? '?'
}

export default function ChannelLogo({
  name,
  fallbackSrc,
  className,
  imgClassName,
  fallbackClassName,
}: ChannelLogoProps) {
  const builtin = useMemo(() => resolveChannelLogo(name), [name])
  const candidates = useMemo(() => {
    const list: LogoCandidate[] = []
    if (builtin) {
      list.push({ key: `builtin:${builtin.dark}`, dark: builtin.dark, light: builtin.light })
    }
    if (fallbackSrc) {
      list.push({ key: `fallback:${fallbackSrc}`, dark: fallbackSrc, light: fallbackSrc })
    }
    return list.filter((candidate, index) => list.findIndex(item => item.key === candidate.key) === index)
  }, [builtin, fallbackSrc])
  const [failedKeys, setFailedKeys] = useState<string[]>([])

  const active = candidates.find(candidate => !failedKeys.includes(candidate.key)) ?? null
  const handleError = () => {
    if (active) {
      setFailedKeys(previous => previous.includes(active.key) ? previous : [...previous, active.key])
    }
  }

  return (
    <span
      aria-hidden="true"
      className={cn(
        'inline-flex shrink-0 items-center justify-center overflow-hidden',
        !active && 'rounded-lg border bg-muted/60 font-semibold leading-none text-foreground/80',
        !fallbackClassName && 'text-[10px]',
        fallbackClassName,
        className,
      )}
    >
      {active ? (
        active.dark === active.light ? (
          <img
            src={active.dark}
            alt=""
            loading="lazy"
            decoding="async"
            className={cn('h-full w-full object-contain p-0.5', imgClassName)}
            onError={handleError}
          />
        ) : (
          <>
            <img
              src={active.light}
              alt=""
              loading="lazy"
              decoding="async"
              className={cn('h-full w-full object-contain p-0.5 dark:hidden', imgClassName)}
              onError={handleError}
            />
            <img
              src={active.dark}
              alt=""
              loading="lazy"
              decoding="async"
              className={cn('hidden h-full w-full object-contain p-0.5 dark:block', imgClassName)}
              onError={handleError}
            />
          </>
        )
      ) : (
        getFallbackMark(name)
      )}
    </span>
  )
}
