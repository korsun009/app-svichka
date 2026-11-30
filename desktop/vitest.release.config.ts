import { defineConfig } from 'vitest/config'

export default defineConfig({ test: { include: ['tests/manual/*.release.ts'], environment: 'node', testTimeout: 360_000, maxWorkers: 1 } })
