/**
 * What a session is doing: `model` (its own turn, between tool calls), `tool`
 * (its own tool call running), `agents` (its turn is over but background
 * agents it started still run), `you` (waiting on the person) or `idle`.
 * Cards and buckets saved before v0.6 have no `agents`: read it as 0.
 */
export type Phase = 'model' | 'tool' | 'agents' | 'you' | 'idle'

export type Limit = { kind: string; percentUsed: number; resetsAt?: string }

/**
 * What a session's subagents spent their time on, added up over all of them:
 * waiting on the model, or running a tool. Agents running side by side each
 * count, so this can exceed the wall-clock time.
 */
export type AgentWork = { model: number; tool: number }

/** A subagent running inside a session. */
export type Helper = {
  id: string
  name: string
  type: string
  model: string
  activity: string
  /** When `activity` last changed. */
  since: number
  /** What it is doing now (`idle` between its turns), and since when; v0.7 on. */
  phase?: 'model' | 'tool' | 'idle'
  phaseSince?: number
  /** Its own time so far, the running phase not yet added. */
  spent?: AgentWork
}

/** One step of a session's task list. */
export type Task = {
  id: string
  subject: string
  activeForm?: string
  status: 'pending' | 'in_progress' | 'completed'
}

/** One memory scan of the machine, written by whichever session holds the scan lease. */
export type RamInfo = {
  at: number
  freeMB: number
  totalMB: number
  /** Working set of each session's process tree, keyed by the session's CLAUDE_PID. */
  perPid: Record<string, number>
  /** Gradle daemons detach from the session that started them, so they are counted apart. */
  gradle: { count: number; mb: number }
}

/**
 * One project's totals for one day: milliseconds per phase, API-equivalent
 * dollars, and how often its sessions stopped to wait on the user (`prompts`:
 * the permission prompts among those). Buckets saved before v0.5 have no counts,
 * and before v0.6 no `agents`.
 */
export type Bucket = Record<Exclude<Phase, 'agents'>, number> & {
  agents?: number
  /** The subagents' own work that day (v0.7 on): on the model and on tools. */
  agentModel?: number
  agentTool?: number
  costUsd: number
  waits?: number
  prompts?: number
}

/** How often a session stopped to wait on the user; `kinds` counts by what it waited on. */
export type Waits = { count: number; kinds: Record<string, number> }

/** One reading of a plan limit: when, and the percentage used then. */
export type Sample = { at: number; pct: number }

/** Daily buckets by local date (YYYY-MM-DD), then by project. */
export type History = Record<string, Record<string, Bucket>>

/** One session's card, as each session publishes it to the shared store. */
export type Card = {
  id: string
  /** The session's own process id (CLAUDE_PID), for the memory scan. */
  pid?: string
  tasks: Task[]
  project: string
  model: string
  phase: Phase
  activity: string
  /** Set while phase is 'you': what the session waits on. */
  waitingFor?: string
  since: number
  updatedAt: number
  /** Milliseconds spent per phase since the session started. */
  spent: Record<Phase, number>
  costUsd?: number
  contextPercent?: number
  /** Tokens the last response was answered over, and the model's window, in tokens. */
  contextTokens?: number
  contextWindow?: number
  limits: Limit[]
  /** When `limits` were last reported by the API (not the heartbeat). */
  measuredAt?: number
  helpers: Helper[]
  /** Every subagent's work since the session started, the running phases not yet added (v0.7 on). */
  agentWork?: AgentWork
  /** Stops to wait on the user since the session started; the time is `spent.you`. */
  waits?: Waits
  /** Recent plan-limit readings by window kind, oldest first, for the pace estimate. */
  burn?: Record<string, Sample[]>
  /** What this session has already added to the daily history. */
  committed?: { spent: Record<Phase, number>; costUsd: number; waits?: number; prompts?: number; agentWork?: AgentWork }
}

declare module 'claude-code' {
  interface PluginState {
    'follow-the-flow': {
      board: Shaped<Card[]>
      card: Shaped<Card | null>
      ram: Shaped<RamInfo | null>
      history: Shaped<History>
    }
  }
}
