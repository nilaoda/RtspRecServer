import { useForm } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import * as z from 'zod'
import { AlertTriangle, Lightbulb } from 'lucide-react'

import { useAppContext } from '../../app/context'
import type { AppConfig } from '../../types'
import Loading from '../shared/Loading'
import PageHeader from '../shared/PageHeader'
import McpSettingsCard from './McpSettingsCard'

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
  Form,
  FormControl,
  FormDescription,
  FormField,
  FormItem,
  FormLabel,
  FormMessage,
} from '@/components/ui/form'
import { Input } from '@/components/ui/input'
import { Switch } from '@/components/ui/switch'
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from '@/components/ui/select'

const restartLabels: Record<string, string> = {
  port: '端口',
  host: '监听地址',
  https: 'HTTPS 访问',
}

const settingsSchema = z
  .object({
    siteName: z.string().max(40, '网站名称不能超过 40 个字符'),
    timeZone: z.string().min(1, '时区不能为空'),
    huaweiTimeOffsetHours: z.coerce.number().int('必须是整数').min(-14, '范围 -14 到 +14').max(14, '范围 -14 到 +14'),
    zteTimeOffsetHours: z.coerce.number().int('必须是整数').min(-14, '范围 -14 到 +14').max(14, '范围 -14 到 +14'),
    port: z.coerce.number().int('必须是整数').min(1, '端口范围 1-65535').max(65535, '端口范围 1-65535'),
    host: z.string().min(1, '监听地址不能为空'),
    httpsEnabled: z.boolean(),
    httpsPort: z.coerce.number().int('必须是整数').min(1, '端口范围 1-65535').max(65535, '端口范围 1-65535'),
    recordPath: z.string().min(1, '录制目录不能为空'),
    useAuth: z.boolean(),
    username: z.string(),
    password: z.string(),
    maxRecordingTasks: z.coerce.number().int('必须是整数').min(1, '最大并发收流数必须大于 0'),
    maxRecordingWriters: z.coerce.number().int('必须是整数').min(0, '最大同时写盘任务数不能小于 0'),
    maxAutoRetries: z.coerce.number().int('必须是整数').min(0, '范围 0-5').max(5, '范围 0-5'),
    hlsPlaybackConcurrency: z.coerce.number().int('必须是整数').min(1, '范围 1-8').max(8, '范围 1-8'),
    recordingTransport: z.enum(['MP2T/TCP', 'MP2T/RTP/TCP']),
    allowRtspPlaybackExtension: z.boolean(),
    preferRtspLiveRecording: z.boolean(),
    writeRecordingLog: z.boolean(),
    taskErrorLogMaxEntries: z.coerce
      .number()
      .int('必须是整数')
      .min(100, '范围 100-50000')
      .max(50_000, '范围 100-50000'),
    epgUrl: z
      .string()
      .min(1, '节目表地址不能为空')
      .refine((value) => /^https?:\/\//i.test(value), '请输入 http(s) 地址'),
    epgUpdateTime: z.string().regex(/^([01]\d|2[0-3]):[0-5]\d$/, '格式为 HH:mm'),
    epgRefreshIntervalHours: z.coerce
      .number()
      .int('必须是整数')
      .min(1, '范围 1-24 小时')
      .max(24, '范围 1-24 小时'),
    epgCacheDurationHours: z.coerce.number().int('必须是整数').min(1, '必须大于 0').max(720, '最多 720 小时'),
  })
  .superRefine((values, ctx) => {
    if (values.useAuth && !values.username.trim()) {
      ctx.addIssue({ code: 'custom', path: ['username'], message: '启用认证时用户名不能为空' })
    }
    if (values.httpsEnabled && values.httpsPort === values.port) {
      ctx.addIssue({ code: 'custom', path: ['httpsPort'], message: 'HTTPS 端口不能与监听端口相同' })
    }
  })

type SettingsFormValues = z.infer<typeof settingsSchema>

function RestartBadge() {
  return (
    <Badge
      variant="outline"
      className="border-amber-500/40 bg-amber-500/10 text-[10px] font-normal text-amber-600 dark:text-amber-400"
    >
      需重启
    </Badge>
  )
}

const SettingsPage = () => {
  const { appConfig, configLoading, reloadConfig } = useAppContext()

  if (appConfig) return <SettingsForm appConfig={appConfig} />
  if (configLoading) return <Loading tip="正在加载配置…" />

  return (
    <Card className="max-w-4xl">
      <CardHeader>
        <CardTitle>加载配置失败</CardTitle>
        <CardDescription>请重试。读取服务端配置后才能修改设置。</CardDescription>
      </CardHeader>
      <CardContent>
        <Button type="button" variant="outline" onClick={() => void reloadConfig()}>重试</Button>
      </CardContent>
    </Card>
  )
}

function getSettingsValues(appConfig: AppConfig): SettingsFormValues {
  return {
    siteName: appConfig.siteName,
    timeZone: appConfig.timeZone,
    huaweiTimeOffsetHours: appConfig.huaweiTimeOffsetHours,
    zteTimeOffsetHours: appConfig.zteTimeOffsetHours,
    port: appConfig.port,
    host: appConfig.host.join(', '),
    httpsEnabled: appConfig.https.enabled,
    httpsPort: appConfig.https.port,
    recordPath: appConfig.recordPath,
    useAuth: appConfig.useAuth,
    username: appConfig.username,
    password: '',
    maxRecordingTasks: appConfig.maxRecordingTasks,
    maxRecordingWriters: appConfig.maxRecordingWriters,
    maxAutoRetries: appConfig.maxAutoRetries ?? 0,
    hlsPlaybackConcurrency: appConfig.hlsPlaybackConcurrency,
    recordingTransport: appConfig.recordingTransport,
    allowRtspPlaybackExtension: appConfig.allowRtspPlaybackExtension,
    preferRtspLiveRecording: appConfig.preferRtspLiveRecording,
    writeRecordingLog: appConfig.writeRecordingLog,
    taskErrorLogMaxEntries: appConfig.taskErrorLogMaxEntries,
    epgUrl: appConfig.epg.url,
    epgUpdateTime: appConfig.epg.updateTime,
    epgRefreshIntervalHours: appConfig.epg.refreshIntervalHours,
    epgCacheDurationHours: appConfig.epg.cacheDurationHours,
  }
}

const SettingsForm = ({ appConfig }: { appConfig: AppConfig }) => {
  const { updateConfig } = useAppContext()
  const restartFields = appConfig.restartRequiredFields ?? []
  const initialValues = getSettingsValues(appConfig)
  const form = useForm<SettingsFormValues>({
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    resolver: zodResolver(settingsSchema) as any,
    defaultValues: initialValues,
    values: initialValues,
    resetOptions: { keepDirtyValues: true },
  })
  // 订阅 dirtyFields，让后台刷新只回填未编辑的字段。
  void form.formState.dirtyFields

  const onSave = async (values: SettingsFormValues) => {
    const hosts = values.host
      .split(/[,\s]+/)
      .map((host) => host.trim())
      .filter(Boolean)
    if (hosts.length === 0) {
      form.setError('host', { message: '监听地址不能为空' })
      return
    }

    try {
      const saved = await updateConfig({
        siteName: values.siteName.trim(),
        timeZone: values.timeZone.trim(),
        huaweiTimeOffsetHours: values.huaweiTimeOffsetHours,
        zteTimeOffsetHours: values.zteTimeOffsetHours,
        port: values.port,
        host: hosts,
        https: {
          enabled: values.httpsEnabled,
          port: values.httpsPort,
        },
        recordPath: values.recordPath.trim(),
        useAuth: values.useAuth,
        username: values.username.trim(),
        password: values.password ? values.password : null,
        maxRecordingTasks: values.maxRecordingTasks,
        maxRecordingWriters: values.maxRecordingWriters,
        maxAutoRetries: values.maxAutoRetries,
        hlsPlaybackConcurrency: values.hlsPlaybackConcurrency,
        recordingTransport: values.recordingTransport,
        allowRtspPlaybackExtension: values.allowRtspPlaybackExtension,
        preferRtspLiveRecording: values.preferRtspLiveRecording,
        writeRecordingLog: values.writeRecordingLog,
        taskErrorLogMaxEntries: values.taskErrorLogMaxEntries,
        epg: {
          url: values.epgUrl.trim(),
          updateTime: values.epgUpdateTime,
          refreshIntervalHours: values.epgRefreshIntervalHours,
          cacheDurationHours: values.epgCacheDurationHours,
        },
      })
      form.reset(getSettingsValues(saved), { keepDirtyValues: false })
    } catch {
      // 错误提示由 api 层统一处理
    }
  }

  return (
    <div className="max-w-5xl space-y-5">
      <PageHeader
        title="应用配置"
        description="站点信息、访问认证、HTTPS、录制与节目表等全局设置；除标注「需重启」的项外，保存后立即生效。"
        actions={(
          <Button type="submit" form="settings-form" disabled={form.formState.isSubmitting} className="w-full sm:w-auto">
            {form.formState.isSubmitting ? '保存中…' : '保存配置'}
          </Button>
        )}
      />

      {restartFields.length > 0 && (
        <div
          role="alert"
          className="flex items-start gap-3 rounded-lg border border-warning/40 bg-warning/10 p-4"
        >
          <AlertTriangle className="mt-0.5 h-5 w-5 shrink-0 text-warning" />
          <div className="space-y-1">
            <div className="font-semibold text-warning">需要重启服务才能生效</div>
            <p className="text-sm text-foreground/80">
              已保存的修改（{restartFields.map((field) => restartLabels[field] ?? field).join('、')}
              ）仅在重启服务后生效，重启后本提示会自动消失。
            </p>
          </div>
        </div>
      )}

      <Form {...form}>
        <form id="settings-form" onSubmit={form.handleSubmit(onSave)} inert={form.formState.isSubmitting} className="space-y-5">
          <Card>
            <CardHeader>
              <CardTitle>站点信息</CardTitle>
              <CardDescription>用于区分同一局域网内的多个部署，例如「家庭直播」「录制中心」。保存后立即生效。</CardDescription>
            </CardHeader>
            <CardContent>
              <FormField
                control={form.control}
                name="siteName"
                render={({ field }) => (
                  <FormItem className="max-w-md">
                    <FormLabel>网站名称</FormLabel>
                    <FormControl>
                      <Input placeholder="RTSP Hub" maxLength={40} {...field} />
                    </FormControl>
                    <FormDescription>
                      显示在侧边栏、手机顶部栏和浏览器标签页；留空使用默认名称 RTSP Hub。
                    </FormDescription>
                    <FormMessage />
                  </FormItem>
                )}
              />
            </CardContent>
          </Card>

          <Card>
            <CardHeader>
              <CardTitle>服务与访问</CardTitle>
              <CardDescription>监听端口、地址和录像目录。端口与监听地址修改后需要重启服务。</CardDescription>
            </CardHeader>
            <CardContent className="grid gap-4 md:grid-cols-2">
              <FormField
                control={form.control}
                name="port"
                render={({ field }) => (
                  <FormItem>
                    <FormLabel className="flex items-center gap-1.5">
                      监听端口
                      <RestartBadge />
                    </FormLabel>
                    <FormControl>
                      <Input type="number" min={1} max={65535} {...field} />
                    </FormControl>
                    <FormDescription>Web 服务监听端口，默认 8080。</FormDescription>
                    <FormMessage />
                  </FormItem>
                )}
              />
              <FormField
                control={form.control}
                name="host"
                render={({ field }) => (
                  <FormItem>
                    <FormLabel className="flex items-center gap-1.5">
                      监听地址
                      <RestartBadge />
                    </FormLabel>
                    <FormControl>
                      <Input placeholder="0.0.0.0, ::" {...field} />
                    </FormControl>
                    <FormDescription>
                      多个地址用逗号分隔。0.0.0.0 监听所有 IPv4 网卡；:: 监听所有 IPv6 并同时覆盖 IPv4
                      （双栈）；::1 仅本机 IPv6 回环。
                    </FormDescription>
                    <FormMessage />
                  </FormItem>
                )}
              />
              <FormField
                control={form.control}
                name="recordPath"
                render={({ field }) => (
                  <FormItem className="md:col-span-2">
                    <FormLabel>录像目录</FormLabel>
                    <FormControl>
                      <Input placeholder="./records" {...field} />
                    </FormControl>
                    <FormDescription>录像与日志的保存目录，支持相对路径；新录制的任务使用新目录，旧目录中的录像不再出现在录制列表里。</FormDescription>
                    <FormMessage />
                  </FormItem>
                )}
              />
              <FormField
                control={form.control}
                name="timeZone"
                render={({ field }) => (
                  <FormItem className="md:col-span-2">
                    <FormLabel>业务时区</FormLabel>
                    <FormControl>
                      <Input placeholder="Asia/Shanghai" {...field} />
                    </FormControl>
                    <FormDescription>
                      IANA 时区名称，例如 Asia/Shanghai。用于文件名、定时规则和 EPG 自动刷新时间；请与使用地区/浏览器时区保持一致，保存后立即生效。
                    </FormDescription>
                    <FormMessage />
                  </FormItem>
                )}
              />
              <div className="grid gap-4 md:col-span-2 md:grid-cols-2">
                <FormField
                  control={form.control}
                  name="huaweiTimeOffsetHours"
                  render={({ field }) => (
                    <FormItem>
                      <FormLabel>华为平台偏移（小时）</FormLabel>
                      <FormControl>
                        <Input type="number" min={-14} max={14} step={1} {...field} />
                      </FormControl>
                      <FormDescription>例如 +8 表示 UTC+8；用于 `/PLTV/` 和 `/TVOD/` 回放参数。</FormDescription>
                      <FormMessage />
                    </FormItem>
                  )}
                />
                <FormField
                  control={form.control}
                  name="zteTimeOffsetHours"
                  render={({ field }) => (
                    <FormItem>
                      <FormLabel>中兴平台偏移（小时）</FormLabel>
                      <FormControl>
                        <Input type="number" min={-14} max={14} step={1} {...field} />
                      </FormControl>
                      <FormDescription>默认 0（UTC）；其余 HLS/RTSP 回放源按此偏移生成参数。</FormDescription>
                      <FormMessage />
                    </FormItem>
                  )}
                />
                <p className="text-xs text-muted-foreground md:col-span-2">
                  平台偏移只影响回放 URL 的时间参数，不影响直播任务、任务调度时间或录像文件名。
                </p>
              </div>
            </CardContent>
          </Card>

          <Card>
            <CardHeader>
              <CardTitle>HTTPS 访问</CardTitle>
              <CardDescription>
                开启后服务端自动生成自签证书并在 HTTPS 端口提供访问，用于浏览器安全上下文（如 WebGPU 与 AVS2 多线程）。修改后需要重启服务。
              </CardDescription>
            </CardHeader>
            <CardContent className="space-y-4">
              <FormField
                control={form.control}
                name="httpsEnabled"
                render={({ field }) => (
                  <FormItem className="flex flex-row items-center justify-between gap-4 rounded-lg border p-3">
                    <div className="space-y-0.5">
                      <FormLabel className="flex items-center gap-1.5">
                        启用 HTTPS
                        <RestartBadge />
                      </FormLabel>
                      <FormDescription>
                        首次访问 https://服务器地址:HTTPS端口 会提示证书不受信任，手动选择继续访问，或安装公钥证书 https-cert.cer 即可；证书默认保存在程序目录，目录不可写时自动改存用户数据目录或系统临时目录，具体路径见启动日志；原 HTTP 端口继续保留。
                      </FormDescription>
                    </div>
                    <FormControl>
                      <Switch checked={field.value} onCheckedChange={field.onChange} />
                    </FormControl>
                  </FormItem>
                )}
              />
              <FormField
                control={form.control}
                name="httpsPort"
                render={({ field }) => (
                  <FormItem className="max-w-md">
                    <FormLabel className="flex items-center gap-1.5">
                      HTTPS 端口
                      <RestartBadge />
                    </FormLabel>
                    <FormControl>
                      <Input type="number" min={1} max={65535} {...field} />
                    </FormControl>
                    <FormDescription>HTTPS 监听端口，默认 8443，不能与普通监听端口相同。</FormDescription>
                    <FormMessage />
                  </FormItem>
                )}
              />
            </CardContent>
          </Card>

          <Card>
            <CardHeader>
              <CardTitle>访问认证</CardTitle>
              <CardDescription>管理页面使用 Basic 认证。导出的 M3U 和播放链接自带播放授权，修改账号或密码后需重新导出。</CardDescription>
            </CardHeader>
            <CardContent className="space-y-4">
              <FormField
                control={form.control}
                name="useAuth"
                render={({ field }) => (
                  <FormItem className="flex flex-row items-center justify-between gap-4 rounded-lg border p-3">
                    <div className="space-y-0.5">
                      <FormLabel>启用认证</FormLabel>
                      <FormDescription>
                        修改后立即生效，无需重启。启用后浏览器会弹出登录框，请牢记账号密码；忘记密码需手动修改 recsettings.json 并重启。
                      </FormDescription>
                    </div>
                    <FormControl>
                      <Switch checked={field.value} onCheckedChange={field.onChange} />
                    </FormControl>
                  </FormItem>
                )}
              />
              <div className="grid gap-4 md:grid-cols-2">
                <FormField
                  control={form.control}
                  name="username"
                  render={({ field }) => (
                    <FormItem>
                      <FormLabel>用户名</FormLabel>
                      <FormControl>
                        <Input autoComplete="username" {...field} />
                      </FormControl>
                      <FormMessage />
                    </FormItem>
                  )}
                />
                <FormField
                  control={form.control}
                  name="password"
                  render={({ field }) => (
                    <FormItem>
                      <FormLabel>密码</FormLabel>
                      <FormControl>
                        <Input
                          type="password"
                          autoComplete="new-password"
                          placeholder={appConfig.hasPassword ? '已设置，留空则不修改' : '留空则不修改'}
                          {...field}
                        />
                      </FormControl>
                      <FormDescription>出于安全考虑不回显当前密码，留空表示保持不变。</FormDescription>
                      <FormMessage />
                    </FormItem>
                  )}
                />
              </div>
            </CardContent>
          </Card>

          <McpSettingsCard useAuth={appConfig.useAuth} hasMcpSigningKey={appConfig.hasMcpSigningKey ?? false} />

          <Card>
            <CardHeader>
              <CardTitle>录制</CardTitle>
              <CardDescription>并发、封装方式、失败重试与录制日志。</CardDescription>
            </CardHeader>
            <CardContent className="space-y-4">
              <div className="grid gap-4 md:grid-cols-2">
                <FormField
                  control={form.control}
                  name="maxRecordingTasks"
                  render={({ field }) => (
                    <FormItem>
                      <FormLabel>最大并发收流数</FormLabel>
                      <FormControl>
                        <Input type="number" min={1} {...field} />
                      </FormControl>
                      <FormDescription>同源直播任务共用一路，回放任务各占一路。</FormDescription>
                      <FormMessage />
                    </FormItem>
                  )}
                />
                <FormField
                  control={form.control}
                  name="maxRecordingWriters"
                  render={({ field }) => (
                    <FormItem>
                      <FormLabel>最大同时写盘任务数</FormLabel>
                      <FormControl>
                        <Input type="number" min={0} {...field} />
                      </FormControl>
                      <FormDescription>填 0 自动取 2 和收流上限两者中的较大值。</FormDescription>
                      <FormMessage />
                    </FormItem>
                  )}
                />
                <FormField
                  control={form.control}
                  name="hlsPlaybackConcurrency"
                  render={({ field }) => (
                    <FormItem>
                      <FormLabel>HLS 回放分片并发数</FormLabel>
                      <FormControl>
                        <Input type="number" min={1} max={8} {...field} />
                      </FormControl>
                      <FormDescription>每个回放任务同时下载的分片数；设为 1 时顺序下载。</FormDescription>
                      <FormMessage />
                    </FormItem>
                  )}
                />
                <FormField
                  control={form.control}
                  name="recordingTransport"
                  render={({ field }) => (
                    <FormItem>
                      <FormLabel>封装方式</FormLabel>
                      <Select onValueChange={field.onChange} value={field.value}>
                        <FormControl>
                          <SelectTrigger>
                            <SelectValue placeholder="选择封装方式" />
                          </SelectTrigger>
                        </FormControl>
                        <SelectContent>
                          <SelectItem value="MP2T/TCP">MP2T/TCP</SelectItem>
                          <SelectItem value="MP2T/RTP/TCP">MP2T/RTP/TCP</SelectItem>
                        </SelectContent>
                      </Select>
                      <FormDescription>适用于 RTSP 直播和回放录制；其他直播源不使用该设置。</FormDescription>
                      <FormMessage />
                    </FormItem>
                  )}
                />
              </div>
              <FormField
                control={form.control}
                name="maxAutoRetries"
                render={({ field }) => (
                  <FormItem className="rounded-lg border p-3">
                    <div className="flex items-center justify-between gap-4">
                      <FormLabel>录制失败后最多自动重试次数（0–5）</FormLabel>
                      <FormControl>
                        <Input className="w-20 shrink-0" type="number" min={0} max={5} step={1} required {...field} />
                      </FormControl>
                    </div>
                    <FormDescription>
                      默认 0 次（关闭）。每次失败后依次等待 10、30、60、120、300 秒再重试，每次另写新文件，保留原录像。修改仅影响之后的失败，不会取消已安排的重试。
                    </FormDescription>
                    <FormMessage />
                  </FormItem>
                )}
              />
              <FormField
                control={form.control}
                name="preferRtspLiveRecording"
                render={({ field }) => (
                  <FormItem className="flex flex-row items-center justify-between gap-4 rounded-lg border p-3">
                    <div className="space-y-0.5">
                      <FormLabel>优先直接录制 RTSP 直播</FormLabel>
                      <FormDescription>当前或未来的 RTSP 直播任务直接录制；开始时间已过去时仍使用回放补录。</FormDescription>
                    </div>
                    <FormControl><Switch checked={field.value} onCheckedChange={field.onChange} /></FormControl>
                  </FormItem>
                )}
              />
              <FormField
                control={form.control}
                name="allowRtspPlaybackExtension"
                render={({ field }) => (
                  <FormItem className="flex flex-row items-center justify-between gap-4 rounded-lg border p-3">
                    <div className="space-y-0.5">
                      <FormLabel>允许延长录制中的 RTSP 回放</FormLabel>
                      <FormDescription>开启时华为回放使用 2099 年结束时间；若平台返回 403，可关闭。关闭后回放只能缩短，不能延长。</FormDescription>
                    </div>
                    <FormControl><Switch checked={field.value} onCheckedChange={field.onChange} /></FormControl>
                  </FormItem>
                )}
              />
              <FormField
                control={form.control}
                name="writeRecordingLog"
                render={({ field }) => (
                  <FormItem className="flex flex-row items-center justify-between gap-4 rounded-lg border p-3">
                    <div className="space-y-0.5">
                      <FormLabel>写入录制日志</FormLabel>
                      <FormDescription>
                        在录像文件旁生成同名 .log，记录 TS 检测和录制状态。关闭后仅影响之后启动的录制。
                      </FormDescription>
                    </div>
                    <FormControl>
                      <Switch checked={field.value} onCheckedChange={field.onChange} />
                    </FormControl>
                  </FormItem>
                )}
              />
            </CardContent>
          </Card>

          <Card>
            <CardHeader>
              <CardTitle>日志</CardTitle>
              <CardDescription>底部实时错误日志面板的内存缓冲设置。</CardDescription>
            </CardHeader>
            <CardContent>
              <FormField
                control={form.control}
                name="taskErrorLogMaxEntries"
                render={({ field }) => (
                  <FormItem>
                    <FormLabel>实时错误日志上限（条）</FormLabel>
                    <FormControl>
                      <Input type="number" min={100} max={50000} {...field} />
                    </FormControl>
                    <FormDescription>
                      内存环形缓冲条数，超出后丢弃最旧记录；修改后立即生效（约 5 秒内），服务重启会清空。
                    </FormDescription>
                    <FormMessage />
                  </FormItem>
                )}
              />
            </CardContent>
          </Card>

          <Card>
            <CardHeader>
              <CardTitle>节目表</CardTitle>
              <CardDescription>节目表数据源与自动更新设置。</CardDescription>
            </CardHeader>
            <CardContent className="space-y-4">
              <FormField
                control={form.control}
                name="epgUrl"
                render={({ field }) => (
                  <FormItem>
                    <FormLabel>节目表地址</FormLabel>
                    <FormControl>
                      <Input placeholder="http://epg.example.com/e.xml.gz" {...field} />
                    </FormControl>
                    <FormDescription>XMLTV 地址，支持 .gz 压缩包。</FormDescription>
                    <FormMessage />
                  </FormItem>
                )}
              />
              <div className="grid gap-4 md:grid-cols-2">
                <FormField
                  control={form.control}
                  name="epgUpdateTime"
                  render={({ field }) => (
                    <FormItem>
                      <FormLabel>自动刷新基准时间</FormLabel>
                      <FormControl>
                        <Input type="time" {...field} />
                      </FormControl>
                      <FormDescription>以此时刻作为刷新周期基准；间隔为 24 小时即每日此时刷新。</FormDescription>
                      <FormMessage />
                    </FormItem>
                  )}
                />
                <FormField
                  control={form.control}
                  name="epgRefreshIntervalHours"
                  render={({ field }) => (
                    <FormItem>
                      <FormLabel>自动刷新间隔（小时）</FormLabel>
                      <FormControl>
                        <Input type="number" min={1} max={24} {...field} />
                      </FormControl>
                      <FormDescription>每隔 1–24 小时刷新一次。间隔不是 24 的约数时，各天的刷新时刻会不同；修改后约 1 分钟内生效。</FormDescription>
                      <FormMessage />
                    </FormItem>
                  )}
                />
                <FormField
                  control={form.control}
                  name="epgCacheDurationHours"
                  render={({ field }) => (
                    <FormItem>
                      <FormLabel>缓存时长（小时）</FormLabel>
                      <FormControl>
                        <Input type="number" min={1} max={720} {...field} />
                      </FormControl>
                      <FormDescription>频道列表内存缓存时长，修改后对新写入的缓存生效，节目表刷新时自动清空。</FormDescription>
                      <FormMessage />
                    </FormItem>
                  )}
                />
              </div>
            </CardContent>
          </Card>

          <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
            <p className="flex items-center gap-1.5 text-xs text-muted-foreground">
              <Lightbulb className="h-3.5 w-3.5 text-warning" />
              除标注「需重启」的项外，其余修改保存后立即生效。
            </p>
          </div>
        </form>
      </Form>
    </div>
  )
}

export default SettingsPage