'use strict'
// Secrets live in the OS keyring through Electron safeStorage, never in settings.json.
// Without a real keyring (basic_text on Linux) a secret is kept in memory until the app quits.
const fs = require('node:fs')
const path = require('node:path')

function secretStore(folder, safeStorage) {
  const values = new Map()
  let keyring = false
  const file = name => path.join(folder, name + '.secret')
  return {
    async load(name) {
      keyring = await safeStorage.isAsyncEncryptionAvailable() &&
        (process.platform !== 'linux' || safeStorage.getSelectedStorageBackend() !== 'basic_text')
      if (!keyring || !fs.existsSync(file(name))) return
      try { values.set(name, (await safeStorage.decryptStringAsync(fs.readFileSync(file(name)))).result) } catch {}
    },
    mode: () => keyring ? 'keyring' : 'session',
    get: name => values.get(name) || '',
    async set(name, value) {
      fs.rmSync(file(name), { force: true })
      if (!value) return void values.delete(name)
      values.set(name, value)
      if (!keyring) return
      fs.mkdirSync(folder, { recursive: true, mode: 0o700 })
      fs.writeFileSync(file(name), await safeStorage.encryptStringAsync(value), { mode: 0o600 })
    }
  }
}
module.exports = { secretStore }
