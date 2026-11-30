import { execFileSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'
import { join } from 'node:path'

export default function buildFixture() {
  const fixture = fileURLToPath(new URL('./fixtures/ProfileCoreBackend/', import.meta.url))
  const output = join(fixture, 'bin', 'local-e2e')
  execFileSync('dotnet', [
    'build', join(fixture, 'ProfileCoreBackend.csproj'),
    '--configuration', 'Release', '--output', output, '--verbosity', 'minimal'
  ], {
    stdio: 'inherit',
    timeout: 180_000
  })
  process.env.CODEX_SWITCHER_CORE_BACKEND = join(output, 'ProfileCoreBackend.exe')
}
