import type { Unchecked } from './types'

// Drops the folders every file shares: one file shows as its name,
// C:/repo/src/a.ts and C:/repo/test/b.ts as src/a.ts and test/b.ts.
export function shortPaths(files: string[]): string[] {
  const parts = files.map(f => f.split(/[\\/]/))
  let n = 0
  while (parts.length > 0 && parts.every(p => n < p.length - 1 && p[n] === parts[0]![n])) n++
  return parts.map(p => p.slice(n).join('/'))
}

const edited = (n: number) => `${n} code file${n === 1 ? '' : 's'} edited`

export function uncheckedLines(u: Unchecked): string[] {
  const head = edited(u.files.length)
  const list = shortPaths(u.files).join(', ')
  const cmd = u.lastCheck && u.lastCheck.length > 160 ? u.lastCheck.slice(0, 160) + '…' : u.lastCheck
  const lines = cmd
    ? [`${head} after the last test or build run: ${list}`, `last check: ${cmd}`]
    : [`${head} and no test or build ran: ${list}`]
  if (u.claim) lines.push(`“${u.claim}”`)
  return lines
}

export function uncheckedBadge(n: number): { text: string; title: string } {
  return { text: `${n} unchecked`, title: `${edited(n)} with no test or build run after` }
}
