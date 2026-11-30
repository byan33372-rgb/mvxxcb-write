/**
 * cdp.mjs — 通过 WebView2 远程调试协议执行页面 JS（自动化测试用）
 *
 * 用法：node scripts/Tools/cdp.mjs "<JavaScript 表达式>" [--json]
 * 前提：应用以 WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS="--remote-debugging-port=9222" 启动。
 * 说明：返回 Runtime.evaluate 的 result.value（returnByValue）；异常时打印异常文本并退出 1。
 */
const port = process.env.CDP_PORT ?? '9222'
const expression = process.argv[2]
const asJson = process.argv.includes('--json')

if (!expression) {
  console.error('usage: node cdp.mjs "<expression>" [--json]')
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

const response = await send('Runtime.evaluate', {
  expression,
  returnByValue: true,
  awaitPromise: true,
  userGesture: true,
})

const result = response.result
if (result.exceptionDetails) {
  console.error(
    'page exception:',
    result.exceptionDetails.exception?.description ?? result.exceptionDetails.text,
  )
  ws.close()
  process.exit(1)
}
const value = result.result?.value
console.log(asJson ? JSON.stringify(value) : value === undefined ? 'undefined' : String(value))
ws.close()