import { resolveConnectionStatus, useAppContext } from "@/app/context"
import { useNow } from "@/features/shared/now-context"
import { cn } from "@/lib/utils"
import {
  Tooltip,
  TooltipContent,
  TooltipProvider,
  TooltipTrigger,
} from "@/components/ui/tooltip"

export function ServerConnectionIndicator() {
  const { wsConnectionStatus, browserOnline, lastApiSuccessAt } = useAppContext()
  const connectionStatus = resolveConnectionStatus(
    { wsConnectionStatus, browserOnline, lastApiSuccessAt },
    useNow().getTime(),
  )

  const { label, dotClass, textClass } = (() => {
    if (connectionStatus === "connected") {
      return { label: "服务在线", dotClass: "bg-success", textClass: "text-primary" }
    }
    if (connectionStatus === "connecting") {
      return { label: "连接中", dotClass: "bg-muted-foreground/70 animate-pulse", textClass: "text-muted-foreground" }
    }
    if (connectionStatus === "reconnecting") {
      return { label: "重连中", dotClass: "bg-warning animate-pulse", textClass: "text-warning" }
    }
    return { label: "已断开", dotClass: "bg-destructive", textClass: "text-destructive" }
  })()

  return (
    <TooltipProvider delayDuration={150}>
      <Tooltip>
        <TooltipTrigger asChild>
          <span
            tabIndex={0}
            role="status"
            aria-label={`服务器连接：${label}`}
            className={cn(
              "inline-flex cursor-default items-center gap-1.5 whitespace-nowrap rounded-md text-xs font-medium outline-none focus-visible:ring-2 focus-visible:ring-ring/50",
              textClass,
            )}
          >
            <span className={cn("h-1.5 w-1.5 shrink-0 rounded-full", dotClass)} aria-hidden="true" />
            {label}
          </span>
        </TooltipTrigger>
        <TooltipContent>
          <p>服务器连接：{label}</p>
        </TooltipContent>
      </Tooltip>
    </TooltipProvider>
  )
}
