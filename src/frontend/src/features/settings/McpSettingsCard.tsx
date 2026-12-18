import { useEffect, useMemo, useState } from 'react'
import { AlertTriangle, Copy, KeyRound, RefreshCw } from 'lucide-react'
import { toast } from 'sonner'

import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import {
  Card,
  CardContent,
  CardDescription,
  CardHeader,
  CardTitle,
} from '@/components/ui/card'
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from '@/components/ui/select'
import {
  createMcpToken,
  resetMcpSigningKey,
  type McpTokenResponse,
  type McpTokenScope,
} from '@/services/api'

import { buildMcpConfigSnippet, resolveMcpEndpointUrl } from './mcp-config'

type McpSettingsCardProps = {
  useAuth: boolean
  hasMcpSigningKey: boolean
}

const McpSettingsCard = ({ useAuth, hasMcpSigningKey }: McpSettingsCardProps) => {
  const [hasKey, setHasKey] = useState(hasMcpSigningKey)
  const [scope, setScope] = useState<McpTokenScope>('read')
  const [expiresInDays, setExpiresInDays] = useState('0')
  const [issued, setIssued] = useState<McpTokenResponse | null>(null)
  const [issuing, setIssuing] = useState(false)
  const [resetting, setResetting] = useState(false)
  const [confirmReset, setConfirmReset] = useState(false)

  useEffect(() => {
    setHasKey(hasMcpSigningKey)
    if (!hasMcpSigningKey || !useAuth) {
      setIssued(null)
      setConfirmReset(false)
    }
  }, [hasMcpSigningKey, useAuth])

  const endpointUrl = useMemo(
    () => resolveMcpEndpointUrl({ origin: window.location.origin, pathname: window.location.pathname }),
    [],
  )
  const snippet = useMemo(() => buildMcpConfigSnippet(endpointUrl, issued?.token), [endpointUrl, issued])

  const copyText = async (text: string, label: string) => {
    try {
      await navigator.clipboard.writeText(text)
      toast.success(`已复制${label}`)
    } catch {
      toast.error('复制失败，请手动选择文本复制')
    }
  }

  const onIssue = async () => {
    if (!useAuth || issuing) return
    setIssuing(true)
    try {
      const result = await createMcpToken(scope, Number(expiresInDays))
      setIssued(result)
      setHasKey(true)
      toast.success('MCP 令牌已生成，请尽快复制保存')
    } catch {
      // 错误提示由 api 层统一处理
    } finally {
      setIssuing(false)
    }
  }

  const onReset = async () => {
    if (!useAuth || resetting) return
    setResetting(true)
    try {
      await resetMcpSigningKey()
      setIssued(null)
      setConfirmReset(false)
      setHasKey(true)
      toast.success('MCP 密钥已重置，旧令牌全部失效')
    } catch {
      // 错误提示由 api 层统一处理
    } finally {
      setResetting(false)
    }
  }

  const expiresText = issued?.expiresAt
    ? `有效期至 ${new Date(issued.expiresAt).toLocaleString()}`
    : '长期有效（直到密钥重置、修改账号密码或关闭认证）'

  return (
    <Card>
      <CardHeader>
        <div className="flex flex-wrap items-center gap-2">
          <CardTitle>MCP 接入</CardTitle>
          <Badge variant="outline" className="text-[10px] font-normal">
            {hasKey ? '已生成密钥' : '未生成密钥'}
          </Badge>
        </div>
        <CardDescription>
          通过 Model Context Protocol 让 AI 助手查询或管理本服务。客户端使用独立的 Bearer 令牌，不需要填写登录账号密码；令牌只对 /mcp 生效，不能访问 /api 接口。
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-5">
        {!useAuth && (
          <div
            role="alert"
            className="flex items-start gap-3 rounded-lg border border-amber-500/50 bg-amber-500/10 p-3 text-sm text-amber-800 dark:text-amber-200"
          >
            <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0 text-amber-600 dark:text-amber-400" />
            <p>
              当前未启用访问认证：/mcp 和网页接口一样无需认证，MCP 令牌不会生效。请先在上方「访问认证」中启用认证并保存。
            </p>
          </div>
        )}

        <div className="space-y-2">
          <div className="text-sm font-medium">MCP 地址</div>
          <div className="flex items-center gap-2 rounded-md border bg-muted/40 px-3 py-2">
            <code className="min-w-0 flex-1 break-all text-xs">{endpointUrl}</code>
            <Button
              type="button"
              variant="outline"
              size="sm"
              className="shrink-0"
              onClick={() => void copyText(endpointUrl, ' MCP 地址')}
            >
              <Copy className="h-3.5 w-3.5" />
              复制
            </Button>
          </div>
          <p className="text-xs text-muted-foreground">
            地址根据当前浏览器访问地址生成，已包含协议、域名、端口和反向代理子路径。
          </p>
        </div>

        <div className="grid gap-4 sm:grid-cols-[minmax(0,1fr)_minmax(0,1fr)_auto] sm:items-end">
          <div className="space-y-2">
            <div className="text-sm font-medium">令牌权限</div>
            <Select value={scope} onValueChange={(value) => setScope(value as McpTokenScope)}>
              <SelectTrigger aria-label="令牌权限">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="read">只读（查询、诊断）</SelectItem>
                <SelectItem value="control">控制（可创建、修改、删除）</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div className="space-y-2">
            <div className="text-sm font-medium">有效期</div>
            <Select value={expiresInDays} onValueChange={setExpiresInDays}>
              <SelectTrigger aria-label="有效期">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="0">长期有效</SelectItem>
                <SelectItem value="30">30 天</SelectItem>
                <SelectItem value="90">90 天</SelectItem>
                <SelectItem value="365">365 天</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <Button type="button" onClick={() => void onIssue()} disabled={!useAuth || issuing || resetting}>
            <KeyRound className="h-4 w-4" />
            {issuing ? '生成中…' : '生成令牌'}
          </Button>
        </div>

        {issued && (
          <div className="space-y-3 rounded-lg border border-emerald-500/40 bg-emerald-500/5 p-3">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="text-sm font-medium">
                {issued.scope === 'read' ? '只读令牌已生成' : '控制令牌已生成'}
                <span className="ml-2 text-xs font-normal text-muted-foreground">{expiresText}</span>
              </div>
              <Button
                type="button"
                variant="outline"
                size="sm"
                onClick={() => void copyText(issued.token, '令牌')}
              >
                <Copy className="h-3.5 w-3.5" />
                复制令牌
              </Button>
            </div>
            <code className="block break-all rounded-md border bg-background px-3 py-2 text-xs">{issued.token}</code>
            <p className="text-xs text-muted-foreground">
              完整令牌只在生成时显示一次，页面刷新或关闭后不会再次回显；请立即复制令牌或配置片段保存。
            </p>
          </div>
        )}

        <div className="space-y-2">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <div className="text-sm font-medium">客户端配置示例</div>
            <Button
              type="button"
              variant="outline"
              size="sm"
              onClick={() => void copyText(snippet, '配置片段')}
            >
              <Copy className="h-3.5 w-3.5" />
              复制配置
            </Button>
          </div>
          <pre className="overflow-x-auto rounded-md border bg-muted/40 p-3 text-xs leading-relaxed">{snippet}</pre>
          <p className="text-xs text-muted-foreground">
            {issued
              ? '配置片段已包含刚生成的令牌；复制到支持 Streamable HTTP 的 MCP 客户端即可。不同客户端的字段名可能略有差异，以客户端文档为准。'
              : '生成令牌后配置片段会自动替换为真实令牌；未生成时为占位符。远程访问请通过 HTTPS 反向代理或 VPN。'}
          </p>
        </div>

        <div className="rounded-lg border p-3">
          <div className="flex flex-wrap items-center justify-between gap-3">
            <div className="space-y-1">
              <div className="text-sm font-medium">吊销已签发令牌</div>
              <p className="text-xs text-muted-foreground">
                重置密钥后所有 MCP 令牌立即失效；修改用户名、密码或认证开关也会自动吊销全部令牌。
              </p>
            </div>
            <Button
              type="button"
              variant="outline"
              onClick={() => setConfirmReset(true)}
              disabled={!useAuth || !hasKey || resetting || issuing}
            >
              <RefreshCw className="h-4 w-4" />
              重置 MCP 密钥
            </Button>
          </div>
          {confirmReset && (
            <div className="mt-3 flex flex-wrap items-center gap-2 rounded-md border border-destructive/40 bg-destructive/5 p-3 text-sm">
              <span className="min-w-0 flex-1">确定重置？已签发的全部 MCP 令牌将立即失效，客户端需要重新配置。</span>
              <Button
                type="button"
                variant="destructive"
                size="sm"
                onClick={() => void onReset()}
                disabled={resetting}
              >
                {resetting ? '处理中…' : '确认重置'}
              </Button>
              <Button
                type="button"
                variant="outline"
                size="sm"
                onClick={() => setConfirmReset(false)}
                disabled={resetting}
              >
                取消
              </Button>
            </div>
          )}
        </div>
      </CardContent>
    </Card>
  )
}

export default McpSettingsCard
