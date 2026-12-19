const { download } = require('../app/models.cjs')
async function prepare() {
  for (const model of ['tiny', 'speaker']) {
    const file = await download('dist/fixtures', model, () => {}, AbortSignal.timeout(240000))
    console.log('Verified', file)
  }
}
prepare().catch(e => { console.error(e); process.exitCode = 1 })
