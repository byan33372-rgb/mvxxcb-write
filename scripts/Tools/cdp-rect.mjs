/**
 * cdp-rect.mjs - resolve an element's CENTER in absolute SCREEN (physical) coordinates
 * so the real-mouse tool (real-click.ps1, DPI-aware) can hit-test it in foreground mode.
 *
 * Usage: WIN_L=60 WIN_T=60 WIN_W=1600 WIN_H=1000 node cdp-rect.mjs "<js returning {x,y}>"
 * Output: "absX absY"
 *
 * Conversion: devicePixelRatio (system scale, e.g. 1.25 at 125%) turns CSS px into
 * physical px; non-client chrome = title bar + borders derived from physical window
 * size (env) minus WebView2 outer size in CSS.
 */
const port = process.env.CDP_PORT ?? '9222'
const winL = Number(process.env.WIN_L ?? 60)
const winT = Number(process.env.WIN_T ?? 60)
const winW = Number(process.env.WIN_W ?? 1600)
const winH = Number(process.env.WIN_H ?? 1000)
const expr = process.argv[2]

if (!expr) {
  console.error('usage: node cdp-rect.mjs "<js>"')
  process.exit(2)
}

const list = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json()
const page = list.find((t) => t.type === 'page' && t.webSocketDebuggerUrl)
if (!page) {
  console.error('no page target')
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

const response = await send('Runtime.evaluate', {
  expression: `(function(){
    const r = (${expr});
    const dpr = window.devicePixelRatio || 1;
    return { vx: r.x, vy: r.y, dpr, outerW: window.outerWidth, outerH: window.outerHeight,
             screenX: window.screenX, screenY: window.screenY };
  })()`,
  returnByValue: true,
  awaitPromise: true,
})
const result = response.result
if (result.exceptionDetails) {
  console.error('page exception:', result.exceptionDetails.exception?.description ?? result.exceptionDetails.text)
  ws.close()
  process.exit(1)
}
const v = result.result?.value
if (!v) {
  console.error('no rect')
  ws.close()
  process.exit(1)
}
// 非客户区（DIP）：物理外框 - DIP 外框；标题栏 = 高度差 - 边框
// 作家助手系 Electron/PMv2 实测：screenX/screenY 即客户区原点（DIP），css 点直接叠加
const absX = Math.round((v.screenX + v.vx) * v.dpr)
const absY = Math.round((v.screenY + v.vy) * v.dpr)
console.log(`${absX} ${absY}`)
ws.close()
