import { expect, mock, test } from 'claude-code/testing'

import type { Card } from '../types'

const PANE = {
  plugin: 'follow-the-flow',
  component: 'Pane',
  requestId: 'follow-the-flow',
  props: {
    title: 'Flow',
    isFocused: false,
    bodyColumns: 40,
    placement: 'dock',
    scroll: { offset: 0, bodyRows: 80 },
    view: {},
  },
} as const

const MIN = 60_000

function card(over: Partial<Card>): Card {
  const t = Date.now()
  return {
    id: 'a',
    project: 'proj',
    model: 'opus',
    phase: 'model',
    activity: 'Sent to opus, LLM processing',
    since: t,
    updatedAt: t,
    spent: { model: 0, tool: 0, agents: 0, you: 0, idle: 0 },
    limits: [],
    helpers: [],
    tasks: [],
    ...over,
  }
}

test('the app plan tool is tracked, and a wait is counted by kind', async ($, on) => {
  let stored: Card | undefined
  // Nothing sits beneath the plugin: each hook here stands for the engine.
  on('command.register', () => ({ value: { command: 'flow' } }))
  on('ui.open', () => ({ value: { isPlaced: true } }))
  on('ui.notify', () => ({ value: { isSent: true, channel: 'client' } }))
  on('ui.cancelNotify', () => ({ value: { isSent: false } }))
  on('clock.every', () => ({ value: undefined }))
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('session.id', () => ({ value: 'sess-1' }))
  on('session.cwd', () => ({ value: '/x/proj' }))
  on('session.model', () => ({ value: 'opus' }))
  on('session.info', () => ({ value: { transcriptPath: '/x/t.jsonl' } }))
  on('process.hookEnv', () => ({ value: { CLAUDE_PID: '123' } }))
  on('session.state', (_, e) => ({ status: e.status }))
  on('tool.call', () => ({ result: {} }))
  on('store.set', (_, e) => {
    if (e.key === 's:sess-1') stored = e.value as Card
    return { value: undefined }
  })

  await $.session.start({ cwd: '/x/proj', surface: 'desktop', isInteractive: true })
  await $.tool.call({
    tool: 'mcp__ccd_turn__update_plan',
    items: [
      { content: 'One', status: 'in_progress' },
      { content: 'Two', status: 'pending' },
      { content: 'Three', status: 'pending' },
    ],
  })
  await $.tool.call({ tool: 'mcp__ccd_turn__update_plan', advance: true })
  await $.session.state({ status: 'waiting', waitingFor: 'permission prompt' })

  expect(stored?.tasks.map(t => t.status)).toEqual(['completed', 'in_progress', 'pending'])
  expect(stored?.waits).toEqual({ count: 1, kinds: { 'permission prompt': 1 } })

  // Out of order, then the turn ends: the app checks off the step left running.
  await $.session.state({ status: 'busy' })
  await $.tool.call({ tool: 'mcp__ccd_turn__update_plan', done: [2], start: 3 })
  await $.session.state({ status: 'idle' })
  await $.session.state({ status: 'waiting', waitingFor: 'input needed' })

  expect(stored?.tasks.map(t => t.status)).toEqual(['completed', 'completed', 'completed'])
  expect(stored?.waits).toEqual({ count: 2, kinds: { 'permission prompt': 1, 'input needed': 1 } })
})

test('a session started in a spare folder takes the name of its project', async ($, on) => {
  let stored: Card | undefined
  let root = '/tmp/spare-d0WA8Y'
  let repo: { root: string; remote: null; internal: false; name: null } | null = null
  on('command.register', () => ({ value: { command: 'flow' } }))
  on('ui.open', () => ({ value: { isPlaced: true } }))
  on('ui.notify', () => ({ value: { isSent: true, channel: 'client' } }))
  on('clock.every', () => ({ value: undefined }))
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('session.id', () => ({ value: 'sess-2' }))
  on('session.cwd', () => ({ value: root }))
  on('session.root', () => ({ value: root }))
  on('session.repo', () => ({ value: repo }))
  on('session.model', () => ({ value: 'opus' }))
  on('session.info', () => ({ value: { transcriptPath: '/x/t.jsonl' } }))
  on('process.hookEnv', () => ({ value: { CLAUDE_PID: '123' } }))
  on('session.state', (_, e) => ({ status: e.status }))
  on('turn.start', (_, e) => ({ turnId: e.turnId }))
  on('store.set', (_, e) => {
    if (e.key === 's:sess-2') stored = e.value as Card
    return { value: undefined }
  })

  await $.session.start({ cwd: root, surface: 'desktop', isInteractive: true })
  expect(stored?.project).toBe('spare-d0WA8Y')

  // the app moves it into a worktree of the project: named after the main folder
  root = 'C:\\work\\Buddy\\.claude\\worktrees\\fix-1'
  repo = { root: 'C:\\work\\Buddy', remote: null, internal: false, name: null }
  await $.turn.start({ text: 'hi', turnId: 't1' })
  await $.session.state({ status: 'waiting', waitingFor: 'input needed' })
  expect(stored?.project).toBe('Buddy')
})

test('after its turn, a session waiting on background agents counts agents time, not LLM time', async ($, on) => {
  let stored: Card | undefined
  const clock = mock.clock(on)
  on('command.register', () => ({ value: { command: 'flow' } }))
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('session.id', () => ({ value: 'sess-3' }))
  on('session.cwd', () => ({ value: '/x/proj' }))
  on('session.model', () => ({ value: 'opus' }))
  on('session.info', () => ({ value: { transcriptPath: '/x/t.jsonl' } }))
  on('process.hookEnv', () => ({ value: { CLAUDE_PID: '123' } }))
  on('session.state', (_, e) => ({ status: e.status }))
  on('turn.start', (_, e) => ({ turnId: e.turnId }))
  on('turn.complete', () => ({ text: '' }))
  on('tool.call', (_, e) => {
    if (e.agentId !== undefined) {
      const until = Date.now() + 25 // a subagent's tool that takes a little real time
      while (Date.now() < until) {
        // wait
      }
    }
    return { result: {} }
  })
  on('agent.spawn', () => ({ model: 'sonnet', agentId: 'h1' }))
  on('agent.report', (_, e) => ({ text: e.text }))
  on('store.set', (_, e) => {
    if (e.key === 's:sess-3') stored = e.value as Card
    return { value: undefined }
  })
  // the card reaches the store on the next one-second flush
  const flush = () => clock.advance(1000)
  const origin = { plugin: 'engine', tier: 'core' } as const

  await $.session.start({ cwd: '/x/proj', surface: 'desktop', isInteractive: true })
  await $.turn.start({ text: 'build it', turnId: 't1' })
  await $.agent.spawn({
    tool_use_id: 'tu1',
    prompt: 'run gradle',
    description: 'Builder',
    subagentType: 'general-purpose',
    provider: origin,
    parentModel: 'opus',
    background: true,
    fork: false,
  })
  // the helper's own turns and tools leave the main card's phase alone
  await $.turn.start({ text: 'run gradle', turnId: 'h1-t1', agentId: 'h1' })
  await $.tool.call({ tool: 'Bash', command: './gradlew build', agentId: 'h1' })
  await flush()
  expect(stored?.phase).toBe('model')
  await $.turn.complete({ answer: 'Started a helper.', durationMs: 5, isAborted: false, turnId: 't1', reason: 'answer' })
  await flush()
  expect(stored?.phase).toBe('agents')
  expect(stored?.activity).toBe('Waiting on 1 background agent')
  // the helper's tool time is its own, and the session's agent work
  expect(stored?.helpers[0]?.phase).toBe('model')
  expect(stored?.helpers[0]?.spent?.tool).toBeGreaterThanOrEqual(25)
  expect(stored?.agentWork?.tool).toBeGreaterThanOrEqual(25)

  // a prompt in the helper, answered: back to agents, since the main turn is over
  await $.session.state({ status: 'waiting', waitingFor: 'permission prompt' })
  expect(stored?.phase).toBe('you')
  await $.session.state({ status: 'busy' })
  await flush()
  expect(stored?.phase).toBe('agents')

  // the helper reports, the session goes quiet
  await $.agent.report({ agentId: 'h1', subagentType: 'general-purpose', provider: origin, status: 'completed', text: 'ok' })
  await $.session.state({ status: 'idle' })
  await flush()
  expect(stored?.phase).toBe('idle')
  expect(stored?.helpers).toEqual([])
  // its work stays with the session once its row is gone
  expect(stored?.agentWork?.tool).toBeGreaterThanOrEqual(25)

  // a turn with no helpers ends straight in idle
  await $.turn.start({ text: 'again', turnId: 't2' })
  await flush()
  expect(stored?.phase).toBe('model')
  await $.turn.complete({ answer: 'Done.', durationMs: 5, isAborted: false, turnId: 't2', reason: 'answer' })
  await flush()
  expect(stored?.phase).toBe('idle')
})

test('the pane shows waits and the pace of a limit that fills before it resets', async ($, on) => {
  const t = Date.now()
  const limits = [
    { kind: 'five_hour', percentUsed: 70, resetsAt: new Date(t + 4 * 60 * MIN).toISOString() },
    { kind: 'seven_day', percentUsed: 20, resetsAt: new Date(t + 24 * 60 * MIN).toISOString() },
  ]
  const cards = [
    card({
      // a card from a session still on v0.5: no agents time
      spent: { model: 10 * MIN, tool: 4 * MIN, you: 6 * MIN, idle: 0 } as Card['spent'],
      waits: { count: 3, kinds: { 'permission prompt': 2, 'input needed': 1 } },
      limits,
      measuredAt: t,
      // 20 points in 40 minutes: 30 an hour, so the last 30 points take an hour
      burn: {
        five_hour: [
          { at: t - 300 * MIN, pct: 95 }, // before the window reset: left out
          { at: t - 41 * MIN, pct: 50 },
          { at: t - MIN, pct: 70 },
        ],
        // 2 points in 2 hours: 24 a day, so 44% when it resets a day on
        seven_day: [
          { at: t - 121 * MIN, pct: 18 },
          { at: t - MIN, pct: 20 },
        ],
      },
    }),
  ]
  on('state.get', (_, e, next) =>
    e.key === 'board' ? { value: { value: { shape: 'board-3', value: cards }, version: 1 } } : next(e),
  )

  const ui = await $.ui.mount({ ...PANE, surface: 'desktop' })
  const text = async (re: RegExp) => (await ui.find({ type: 'Text', text: re }))?.text.trim()

  expect(await text(/prompts/)).toBe('🙋 3 waits · avg 2m · 2 prompts')
  expect(await text(/🙋 \d+%$/)).toBe('🧠 50%  ⚙️ 20%  🙋 30%')
  expect(await text(/%\/h/)).toBe('pace +30%/h')
  expect(await text(/before reset/)).toMatch(/^⚠️ full ~\d\d:\d\d, before reset$/)
  expect(await text(/%\/day/)).toBe('pace +24%/day')
  expect(await text(/by reset/)).toBe('~44% by reset')
  await ui.unmount()

  const widget = await $.ui.mount({ ...PANE, surface: 'desktop', props: { ...PANE.props, placement: 'widget' } })
  expect((await widget.find({ type: 'Text', text: /full/ }))?.text).toMatch(/^⚠️ 5-hour full ~\d\d:\d\d$/)
  await widget.unmount()
})

test('the pane shows the agents\' own work apart: per helper, per session and in history', async ($, on) => {
  const t = Date.now()
  const cards = [
    card({
      phase: 'agents',
      agentWork: { model: 20 * MIN, tool: 60 * MIN },
      helpers: [
        {
          id: 'h1',
          name: 'Builder',
          type: 'general-purpose',
          model: 'sonnet',
          activity: 'Java Gradle running: ./gradlew test',
          since: t - 10 * MIN,
          phase: 'tool',
          phaseSince: t - 10 * MIN,
          spent: { model: 10 * MIN, tool: 20 * MIN },
        },
      ],
    }),
  ]
  const day = new Date(t)
  const today = `${day.getFullYear()}-${String(day.getMonth() + 1).padStart(2, '0')}-${String(day.getDate()).padStart(2, '0')}`
  const history = { [today]: { proj: { model: MIN, tool: MIN, agents: 8 * MIN, you: 0, idle: 0, costUsd: 1, agentModel: 30 * MIN, agentTool: 90 * MIN } } }
  on('state.get', (_, e, next) =>
    e.key === 'board'
      ? { value: { value: { shape: 'board-3', value: cards }, version: 1 } }
      : e.key === 'history'
        ? { value: { value: { shape: 'history-1', value: history }, version: 1 } }
        : next(e),
  )

  const ui = await $.ui.mount({ ...PANE, surface: 'desktop', props: { ...PANE.props, bodyColumns: 60 } })
  const texts = (await ui.findAll({ type: 'Text', text: /🤖 work/ })).map(x => x.text.trim())
  // the helper: 10m model, 20m + 10m running tool
  expect(texts).toContain('🤖 work 40m · 🧠 25% ⚙️ 75%')
  // the session: 20m model, 60m + 10m tool
  expect(texts).toContain('🤖 work 1h30 · 🧠 22% ⚙️ 78%')
  // today's history
  expect(texts).toContain('🤖 work 2h00 · 🧠 25% ⚙️ 75%')
  // the time waiting on agents divided as their work was: 8 of 10 minutes, 1 to 3
  const splits = (await ui.findAll({ type: 'Text', text: /🤖🧠/ })).map(x => x.text.trim())
  expect(splits).toContain('🧠 10%  ⚙️ 10%  🤖🧠 20%  🤖⚙️ 60%')
  // the session, all of whose time went to waiting on agents
  expect(splits).toContain('🤖🧠 22%  🤖⚙️ 78%')
  await ui.unmount()
})

test('a limit with too short a trail shows no pace', async ($, on) => {
  const t = Date.now()
  const cards = [
    card({
      limits: [{ kind: 'five_hour', percentUsed: 12 }],
      measuredAt: t,
      burn: { five_hour: [{ at: t - 3 * MIN, pct: 10 }, { at: t - MIN, pct: 12 }] },
    }),
  ]
  on('state.get', (_, e, next) =>
    e.key === 'board' ? { value: { value: { shape: 'board-3', value: cards }, version: 1 } } : next(e),
  )

  const ui = await $.ui.mount({ ...PANE, surface: 'desktop' })
  expect(await ui.find({ type: 'Text', text: /pace/ })).toBeUndefined()
  await ui.unmount()
})

test('long lines are cut to the pane, not to the window', async ($, on) => {
  const cards = [card({ activity: 'Java Gradle running: ./gradlew assembleRelease --stacktrace' })]
  on('state.get', (_, e, next) =>
    e.key === 'board' ? { value: { value: { shape: 'board-3', value: cards }, version: 1 } } : next(e),
  )

  const ui = await $.ui.mount({
    ...PANE,
    surface: 'desktop',
    viewport: { columns: 200, rows: 50 },
    props: { ...PANE.props, bodyColumns: 24 },
  })
  const row = (await ui.find({ type: 'Text', text: /Gradle/ }))?.text ?? ''
  expect(row.endsWith('…')).toBe(true)
  expect(row.length).toBe(24)
  await ui.unmount()
})
