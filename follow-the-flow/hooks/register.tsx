// SPIKE: each session publishes what it is doing to the shared store; the
// "Flow" pane in any session reads every session's card.
import { atom, read, update } from 'claude-code'
import type { EngineInterface, Register } from 'claude-code'

import type { Card, Helper, Phase, RamInfo, Task } from '../types'

const PANE = 'follow-the-flow'
const PREFIX = 's:'
const STALE_MS = 90_000
const HEARTBEAT_MS = 20_000
const FLUSH_MS = 1_000
const REFRESH_MS = 2_000
const RAM_MS = 30_000
const NOTIFY_DELAY_MS = 10_000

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
let lastToolActivity = ''
let dirty = false
let lastBoardJson = ''
let lastRamAt = 0
let pendingNotify: Promise<unknown> | undefined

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

const emptySpent = (): Record<Phase, number> => ({ model: 0, tool: 0, you: 0, idle: 0 })
const thinking = () => `Sent to ${card?.model ?? 'model'}, LLM processing`

function field(e: unknown, name: string): string {
  const o = e as Record<string, unknown> & { input?: Record<string, unknown> }
  const v = o[name] ?? o.input?.[name]
  return typeof v === 'string' ? v : ''
}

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
      return `Tool: ${e.tool}`
  }
}

function applyPhase(phase: Phase, activity: string, waitingFor?: string) {
  if (!card) return
  const t = Date.now()
  card.spent[card.phase] += t - card.since
  card.phase = phase
  card.activity = activity
  card.waitingFor = waitingFor
  card.since = t
  dirty = true
}

function setHelper(id: string, activity: string) {
  const h = card?.helpers.find(x => x.id === id)
  if (h && h.activity !== activity) {
    h.activity = activity
    h.since = Date.now()
    dirty = true
  }
}

async function flush($: EngineInterface, force: boolean) {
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

async function ensureCard($: EngineInterface) {
  if (card) return
  const id = await $.session.id()
  const saved = await read($, savedCard)
  if (saved && saved.id === id) {
    card = saved
    return
  }
  const cwd = await $.session.cwd()
  const t = Date.now()
  card = {
    id,
    project: cwd.split(/[\\/]/).filter(Boolean).pop() ?? cwd,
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
  else if (state?.status === 'busy') applyPhase('model', thinking())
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
  if (tool === 'TodoWrite' && Array.isArray(input.todos)) {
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

function nowNext(c: Card): string | undefined {
  const tasks = c.tasks ?? []
  if (tasks.length === 0) return undefined
  const done = tasks.filter(t => t.status === 'completed').length
  const cur = tasks.find(t => t.status === 'in_progress')
  const nxt = tasks.find(t => t.status === 'pending')
  const parts = [
    cur ? `Now: ${cur.activeForm ?? cur.subject}` : undefined,
    nxt ? `Next: ${nxt.subject}` : 'Next: nothing queued',
    `${done}/${tasks.length} done`,
  ]
  return parts.filter(Boolean).join(' · ')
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

function resetLabel(iso: string) {
  const d = new Date(iso)
  const hm = `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`
  const sameDay = d.toDateString() === new Date().toDateString()
  return sameDay ? hm : `${['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'][d.getDay()]} ${hm}`
}

export const register: Register = on => {
  on('session.start', async ($, e, next) => {
    await ensureCard($)
    await flush($, true)

    await $.command.register({ name: 'flow', description: 'Open the Flow pane (all sessions)' })
    void $.ui.open({ id: PANE, title: 'Flow', placement: 'widget' })

    $.clock.every(FLUSH_MS, () => void flush($, false))
    $.clock.every(HEARTBEAT_MS, () => void flush($, true))
    $.clock.every(REFRESH_MS, () => void refreshBoard($).catch(() => undefined))
    $.clock.every(RAM_MS, () => void scanRam($).catch(() => undefined))

    return next(e)
  })

  on('command.run', { command: 'flow' }, async $ => {
    await $.ui.open({ id: PANE, title: 'Flow' })
    return { text: 'Flow pane opened.' }
  })

  on('turn.start', async ($, e, next) => {
    await ensureCard($)
    if (e.agentId !== undefined) {
      setHelper(e.agentId, 'Thinking')
    } else if (card) {
      card.model = await $.session.model()
      if (inFlight === 0) applyPhase('model', thinking())
    }
    return next(e)
  })

  on('tool.call', async ($, e, next) => {
    await ensureCard($)
    const what = describeTool(e)
    if (e.agentId !== undefined) {
      setHelper(e.agentId, what)
      const ran = await next(e)
      setHelper(e.agentId, 'Thinking')
      return ran
    }
    inFlight++
    lastToolActivity = what
    applyPhase('tool', what)
    try {
      const ran = await next(e)
      if (e.tool === 'TodoWrite' || e.tool === 'TaskCreate' || e.tool === 'TaskUpdate') {
        const input = ((e as unknown as { input?: Record<string, unknown> }).input ?? e) as Record<string, unknown>
        trackTasks(e.tool, input, ran)
      }
      return ran
    } finally {
      inFlight = Math.max(0, inFlight - 1)
      if (card?.phase === 'tool' && inFlight === 0) applyPhase('model', thinking())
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
      applyPhase('idle', 'Idle (turn finished)')
    } else if (card && (card.phase === 'you' || card.phase === 'idle')) {
      // back to busy, e.g. a permission was granted mid tool call
      if (inFlight > 0) applyPhase('tool', lastToolActivity)
      else applyPhase('model', thinking())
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
      }
      card.helpers = [...card.helpers.filter(x => x.id !== h.id), h]
      dirty = true
    }
    return res
  }).catch(($, e, next) => (next.called ? next(e) : next(e)))

  on('agent.report', async ($, e, next) => {
    if (card) {
      card.helpers = card.helpers.filter(x => x.id !== e.agentId)
      dirty = true
    }
    return next(e)
  })

  on('session.measure', async ($, e, next) => {
    await ensureCard($)
    if (card) {
      if (e.rateLimits.length > 0) {
        card.limits = e.rateLimits.map(r => ({ kind: r.kind, percentUsed: r.percentUsed, resetsAt: r.resetsAt }))
        card.measuredAt = Date.now()
      }
      card.costUsd = e.cost?.usd
      card.contextPercent = e.context.percent
      dirty = true
    }
    return next(e)
  })

  on('session.end', async ($, e, next) => {
    if (card) {
      const id = card.id
      card = undefined
      inFlight = 0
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
    const icon: Record<Phase, string> = { model: '🧠', tool: '⚙️', you: '🙋', idle: '💤' }
    const label = (k: string) => (k === 'five_hour' ? '5-hour' : k === 'seven_day' ? 'Weekly' : k)

    // Overall split across every session, idle left out of the percentages.
    const total = { model: 0, tool: 0, you: 0, idle: 0 }
    for (const c of cards) {
      for (const p of ['model', 'tool', 'you', 'idle'] as const) {
        total[p] += c.spent[p] + (c.phase === p ? t - c.since : 0)
      }
    }
    const active = total.model + total.tool + total.you
    const pct = (ms: number) => (active > 0 ? Math.round((ms / active) * 100) : 0)
    const split =
      active > 0
        ? `🧠 LLM ${pct(total.model)}% · ⚙️ tools ${pct(total.tool)}% · 🙋 you ${pct(total.you)}%`
        : 'No activity yet'
    const needYou = cards.filter(c => c.phase === 'you')
    const usageShort = latest
      ? latest.limits.map(l => `${label(l.kind)} ${Math.round(l.percentUsed)}%`).join(' · ')
      : 'usage: no reading yet'
    const r = await read($, ram)
    const advice = ramAdvice(r, cards)
    const ramOf = (c: Card) => (r && c.pid ? r.perPid[c.pid] : undefined)

    if (e.props.placement === 'widget') {
      return (
        <Box flexDirection="column">
          <Text bold>
            {needYou.length > 0
              ? `🙋 ${needYou.length} need${needYou.length === 1 ? 's' : ''} you: ${needYou.map(c => c.project).join(', ')}`
              : `${cards.length} session${cards.length === 1 ? '' : 's'}, none waiting on you`}
          </Text>
          <Text>{split}</Text>
          <Text dimColor>{usageShort}</Text>
          {advice && <Text>{advice}</Text>}
        </Box>
      )
    }

    return (
      <Box flexDirection="column">
        <Text bold>Overall (all sessions, idle excluded)</Text>
        <Text>{split}</Text>
        <Text dimColor>
          {'   '}LLM {mins(total.model)} · tools {mins(total.tool)} · you {mins(total.you)} · idle {mins(total.idle)}
        </Text>
        <Text> </Text>
        <Text bold>Plan usage</Text>
        {latest ? (
          latest.limits.map(l => (
            <Text>
              {label(l.kind)}: {l.percentUsed}% used
              {l.resetsAt ? ` (resets ${resetLabel(l.resetsAt)})` : ''}
            </Text>
          ))
        ) : (
          <Text dimColor>No reading yet (appears after a session's first reply)</Text>
        )}
        <Text> </Text>
        <Text bold>Memory</Text>
        {r ? (
          <Text>
            {gb(r.freeMB)} free of {gb(r.totalMB)}
            {r.gradle.count > 0 ? ` · Gradle daemons: ${r.gradle.count}, ${gb(r.gradle.mb)} (shared)` : ''}
          </Text>
        ) : (
          <Text dimColor>No scan yet (every 30 s)</Text>
        )}
        {advice && <Text>{advice}</Text>}
        <Text> </Text>
        <Text bold>Sessions ({cards.length})</Text>
        {cards.length === 0 && <Text dimColor>No sessions reporting yet.</Text>}
        {cards.map(c => {
          const spent = { ...c.spent, [c.phase]: c.spent[c.phase] + (t - c.since) }
          const plan = nowNext(c)
          const mb = ramOf(c)
          return (
            <Box flexDirection="column">
              <Text bold>
                {icon[c.phase]} {c.project}
                {mb !== undefined ? `  (${gb(mb)})` : ''}
                {c.phase === 'you' ? '  ← NEEDS YOU' : ''}
              </Text>
              <Text>
                {'   '}
                {c.activity} · {mins(t - c.since)}
              </Text>
              {plan && <Text>{`   📋 ${plan}`}</Text>}
              {c.helpers.map(h => (
                <Text>
                  {'   ↳ '}
                  {h.name} ({h.model}) · {h.activity} · {mins(t - h.since)}
                </Text>
              ))}
              <Text dimColor>
                {'   '}model {mins(spent.model)} · tools {mins(spent.tool)} · you {mins(spent.you)} · idle{' '}
                {mins(spent.idle)}
                {c.contextPercent !== undefined ? ` · context ${Math.round(c.contextPercent)}%` : ''}
                {c.costUsd !== undefined ? ` · ~$${c.costUsd.toFixed(2)} API-equiv` : ''}
              </Text>
            </Box>
          )
        })}
      </Box>
    )
  })
}
