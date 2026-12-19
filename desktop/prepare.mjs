// Share the original Windows artwork with both desktop builds.
import { readFileSync, writeFileSync, mkdirSync } from 'node:fs'

const src = '../src/HaakonyToolbox'
const dir = 'app/generated'
mkdirSync(dir, { recursive: true })
const ico = readFileSync(src + '/app.ico')
const png = ico.indexOf(Buffer.from('89504e470d0a1a0a', 'hex'))
if (png < 0) throw Error('Missing PNG in app.ico')
const image = ico.subarray(png)
writeFileSync(dir + '/icon.png', image)
const icns = Buffer.from('icns0000ic08' + '0000')
icns.writeUInt32BE(image.length + 16, 4)
icns.writeUInt32BE(image.length + 8, 12)
writeFileSync(dir + '/icon.icns', Buffer.concat([icns, image]))
