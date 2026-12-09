import { describe, expect, it } from 'vitest'
import { shortPaths, uncheckedBadge, uncheckedLines } from './unchecked'

describe('shortPaths', () => {
  it('keeps the folders that tell files apart', () => {
    expect(shortPaths(['C:/repo/src/a.ts', 'C:/repo/test/b.ts'])).toEqual(['src/a.ts', 'test/b.ts'])
    expect(shortPaths(['C:\\work\\src\\a.ts', 'C:\\work\\src\\b.ts'])).toEqual(['a.ts', 'b.ts'])
  })
  it('shows a single file by name', () => {
    expect(shortPaths(['C:\\work\\invoices\\src\\invoice.js'])).toEqual(['invoice.js'])
  })
  it('keeps the name when one path is a folder of another', () => {
    expect(shortPaths(['/r/a.ts', '/r/a.ts/b.ts'])).toEqual(['a.ts', 'a.ts/b.ts'])
  })
})

describe('uncheckedLines', () => {
  it('names the last check and quotes the claim', () => {
    expect(uncheckedLines({ files: ['/r/src/a.ts', '/r/src/b.ts'], lastCheck: 'npm test', claim: 'All tests pass.' })).toEqual([
      '2 code files edited after the last test or build run: a.ts, b.ts',
      'last check: npm test',
      '“All tests pass.”',
    ])
  })
  it('says when nothing was checked', () => {
    expect(uncheckedLines({ files: ['/r/a.py'], lastCheck: null, claim: null })).toEqual([
      '1 code file edited and no test or build ran: a.py',
    ])
  })
  it('cuts a long command', () => {
    const [, check] = uncheckedLines({ files: ['a.go'], lastCheck: 'go test ' + 'x'.repeat(300), claim: null })
    expect(check).toHaveLength('last check: '.length + 161)
    expect(check!.endsWith('…')).toBe(true)
  })
})

describe('uncheckedBadge', () => {
  it('counts files', () => {
    expect(uncheckedBadge(1)).toEqual({ text: '1 unchecked', title: '1 code file edited with no test or build run after' })
    expect(uncheckedBadge(3).title).toBe('3 code files edited with no test or build run after')
  })
})
