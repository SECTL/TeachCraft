# SECTL 集控中心接入 · 契约与实现记录（1.46.0）

## 一、定位与边界

- **平台与协议**：`platform = "teachcraft"`，`protocol = 4`，默认服务地址 `https://sectl.cn`（WebSocket 路由 `/control/ws`，REST 前缀 `/control/api/*`）。
- **零新增 NuGet 依赖**：WebSocket 直接使用 .NET 10 BCL `ClientWebSocket`（经 `IControlWebSocket` 抽象支持测试替身）；凭据保护复用 `ITokenProtector`（Windows 使用 `DpapiTokenProtector`）。
- **默认关闭**：`ControlSettings.Enabled = false`、`LocalRemoteAllowed = true`、`Ipc = false`、`AutoReselect = false`。走查参数（`--*` → `isWalkthrough = true`）在 `ControlWiring.Create` 直接返回 `ControlRuntime.Disabled`，绝不构造服务、不读写 `%LOCALAPPDATA%\TeachCraft\Control\`、不建连接。
- **存储路径隔离**：
  - `%LOCALAPPDATA%\TeachCraft\Control\settings.json`
  - `%LOCALAPPDATA%\TeachCraft\Control\credential.json`（由 `.gitignore` 按文件名忽略）
  - `%LOCALAPPDATA%\TeachCraft\Control\state.json`（保存 `applied_state_revision` 与最近 512 条指令幂等回执）
  - 绝不使用 `%LOCALAPPDATA%\SECTL\`，避免与同机其他 SECTL 客户端互相干扰；若校园网教室机装有还原卡，需把上述 `TeachCraft\Control` 目录加入穿透白名单。

## 二、接入与自助接口

1. **匿名双因子接入**：`POST /control/api/enroll`（`site_id` + `code` + `platform` + `device_name` + `machine { host, guid }`），成功后立即清除输入框内的配对码。
2. **SECTL 账号接入**：当用户在「账号与云同步」完成登录后，可先调 `GET /control/api/sites` 读取地点列表，再通过 `POST /control/api/device/enroll`（`Authorization: Bearer <token>` + `siteId` + `platform` + `deviceName` + `machine`）直接接入，免填配对码。
3. **设备自助**：`POST /control/api/device/tree`（班级树）、`POST /control/api/device/assign`（归属班级）、`POST /control/api/device/seats`（本班座签几何与标签，不含姓名）、`POST /control/api/device/unenroll`（退出并清理本机凭证）。

## 三、能力与官方云传输边界

声明能力已扩展以支持官方 SECTL 云传输（`server/control-hub/protocol.mjs` 对齐 **12 项**命令）：

- 桌面工具箱基础 8 项：`seatgrid.open`（`view?: teacher|student`）、`seatgrid.view`（`view`）、`seatgrid.project`（`on`）、`seatgrid.exam`（`on`, `columns?: 4..8`）、`classblock.show`（`class_name?: <=20`）、`seatgrid.read`、`classblock.read`、`gradeweave.read`。
- 教室端扩展 4 项：`homework.board.open`、`homework.board.read`、`classroom.sync`（通知教室端从官方 SECTL 云拉取最新快照）、`roster.read`（最低 `admin` 角色，官方授权读取班级名单）。

**策略更新（2026-12-20）**：经**官方 SECTL 账号登录 / 集控中心**授权的云传输通道，**允许**在角色权限与用户开关控制下同步学生姓名、学号、座位表（含日常/考场快照）、课程表、课表总览与作业提交数据；仍严禁向未经授权的第三方服务或默认关闭的模型端点发送学生数据，且不声明 `draw.lock`、不伪造命名管道。所有触碰窗口 / ViewModel 的操作仍经 `Dispatcher.UIThread.InvokeAsync` 调度回 UI 线程，并在 `DeferredReply` 下异步 `ReportAsync`，避免阻塞 WebSocket 接收循环。
