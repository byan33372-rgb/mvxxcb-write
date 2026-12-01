/**
 * Bridge 载荷规范化工具
 *
 * 背景：C# DTO 记录的属性为 PascalCase，BridgeDispatcher 以共享 JsonSerializerOptions
 * 直出响应（未启用 camelCase 策略）；而前端按 camelCase 声明接口。
 * 本工具把宿主回包（含嵌套数组/对象）统一转为 camelCase，保证前端类型声明成立。
 * 深浅主题之外不修改任何值语义，只重命名键。
 */

/** 首字母小写（PascalCase → camelCase） */
function lowerFirst(key: string): string {
  return key.charAt(0).toLowerCase() + key.slice(1)
}

/** 判断是否纯对象（排除 null / 数组 / Date 等） */
function isPlainObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

/**
 * 深度递归把对象键统一转为 camelCase（原地语义、返回新对象）。
 * - 纯对象：键改写后逐值递归；
 * - 数组：逐元素递归；
 * - 其他原始值：原样返回。
 */
export function normalizeKeys<T>(value: T): T {
  if (Array.isArray(value)) {
    return value.map((item) => normalizeKeys(item)) as T
  }
  if (isPlainObject(value)) {
    const out: Record<string, unknown> = {}
    for (const [key, val] of Object.entries(value)) {
      out[lowerFirst(key)] = normalizeKeys(val)
    }
    return out as T
  }
  return value
}
