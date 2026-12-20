import { packager } from '@electron/packager'
import { execFileSync } from 'node:child_process'
import { existsSync, cpSync, chmodSync, readFileSync, rmSync } from 'node:fs'
import { resolve } from 'node:path'

const pkg = JSON.parse(readFileSync('package.json'))
const [platform = process.platform, arch = process.arch] = process.argv.slice(2)
const mac = platform === 'darwin'
if (!['linux', 'darwin'].includes(platform) || !['x64', 'arm64'].includes(arch))
  throw Error('Usage: npm run build -- linux|darwin x64|arm64')

const name = pkg.productName
const runtime = resolve('dist', 'speech-' + platform + '-' + arch)
// Native bindings have to live outside the ASAR, beside their platform library.
const voices = resolve('dist', 'voices-' + platform + '-' + arch)
for (const dep of ['onnxruntime-node', 'onnxruntime-common']) {
  for (const file of ['package.json', 'dist'])
    cpSync(resolve('node_modules', dep, file), resolve(voices, 'node_modules', dep, file), { recursive: true })
}
const native = 'node_modules/onnxruntime-node/bin/napi-v3/' + platform + '/' + arch
const files = mac ? ['libonnxruntime.' + pkg.devDependencies['onnxruntime-node'] + '.dylib'] : ['libonnxruntime.so.1']
for (const file of [...files, 'onnxruntime_binding.node']) {
  const dest = resolve(voices, native, file)
  cpSync(resolve(native, file), dest)
  chmodSync(dest, 0o755)
}
cpSync('onnxruntime-LICENSE', resolve(voices, 'onnxruntime-LICENSE'))
const [out] = await packager({
  dir: '.', name, out: process.env.TOOLBOX_BUILD_DIR || 'dist', platform, arch, overwrite: true, asar: true,
  extraResource: [
    voices, ...(mac ? [] : ['portal.py', 'snip.py', 'snip_overlay.py'].map(file => resolve(file))),
    ...(existsSync(resolve(runtime, 'whisper-cli')) ? [runtime] : [])
  ],
  executableName: mac ? name : pkg.name,
  electronVersion: pkg.devDependencies.electron,
  appBundleId: 'no.haakony.toolbox',
  icon: mac ? 'app/generated/icon.icns' : undefined,
  extendInfo: {
    NSAppleEventsUsageDescription: 'Paste items and switch windows of the active app when you enable these shortcuts.',
    NSAudioCaptureUsageDescription: 'Include computer sound in a recording or transcription when selected.',
    NSMicrophoneUsageDescription: 'Use your microphone for transcription or a screen recording you start.',
    NSScreenCaptureUsageDescription: 'Capture the screen or window you choose.'
  },
  ignore: [/^\/app\/generated\/(?!icon\.(png|icns)$)/, /(^|\/)\.env(\.|$)/, /^\/(dist|test|node_modules)(\/|$)/, /^\/(?!app\/|app$|package\.json$)/],
  prune: false
})
const run = (exe, args, cwd = '.') => execFileSync(exe, args, { cwd, stdio: 'inherit' })
const base = resolve('dist', pkg.name + '-' + pkg.version + '-' + platform + '-' + arch)
if (mac) {
  const bundle = name + '.app'
  const check = 'Test Toolbox.command'
  cpSync('mac-check.command', resolve(out,check))
  rmSync(base + '.zip', { force: true })
  if (process.platform === 'darwin') {
    run('codesign', ['--force', '--deep', '--sign', '-', bundle], out)
    run('codesign', ['--verify', '--deep', '--strict', bundle], out)
    run('ditto', ['-c', '-k', '.', base + '.zip'], out)
  } else {
    run('rcodesign', ['sign', bundle], out)
    run('zip', ['-qry', base + '.zip', bundle, check], out)
  }
} else {
  run('tar', ['-czf', base + '.tar.gz', '-C', out, '.'])
}
