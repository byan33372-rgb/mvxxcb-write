# 茶间 · ChaJian

单机离线的中文小说创作工作站 —— 面向个人小说作者的 Windows 桌面应用。

围绕"写长篇"这一件事，提供项目管理、正文编辑与版本快照、批注、设定库（词条与关联）、
时间线与剧情卡、伏笔管理、素材收集与导入、导出（TXT 分卷分章 / Markdown）、备份与恢复等能力。
**无账号、无遥测、无后台同步，数据完全留在你自己的磁盘上；内置浏览器侧栏为可选联网功能，仅在你打开时访问网络。**

## 技术栈

| 层 | 选型 |
|---|---|
| 桌面壳 | WPF (.NET 10) + 无边框可缩放窗口（自研标题栏 / DWM 描边移除 / 边缘热区缩放） |
| 界面 | WebView2 (Evergreen Chromium) + React 19 + TypeScript + Vite |
| 数据 | SQLite（单项目单库 `.chajian` 文件，Dapper；迁移脚本化） |
| 通信 | 自研 JS↔WPF 桥（白名单方法表 + 结构化错误 + 窗口控制零延迟快路径） |
| 测试 | xUnit（数据层/服务层/桥接契约） |

## 功能一览

- **工作台**：最近项目卡片、仪表盘统计（字数/章节/连续写作/目标进度）、新建/打开/导出
- **写作台**：章节树（卷/章）、沉浸写作（F11）、自动保存、版本快照与恢复
- **批注 / 设定库 / 关系图 / 时间线 / 剧情规划 / 伏笔 / 统计**：完整策划与梳理工具链
- **素材**：TXT/EPUB/PDF/HTML/MHTML 导入与摘录管理
- **全局搜索**：跨库全文检索（Ctrl+Shift+F）
- **导出**：TXT 分卷分章（每卷文件夹/每章文件/全文合并，UTF-8 BOM 记事本直读）、TXT/Markdown 单文件
- **数据管理**：一键备份/恢复、完整性检查
- **主题**：水墨浅色 / 石墨深色双主题；交互微反馈（reduced-motion 全降级）

## 从源码构建

系统要求：Windows 10 1809+ x64、.NET 10 SDK、Node.js LTS。

```powershell
# 1) 还原并构建后端 + 跑测试
dotnet build ChaJian.slnx -c Release
dotnet test  ChaJian.slnx -c Release

# 2) 构建前端
cd frontend
npm ci
npm run build

# 3) 一键发布（build + test + 前端 + self-contained 单文件发布，产物落 Releases/v<版本>）
cd ..
pwsh scripts/Publish/build.ps1 -Overwrite
```

版本唯一来源：仓库根 `Directory.Build.props`。

> 说明：源码中的命名空间/程序集名保留历史命名 `Mojing.*`（创作代号），不影响使用与二次开发。

## 数据与隐私

- 项目库（`.chajian`）与你选择的目录同目录保存，含 `attachments/` 与 `backups/`
- 无任何网络请求；WebView2 仅加载打包在应用内的本地界面
- 卸载不删除项目数据

## 许可证

[MIT](LICENSE)