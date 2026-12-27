# 月末机房管理 · 项目约定

- 技术栈：C# / WPF（.NET 8），VS2022 可直接打开 `月末机房管理.sln` 编译；Core 类库 + Teacher 教师端 + Student 学生端。
- 通信：TCP 45200（4 字节大端长度前缀 + JSON `MessageEnvelope`，可带 Binary），UDP 45201 广播发现，手机遥控 HTTP 45202，屏幕广播 UDP 组播 `239.255.42.1:45210`（默认组播，可切 TCP 单播）。
- 测试：`tools/联调测试`（126 项）、`tools/窗口验证` 均不在 .sln 中，需单独 `dotnet run -c Debug`。
- UI 偏好（用户明确反馈）：不要 SaaS 模板 / 「AI 味」风格（紫靛渐变、浅色胶囊按钮、悬浮阴影卡片、大圆 emoji 徽章、玻璃拟态）。偏好传统专业桌面工具观感：纯色深蓝顶栏、1px 描边平面分区、纯文字按钮按组细线分隔、紧凑表格行、线框图标、无 emoji、无装饰阴影。主色 `#1B5AA6`，顶栏 `#1B4F8A`，语义色仅用于必要提示。
- 功能约束：严格模式只拦截退出/关闭/切走类热键（单按 Win/Esc 与无关组合放行）；L+Y+M 三键同时按下为紧急退出后门并显示「已强制退出」；广播/锁屏强制全屏；关闭窗口按钮为隐藏到托盘，托盘菜单退出；学生端严格模式下托盘退出项禁用。
- 第四轮新增：UDP 组播广播 + 两级变化检测（32×18 签名 + 编码后字节比对，2 秒心跳补帧）；全体静音/音量（Core Audio，无管理员权限）；一键全体快照（`%LocalAppData%\月末机房管理\屏幕快照\yyyy-MM-dd_HHmmss\`）；学生列表搜索/筛选/列排序；手机遥控 4 位 PIN（`POST /api/login` 签发 8 小时令牌、`X-Auth-Token`、8 次输错锁 5 分钟、改口令清空全部令牌）；`teacher-config.json` 增加 `MobilePin` 与 `UseMulticast`；「设置」窗口可切 广播通道。
- 手机遥控 Web 的 JSON 用 camelCase（`WebJsonOptions`），协议层 `Protocol.JsonOptions` 保持 PascalCase，不要混用。
- 经验：`Process.Kill()` 是异步的，杀完 EXE 要 `WaitForExit` 再释放端口；`TeacherClient.Stop()` 已等待监听循环退出，否则紧接着重新绑定 45200 会 10048。
