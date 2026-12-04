# 在腾讯 WorkBuddy 中接入「知微 · TeachCraft」

本目录提供让 **WorkBuddy 桌面端**（以及绑定到企微 / QQ 的 WorkBuddy 远程助理）直接操作本机知微与「辑册 · WorkFolio」的标准 **MCP（Stdio）接入配置**与 **Skill 技能包**。

---

## 第一步：把 `TeachCraft` 注册为 WorkBuddy MCP 连接器

知微主程序内置 `--mcp` 无界面模式（Stdio JSON-RPC 2.0），无需单独安装服务进程，且在老师同时开着知微窗口时也可并发运行。

### 方式 A：通过 WorkBuddy 客户端界面添加

1. 打开 WorkBuddy → 左侧 **连接器 / MCP 设置** → **添加自定义连接器**（Stdio 类型）。
2. **命令（Command）** 填写本机 `TeachCraft.exe` 的实际路径，例如：
   - 安装版：`C:\Program Files\TeachCraft\TeachCraft.exe`
   - 便携版 / 构建目录：`<你的知微目录>\TeachCraft.exe`
3. **参数（Args）** 填写：`--mcp`
4. 保存后确认状态显示 **已连接**。

### 方式 B：直接编辑 `.mcp.json`

参考 [mcp-config.example.json](mcp-config.example.json)，将 `teachcraft` 段合并进 WorkBuddy 的 `.mcp.json`（请把 `command` 改成你电脑上的真实 `TeachCraft.exe` 路径；macOS / Linux 改为对应可执行文件路径）。

---

## 第二步：导入 `teachcraft-assistant` Skill

将本目录下的 `teachcraft-assistant` 文件夹（包含 [SKILL.md](teachcraft-assistant/SKILL.md)）导入到 WorkBuddy 的 **技能（Skills）** 管理页或放进你的 WorkBuddy 工作区 `skills/` 目录（推荐直接在知微侧栏点 **WorkBuddy → 一键接入并打开 WorkBuddy** 自动完成写入与跳转）。

> **多智能体并行建议**：当你需要让 WorkBuddy 批量协同处理**姓名匹配**或**AI 批改**时，技能包会引导助手在询问确认后启用最多子代理并发。如未开启多智能体能力，请打开 **WorkBuddy 设置 → 智能体**，将 **智能体团队管理** 切换为 **开启**。

---

## 第三步：可用工具与常见用法

连接成功后，你可以直接在 WorkBuddy 里说：

- **查缺交与进度**：“帮我查一下辑册里最新的作业批次，看看还有谁没交、哪些学生少交页、哪几题错误最多。”
- **自动投递收件箱**：“把桌面 `今日收集/` 里的作业 PDF 投递到知微扫描收件箱。”
- **生成答题卡**：“在桌面生成一个 4 位学号、标题叫「八年级物理周测」的 A4 学号填涂卡 PDF。”
- **一键归档导出**：“把批次1按带索引工作簿的形态导出到 `D:\作业归档\周测`。”
- **14 件文件工具**：“帮我把这两份 Excel 核对一下谁没交” / “把这个成绩总表按班级拆成多个 Excel” / “把这套 A4 试卷拼成双栏讲义 PDF”。

> 可用工具共 13 项：`teachcraft_overview`、`homework_list_batches`、`homework_get_batch_report`、`homework_get_batch_details`、`homework_prepare_page_crops`、`homework_report_external_progress`、`homework_apply_ai_matches`、`homework_apply_ai_gradings`、`homework_scan_inbox_status`、`homework_deliver_to_scan_inbox`、`homework_create_fillin_sheet`、`homework_export_batch`、`teachcraft_run_tool`。写回匹配或批改后已打开的辑册窗口会自动实时热刷新可视化，无需关闭重开。
