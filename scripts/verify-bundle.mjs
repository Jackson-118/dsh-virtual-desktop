/**
 * Guards the mistakes that silently disable a bundle: the client module loader
 * looks the factory up by package name, and the patch row must reference that
 * same package name. Also checks the local helpers and the double-written DSH
 * version range are actually present in the published file set.
 */
import { readFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const here = dirname(fileURLToPath(import.meta.url))
const root = join(here, '..')
const pkg = JSON.parse(readFileSync(join(root, 'package.json'), 'utf8'))
const client = readFileSync(join(root, 'client.js'), 'utf8')

const match = client.match(/__ModuleLoader__\.load\(\{\s*id:\s*'([^']+)'/)
if (match === null) {
  console.error('verify-bundle: client.js has no __ModuleLoader__.load({ id: ... })')
  process.exit(1)
}
if (match[1] !== pkg.name) {
  console.error(`verify-bundle: bundle id "${match[1]}" !== package name "${pkg.name}"`)
  process.exit(1)
}

const patch = readFileSync(join(root, 'cordis.patch.yml'), 'utf8')
if (!patch.includes(pkg.name)) {
  console.error(`verify-bundle: cordis.patch.yml does not reference ${pkg.name}`)
  process.exit(1)
}

const files = pkg.files ?? []
const coverage = (target) => files.some((entry) => {
  const clean = String(entry).replace(/^\.\//, '').replace(/\/$/, '')
  return target === clean || target.startsWith(clean + '/')
})
for (const required of ['index.js', 'client.js', 'cordis.patch.yml', 'capture.ps1', 'input.ps1', 'fullscreen.ps1']) {
  if (!coverage(required)) {
    console.error(`verify-bundle: files does not cover ${required}`)
    process.exit(1)
  }
}

const engines = pkg.engines?.dsh
const compatibility = pkg.dsh?.compatibility?.dsh
if (engines !== compatibility) {
  console.error(`verify-bundle: engines.dsh "${engines}" !== dsh.compatibility.dsh "${compatibility}"`)
  process.exit(1)
}

for (const section of ['peerDependencies', 'devDependencies']) {
  const range = pkg[section]?.['@deepseek-ai/dsh-tools']
  if (typeof range !== 'string' || range.length === 0) {
    console.error(`verify-bundle: ${section} missing @deepseek-ai/dsh-tools`)
    process.exit(1)
  }
}

console.log(`verify-bundle ok: ${pkg.name}@${pkg.version}`)
