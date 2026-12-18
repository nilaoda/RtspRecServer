import assert from 'node:assert/strict'
import test from 'node:test'

import { buildMcpConfigSnippet, resolveMcpEndpointUrl } from '../src/features/settings/mcp-config.ts'

test('resolves MCP endpoint from root and reverse-proxy subpaths', () => {
  assert.equal(
    resolveMcpEndpointUrl({ origin: 'http://192.168.1.10:8080', pathname: '/settings' }),
    'http://192.168.1.10:8080/mcp',
  )
  assert.equal(
    resolveMcpEndpointUrl({ origin: 'https://example.com', pathname: '/rtsp/settings' }),
    'https://example.com/rtsp/mcp',
  )
  assert.equal(
    resolveMcpEndpointUrl({ origin: 'https://example.com', pathname: '/rtsp/settings/' }),
    'https://example.com/rtsp/mcp',
  )
  assert.equal(
    resolveMcpEndpointUrl({ origin: 'https://example.com', pathname: '/my-settings/settings' }),
    'https://example.com/my-settings/mcp',
  )
})

test('builds client snippet with placeholder or issued token', () => {
  const placeholder = JSON.parse(buildMcpConfigSnippet('https://example.com/rtsp/mcp'))
  assert.equal(placeholder.mcpServers['rtsp-rec-server'].url, 'https://example.com/rtsp/mcp')
  assert.equal(placeholder.mcpServers['rtsp-rec-server'].headers.Authorization, 'Bearer <YOUR_TOKEN>')

  const concrete = JSON.parse(buildMcpConfigSnippet('https://example.com/mcp', 'mcp1.read.0.abc'))
  assert.equal(concrete.mcpServers['rtsp-rec-server'].headers.Authorization, 'Bearer mcp1.read.0.abc')
})
