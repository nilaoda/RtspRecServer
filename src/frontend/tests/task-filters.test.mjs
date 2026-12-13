import test from 'node:test'
import assert from 'node:assert/strict'
import { historyQuery, matchesActiveTask, taskFilters } from '../src/features/tasks/task-filters.ts'

const now = new Date('2026-03-08T12:00:00')
const parse = query => taskFilters(new URLSearchParams(query), now)

test('筛选任务时可组合频道、状态与来源，#ID 精确定位', () => {
  const task = { id: 8, channelName: 'CCTV 8', autoRecRuleId: 1 }
  const filters = parse('q=cctv&source=auto&status=Pending')
  assert.ok(matchesActiveTask(task, 'Pending', filters))
  assert.ok(!matchesActiveTask(task, 'Recording', filters))
  assert.ok(!matchesActiveTask({ ...task, autoRecRuleId: null, timerId: 3 }, 'Pending', filters))
  assert.ok(matchesActiveTask(task, 'Pending', parse('q=%238')))
  assert.ok(!matchesActiveTask(task, 'Pending', parse('q=%2380')))
})

test('自定义日期包括本地截止日，不包括次日零点', () => {
  const filters = parse('tab=completed&range=custom&start=2026-03-08&end=2026-03-08')
  assert.equal(filters.from, new Date('2026-03-08T00:00:00').getTime())
  assert.equal(filters.until, new Date('2026-03-09T00:00:00').getTime())
  const query = new URLSearchParams(historyQuery(filters, 3, 20))
  assert.equal(query.get('page'), '3')
  assert.equal(Date.parse(query.get('from')), filters.from)
  assert.equal(Date.parse(query.get('until')), filters.until)
})
