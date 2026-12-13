import assert from 'node:assert/strict'
import test from 'node:test'

import { activeRetriesByRoot, isAutoRetry, pendingLabel, retryRootId } from '../src/features/shared/recording-task.ts'

test('retry countdown rounds up, then yields to dispatch or resource limits', () => {
  const task = { autoRetryAttempt: 2, retryNotBefore: '2026-01-01T00:00:30Z' }
  const deadline = Date.parse(task.retryNotBefore)
  assert.equal(pendingLabel(task, undefined, deadline - 1), '1 秒后重试')
  assert.equal(pendingLabel(task, 'retryBackoff', deadline), '等待调度')
  assert.equal(pendingLabel(task, 'sourceLimit', deadline), '等待收流名额')
  assert.equal(pendingLabel(task, 'writerLimit', deadline + 1), '等待写盘名额')
  assert.equal(pendingLabel({}, 'catchup', deadline), '等待回看片段生成')
})

test('active retries block the whole chain, not unrelated or finished tasks', () => {
  const manual = { id: 2, retryOfTaskId: 1, autoRetryAttempt: 0, status: 'Failed' }
  const automatic = { id: 3, retryOfTaskId: 2, retryRootTaskId: 1, autoRetryAttempt: 1, status: 0 }
  const retries = activeRetriesByRoot([manual, automatic, { id: 4, status: 'Recording' }])
  assert.equal(isAutoRetry(manual), false)
  assert.equal(isAutoRetry(automatic), true)
  assert.equal(retries.get(retryRootId({ id: 1 })), automatic)
  assert.equal(retries.get(retryRootId(manual)), automatic)
  assert.equal(retries.has(4), false)
  assert.equal(activeRetriesByRoot([{ ...manual, status: 1 }]).has(1), true)
  assert.equal(activeRetriesByRoot([{ ...automatic, status: 'Stopped' }]).size, 0)
})
