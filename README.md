# zwcad-control-mcp

面向 ZWCAD 的本地 MCP 控制服务，当前版本为 **0.4.1**。服务端通过标准输入输出提供 MCP JSON-RPC 接口，ZWCAD 插件在进程内执行 CAD 操作，二者通过本地命名管道通信。

## 当前工具

### `get_zwcad_context`

列出当前可用的 ZWCAD 实例和图纸上下文。返回字段为：

- `instance_id`
- `document_id`
- `document_path`
- `cad_version`

如果返回多个上下文，Agent 必须先向用户确认目标图纸。除本工具外，所有工具都必须传入确认后的 `instance_id` 和 `document_id`。

### `select_entities`

保存一个选择集并返回：

- `selection_id`：不透明标识符，后续原样传入其他工具；
- `selection_path`：完整选择集 JSON 文件路径；
- `entity_count`：选择集中的实体数量；
- `summary`：实体类型、图层和 WCS 范围摘要；
- `entities`：实体数量不超过 500 时返回实体详情；
- `truncated`：实体数量超过 500 时为 `true`。

支持两种模式：

- `user_choice`：提示用户在 ZWCAD 中选择实体；
- `preselection`：保存当前已经预选的实体。

### `run_csharp`

在指定活动图纸的 ZWCAD 命令上下文中编译并执行受信任的 C# 代码。`code` 是方法体，不是完整程序，服务端会将其包装为：

```csharp
public object Execute(ZwcadScriptContext Cad)
{
    // submitted code
}
```

代码默认导入 `System`、集合、LINQ、`System.Numerics`、线程库、ZWCAD API 和插件命名空间。可使用 `Cad.Document`、`Cad.Database`、`Cad.Editor`、`Cad.Selection`、`Cad.WriteLine(value)` 和取消检查方法。

代码同步运行在活动 ZWCAD 命令上下文中，不自动开启数据库事务。不要创建后台线程、定时器、长期事件处理器或持久静态状态。

### `run_lisp`

在指定活动图纸中执行一个或多个 ZWCAD LISP 表达式。代码会被包装在 `(progn ...)` 中；如果传入 `selection_id`，对应选择集会通过 `*zwmcp-selection*` 提供给 LISP。交互函数可能等待用户在 ZWCAD 中输入或选择。

### `capture`

根据以下来源生成 PNG：

- `source=selection_id`：捕获已保存选择集的范围；
- `source=window`：让用户在 ZWCAD 中指定矩形窗口。

PNG 以 MCP image content 直接返回，不返回 PDF，也不返回实体明细。`dpi` 范围为 72–300，默认值为 150，返回结果包含实际生效的 `png_dpi`。

### Phase 2 高阶 2D 工具

只读查询工具：

- `scan_sheets`：扫描模型/布局空间中的图框与标题块，返回图纸目录索引（图名、图号、比例、属性、外框范围）；可用 `frame_layers`、`title_block_patterns` 限定候选。
- `query_region`：按 `bbox`（`[minX,minY,maxX,maxY]`）、图层（支持通配符）与实体类型查询当前空间图元；`mode=summary` 返回统计，`mode=detail` 分页返回实体详情，`include_proxy_geometry=true` 可对代理实体做内存炸开读取几何。代理实体字段含 `original_class`、`application` 与代理级别。

写入工具（均支持 `dry_run` 预演，统一受 `read_only` 与 `protected_layers` 约束，单次调用使用一个事务）：

- `draw_geometry_batch`：批量绘制直线、带凸度/线宽的 `Polyline`、圆、弧、闭合 `Hatch`，自动建层。
- `edit_geometry_ops`：按 handle 批量执行移动、旋转、缩放、删除、偏移、打断、圆角（两直线）。
- `create_dimensions_batch`：批量创建线性、对齐、半径、直径、连续标注与 `MLeader`，可通过 `reference_dim_handle` 或 `dim_style` 继承标注样式。
- `create_rich_mtext`：按分段数组生成多字体混排 `MText`（TTF 生成 `\f字体|b..|i..|c134|p2;`，SHX 生成 `\F字体.shx;`），校验字体并返回 `missing_fonts`。
- `create_table`：由二维字符串数组创建原生 `Table`，支持列宽、行高、单元格字高。
- `clone_and_update_blocks`：复制源块参照到多个目标位置并批量改写属性；属性参照按块定义重建，避免裸 `Entity.Clone()` 丢失 `AttributeReference`。
- `define_or_sync_block`：新建块（属性定义 + 图元 / 收集散图元）并对全图块参照执行等效 `ATTSYNC` 的属性同步。
- `layout_blocks_along_curve`：沿曲线等距布块，按切向旋转、法向偏移，支持单侧/双侧/双侧交错与自动编号。
- `import_from_template`：后台只读打开样板 DWG，导入指定块、文字样式、标注样式、线型、图层。

> 说明：ZWCAD 2026 的 .NET API 未暴露 `Database.DeepCloneObjects` / `WblockCloneObjects` 以及 `AngularDimension` 创建入口，因此块复制采用“按定义重建 `AttributeReference`”方案，角度标注暂不支持，请用 `run_lisp` 或线性/对齐标注替代。

## 安装与加载

1. 准备 ZWCAD 2024 或兼容版本，并确保安装 .NET Framework 4.8。
2. 将发布目录中的 `plugin/Zwcad.ControlMcp.Plugin.dll` 通过 ZWCAD `NETLOAD` 加载。
3. 在 ZWCAD 中执行 `ZWMCPSTATUS`，确认插件已启动。
4. 将 MCP Server 的可执行文件配置到 Agent 客户端。

发布目录需要保持完整，至少包含：

```text
server-0.4.1/
├─ zwcad-control-mcp.exe
├─ zwcad-control-mcp.json
└─ plugin/
   └─ Zwcad.ControlMcp.Plugin.dll
```

## Codex 配置

在 `%USERPROFILE%\.codex\config.toml` 中添加或更新：

```toml
[mcp_servers.zwcad_control_mcp]
enabled = true
startup_timeout_sec = 60
tool_timeout_sec = 900
command = 'C:\\Path\\To\\server-0.4.1\\zwcad-control-mcp.exe'
args = []
cwd = 'C:\\Path\\To\\server-0.4.1'

[mcp_servers.zwcad_control_mcp.env]
ZWCAD_DIR = 'C:\\Program Files\\ZWSOFT\\ZWCAD 2024'
```

修改配置后重启 Codex 或重新加载 MCP 服务。

其他 MCP 客户端可以参考 [`examples/mcp-config.example.json`](examples/mcp-config.example.json)。

## 从源码构建

### 便携打包（跨机部署）

```powershell
pwsh.exe -NoProfile -File .\scripts\pack-portable.ps1 -ZwcadDir 'E:\software\zwcad'
```

输出 `dist/zwcad-control-mcp-portable/`，包含 `zwcad-control-mcp.exe` 及依赖、`zwcad-control-mcp.json` 配置模板、`plugin/`（插件与 Contracts DLL）、`ref/net48/`（Roslyn 编译所需 7 个参考程序集）和 `deploy-on-new-pc.ps1`。新电脑拷贝整个目录后运行 `deploy-on-new-pc.ps1`，会递归 `Unblock-File`、探测本机中望安装目录并生成 `mcp-config.generated.json`。

### 常规构建

所有命令使用 PowerShell 7：

```powershell
pwsh.exe -NoProfile -File .\scripts\build.ps1 `
  -Configuration Release `
  -ZwcadDir 'C:\Program Files\ZWSOFT\ZWCAD 2024'
```

构建会执行测试并生成：

```text
artifacts/server-0.4.1/zwcad-control-mcp.exe
artifacts/server-0.4.1/plugin/Zwcad.ControlMcp.Plugin.dll
```

仅运行测试：

```powershell
dotnet test
```

## 运行数据

默认运行数据位于服务端目录下的 `data` 子目录，可通过同目录的 `zwcad-control-mcp.json` 或 `ZWCAD_CONTROL_DATA_DIR` 环境变量调整。`zwcad-control-mcp.json` 还支持安全护栏配置：

```json
{
  "data_directory": "data",
  "read_only": false,
  "protected_layers": ["Defpoints", "*红线*", "*底图*", "*地形*"]
}
```

- `read_only=true`：禁用全部写入类工具（返回 `read_only`）；
- `protected_layers`：支持通配符 `*`/`?` 的图层名列表，命中图层上的新建/修改/删除操作一律返回 `protected_layer`。

数据目录包括：

- `selections`：持久化选择集 JSON；
- `captures`：截图生成过程使用的文件；
- `instances`：插件实例登记；
- `logs`：插件运行日志。

选择集 JSON 可以由 Agent 根据 `selection_path` 自行读取。删除对应文件后，原 `selection_id` 将失效。

更多手工测试步骤见 [`docs/MANUAL-TEST.md`](docs/MANUAL-TEST.md)，选择和截图行为说明见 [`docs/SELECTION-TOOLS.md`](docs/SELECTION-TOOLS.md)。
