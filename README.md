<p align="center">
  <img src="frontend/public/app-icon.png" width="76" alt="茶间图标" />
</p>

<h1 align="center">茶间</h1>

<p align="center">
  <strong>单机离线的中文小说创作工作站</strong><br/>
  为个人小说作者打造的 Windows 桌面写作软件
</p>

<p align="center">
  <a href="https://github.com/byan33372-rgb/mvxxcb-write/releases/latest"><b>⬇ 下载最新版</b></a>
  &nbsp;·&nbsp;
  <a href="https://byan33372-rgb.github.io/mvxxcb-write/">项目主页</a>
  &nbsp;·&nbsp;
  <a href="CHANGELOG.md">更新记录</a>
</p>

<p align="center"><sub>Windows 10 / 11 · x64 · 约 78 MB · 开源协议 MIT</sub></p>

---

## 为什么是茶间

写作软件很多，但大多数要么绑定账号与云同步，要么把稿子锁在私有格式里。
茶间只做一件事：**把长篇写顺**——用最少的干扰，把章节、设定、时间线和素材放在触手可及的地方，
所有数据以单个 `.chajian` 库文件保存在你自己的磁盘上。
**无账号、无遥测、无后台同步**——写作、整理、导出、备份全程本地；内置浏览器侧栏是可选联网功能，仅在你主动打开时访问网络（必应搜索 / 网页 / AI 站点），不打开则不发出任何网络请求。

## 一间之内

- **写作台** —— 章节树（卷/章）、沉浸模式、自动保存、版本快照与一键恢复
- **批注** —— 章内批注 / 疑问 / 素材溯源，回看时逐条定位
- **设定库与关系图** —— 人物、地点、组织、词条关联，世界观网络一眼可见
- **时间线与剧情规划** —— 纪元与故事线梳理、待定区收纳、模糊时间不做伪精确
- **伏笔与统计** —— 伏笔登记与回收、字数与写作进度统计
- **素材** —— TXT / EPUB / PDF / HTML / MHTML 导入与摘录管理
- **导出** —— TXT 自动按卷分文件夹、按章分文件（另附全文合并）；Markdown 单文件
- **数据管理** —— 一键备份与恢复、完整性检查；卸载不删除作品

## 技术栈

| 层 | 选型 |
|---|---|
| 桌面壳 | WPF (.NET 10) · 自研无边框可缩放窗口 |
| 界面 | WebView2 + React 19 + TypeScript + Vite |
| 数据 | SQLite 单文件项目库（`.chajian`） |
| 通信 | 自研 JS↔WPF 桥（白名单方法表 + 结构化错误） |
| 测试 | xUnit（106 项，数据层 / 服务层 / 桥接契约） |

> 源码中命名空间保留历史命名 `Mojing.*`（创作代号），不影响使用与二次开发。

## 从源码构建

需要 **Windows 10 1809+ x64、.NET 10 SDK、Node.js LTS**：

```powershell
dotnet build ChaJian.slnx -c Release
dotnet test  ChaJian.slnx -c Release

# 前端
cd frontend && npm ci && npm run build && cd ..

# 一键发布（产物落 Releases/v<版本>）
pwsh scripts/Publish/build.ps1 -Overwrite
```

版本唯一来源：仓库根 `Directory.Build.props`。

## 数据与隐私

- 项目库（`.chajian`）与 `attachments/`、`backups/` 一起存放在你选择的目录，拷走即可迁移
- 默认使用（写作 / 整理 / 导出 / 备份）全程不联网，界面资源全部打包在应用内
- 可选功能：内置浏览器侧栏（必应搜索 / 网页 / AI 站点）——仅在你打开侧栏时才发起网络请求
- 支持水墨浅色 / 石墨深色双主题，动效遵循系统 reduced-motion 设置

## 许可证

[MIT](LICENSE)