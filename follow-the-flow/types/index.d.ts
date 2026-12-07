export type Phase = 'model' | 'tool' | 'you' | 'idle'

export type Limit = { kind: string; percentUsed: number; resetsAt?: string }

/** A subagent running inside a session. */
export type Helper = {
  id: string
  name: string
  type: string
  model: string
  activity: string
  since: number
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

/** One project's totals for one day: milliseconds per phase and API-equivalent dollars. */
export type Bucket = Record<Phase, number> & { costUsd: number }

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
  limits: Limit[]
  /** When `limits` were last reported by the API (not the heartbeat). */
  measuredAt?: number
  helpers: Helper[]
  /** What this session has already added to the daily history. */
  committed?: { spent: Record<Phase, number>; costUsd: number }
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
