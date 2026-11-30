/**
 * 模块占位页通用组件（v0.6.0 脚手架阶段）
 * 各模块页 = 标题 + 说明 + 将实现的控件清单 + Bridge 接入状态提示。
 * 后续各 Agent 填充真实功能时替换页面主体，保留此组件给未完成模块。
 */
import type { ReactNode } from 'react'
import { Hourglass } from 'lucide-react'
import styles from './PlaceholderPage.module.css'

export interface PlaceholderPageProps {
  /** 页面标题 */
  title: string
  /** 一句话说明该页职责 */
  description: string
  /** 该页将来要实现的控件清单（如实标注，不做假 UI） */
  plannedControls: string[]
  /** 额外的自定义内容（可选） */
  children?: ReactNode
}

export function PlaceholderPage({
  title,
  description,
  plannedControls,
  children,
}: PlaceholderPageProps) {
  return (
    <div className={styles.page}>
      <h1 className={styles.title}>{title}</h1>
      <p className={styles.description}>{description}</p>

      <div className={styles.bridgeNote}>
        <Hourglass size={16} aria-hidden />
        <span>等待 Bridge 接入——本页数据全部来自 C# 宿主，当前渲染空态</span>
      </div>

      <section className={styles.planned}>
        <h2 className={styles.plannedTitle}>本页将实现的控件</h2>
        <ul className={styles.plannedList}>
          {plannedControls.map((item) => (
            <li key={item}>{item}</li>
          ))}
        </ul>
      </section>

      {children}
    </div>
  )
}
