[English](README.md) | 简体中文

# Jellyfin.Plugin.PersonGuard

Jellyfin `10.11.x` 插件，用于防止跨元数据刮削器导致的 `Person`（人物/演员）名称被意外覆盖，提供存量错位诊断修复及演职员关联批量合并重映射能力。

## 解决什么问题

在 Jellyfin 中，`Person` 是跨媒体库全局共享的实体，官方不支持按媒体库单独配置人物刮削器。当不同媒体库使用不同刮削源时，容易出现以下两个问题：

1. **名称与元数据目录错位**：某个刮削器把人物的显示名称改写成了另一个名字（例如别名、译名或艺名被覆盖），但元数据目录（`People/<首字母>/<原始名称>`）仍保留着最初的名称。
2. **新媒体导入后界面不显示演员**：新入库的媒体在演职员表或 `.nfo` 中仍引用原始名称，但由于对应的人物实体已被改名占坑，Jellyfin 在库中找不到同名 `Person` 实体，导致媒体详情页完全不显示该人物。

PersonGuard 通过 Jellyfin 官方 `ILibraryManager` 接口（不直接读写 `jellyfin.db`），同时提供**防覆盖（实时监听 + 定时锁定巡检）**与**治历史（错位扫描修复 + 别名合并替换）**能力。

## 核心功能

1. **实时防护 + 定时巡检**
   - 通过有界队列、条纹锁与写前重读安全处理元数据新增与更新事件。
   - 支持按 **受保护元数据来源** 或 **受保护媒体库路径前缀**（按目录边界精确匹配）判定保护范围；默认两项均为空，可按需配置。
   - 当受保护人物名称被改写时自动还原为原始目录名（或实体名称恢复规则），并自动锁定 `Name` 字段。
2. **存量错位诊断与安全修复**
   - 结合 Jellyfin `IFileSystem.GetValidFilename` 排除末尾点号、引号等合法文件名清洗差异，只识别实质性错位。
   - 批量修复默认仅作用于受保护人物，改名前自动校验重名冲突（`409 Conflict`）；同时支持扫描界面不显示的未链接演职员名称。
3. **人物合并 / 替换**
   - 将源名称名下的媒体重映射到目标名称，自动去重并同步写回本地 `.nfo`；支持清理已空置的源人物条目，并将持久化演职员重映射规则与实体名称恢复规则严格隔离。
4. **中英双语配置页**
   - 根据浏览器语言自动切换中/英文界面，并支持右上角一键手动切换。

## 构建与测试

基于 `10.11.0` ABI 编译，兼容 Jellyfin `10.11.x` 系列：

```bash
dotnet restore Jellyfin.Plugin.PersonGuard.sln
dotnet build Jellyfin.Plugin.PersonGuard.sln -c Release --no-restore
dotnet test Jellyfin.Plugin.PersonGuard.sln -c Release --no-build
```

## 部署说明

1. 执行批量修复前，建议先备份 Jellyfin 数据库（`jellyfin.db`）。
2. 将 Release 编译产物复制到 Jellyfin 插件目录的 `Jellyfin.Plugin.PersonGuard/` 子目录下：
   - `Jellyfin.Plugin.PersonGuard/bin/Release/net9.0/Jellyfin.Plugin.PersonGuard.dll`
   - `Jellyfin.Plugin.PersonGuard/bin/Release/net9.0/meta.json`

   常见路径示例：
   - **Docker / Linux**：`<jellyfin-config>/data/plugins/Jellyfin.Plugin.PersonGuard/`
   - **Unraid**：`/mnt/user/appdata/jellyfin/data/plugins/Jellyfin.Plugin.PersonGuard/`
   - **Windows**：`%LOCALAPPDATA%\jellyfin\plugins\Jellyfin.Plugin.PersonGuard\`
3. 重启 Jellyfin 后，在 **控制台 → 插件 → PersonGuard**（点击 `⋮ → 设置`）中配置规则并先执行只读扫描验证。
   - **路径前缀**：请填写 **Jellyfin 内部看到的路径**（例如容器内路径 `/media/library-a/`，而非宿主机路径）。
   - **存储库提示**：手动安装的本地插件在插件详情页顶部出现“从存储库获取插件详情时发生错误”黄字提示属正常现象，不影响配置与运行。

## REST API（需管理员权限 `X-Emby-Token`）

- `GET /PersonGuard/Scan`：扫描错位人物
- `GET /PersonGuard/ScanUnlinked`：扫描缺失独立人物条目的未链接演职员
- `POST /PersonGuard/Repair`：修复单个人物（`200` 成功/无需修改、`404` 未找到、`409` 目标重名冲突）
- `POST /PersonGuard/RepairAll`：批量修复（默认 `includeUnprotected = false`，或传 `items` / `personIds` 定向修复）
- `GET /PersonGuard/MergePreview?sourceName=...&targetName=...`：预览合并影响媒体
- `POST /PersonGuard/Merge`：执行演职员合并与 `.nfo` 同步

## 开源协议

本项目采用 [GNU General Public License v3.0 (GPL-3.0)](LICENSE) 协议开源。
