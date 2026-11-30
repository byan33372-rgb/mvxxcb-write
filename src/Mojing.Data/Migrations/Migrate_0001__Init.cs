namespace Mojing.Data.Migrations;

/// <summary>
/// 迁移单元接口（Database/05 §8 迁移单元结构规范）。
/// 每个迁移 = 顺序 SQL 脚本（语句数组，逐条执行）+ 可选数据搬运钩子；自包含、不依赖其他迁移中间态。
/// 禁止包含：连接级/不可入事务 PRAGMA（journal_mode/synchronous/foreign_keys/busy_timeout）、文件 I/O、网络行为。
/// </summary>
internal interface IMigration
{
    /// <summary>迁移目标版本号（执行完成后写入 PRAGMA user_version）。</summary>
    int Version { get; }

    /// <summary>迁移名（Build_Log 登记与日志用，如 Migrate_0001__Init）。</summary>
    string Name { get; }

    /// <summary>顺序 SQL 脚本（数组逐条执行，不解析分号避免注释/字符串误切）。</summary>
    IReadOnlyList<string> Statements { get; }
}

/// <summary>
/// Migrate_0001__Init：v1 全新库一次性建全量结构（Database/02 全部表 DDL + §10 A00 裁决回填 + Database/04 §2 索引 + FTS 虚表）。
/// 纯建表无数据搬运；Project 行与 WritingGoal(id=1) 行由项目创建流程写入（Database/05 §2），本迁移不写业务数据。
/// </summary>
/// <remarks>
/// 对象计数核对（Database/05 §2 + Database/02 §10）：普通表 35（§2 清单 31 + §10 新增 ForeshadowEntryLink/PlotCardEventLink/EntryTag/EntryTagLink）
/// + FTS 虚表 3 + 显式索引 22（Database/04 §2 共 20 + §10 新增 idx_chapter_deleted/idx_material_sha）。
/// §10 的 ALTER 语句已按"直接并入首版 DDL"裁决合并进各表定义（Database/02 §10 题头），不留历史 ALTER。
/// </remarks>
internal sealed class Migrate_0001__Init : IMigration
{
    /// <inheritdoc />
    public int Version => 1;

    /// <inheritdoc />
    public string Name => "Migrate_0001__Init";

    /// <inheritdoc />
    public IReadOnlyList<string> Statements { get; } = new[]
    {
        // ============ 1. 项目 / 卷 / 章 / 版本快照（Database/02 §1） ============
        """
        -- 项目信息：单库单项目（AD-043），本表恒一行，由项目创建流程写入；库内无 project_id
        CREATE TABLE Project (
          id          INTEGER PRIMARY KEY AUTOINCREMENT,
          name        TEXT NOT NULL,                  -- 项目名（默认=库文件名）
          description TEXT NOT NULL DEFAULT '',       -- 项目简介（可选）
          created_at  TEXT NOT NULL,
          updated_at  TEXT NOT NULL
        )
        """,
        """
        -- 卷：章可不属于任何卷（volume_id 为空=未分卷）
        CREATE TABLE Volume (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          title      TEXT NOT NULL,
          sort_order INTEGER NOT NULL DEFAULT 0,      -- 卷排序；同序按 id 稳定
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL
        )
        """,
        """
        -- 章节：正文直存本表（AD-006）；deleted_at 为 AD-055 软删除（回收站，NULL=正常）
        CREATE TABLE Chapter (
          id          INTEGER PRIMARY KEY AUTOINCREMENT,
          volume_id   INTEGER REFERENCES Volume(id) ON DELETE SET NULL, -- 删卷→章转未分卷
          title       TEXT NOT NULL,
          sort_order  INTEGER NOT NULL DEFAULT 0,     -- 卷内/未分卷区排序
          body_text   TEXT NOT NULL DEFAULT '',       -- 正文全文（ChapterContent 语义，AD-006）
          word_count  INTEGER NOT NULL DEFAULT 0,     -- 非空白字符数缓存；与 body_text 同事务更新（AD-008）
          status      TEXT NOT NULL DEFAULT 'Draft' CHECK (status IN ('Draft','Writing','Completed','Locked')),
          outline     TEXT NOT NULL DEFAULT '',       -- 章级大纲（AD-013）
          deleted_at  TEXT NULL,                      -- AD-055：软删除时间；NULL=正常，查询默认过滤非 NULL
          created_at  TEXT NOT NULL,
          updated_at  TEXT NOT NULL                   -- 自动保存节流与快照阈值判断依据（AD-013）
        )
        """,
        """
        -- 正文历史快照：全文快照 + GZip 压缩 BLOB（AD-037 弃差异链）；reason 四值含 AD-055 的 'Import'
        CREATE TABLE ManuscriptVersion (
          id          INTEGER PRIMARY KEY AUTOINCREMENT,
          chapter_id  INTEGER NOT NULL REFERENCES Chapter(id) ON DELETE CASCADE, -- 删章→快照随之清除
          body_blob   BLOB NOT NULL,                  -- 正文 UTF-8 字节；'GZip' 时为 GZip 压缩流，'Raw' 时为未压缩 UTF-8
          compression TEXT NOT NULL DEFAULT 'GZip' CHECK (compression IN ('GZip','Raw')), -- 压缩标记列（AD-037）
          word_count  INTEGER NOT NULL,               -- 快照时字数
          reason      TEXT NOT NULL CHECK (reason IN ('Manual','Auto','PreRestore','Import')), -- 快照原因（AD-009 + AD-055）
          name        TEXT NOT NULL DEFAULT '',       -- AD-055：快照显示名
          note        TEXT NOT NULL DEFAULT '',       -- AD-055：快照备注
          created_at  TEXT NOT NULL
        )
        """,
        // ============ 2. 批注（Database/02 §2） ============
        """
        -- 章内批注/高亮/疑问/素材溯源（AD-014 四类）；selected_text 为 AD-056 五级修复第②⑤级必要输入
        CREATE TABLE Annotation (
          id             INTEGER PRIMARY KEY AUTOINCREMENT,
          chapter_id     INTEGER NOT NULL REFERENCES Chapter(id) ON DELETE CASCADE,
          start_offset   INTEGER NOT NULL,            -- UTF-16 char 索引（AD-007）
          end_offset     INTEGER NOT NULL,
          selected_text  TEXT NOT NULL DEFAULT '',    -- AD-056：批注所选原文快照（锚点修复依据）
          note_text      TEXT NOT NULL DEFAULT '',    -- 批注内容；kind='MaterialRef' 时为 JSON 溯源快照（AD-014）
          kind           TEXT NOT NULL DEFAULT 'Comment'
                         CHECK (kind IN ('Comment','Highlight','Question','MaterialRef')),
          status         TEXT NOT NULL DEFAULT 'Open' CHECK (status IN ('Open','Resolved')), -- AD-048
          degraded       INTEGER NOT NULL DEFAULT 0 CHECK (degraded IN (0,1)), -- 锚点失配降级持久化（AD-013）
          context_before TEXT NOT NULL DEFAULT '',    -- 创建时前文快照（五级修复第③级上下文匹配依据）
          context_after  TEXT NOT NULL DEFAULT '',    -- 创建时后文快照（AD-038）
          created_at     TEXT NOT NULL,
          updated_at     TEXT NOT NULL,
          CHECK (end_offset >= start_offset)
        )
        """,
        // ============ 3. 素材库（Database/02 §3） ============
        """
        -- 素材（文件导入/手动新建/剪贴板）；content_text 落库上限 2 MB（A05 §4.1）；source_sha256 为 AD-063 重复检测指纹
        CREATE TABLE Material (
          id            INTEGER PRIMARY KEY AUTOINCREMENT,
          title         TEXT NOT NULL,
          source_type   TEXT NOT NULL CHECK (source_type IN ('Manual','Txt','Epub','Pdf','Html','Mhtml','Clipboard')),
          origin_ref    TEXT NOT NULL DEFAULT '',     -- 来源定位：文件绝对路径或 clipboard://<导入时刻>（格式 A05 定稿）
          content_text  TEXT NOT NULL DEFAULT '',     -- 素材全文
          favorite      INTEGER NOT NULL DEFAULT 0 CHECK (favorite IN (0,1)), -- 收藏标记（AD-048）
          source_sha256 TEXT NULL,                    -- AD-063：导入文件流式指纹；手动/剪贴板素材为 NULL
          created_at    TEXT NOT NULL,
          updated_at    TEXT NOT NULL
        )
        """,
        """
        -- 素材摘录（AD-040 一等公民：可独立编辑/打标/收藏；插入正文优先从摘录进行）
        CREATE TABLE MaterialExcerpt (
          id           INTEGER PRIMARY KEY AUTOINCREMENT,
          material_id  INTEGER NOT NULL REFERENCES Material(id) ON DELETE CASCADE, -- 删素材→摘录随之清除
          title        TEXT NOT NULL DEFAULT '',      -- 摘录标题
          content_text TEXT NOT NULL,                 -- 摘录正文（独立于素材全文，可编辑）
          position_ref TEXT NOT NULL DEFAULT '',      -- 在素材中的位置引用（页码/章节/锚点，格式 A05 定稿）
          favorite     INTEGER NOT NULL DEFAULT 0 CHECK (favorite IN (0,1)),
          created_at   TEXT NOT NULL,
          updated_at   TEXT NOT NULL
        )
        """,
        """
        -- 素材标签（全局标签池，名称唯一；素材与摘录共用）
        CREATE TABLE MaterialTag (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          name       TEXT NOT NULL UNIQUE,
          created_at TEXT NOT NULL
        )
        """,
        """
        -- 素材↔标签多对多
        CREATE TABLE MaterialTagLink (
          id          INTEGER PRIMARY KEY AUTOINCREMENT,
          material_id INTEGER NOT NULL REFERENCES Material(id) ON DELETE CASCADE,
          tag_id      INTEGER NOT NULL REFERENCES MaterialTag(id) ON DELETE CASCADE, -- 删标签→仅解除关联
          UNIQUE (material_id, tag_id)
        )
        """,
        """
        -- 摘录↔标签多对多（AD-040"摘录可独立打标"，Database/01 映射表）
        CREATE TABLE MaterialExcerptTagLink (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          excerpt_id INTEGER NOT NULL REFERENCES MaterialExcerpt(id) ON DELETE CASCADE,
          tag_id     INTEGER NOT NULL REFERENCES MaterialTag(id) ON DELETE CASCADE,
          UNIQUE (excerpt_id, tag_id)
        )
        """,
        // ============ 4. 设定库（Database/02 §4） ============
        """
        -- 设定词条（六类）；favorite 按 AD-048
        CREATE TABLE Entry (
          id          INTEGER PRIMARY KEY AUTOINCREMENT,
          type        TEXT NOT NULL CHECK (type IN ('Character','Location','Organization','Item','Event','Concept')),
          name        TEXT NOT NULL,
          summary     TEXT NOT NULL DEFAULT '',       -- 一句话摘要（列表/卡片展示）
          detail_text TEXT NOT NULL DEFAULT '',       -- 详情正文
          favorite    INTEGER NOT NULL DEFAULT 0 CHECK (favorite IN (0,1)),
          created_at  TEXT NOT NULL,
          updated_at  TEXT NOT NULL
        )
        """,
        """
        -- 词条别名（提及扫描驱动源）。单字别名允许登记但排除自动扫描（AD-025 Q2）
        CREATE TABLE EntryAlias (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          entry_id   INTEGER NOT NULL REFERENCES Entry(id) ON DELETE CASCADE,
          alias_text TEXT NOT NULL,
          created_at TEXT NOT NULL,
          UNIQUE (entry_id, alias_text)
        )
        """,
        """
        -- 词条自定义字段定义（AD-035）：value_type 扩九值（AD-057 裁决），Option/MultiOption 选项集存 options_text
        CREATE TABLE EntryFieldDefinition (
          id          INTEGER PRIMARY KEY AUTOINCREMENT,
          entry_type  TEXT NOT NULL CHECK (entry_type IN ('Character','Location','Organization','Item','Event','Concept')),
          field_key   TEXT NOT NULL,                  -- 字段键（英文标识，如 age / birth_date）
          label       TEXT NOT NULL,                  -- 显示名（如"年龄"）
          value_type  TEXT NOT NULL DEFAULT 'Text'
                      CHECK (value_type IN ('Text','MultiText','Number','Date','FuzzyDate','Option','MultiOption','Bool','EntryRef')), -- AD-057 九值
          options_text TEXT NOT NULL DEFAULT '',      -- AD-057：Option/MultiOption 选项集（竖线分隔）
          is_archived INTEGER NOT NULL DEFAULT 0 CHECK (is_archived IN (0,1)), -- AD-057：停用制（不物理删除，保护已存数据）
          sort_order  INTEGER NOT NULL DEFAULT 0,     -- 同类型域内显示排序
          is_required INTEGER NOT NULL DEFAULT 0 CHECK (is_required IN (0,1)), -- 必填标记（应用层校验）
          created_at  TEXT NOT NULL,
          updated_at  TEXT NOT NULL,
          UNIQUE (entry_type, field_key)
        )
        """,
        """
        -- 词条字段值（一行一字段值）。value_text 统一 TEXT 存储，按定义 value_type 解释；
        -- EntryRef 悬空引用不做外键清理，统一由一致性服务扫描为"引用异常"（Database/02 §10 AD-057 条款）
        CREATE TABLE EntryFieldValue (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          entry_id   INTEGER NOT NULL REFERENCES Entry(id) ON DELETE CASCADE,
          field_id   INTEGER NOT NULL REFERENCES EntryFieldDefinition(id) ON DELETE CASCADE, -- 删定义→值随之清除
          value_text TEXT NOT NULL DEFAULT '',
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL,
          UNIQUE (entry_id, field_id)
        )
        """,
        """
        -- 资源文件登记（图片等二进制资源）。sha256 内容寻址去重 + 引用计数；存储规则见 Security/03 §4
        CREATE TABLE AssetFile (
          id             INTEGER PRIMARY KEY AUTOINCREMENT,
          rel_path       TEXT NOT NULL UNIQUE,        -- 相对项目 attachments/ 的路径：<sha256 前 2 位>/<sha256>.<扩展名>
          sha256         TEXT NOT NULL UNIQUE,        -- 内容摘要；同内容仅存一份
          byte_size      INTEGER NOT NULL CHECK (byte_size >= 0),
          width          INTEGER,                     -- 像素宽；非图片资源为 NULL
          height         INTEGER,                     -- 像素高；非图片资源为 NULL
          thumb_rel_path TEXT,                        -- 缩略图相对路径；无缩略图为 NULL
          ref_count      INTEGER NOT NULL DEFAULT 0 CHECK (ref_count >= 0), -- 引用计数（应用层维护）
          created_at     TEXT NOT NULL
        )
        """,
        """
        -- 词条图片集（AD-035 P0）
        CREATE TABLE EntryImage (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          entry_id   INTEGER NOT NULL REFERENCES Entry(id) ON DELETE CASCADE, -- 删词条→图片关联清除
          asset_id   INTEGER NOT NULL REFERENCES AssetFile(id) ON DELETE RESTRICT, -- 仍被引用的资源禁止直删
          sort_order INTEGER NOT NULL DEFAULT 0,      -- 词条内排序
          caption    TEXT NOT NULL DEFAULT '',        -- 图注
          created_at TEXT NOT NULL,
          UNIQUE (entry_id, asset_id)
        )
        """,
        """
        -- 词条弱引用"参见"（AD-035）：无类型语义、仅导航跳转
        CREATE TABLE EntryLink (
          id            INTEGER PRIMARY KEY AUTOINCREMENT,
          from_entry_id INTEGER NOT NULL REFERENCES Entry(id) ON DELETE CASCADE,
          to_entry_id   INTEGER NOT NULL REFERENCES Entry(id) ON DELETE CASCADE, -- 任一侧删词条→链接清除
          note          TEXT NOT NULL DEFAULT '',     -- 参见说明
          created_at    TEXT NOT NULL,
          CHECK (from_entry_id <> to_entry_id),
          UNIQUE (from_entry_id, to_entry_id)
        )
        """,
        """
        -- 词条类型化语义关系（亲属/师徒/敌对等）。rel_type 为开放词表（A06 定稿），v1 不设 CHECK
        CREATE TABLE EntryRelation (
          id            INTEGER PRIMARY KEY AUTOINCREMENT,
          from_entry_id INTEGER NOT NULL REFERENCES Entry(id) ON DELETE CASCADE,
          to_entry_id   INTEGER NOT NULL REFERENCES Entry(id) ON DELETE CASCADE,
          rel_type      TEXT NOT NULL DEFAULT 'Related',
          rel_text      TEXT NOT NULL DEFAULT '',     -- 关系补充说明
          bidirectional INTEGER NOT NULL DEFAULT 0 CHECK (bidirectional IN (0,1)),
          created_at    TEXT NOT NULL,
          CHECK (from_entry_id <> to_entry_id)        -- 禁止自关联
        )
        """,
        """
        -- 正文提及（扫描触发契约沿 AD-021：章保存后广播重扫，整章重建）
        CREATE TABLE Mention (
          id           INTEGER PRIMARY KEY AUTOINCREMENT,
          chapter_id   INTEGER NOT NULL REFERENCES Chapter(id) ON DELETE CASCADE,
          entry_id     INTEGER NOT NULL REFERENCES Entry(id) ON DELETE CASCADE,
          start_offset INTEGER NOT NULL,              -- UTF-16 char 索引（AD-007）
          end_offset   INTEGER NOT NULL,
          matched_text TEXT NOT NULL,                 -- 命中的别名/正名文本
          status       TEXT NOT NULL DEFAULT 'Candidate' CHECK (status IN ('Candidate','Confirmed','Ignored')), -- AD-025 Q1
          created_at   TEXT NOT NULL,
          CHECK (end_offset >= start_offset)
        )
        """,
        // ============ 5. 时间线与剧情（Database/02 §5） ============
        """
        -- 故事纪元（虚构历法，只排序不校验，A07 §1）
        CREATE TABLE StoryEra (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          name       TEXT NOT NULL,                   -- 纪元名可任意（如"永昌"）
          sort_order INTEGER NOT NULL DEFAULT 0,      -- 纪元先后；调整后需批量重算事件 story_sort_key
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL
        )
        """,
        """
        -- 故事线（泳道，Storyline→StoryArc）
        CREATE TABLE StoryArc (
          id          INTEGER PRIMARY KEY AUTOINCREMENT,
          name        TEXT NOT NULL,
          color       TEXT NOT NULL DEFAULT '#808080', -- 泳道色块
          description TEXT NOT NULL DEFAULT '',
          created_at  TEXT NOT NULL,
          updated_at  TEXT NOT NULL
        )
        """,
        """
        -- 时间轴事件（时间三层存储见 A07 §1）；story_sort_key 0=未锚定待定区哨兵（AD-026 恒 NOT NULL）
        CREATE TABLE TimelineEvent (
          id                   INTEGER PRIMARY KEY AUTOINCREMENT,
          era_id               INTEGER NOT NULL REFERENCES StoryEra(id) ON DELETE RESTRICT, -- 删纪元须先迁走事件
          title                TEXT NOT NULL,
          description          TEXT NOT NULL DEFAULT '',
          story_sort_key       INTEGER NOT NULL,      -- 64 位排序键
          story_time_raw       TEXT NOT NULL DEFAULT '', -- 时间原文，原样保留原样显示，永不改写
          time_precision       TEXT NOT NULL DEFAULT 'Exact' CHECK (time_precision IN ('Exact','Month','Fuzzy')), -- AD-013
          arc_id               INTEGER REFERENCES StoryArc(id) ON DELETE SET NULL, -- 泳道归属（AD-013）；NULL=未分组
          narrative_chapter_id INTEGER REFERENCES Chapter(id) ON DELETE SET NULL, -- 叙事轴挂载章；NULL=纯规划事件
          created_at           TEXT NOT NULL,
          updated_at           TEXT NOT NULL
        )
        """,
        """
        -- 事件↔词条多对多（AD-012）；role 为开放词表（A07 推荐集）
        CREATE TABLE TimelineEventLink (
          id       INTEGER PRIMARY KEY AUTOINCREMENT,
          event_id INTEGER NOT NULL REFERENCES TimelineEvent(id) ON DELETE CASCADE,
          entry_id INTEGER NOT NULL REFERENCES Entry(id) ON DELETE CASCADE, -- 删词条→链接清除（AD-025 Q4：仅 UI 提示）
          role     TEXT NOT NULL,                     -- Participant/Location/Item/Cause/Result/Other
          UNIQUE (event_id, entry_id, role)
        )
        """,
        """
        -- 剧情卡。status 四态沿 AD-010（弃置列看板折叠显示）
        CREATE TABLE PlotCard (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          arc_id     INTEGER NOT NULL REFERENCES StoryArc(id) ON DELETE CASCADE, -- 删故事线→卡片随之清除
          title      TEXT NOT NULL,
          content    TEXT NOT NULL DEFAULT '',        -- 卡片梗概
          status     TEXT NOT NULL DEFAULT 'Idea' CHECK (status IN ('Idea','Drafted','Final','Discarded')), -- AD-010
          sort_order INTEGER NOT NULL DEFAULT 0,      -- 同故事线/同状态列内排序
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL
        )
        """,
        """
        -- 剧情卡↔章节挂载（一卡多章、一章多卡）
        CREATE TABLE CardLink (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          card_id    INTEGER NOT NULL REFERENCES PlotCard(id) ON DELETE CASCADE,
          chapter_id INTEGER NOT NULL REFERENCES Chapter(id) ON DELETE CASCADE, -- 删章→挂载关系清除
          UNIQUE (card_id, chapter_id)
        )
        """,
        """
        -- 伏笔（五态生命周期 AD-046）；PaidOff 回退须在 note 留审计记录（A07 §5）
        -- description/expected_payoff_chapter_id 为 AD-061 增列（并入首版 DDL）
        CREATE TABLE Foreshadow (
          id                         INTEGER PRIMARY KEY AUTOINCREMENT,
          title                      TEXT NOT NULL,
          plant_chapter_id           INTEGER REFERENCES Chapter(id) ON DELETE RESTRICT, -- 删埋设章须先处理伏笔
          payoff_chapter_id          INTEGER REFERENCES Chapter(id) ON DELETE SET NULL, -- 回收章删除受下方 CHECK 收紧（等效 RESTRICT）
          expected_payoff_chapter_id INTEGER NULL REFERENCES Chapter(id) ON DELETE SET NULL, -- AD-061：预期回收章
          status                     TEXT NOT NULL DEFAULT 'Planned'
                                     CHECK (status IN ('Planned','Planted','PendingPayoff','PaidOff','Abandoned')), -- AD-046 五态
          note                       TEXT NOT NULL DEFAULT '', -- 说明/放弃原因/回退审计
          description                TEXT NOT NULL DEFAULT '', -- AD-061：伏笔描述
          created_at                 TEXT NOT NULL,
          updated_at                 TEXT NOT NULL,
          CHECK (status = 'Planned' OR plant_chapter_id IS NOT NULL),   -- 非未埋设态必须有埋设章
          CHECK (status <> 'PaidOff' OR payoff_chapter_id IS NOT NULL)  -- 已回收态必须有回收章
        )
        """,
        """
        -- 伏笔↔词条关联（AD-061 新增表，并入首版 DDL）
        CREATE TABLE ForeshadowEntryLink (
          id           INTEGER PRIMARY KEY AUTOINCREMENT,
          foreshadow_id INTEGER NOT NULL REFERENCES Foreshadow(id) ON DELETE CASCADE,
          entry_id     INTEGER NOT NULL REFERENCES Entry(id) ON DELETE CASCADE,
          UNIQUE (foreshadow_id, entry_id)
        )
        """,
        """
        -- 剧情卡↔时间轴事件关联（AD-061 新增表，并入首版 DDL）
        CREATE TABLE PlotCardEventLink (
          id       INTEGER PRIMARY KEY AUTOINCREMENT,
          card_id  INTEGER NOT NULL REFERENCES PlotCard(id) ON DELETE CASCADE,
          event_id INTEGER NOT NULL REFERENCES TimelineEvent(id) ON DELETE CASCADE,
          UNIQUE (card_id, event_id)
        )
        """,
        // ============ 6. 统计与设置（Database/02 §6） ============
        """
        -- 写作目标（项目级单行配置，项目创建时写入 id=1）
        CREATE TABLE WritingGoal (
          id                 INTEGER PRIMARY KEY AUTOINCREMENT CHECK (id = 1), -- 恒一行约束
          total_target_words INTEGER NOT NULL DEFAULT 0 CHECK (total_target_words >= 0), -- 全书目标字数；0=未设置
          daily_target_words INTEGER NOT NULL DEFAULT 0 CHECK (daily_target_words >= 0), -- 每日目标字数；0=未设置
          plan_due_date      TEXT,                    -- 计划完成日期 'YYYY-MM-DD'；未设置为 NULL
          created_at         TEXT NOT NULL,
          updated_at         TEXT NOT NULL
        )
        """,
        """
        -- 每日写作统计（AD-041 三分口径：新增/删除/净变化）；随章节保存事务原子 upsert
        CREATE TABLE DailyWritingStat (
          id               INTEGER PRIMARY KEY AUTOINCREMENT,
          stat_date        TEXT NOT NULL UNIQUE,      -- 'YYYY-MM-DD' 本地日期
          words_added      INTEGER NOT NULL DEFAULT 0 CHECK (words_added >= 0),   -- 当日新增字数
          words_deleted    INTEGER NOT NULL DEFAULT 0 CHECK (words_deleted >= 0), -- 当日删除字数
          words_net        INTEGER NOT NULL DEFAULT 0, -- 净变化=新增-删除，可为负（AD-041）
          chapters_touched INTEGER NOT NULL DEFAULT 0 CHECK (chapters_touched >= 0), -- 当日实际保存过的章节去重数
          updated_at       TEXT NOT NULL
        )
        """,
        """
        -- 软件设置键值（随项目库走）。命名空间点分键；编辑器光标前缀 editor.cursor.（AD-017，仅保留最近 50 章）
        CREATE TABLE Preference (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          key        TEXT NOT NULL UNIQUE,
          value_text TEXT NOT NULL DEFAULT '',
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL
        )
        """,
        // ============ 7. 数据管理（Database/02 §7） ============
        """
        -- 备份登记（AD-036）：备份落位后登记，恢复/清理前以此校验；file_path 为 backups/ 内文件名（相对定位，Database/02 §7）
        CREATE TABLE BackupRecord (
          id          INTEGER PRIMARY KEY AUTOINCREMENT,
          backup_type TEXT NOT NULL CHECK (backup_type IN ('Manual','AutoExit','PreMigration','PreRestore')), -- 触发类型
          file_path   TEXT NOT NULL,                  -- 备份文件名（backups/ 目录内唯一）
          file_sha256 TEXT NOT NULL,                  -- 备份容器整体 SHA-256（恢复前强校验）
          file_size   INTEGER NOT NULL CHECK (file_size >= 0), -- 字节数
          status      TEXT NOT NULL DEFAULT 'Ok' CHECK (status IN ('Ok','Missing','Corrupt','Deleted')),
          note        TEXT NOT NULL DEFAULT '',
          created_at  TEXT NOT NULL
        )
        """,
        """
        -- 操作日志（红线 Security/02 §5：禁止记录正文/素材/批注内容；错误引用截断 ≤20 字符加 […]；路径记相对数据根路径）
        -- category/action 为开放集合不设 CHECK——日志类别高频扩展的显式豁免（Database/02 §7 注）
        CREATE TABLE OperationLog (
          id          INTEGER PRIMARY KEY AUTOINCREMENT,
          logged_at   TEXT NOT NULL,                  -- ISO-8601 UTC
          category    TEXT NOT NULL,                  -- 类别：Backup/Restore/Migration/Chapter/Entry/…
          object_type TEXT NOT NULL DEFAULT '',       -- 对象类型（Chapter/Entry/AssetFile/Schema…）
          object_id   INTEGER,                        -- 对象 id；对象已删除或无单体对象时为 NULL
          action      TEXT NOT NULL,                  -- 动作：Create/Update/Delete/Backup/Restore/Migrate/…
          summary     TEXT NOT NULL DEFAULT ''        -- 脱敏摘要
        )
        """,
        // ============ 8. 词条标签（Database/02 §10 AD-057） ============
        """
        -- 词条标签（列表页标签筛选；AD-057 裁决新增）
        CREATE TABLE EntryTag (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          name       TEXT NOT NULL UNIQUE,
          created_at TEXT NOT NULL
        )
        """,
        """
        -- 词条↔标签多对多（AD-057 裁决新增）
        CREATE TABLE EntryTagLink (
          id       INTEGER PRIMARY KEY AUTOINCREMENT,
          entry_id INTEGER NOT NULL REFERENCES Entry(id) ON DELETE CASCADE,
          tag_id   INTEGER NOT NULL REFERENCES EntryTag(id) ON DELETE CASCADE,
          UNIQUE (entry_id, tag_id)
        )
        """,
        // ============ 9. FTS5 全文检索虚表（Database/02 §8；trigram 主方案） ============
        """
        -- 素材全文子串检索（A05 §5 定稿）；独立内容行（非 content= 外部内容表），同步由应用层异步队列完成
        CREATE VIRTUAL TABLE material_fts USING fts5(
          material_id UNINDEXED, content, tokenize = 'trigram')
        """,
        """
        -- 词条检索（草案：列集与同步方式 M4 前由 A06+A04 终稿，AD-016；仍随本迁移创建）
        CREATE VIRTUAL TABLE entry_fts USING fts5(
          entry_id UNINDEXED, name, summary, detail_text, tokenize = 'trigram')
        """,
        """
        -- 正文全局搜索（草案：AD-039，M3 前由 A05+A04 终稿）；synced_updated_at 供启动对账发现过期行
        CREATE VIRTUAL TABLE chapter_fts USING fts5(
          chapter_id UNINDEXED, title, body, synced_updated_at UNINDEXED, tokenize = 'trigram')
        """,
        // ============ 10. 显式索引（Database/04 §2 全部 20 个 + Database/02 §10 新增 2 个） ============
        "CREATE INDEX idx_chapter_volume_sort ON Chapter(volume_id, sort_order)", // 卷章树：卷内排序 + 未分卷区排序
        "CREATE INDEX idx_version_chapter_time ON ManuscriptVersion(chapter_id, created_at DESC)", // 版本历史：最近快照 + 保留清理
        "CREATE INDEX idx_annotation_chapter ON Annotation(chapter_id)", // 章内批注列表
        "CREATE INDEX idx_entry_name ON Entry(name)", // 词条名查找（设定库列表/搜索联想）
        "CREATE INDEX idx_alias_text ON EntryAlias(alias_text)", // 别名驱动提及扫描
        "CREATE INDEX idx_relation_from ON EntryRelation(from_entry_id)", // 词条关系正向查询
        "CREATE INDEX idx_relation_to ON EntryRelation(to_entry_id)", // 词条关系反向查询
        "CREATE INDEX idx_entryvalue_field ON EntryFieldValue(field_id)", // 按字段定义反查持有词条
        "CREATE INDEX idx_mention_chapter_offset ON Mention(chapter_id, start_offset)", // 按章重定位提及（高亮/滚动定位）
        "CREATE INDEX idx_mention_entry ON Mention(entry_id)", // 按词条反查出场章节
        "CREATE INDEX idx_taglink_tag ON MaterialTagLink(tag_id)", // 按标签过滤素材
        "CREATE INDEX idx_excerpt_material ON MaterialExcerpt(material_id, created_at DESC)", // 素材内摘录列表（时间倒序）
        "CREATE INDEX idx_event_era_key ON TimelineEvent(era_id, story_sort_key)", // 纪元内按排序键排布（时间轴渲染）
        "CREATE INDEX idx_eventlink_entry ON TimelineEventLink(entry_id)", // 按词条反查参与事件
        "CREATE INDEX idx_plotcard_arc_sort ON PlotCard(arc_id, sort_order)", // 故事线内卡片排序（看板列）
        "CREATE INDEX idx_cardlink_chapter ON CardLink(chapter_id)", // 按章反查剧情卡
        "CREATE INDEX idx_foreshadow_plant ON Foreshadow(plant_chapter_id)", // 按章列伏笔（埋设侧）
        "CREATE INDEX idx_foreshadow_payoff ON Foreshadow(payoff_chapter_id)", // 按章列伏笔（回收侧）
        "CREATE INDEX idx_oplog_time ON OperationLog(logged_at DESC)", // 操作日志时间倒序（审计）
        "CREATE INDEX idx_backup_created ON BackupRecord(created_at)", // 备份保留清理扫描（从旧到新）
        "CREATE INDEX idx_chapter_deleted ON Chapter(deleted_at) WHERE deleted_at IS NOT NULL", // AD-055：回收站扫描（部分索引）
        "CREATE INDEX idx_material_sha ON Material(source_sha256) WHERE source_sha256 IS NOT NULL", // AD-063：素材重复检测（部分索引）
    };
}
