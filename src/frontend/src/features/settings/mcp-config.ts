export type McpLocationLike = {
  origin: string
  pathname: string
}

/**
 * 从设置页当前浏览器地址推断 MCP 端点：保留协议/域名/端口和反代子路径。
 * 设置页固定路由为 /settings，因此去掉结尾的 /settings 即为部署前缀。
 */
export function resolveMcpEndpointUrl(location: McpLocationLike): string {
  const pathname = location.pathname.replace(/\/+$/, '') || '/'
  const settingsPath = '/settings'
  let basePath = ''
  if (pathname === settingsPath) {
    basePath = ''
  } else if (pathname.endsWith(settingsPath)) {
    basePath = pathname.slice(0, -settingsPath.length)
  }
  return `${location.origin}${basePath}/mcp`
}

export function buildMcpConfigSnippet(url: string, token?: string | null): string {
  return JSON.stringify(
    {
      mcpServers: {
        'rtsp-rec-server': {
          type: 'http',
          url,
          headers: {
            Authorization: `Bearer ${token || '<YOUR_TOKEN>'}`,
          },
        },
      },
    },
    null,
    2,
  )
}
