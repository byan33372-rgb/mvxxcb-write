/**
 * cdp-shot.mjs — capture the WebView2 page viewport to a PNG via CDP (automation evidence).
 *
 * Usage: node scripts/Tools/cdp-shot.mjs <output.png> [width] [height]
 * Prereq: app launched with WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS="--remote-debugging-port=<port>".
 * Env: CDP_PORT (default 9222).
 * Notes: uses Page.captureScreenshot (works even when the window is not focused/foreground).
 */
import fs from 'node:fs'

const port = process.env.CDP_PORT ?? '9222'
const out = process.argv[2]
const width = Number(process.argv[3] ?? 0)
const height = Number(process.argv[4] ?? 0)

if (!out) {
  console.error('usage: node cdp-shot.mjs <output.png> [width] [height]')
  process.exit(2)
}

const list = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json()
const page = list.find((t) => t.type === 'page' && t.webSocketDebuggerUrl)
if (!page) {
  console.error('no page target; is the app running with remote debugging?')
  process.exit(3)
}

const ws = new WebSocket(page.webSocketDebuggerUrl)
await new Promise((resolve, reject) => {
  ws.onopen = resolve
  ws.onerror = () => reject(new Error('ws connect failed'))
})

let nextId = 0
const pending = new Map()
ws.onmessage = (event) => {
  const msg = JSON.parse(event.data)
  if (msg.id && pending.has(msg.id)) {
    pending.get(msg.id)(msg)
    pending.delete(msg.id)
  }
}
function send(method, params) {
  const id = ++nextId
  ws.send(JSON.stringify({ id, method, params }))
  return new Promise((resolve) => pending.set(id, resolve))
}

await send('Page.enable')
if (width > 0 && height > 0) {
  await send('Emulation.setDeviceMetricsOverride', {
    width,
    height,
    deviceScaleFactor: 1,
    mobile: false,
  })
  await new Promise((r) => setTimeout(r, 400))
}
const shot = await send('Page.captureScreenshot', { format: 'png', fromSurface: true })
if (!shot.result?.data) {
  console.error('capture failed')
  ws.close()
  process.exit(1)
}
fs.writeFileSync(out, Buffer.from(shot.result.data, 'base64'))
console.log(`saved ${out} (${fs.statSync(out).size} bytes)`)
ws.close()
