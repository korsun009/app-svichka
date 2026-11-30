import type { FullConfig, FullResult, Reporter, Suite } from '@playwright/test/reporter'

export default class RequiredTestsReporter implements Reporter {
  private suite?: Suite

  onBegin(_config: FullConfig, suite: Suite) {
    this.suite = suite
  }

  async onEnd(result: FullResult): Promise<{ status: FullResult['status'] } | void> {
    if (result.status !== 'passed') return
    const tests = this.suite?.allTests() ?? []
    const skipped = tests.filter(test => test.outcome() === 'skipped')
    if (tests.length > 0 && skipped.length === 0) return

    console.error(tests.length === 0
      ? 'No required local E2E scenarios ran.'
      : 'Required local E2E scenarios skipped: ' + skipped.map(test => test.title).join(', '))
    return { status: 'failed' }
  }
}
