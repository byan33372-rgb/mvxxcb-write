import { fileURLToPath, URL } from 'node:url'
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// https://vite.dev/config/
export default defineConfig({
  plugins: [react()],
  // base="./"：WebView2 通过虚拟主机映射加载 dist 时必须使用相对路径，
  // 否则资源会以绝对路径 /assets/... 引用导致加载失败
  base: './',
  resolve: {
    alias: {
      // 路径别名 @/ → src/
      '@': fileURLToPath(new URL('./src', import.meta.url)),
    },
  },
  build: {
    // 构建产物输出目录，C# 宿主将该目录映射给 WebView2
    outDir: 'dist',
    emptyOutDir: true,
  },
})
