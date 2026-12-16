// SPIKE: each session publishes what it is doing to the shared store; the
// "Flow" pane in any session reads every session's card.
import { atom, read, update } from 'claude-code'
import type { EngineInterface, Register } from 'claude-code'

import type { AgentWork, Bucket, Card, Helper, History, Limit, Phase, RamInfo, Sample, Task } from '../types'

const PANE = 'follow-the-flow'
const PREFIX = 's:'
const STALE_MS = 90_000
const HEARTBEAT_MS = 20_000
const FLUSH_MS = 1_000
const REFRESH_MS = 2_000
const RAM_MS = 30_000
const HISTORY_MS = 60_000
const HISTORY_PREFIX = 'h:'
const HISTORY_DAYS = 35
const NOTIFY_DELAY_MS = 10_000
// No tick for this long means the machine slept: that time counts for no phase.
const GAP_MS = 60_000
const PROMPT = 'permission prompt'
const BURN_KEEP_MS = 6 * 3_600_000
const BURN_MAX = 30
const BURN_EVERY_MS = 5 * 60_000
const PACE_MIN_SPAN_MS = 10 * 60_000

const board = atom({ plugin: 'follow-the-flow', key: 'board' } as const, [], {
  shape: 'board-3',
})
// The session's own card survives a hot reload here; the module copy below is
// the working one, mutated synchronously so events cannot interleave.
const savedCard = atom({ plugin: 'follow-the-flow', key: 'card' } as const, null, {
  shape: 'card-3',
})
const ram = atom({ plugin: 'follow-the-flow', key: 'ram' } as const, null, {
  shape: 'ram-1',
})

let card: Card | undefined
let inFlight = 0
// Between the main loop's turn.start and its turn.complete. After it, a busy
// session is waiting on background agents, not on the model.
let turnOpen = false
let lastToolActivity = ''
let dirty = false
let lastBoardJson = ''
let lastRamAt = 0
let pendingNotify: Promise<unknown> | undefined
let lastHistoryJson = ''
let lastHistoryRead = 0
let lastTick = 0
// The desktop app checks off the plan's last step itself when the turn ends.
let isAppPlan = false

const history = atom({ plugin: 'follow-the-flow', key: 'history' } as const, {}, {
  shape: 'history-1',
})

/** Local date as YYYY-MM-DD, `back` days ago. */
function dayKey(back = 0): string {
  const d = new Date()
  d.setDate(d.getDate() - back)
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`
}

// Adds what this session has not yet counted to today's bucket for its project.
async function commitHistory($: EngineInterface) {
  if (!card) return
  skipGap()
  const t = Date.now()
  const spent = { ...card.spent, [card.phase]: card.spent[card.phase] + (t - card.since) }
  const cost = card.costUsd ?? 0
  const waits = card.waits?.count ?? 0
  const prompts = card.waits?.kinds[PROMPT] ?? 0
  const work = agentWorkNow(card, t)
  const prev = card.committed ?? { spent: emptySpent(), costUsd: 0 }
  const delta: Required<Bucket> = {
    model: Math.max(0, spent.model - prev.spent.model),
    tool: Math.max(0, spent.tool - prev.spent.tool),
    agents: Math.max(0, spent.agents - (prev.spent.agents ?? 0)),
    you: Math.max(0, spent.you - prev.spent.you),
    idle: Math.max(0, spent.idle - prev.spent.idle),
    costUsd: Math.max(0, cost - prev.costUsd),
    waits: Math.max(0, waits - (prev.waits ?? 0)),
    prompts: Math.max(0, prompts - (prev.prompts ?? 0)),
    agentModel: Math.max(0, work.model - (prev.agentWork?.model ?? 0)),
    agentTool: Math.max(0, work.tool - (prev.agentWork?.tool ?? 0)),
  }
  const moved = delta.model + delta.tool + delta.agents + delta.you + delta.idle + delta.agentModel + delta.agentTool
  if (moved + delta.waits === 0 && delta.costUsd === 0) return
  const key = HISTORY_PREFIX + dayKey()
  const project = card.project
  for (let attempt = 0; attempt < 5; attempt++) {
    const held = await $.store.get(key, { isVersioned: true })
    const day = { ...((held.value as Record<string, Bucket> | undefined) ?? {}) }
    const b = day[project] ?? { model: 0, tool: 0, you: 0, idle: 0, costUsd: 0 }
    day[project] = {
      model: b.model + delta.model,
      tool: b.tool + delta.tool,
      agents: (b.agents ?? 0) + delta.agents,
      you: b.you + delta.you,
      idle: b.idle + delta.idle,
      costUsd: b.costUsd + delta.costUsd,
      waits: (b.waits ?? 0) + delta.waits,
      prompts: (b.prompts ?? 0) + delta.prompts,
      agentModel: (b.agentModel ?? 0) + delta.agentModel,
      agentTool: (b.agentTool ?? 0) + delta.agentTool,
    }
    const res = await $.store.set(key, day, { ifVersion: held.version })
    if (res.isSet) {
      if (card) {
        card.committed = { spent, costUsd: cost, waits, prompts, agentWork: work }
        dirty = true
      }
      return
    }
  }
}

async function pruneHistory($: EngineInterface) {
  const oldest = HISTORY_PREFIX + dayKey(HISTORY_DAYS)
  for (const k of await $.store.keys()) {
    if (k.startsWith(HISTORY_PREFIX) && k < oldest) await $.store.delete(k).catch(() => undefined)
  }
}

async function readHistory($: EngineInterface) {
  const h: History = {}
  for (let back = 0; back < 7; back++) {
    const day = dayKey(back)
    const v = (await $.store.get(HISTORY_PREFIX + day)) as Record<string, Bucket> | undefined
    if (v) h[day] = v
  }
  const json = JSON.stringify(h)
  if (json === lastHistoryJson) return
  lastHistoryJson = json
  await update($, history, () => h)
}

/** Sums buckets across days and projects; also totals per project. */
function sumHistory(h: History, days: string[]) {
  const total: Required<Bucket> = { model: 0, tool: 0, agents: 0, you: 0, idle: 0, costUsd: 0, waits: 0, prompts: 0, agentModel: 0, agentTool: 0 }
  const byProject: Record<string, number> = {}
  for (const d of days) {
    for (const [project, b] of Object.entries(h[d] ?? {})) {
      total.model += b.model
      total.tool += b.tool
      total.agents += b.agents ?? 0
      total.you += b.you
      total.idle += b.idle
      total.costUsd += b.costUsd
      total.waits += b.waits ?? 0
      total.prompts += b.prompts ?? 0
      total.agentModel += b.agentModel ?? 0
      total.agentTool += b.agentTool ?? 0
      byProject[project] = (byProject[project] ?? 0) + b.model + b.tool + (b.agents ?? 0) + b.you
    }
  }
  const top = Object.entries(byProject)
    .filter(([, ms]) => ms > 0)
    .sort((a, b) => b[1] - a[1])
    .slice(0, 3)
  return { total, top }
}

// Sums each session's process tree, counts detached Gradle daemons, and reads
// free memory, in one process-table query. {PIDS} is replaced with the list.
const RAM_SCRIPT = `
$pids = @({PIDS})
$all = Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name,WorkingSetSize,CommandLine
$byId = @{}; $kids = @{}
foreach ($p in $all) { $byId[[int]$p.ProcessId] = $p; $k = [int]$p.ParentProcessId; if (-not $kids.ContainsKey($k)) { $kids[$k] = New-Object System.Collections.ArrayList }; [void]$kids[$k].Add([int]$p.ProcessId) }
$per = @{}
foreach ($r in $pids) {
  $sum = 0; $seen = @{}; $q = New-Object System.Collections.Queue; $q.Enqueue([int]$r)
  while ($q.Count -gt 0) { $x = $q.Dequeue(); if ($seen[$x]) { continue }; $seen[$x] = 1
    if ($byId.ContainsKey($x)) { $sum += $byId[$x].WorkingSetSize }
    if ($kids.ContainsKey($x)) { foreach ($c in $kids[$x]) { $q.Enqueue($c) } } }
  $per[[string]$r] = [math]::Round($sum / 1MB)
}
$g = @($all | Where-Object { $_.Name -eq 'java.exe' -and $_.CommandLine -match 'GradleDaemon' })
$os = Get-CimInstance Win32_OperatingSystem
@{ freeMB = [math]::Round($os.FreePhysicalMemory / 1KB); totalMB = [math]::Round($os.TotalVisibleMemorySize / 1KB);
   perPid = $per; gradle = @{ count = $g.Count; mb = [math]::Round((($g | Measure-Object WorkingSetSize -Sum).Sum) / 1MB) } } | ConvertTo-Json -Compress -Depth 4
`

const PHASES = ['model', 'tool', 'agents', 'you', 'idle'] as const
const emptySpent = (): Record<Phase, number> => ({ model: 0, tool: 0, agents: 0, you: 0, idle: 0 })

/** Where a busy session stands with no tool of its own running: its own turn, or its background agents'. */
function busyPhase(): [Phase, string] {
  return turnOpen ? ['model', thinking()] : ['agents', helpersText()]
}

function helpersText(): string {
  const n = card?.helpers.length ?? 0
  return n > 0 ? `Waiting on ${n} background agent${n === 1 ? '' : 's'}` : 'Waiting on background agents'
}
const thinking = () => `Sent to ${card?.model ?? 'model'}, LLM processing`

function field(e: unknown, name: string): string {
  const o = e as Record<string, unknown> & { input?: Record<string, unknown> }
  const v = o[name] ?? o.input?.[name]
  return typeof v === 'string' ? v : ''
}

/** The desktop app's task list (`mcp__ccd_turn__update_plan`), which stands in for TodoWrite there. */
const isPlanTool = (tool: string) => tool.endsWith('__update_plan')

function describeTool(e: { tool: string }): string {
  const cmd = field(e, 'command').trim()
  const file = field(e, 'file_path').split(/[\\/]/).pop() ?? ''
  switch (e.tool) {
    case 'Bash':
    case 'PowerShell':
      if (/\bgradlew?\b/.test(cmd)) return `Java Gradle running: ${cmd.slice(0, 50)}`
      if (/\b(npm|pnpm|yarn|bun|npx)\b/.test(cmd)) return `Node running: ${cmd.slice(0, 50)}`
      if (/\b(pytest|python|uv)\b/.test(cmd)) return `Python running: ${cmd.slice(0, 50)}`
      if (/\bgit\b/.test(cmd)) return `Git: ${cmd.slice(0, 50)}`
      return `Shell: ${cmd.slice(0, 60)}`
    case 'Read':
      return `Reading ${file}`
    case 'Edit':
    case 'Write':
      return `Editing ${file}`
    case 'Grep':
    case 'Glob':
      return 'Searching files'
    case 'WebSearch':
    case 'WebFetch':
      return 'Web lookup'
    case 'Agent':
      return 'Starting a helper'
    default:
      return isPlanTool(e.tool) ? 'Updating the plan' : `Tool: ${e.tool}`
  }
}

/** Drops time the machine was asleep, seen as a tick that came over a minute late. */
function skipGap() {
  const t = Date.now()
  const gap = lastTick > 0 ? t - lastTick : 0
  lastTick = t
  if (!card || gap < GAP_MS) return
  card.since = Math.min(t, card.since + gap)
  for (const h of card.helpers) {
    h.since = Math.min(t, h.since + gap)
    if (h.phaseSince !== undefined) h.phaseSince = Math.min(t, h.phaseSince + gap)
  }
  dirty = true
}

function applyPhase(phase: Phase, activity: string, waitingFor?: string) {
  if (!card) return
  skipGap()
  const t = Date.now()
  card.spent[card.phase] += t - card.since
  if (phase === 'you' && (card.phase !== 'you' || card.waitingFor !== waitingFor)) {
    const waits = (card.waits ??= { count: 0, kinds: {} })
    const kind = waitingFor ?? 'input needed'
    waits.count++
    waits.kinds[kind] = (waits.kinds[kind] ?? 0) + 1
  }
  card.phase = phase
  card.activity = activity
  card.waitingFor = waitingFor
  card.since = t
  dirty = true
}

/** A helper's open phase as milliseconds so far: none while it is between turns. */
function openHelperTime(h: Helper, t: number): AgentWork {
  const phase = h.phase ?? 'model'
  const ms = Math.max(0, t - (h.phaseSince ?? h.since))
  return { model: phase === 'model' ? ms : 0, tool: phase === 'tool' ? ms : 0 }
}

/** A session's subagent work up to `t`: closed phases plus each helper's open one. */
function agentWorkNow(c: Card, t: number): AgentWork {
  const w = { model: c.agentWork?.model ?? 0, tool: c.agentWork?.tool ?? 0 }
  for (const h of c.helpers) {
    const open = openHelperTime(h, t)
    w.model += open.model
    w.tool += open.tool
  }
  return w
}

/** One helper's own work up to `t`. */
function helperWorkNow(h: Helper, t: number): AgentWork {
  const open = openHelperTime(h, t)
  return { model: (h.spent?.model ?? 0) + open.model, tool: (h.spent?.tool ?? 0) + open.tool }
}

/** Ends a helper's open phase into its own time and the session's, and starts `phase`. */
function helperPhase(h: Helper, phase: NonNullable<Helper['phase']>) {
  if (!card) return
  const t = Date.now()
  const open = openHelperTime(h, t)
  h.spent = { model: (h.spent?.model ?? 0) + open.model, tool: (h.spent?.tool ?? 0) + open.tool }
  const w = (card.agentWork ??= { model: 0, tool: 0 })
  w.model += open.model
  w.tool += open.tool
  h.phase = phase
  h.phaseSince = t
  dirty = true
}

function setHelper(id: string, activity: string, phase: NonNullable<Helper['phase']>) {
  const h = card?.helpers.find(x => x.id === id)
  if (!h) return
  skipGap()
  if (h.phase !== phase) helperPhase(h, phase)
  if (h.activity !== activity) {
    h.activity = activity
    h.since = Date.now()
    dirty = true
  }
}

async function flush($: EngineInterface, force: boolean) {
  skipGap()
  if (!card || (!dirty && !force)) return
  dirty = false
  card.updatedAt = Date.now()
  const snap = JSON.parse(JSON.stringify(card)) as Card
  try {
    await $.store.set(PREFIX + snap.id, snap)
    await update($, savedCard, () => snap)
  } catch {
    dirty = true // store busy: retry on the next tick
  }
}

/**
 * The project's name: the repository's folder (a worktree's main one), else
 * the session's root. Read again at each turn, since the desktop app starts
 * sessions ahead of time in a `spare-…` folder and moves them to the project
 * once one is picked.
 */
async function projectName($: EngineInterface): Promise<string> {
  let root: string | undefined
  try {
    root = (await $.session.repo())?.root
  } catch {
    // no repository to ask about
  }
  try {
    root ??= await $.session.root()
  } catch {
    // an engine without it: the working directory will do
  }
  root ??= await $.session.cwd()
  return root.split(/[\\/]/).filter(Boolean).pop() ?? root
}

async function ensureCard($: EngineInterface) {
  if (card) return
  const id = await $.session.id()
  const saved = await read($, savedCard)
  if (saved && saved.id === id) {
    card = JSON.parse(JSON.stringify(saved)) as Card // a copy: the stored value is not ours to mutate
    // a card saved before v0.6 has no agents time
    card.spent = { ...emptySpent(), ...card.spent }
    turnOpen = card.phase === 'model' || card.phase === 'tool'
    return
  }
  const t = Date.now()
  card = {
    id,
    project: await projectName($),
    model: await $.session.model(),
    phase: 'idle',
    activity: 'Idle',
    since: t,
    updatedAt: t,
    spent: emptySpent(),
    limits: [],
    helpers: [],
    tasks: [],
  }
  try {
    card.pid = (await $.process.hookEnv()).CLAUDE_PID
  } catch {
    // no process access here: this session's RAM stays unknown
  }
  const state = (await $.session.info()).state
  if (state?.status === 'waiting') applyPhase('you', `Needs you: ${state.waitingFor ?? 'input'}`, state.waitingFor)
  else if (state?.status === 'busy') {
    turnOpen = true // most likely a turn under way
    applyPhase('model', thinking())
  }
  dirty = true
}

async function refreshBoard($: EngineInterface) {
  const panes = await $.ui.panes()
  if (!panes.some(p => p.id === PANE && p.isShown)) return
  const t = Date.now()
  const keys = (await $.store.keys()).filter(k => k.startsWith(PREFIX))
  const cards: Card[] = []
  for (const k of keys) {
    const held = await $.store.get(k, { isVersioned: true })
    const c = held.value as Card | undefined
    if (!c) continue
    if (t - c.updatedAt > STALE_MS) {
      await $.store.delete(k, { ifVersion: held.version }).catch(() => undefined)
      continue
    }
    cards.push(c)
  }
  const rank = (c: Card) => (c.phase === 'you' ? 0 : 1)
  cards.sort((a, b) => rank(a) - rank(b) || a.project.localeCompare(b.project))
  if (t - lastHistoryRead > 30_000) {
    lastHistoryRead = t
    await readHistory($)
  }
  const r = (await $.store.get('ram')) as RamInfo | undefined
  if (r && r.at !== lastRamAt) {
    lastRamAt = r.at
    await update($, ram, () => r)
  }
  const json = JSON.stringify(cards)
  if (json === lastBoardJson) return
  lastBoardJson = json
  await update($, board, () => cards)
}

// One session at a time holds a lease and scans memory for everyone.
async function scanRam($: EngineInterface) {
  if (!card) return
  const t = Date.now()
  const lease = await $.store.get('scanner', { isVersioned: true })
  const holder = lease.value as { id: string; until: number } | undefined
  if (holder && holder.id !== card.id && holder.until > t) return
  const won = await $.store.set('scanner', { id: card.id, until: t + 3 * RAM_MS }, { ifVersion: lease.version })
  if (!won.isSet) return
  await pruneHistory($)

  const pids: string[] = []
  for (const k of (await $.store.keys()).filter(x => x.startsWith(PREFIX))) {
    const c = (await $.store.get(k)) as Card | undefined
    if (c?.pid && /^\d+$/.test(c.pid)) pids.push(c.pid)
  }
  const script = RAM_SCRIPT.replace('{PIDS}', pids.join(','))
  const out = await $.process.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-Command', script], {
    timeoutMs: 20_000,
  })
  if (out.exitCode !== 0) return
  const parsed = JSON.parse(out.stdout.trim()) as Omit<RamInfo, 'at'>
  await $.store.set('ram', { ...parsed, at: t })
}

// Task-list tools carry what each session will do next.
function trackTasks(tool: string, input: Record<string, unknown>, ran: unknown) {
  if (!card) return
  if (isPlanTool(tool)) {
    isAppPlan = true
    const status = (v: unknown): Task['status'] => (v === 'in_progress' || v === 'completed' ? v : 'pending')
    if (Array.isArray(input.items)) {
      // the whole plan, replacing the last one
      card.tasks = (input.items as { content?: unknown; status?: unknown }[]).map((t, i) => ({
        id: String(i + 1),
        subject: String(t.content ?? ''),
        status: status(t.status),
      }))
    } else {
      const tasks = card.tasks.map(t => ({ ...t }))
      const set = (n: unknown, to: Task['status']) => {
        const task = typeof n === 'number' ? tasks[n - 1] : undefined // steps are numbered from 1
        if (task) task.status = to
      }
      if (input.advance === true) {
        set(tasks.findIndex(t => t.status === 'in_progress') + 1, 'completed')
        set(tasks.findIndex(t => t.status === 'pending') + 1, 'in_progress')
      }
      if (Array.isArray(input.done)) for (const n of input.done) set(n, 'completed')
      set(input.start, 'in_progress')
      card.tasks = tasks
    }
    dirty = true
  } else if (tool === 'TodoWrite' && Array.isArray(input.todos)) {
    isAppPlan = false
    card.tasks = (input.todos as { content: string; status: Task['status']; activeForm?: string }[]).map((t, i) => ({
      id: String(i),
      subject: t.content,
      activeForm: t.activeForm,
      status: t.status,
    }))
    dirty = true
  } else if (tool === 'TaskCreate' && typeof input.subject === 'string') {
    const m = JSON.stringify(ran ?? '').match(/"id"\s*:\s*"?(\w+)|#(\d+)/)
    const id = m?.[1] ?? m?.[2] ?? `new-${card.tasks.length}`
    const activeForm = typeof input.activeForm === 'string' ? input.activeForm : undefined
    card.tasks = [...card.tasks, { id, subject: input.subject, activeForm, status: 'pending' }]
    dirty = true
  } else if (tool === 'TaskUpdate' && typeof input.taskId === 'string') {
    const id = input.taskId
    if (input.status === 'deleted') card.tasks = card.tasks.filter(t => t.id !== id)
    else
      card.tasks = card.tasks.map(t =>
        t.id !== id
          ? t
          : {
              ...t,
              subject: typeof input.subject === 'string' ? input.subject : t.subject,
              activeForm: typeof input.activeForm === 'string' ? input.activeForm : t.activeForm,
              status:
                input.status === 'pending' || input.status === 'in_progress' || input.status === 'completed'
                  ? input.status
                  : t.status,
            },
      )
    dirty = true
  }
}

// Keeps a short trail of each limit's readings; a falling percentage means the window reset.
function noteBurn(limits: readonly Limit[]) {
  if (!card) return
  const t = Date.now()
  const burn = (card.burn ??= {})
  for (const l of limits) {
    let list = burn[l.kind] ?? []
    const last = list[list.length - 1]
    if (last && l.percentUsed < last.pct) list = []
    if (!last || list.length === 0 || last.pct !== l.percentUsed || t - last.at >= BURN_EVERY_MS) {
      list = [...list, { at: t, pct: l.percentUsed }]
    }
    burn[l.kind] = list.filter(s => t - s.at <= BURN_KEEP_MS).slice(-BURN_MAX)
  }
}

/**
 * How fast a limit fills, from every session's readings of it (the limit is
 * the account's): percent per hour over the last hour of use (six hours for
 * the weekly one), and where that pace leads: `fullAt` when it fills before
 * the window resets, else `atReset`, the percentage it would reach by then.
 * Nothing without ten minutes of rising readings, or once the last is stale.
 */
function pace(cards: Card[], limit: Limit, t: number) {
  const span = limit.kind === 'five_hour' ? 3_600_000 : BURN_KEEP_MS
  let all: Sample[] = cards.flatMap(c => c.burn?.[limit.kind] ?? []).sort((a, b) => a.at - b.at)
  for (let i = all.length - 1; i > 0; i--) {
    if ((all[i]?.pct ?? 0) < (all[i - 1]?.pct ?? 0)) {
      all = all.slice(i) // the window reset here
      break
    }
  }
  const last = all[all.length - 1]
  if (!last || t - last.at > span) return undefined
  const first = all.find(s => s.at >= last.at - span)
  if (!first || last.at - first.at < PACE_MIN_SPAN_MS || last.pct <= first.pct) return undefined
  const perMs = (last.pct - first.pct) / (last.at - first.at)
  const fullAt = last.at + (100 - last.pct) / perMs
  const reset = limit.resetsAt ? Date.parse(limit.resetsAt) : NaN
  if (Number.isNaN(reset) || fullAt < reset) return { perHour: perMs * 3_600_000, fullAt }
  return { perHour: perMs * 3_600_000, atReset: Math.min(100, last.pct + perMs * (reset - last.at)) }
}

function gb(mb: number) {
  return mb >= 1024 ? `${(mb / 1024).toFixed(1)} GB` : `${mb} MB`
}

/** Low memory: under 2 GB or 10% free. Suggests the biggest session not working right now. */
function ramAdvice(r: RamInfo | null, cards: Card[]): string | undefined {
  if (!r) return undefined
  if (r.freeMB >= Math.max(2048, r.totalMB * 0.1)) return undefined
  const sized = cards
    .map(c => ({ c, mb: (c.pid && r.perPid[c.pid]) || 0 }))
    .filter(x => x.mb > 0)
    .sort((a, b) => b.mb - a.mb)
  const quiet = sized.find(x => x.c.phase === 'idle' || x.c.phase === 'you')
  const pick = quiet ?? sized[0]
  const base = `⚠️ RAM low: ${gb(r.freeMB)} free`
  if (!pick) return base
  return `${base}. Consider closing ${pick.c.project} (${gb(pick.mb)}, ${quiet ? pick.c.phase === 'idle' ? 'idle' : 'waiting on you' : 'busy'})`
}

function mins(ms: number) {
  const m = Math.round(ms / 60_000)
  return m >= 60 ? `${Math.floor(m / 60)}h${String(m % 60).padStart(2, '0')}` : `${m}m`
}

/** A wait's length: seconds under a minute, else as `mins`. */
function brief(ms: number) {
  return ms < 60_000 ? `${Math.round(ms / 1000)}s` : mins(ms)
}

function resetLabel(iso: string | number) {
  const d = new Date(iso)
  const hm = `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`
  const sameDay = d.toDateString() === new Date().toDateString()
  return sameDay ? hm : `${['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'][d.getDay()]} ${hm}`
}

export const register: Register = on => {
  on('session.start', async ($, e, next) => {
    await ensureCard($)
    await flush($, true)

    // the pane opens only on /flow: the tray app shows the same without one in every session
    await $.command.register({ name: 'flow', description: 'Open the Flow pane (all sessions)' })

    $.clock.every(FLUSH_MS, () => void flush($, false))
    $.clock.every(HEARTBEAT_MS, () => void flush($, true))
    $.clock.every(REFRESH_MS, () => void refreshBoard($).catch(() => undefined))
    $.clock.every(RAM_MS, () => void scanRam($).catch(() => undefined))
    $.clock.every(HISTORY_MS, () => void commitHistory($).catch(() => undefined))

    return next(e)
  })

  on('command.run', { command: 'flow' }, async $ => {
    await $.ui.open({ id: PANE, title: 'Flow' })
    return { text: 'Flow pane opened.' }
  })

  on('turn.start', async ($, e, next) => {
    await ensureCard($)
    if (e.agentId !== undefined) {
      setHelper(e.agentId, 'Thinking', 'model')
    } else if (card) {
      card.model = await $.session.model()
      const project = await projectName($)
      if (card && project !== card.project) {
        // history already saved stays under the old name; what follows goes to this one
        card.project = project
        dirty = true
      }
      turnOpen = true
      if (inFlight === 0) applyPhase('model', thinking())
    }
    return next(e)
  })

  on('turn.complete', async ($, e, next) => {
    if (e.agentId !== undefined) {
      setHelper(e.agentId, 'Between turns', 'idle')
    } else if (card) {
      // The main loop's turn is over. A session still busy now waits on its
      // background agents; session.state idle settles it once they are done.
      turnOpen = false
      inFlight = 0
      if (card.phase === 'model' || card.phase === 'tool') {
        if (card.helpers.length > 0) applyPhase('agents', helpersText())
        else applyPhase('idle', 'Idle (turn finished)')
      }
    }
    return next(e)
  })

  on('tool.call', async ($, e, next) => {
    await ensureCard($)
    const what = describeTool(e)
    if (e.agentId !== undefined) {
      setHelper(e.agentId, what, 'tool')
      const ran = await next(e)
      setHelper(e.agentId, 'Thinking', 'model')
      return ran
    }
    inFlight++
    lastToolActivity = what
    applyPhase('tool', what)
    try {
      const ran = await next(e)
      if (e.tool === 'TodoWrite' || e.tool === 'TaskCreate' || e.tool === 'TaskUpdate' || isPlanTool(e.tool)) {
        const input = ((e as unknown as { input?: Record<string, unknown> }).input ?? e) as Record<string, unknown>
        trackTasks(e.tool, input, ran)
      }
      return ran
    } finally {
      inFlight = Math.max(0, inFlight - 1)
      if (card?.phase === 'tool' && inFlight === 0) applyPhase(...busyPhase())
    }
  }).catch(($, e, next) => (next.called ? next(e) : next(e)))

  on('session.state', async ($, e, next) => {
    await ensureCard($)
    const wasWaiting = card?.phase === 'you'
    if (wasWaiting && e.status !== 'waiting' && card && pendingNotify) {
      // answered: take back the Windows notification, shown or still booked
      await pendingNotify
      pendingNotify = undefined
      await $.ui.cancelNotify(`need-${card.id}`).catch(() => undefined)
    }
    if (e.status === 'waiting') {
      applyPhase('you', `Needs you: ${e.waitingFor ?? 'input'}`, e.waitingFor)
      await flush($, false) // don't make "needs you" wait for the next tick
      if (card && !wasWaiting) {
        pendingNotify = $.ui
          .notify(`${card.project} needs you: ${e.waitingFor ?? 'input'}`, {
            title: 'Claude Flow',
            key: `need-${card.id}`,
            delayMs: NOTIFY_DELAY_MS,
            untilBack: true,
          })
          .catch(() => undefined)
      }
    } else if (e.status === 'idle') {
      inFlight = 0
      turnOpen = false
      if (card && isAppPlan && !card.tasks.some(x => x.status === 'pending')) {
        // the app checks off the last step when the turn ends
        card.tasks = card.tasks.map(x => (x.status === 'in_progress' ? { ...x, status: 'completed' } : x))
      }
      applyPhase('idle', 'Idle (turn finished)')
    } else if (card && (card.phase === 'you' || card.phase === 'idle')) {
      // back to busy: a permission granted mid tool call, or background agents
      // still running (or newly started) after the main turn ended
      if (inFlight > 0) applyPhase('tool', lastToolActivity)
      else applyPhase(...busyPhase())
    }
    return next(e)
  })

  on('agent.spawn', async ($, e, next) => {
    const res = await next(e)
    if ('agentId' in res && res.agentId && card) {
      const h: Helper = {
        id: res.agentId,
        name: e.description || e.subagentType,
        type: e.subagentType,
        model: res.model,
        activity: 'Starting',
        since: Date.now(),
        phase: 'model',
        phaseSince: Date.now(),
        spent: { model: 0, tool: 0 },
      }
      card.helpers = [...card.helpers.filter(x => x.id !== h.id), h]
      if (card.phase === 'agents') card.activity = helpersText()
      dirty = true
    }
    return res
  }).catch(($, e, next) => (next.called ? next(e) : next(e)))

  on('agent.report', async ($, e, next) => {
    if (card) {
      // its last phase goes into the session's agent work before its row goes
      const h = card.helpers.find(x => x.id === e.agentId)
      if (h) helperPhase(h, 'idle')
      card.helpers = card.helpers.filter(x => x.id !== e.agentId)
      if (card.phase === 'agents') card.activity = helpersText()
      dirty = true
    }
    return next(e)
  })

  on('session.measure', async ($, e, next) => {
    await ensureCard($)
    if (card) {
      if (e.rateLimits.length > 0) {
        card.limits = e.rateLimits.map(r => ({ kind: r.kind, percentUsed: r.percentUsed, resetsAt: r.resetsAt }))
        noteBurn(card.limits)
        card.measuredAt = Date.now()
      }
      card.costUsd = e.cost?.usd
      card.contextPercent = e.context.percent
      card.contextTokens = e.context.tokens
      card.contextWindow = e.context.window
      dirty = true
    }
    return next(e)
  })

  on('session.end', async ($, e, next) => {
    if (card) {
      await commitHistory($).catch(() => undefined)
      const id = card.id
      card = undefined
      inFlight = 0
      turnOpen = false
      await $.store.delete(PREFIX + id).catch(() => undefined)
      await update($, savedCard, () => null).catch(() => undefined)
    }
    return next(e)
  })

  on('ui.render', { component: 'Pane', requestId: PANE }, async ($, e) => {
    const { Box, Text } = $.ui.resolve(e)
    const cards = await read($, board)
    const t = Date.now()
    const latest = cards
      .filter(c => c.limits.length > 0 && c.measuredAt !== undefined)
      .sort((a, b) => (b.measuredAt ?? 0) - (a.measuredAt ?? 0))[0]
    const icon: Record<Phase, string> = { model: '🧠', tool: '⚙️', agents: '🤖', you: '🙋', idle: '💤' }
    const label = (k: string) => (k === 'five_hour' ? '5-hour' : k === 'seven_day' ? 'Weekly' : k)

    // Overall split across every session, idle left out of the percentages.
    // a card from a session still on an older version has no agents time
    const spentOf = (c: Card): Record<Phase, number> => {
      const s = { ...emptySpent(), ...c.spent }
      s[c.phase] += t - c.since
      return s
    }
    const total = emptySpent()
    for (const c of cards) {
      const s = spentOf(c)
      for (const p of PHASES) total[p] += s[p]
    }
    const waitCount = cards.reduce((n, c) => n + (c.waits?.count ?? 0), 0)
    const waitLine = (count: number, youMs: number) => `🙋 ${count} wait${count === 1 ? '' : 's'} · avg ${brief(youMs / count)}`
    const paces = (latest?.limits ?? []).map(l => ({ l, p: pace(cards, l, t) }))
    const paceLine = (kind: string, perHour: number) =>
      kind === 'seven_day' ? `pace +${(perHour * 24).toFixed(0)}%/day` : `pace +${perHour.toFixed(0)}%/h`
    const filling = paces.find(x => x.p?.fullAt !== undefined)
    const needYou = cards.filter(c => c.phase === 'you')
    const usageShort = latest
      ? latest.limits.map(l => `${label(l.kind)} ${Math.round(l.percentUsed)}%`).join(' · ')
      : 'usage: no reading yet'
    const r = await read($, ram)
    const advice = ramAdvice(r, cards)
    const ramOf = (c: Card) => (r && c.pid ? r.perPid[c.pid] : undefined)

    // Laid out for a narrow, tall column: short stacked lines, long text clipped.
    const width = Math.max(20, e.props.bodyColumns || 40)
    const clip = (s: string, room = width) => (s.length > room ? `${s.slice(0, Math.max(1, room - 1))}…` : s)
    // The subagents' own work, apart: several at once each count, so it is not a share of the session's time.
    const hasWork = (w: AgentWork) => w.model + w.tool > 0
    const workLine = (w: AgentWork) => {
      const all = w.model + w.tool
      if (all === 0) return '🤖 work 0m'
      const p = (ms: number) => Math.round((ms / all) * 100)
      return `🤖 work ${mins(all)} · 🧠 ${p(w.model)}% ⚙️ ${p(w.tool)}%`
    }
    const totalWork = cards.reduce<AgentWork>((s, c) => {
      const w = agentWorkNow(c, t)
      return { model: s.model + w.model, tool: s.tool + w.tool }
    }, { model: 0, tool: 0 })

    // Active time split: the main loop's model and tools, its background agents, you.
    // Time waiting on agents is divided as their own work was (🤖🧠 model, 🤖⚙️ tools);
    // with no agent work recorded (before v0.7) it stays one 🤖 share. 0% shares are left out.
    const split = (b: { model: number; tool: number; agents?: number; you: number }, work?: AgentWork) => {
      const ag = b.agents ?? 0
      const act = b.model + b.tool + ag + b.you
      if (act === 0) return 'No activity yet'
      const all = (work?.model ?? 0) + (work?.tool ?? 0)
      const parts: [string, number][] = [
        ['🧠', b.model],
        ['⚙️', b.tool],
        ...(all > 0 && work
          ? ([
              ['🤖🧠', (ag * work.model) / all],
              ['🤖⚙️', (ag * work.tool) / all],
            ] as [string, number][])
          : ([['🤖', ag]] as [string, number][])),
        ['🙋', b.you],
      ]
      return parts
        .map(([icon, ms]) => [icon, Math.round((ms / act) * 100)] as const)
        .filter(([, pct]) => pct > 0)
        .map(([icon, pct]) => `${icon} ${pct}%`)
        .join('  ')
    }

    const hist = await read($, history)
    const week = Array.from({ length: 7 }, (_, i) => dayKey(i))
    const today = sumHistory(hist, [week[0] ?? dayKey()])
    const last7 = sumHistory(hist, week)
    const histBlock = (name: string, b: Required<Bucket>) => {
      const act = b.model + b.tool + b.agents + b.you
      const rows = [
        `${name} · ${mins(act)} · ~$${b.costUsd.toFixed(2)}`,
        `   ${act > 0 ? split(b, { model: b.agentModel, tool: b.agentTool }) : 'nothing saved yet'}`,
      ]
      const work = { model: b.agentModel, tool: b.agentTool }
      if (hasWork(work)) rows.push(`   ${workLine(work)}`)
      if (b.waits > 0) rows.push(`   ${waitLine(b.waits, b.you)}`, `   ${b.prompts} permission prompt${b.prompts === 1 ? '' : 's'}`)
      return rows
    }

    const headline =
      needYou.length > 0
        ? `🙋 ${needYou.length} need${needYou.length === 1 ? 's' : ''} you: ${needYou.map(c => c.project).join(', ')}`
        : `${cards.length} session${cards.length === 1 ? '' : 's'} · none waiting`

    if (e.props.placement === 'widget') {
      return (
        <Box flexDirection="column">
          <Text bold>{clip(headline)}</Text>
          <Text>{clip(split(total, totalWork))}</Text>
          <Text dimColor>{clip(usageShort)}</Text>
          {filling?.p?.fullAt !== undefined && (
            <Text>{clip(`⚠️ ${label(filling.l.kind)} full ~${resetLabel(filling.p.fullAt)}`)}</Text>
          )}
          {advice && <Text>{clip(advice)}</Text>}
        </Box>
      )
    }

    return (
      <Box flexDirection="column">
        <Text bold>{clip(headline)}</Text>
        {advice && <Text>{advice}</Text>}
        <Text> </Text>

        <Text bold>Memory</Text>
        {r ? (
          <Box flexDirection="column">
            <Text>{`   ${gb(r.freeMB)} free of ${gb(r.totalMB)}`}</Text>
            {r.gradle.count > 0 && (
              <Text dimColor>{`   Gradle: ${r.gradle.count} daemon${r.gradle.count === 1 ? '' : 's'}, ${gb(r.gradle.mb)}`}</Text>
            )}
          </Box>
        ) : (
          <Text dimColor>   No scan yet (every 30 s)</Text>
        )}
        <Text> </Text>

        {cards.length === 0 && <Text dimColor>No sessions reporting yet.</Text>}
        {cards.map(c => {
          const spent = spentOf(c)
          const mb = ramOf(c)
          const tasks = c.tasks ?? []
          const cur = tasks.find(x => x.status === 'in_progress')
          const nxt = tasks.find(x => x.status === 'pending')
          const done = tasks.filter(x => x.status === 'completed').length
          const waits = c.waits
          const prompts = waits?.kinds[PROMPT] ?? 0
          const facts = [
            mb !== undefined ? gb(mb) : undefined,
            c.contextPercent !== undefined ? `ctx ${Math.round(c.contextPercent)}%` : undefined,
            c.costUsd !== undefined ? `~$${c.costUsd.toFixed(2)}` : undefined,
          ].filter(Boolean)
          return (
            <Box flexDirection="column">
              <Text bold>{clip(`${icon[c.phase]} ${c.project}${c.phase === 'you' ? ' ← NEEDS YOU' : ''}`)}</Text>
              <Text>{clip(`   ${c.activity}`)}</Text>
              <Text dimColor>{`   for ${mins(t - c.since)}`}</Text>
              {cur && <Text>{clip(`   📋 Now: ${cur.activeForm ?? cur.subject}`)}</Text>}
              {tasks.length > 0 && <Text>{clip(`   ⏭ Next: ${nxt ? nxt.subject : 'nothing queued'}`)}</Text>}
              {tasks.length > 0 && <Text dimColor>{`   ${done}/${tasks.length} steps done`}</Text>}
              {c.helpers.map(hp => (
                <Box flexDirection="column">
                  <Text>{clip(`   ↳ ${hp.name}`)}</Text>
                  <Text dimColor>{clip(`     ${hp.model} · ${hp.activity} · ${mins(t - hp.since)}`)}</Text>
                  <Text dimColor>{clip(`     ${workLine(helperWorkNow(hp, t))}`)}</Text>
                </Box>
              ))}
              <Text dimColor>{clip(`   ${split(spent, agentWorkNow(c, t))}`)}</Text>
              {hasWork(agentWorkNow(c, t)) && <Text dimColor>{clip(`   ${workLine(agentWorkNow(c, t))}`)}</Text>}
              {waits && waits.count > 0 && (
                <Text dimColor>
                  {clip(`   ${waitLine(waits.count, spent.you)}${prompts > 0 ? ` · ${prompts} prompt${prompts === 1 ? '' : 's'}` : ''}`)}
                </Text>
              )}
              {facts.length > 0 && <Text dimColor>{clip(`   ${facts.join(' · ')}`)}</Text>}
              <Text> </Text>
            </Box>
          )
        })}

        <Text bold>Now, all sessions</Text>
        <Text>{clip(`   ${split(total, totalWork)}`)}</Text>
        <Text dimColor>{`   🧠 ${mins(total.model)}  ⚙️ ${mins(total.tool)}  🤖 ${mins(total.agents)}`}</Text>
        {hasWork(totalWork) && <Text dimColor>{clip(`   ${workLine(totalWork)}`)}</Text>}
        <Text dimColor>{`   🙋 ${mins(total.you)}  💤 ${mins(total.idle)}`}</Text>
        {waitCount > 0 && <Text dimColor>{`   ${waitLine(waitCount, total.you)}`}</Text>}
        <Text> </Text>

        <Text bold>Plan usage</Text>
        {latest ? (
          paces.map(({ l, p }) => (
            <Box flexDirection="column">
              <Text>{`   ${label(l.kind)}: ${l.percentUsed}% used`}</Text>
              {l.resetsAt && <Text dimColor>{`   resets ${resetLabel(l.resetsAt)}`}</Text>}
              {p && <Text dimColor>{`   ${paceLine(l.kind, p.perHour)}`}</Text>}
              {p?.fullAt !== undefined && <Text>{clip(`   ⚠️ full ~${resetLabel(p.fullAt)}, before reset`)}</Text>}
              {p?.atReset !== undefined && <Text dimColor>{`   ~${Math.round(p.atReset)}% by reset`}</Text>}
            </Box>
          ))
        ) : (
          <Text dimColor>   No reading yet</Text>
        )}
        <Text> </Text>

        <Text bold>History</Text>
        {[...histBlock('Today', today.total), ...histBlock('7 days', last7.total)].map(row => (
          <Text>{clip(row)}</Text>
        ))}
        {last7.top.length > 0 && <Text dimColor>   Top (7 days):</Text>}
        {last7.top.map(([p, ms]) => (
          <Text dimColor>{clip(`   ${p} ${mins(ms)}`)}</Text>
        ))}
      </Box>
    )
  })
}
