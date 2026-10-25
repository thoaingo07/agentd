import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import FindingCard from '../ClientApps/shared/review/FindingCard.vue'
import { isBlocker, severityIcon } from '../ClientApps/shared/review/severity'

// The rubric (review-sessions.md §3): each finding has an area, a severity and a confidence, and names a broken rule.
const finding = (over: Record<string, unknown> = {}) => ({
  number: 3, severity: 'blocker', file: 'src/Orders/OrderQuery.cs', line: 42, title: 'Order filter is concatenated into SQL',
  detail: 'status reaches the command text.', suggestion: 'Pass it as a parameter.', decision: 'kept', edited: null,
  area: 'security', confidence: 'high', rule: 'AGENTS.md: typed positional parameters, never string concatenation', ...over,
})

describe('A finding', () => {
  it('shows its severity, area and the rule it breaks; a sure one has no confidence note', () => {
    const w = mount(FindingCard, { props: { finding: finding() } })

    expect(w.get('header').text()).toContain('🔴')
    expect(w.get('[data-testid=finding-area]').text()).toBe('security')
    expect(w.text()).not.toContain('confidence')
    expect(w.get('[data-testid=finding-rule]').text()).toBe('Rule: AGENTS.md: typed positional parameters, never string concatenation')
  })

  it('says when it is less sure, and an older review\'s finding has no area or rule', () => {
    const medium = mount(FindingCard, { props: { finding: finding({ severity: 'minor', area: 'tests', confidence: 'medium', rule: null }) } })
    const older = mount(FindingCard, { props: { finding: finding({ severity: 'performance', area: null, confidence: null, rule: null }) } })

    expect(medium.get('header').text()).toContain('🟡')
    expect(medium.text()).toContain('medium confidence')
    expect(medium.find('[data-testid=finding-rule]').exists()).toBe(false)
    expect(older.get('header').text()).toContain('🟠')
    expect(older.find('[data-testid=finding-area]').exists()).toBe(false)
  })

  it('reads older reviews\' severities: breaks is a blocker, performance is major', () => {
    expect([isBlocker('breaks'), isBlocker('blocker'), isBlocker('major'), isBlocker('performance')]).toEqual([true, true, false, false])
    expect(['blocker', 'breaks', 'major', 'performance', 'minor'].map(severityIcon)).toEqual(['🔴', '🔴', '🟠', '🟠', '🟡'])
  })
})
