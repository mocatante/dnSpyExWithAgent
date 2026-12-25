# dnSpyExWithAgent

[注意] 此文档即整个项目扩展部分全是ai生成的. 我没有看过里面的代码. agent只是简单实现, 用起来消耗token很快, 未来也许会优化

基于 [dnSpyEx](https://github.com/dnSpyEx/dnSpy) 的增强版 .NET 反编译 / 程序集编辑工具，内置一个可调用大模型的 Agent 面板（`View → Agent`，快捷键 `Ctrl+Alt+A`）。

Agent 通过本地回环 JSON-RPC 桥接 dnSpy 的反编译与编辑 API，由内嵌 Python 进程调用 OpenAI 兼容的 Chat Completions 接口（默认 DeepSeek），可搜索类型/成员/字符串、反编译 C#/IL、修改方法或类、打 IL 补丁，并在修改前自动备份、修改后编译校验。

- 上游基线：`dnSpyEx/dnSpy` `master` 分支，commit [`e8deb51`](https://github.com/dnSpyEx/dnSpy/commit/e8deb51ccc)（2026-12-23）
- 许可证：GPL-3.0（见上游 `LICENSE.txt`）

## 功能

- **内置 WPF Agent 面板**：对话、工具调用轨迹、日志、审批对话框、备份浏览/恢复、`.env` 设置对话框。
- **本地桥接**：仅监听 `127.0.0.1` 随机端口，并要求 `X-Agent-Token`（首次启动自动生成到 `agent/bridge.json`）。
- **工具集（18 个）**
  - 查询：`get_status`、`list_assemblies`、`open_assembly`、`get_active_context`、`search_types`、`search_strings`、`search_members`、`find_references`
  - 反编译：`decompile_type`、`decompile_method`、`get_method_il`
  - 编辑：`edit_method_csharp`、`edit_class_csharp`、`patch_il`
  - 备份：`list_backups`、`get_backup`、`restore_backup`、`reload_assembly`
- **安全默认值**：写操作前弹出审批对话框（`AGENT_REQUIRE_APPROVAL=true`）；修改前生成 `.bak` + `.json` 备份；C# 编辑先编译校验，失败时原文件保持不变。
- **防循环保护**：重复工具调用折叠 + 断路器，避免模型原地打转烧 token。

## 目录结构

```
Extensions/dnSpy.AsmEditor/Agent/   C# 侧内置 Agent（HTTP 桥、WPF 面板、配置、备份、事件总线）
agent/                              Python Agent（agent.py、tools.py、.env.example）
selftest/                           自测脚本 + TestLib 测试目标（不含 bin/obj）
build-agent.ps1                     构建 .NET Framework 4.8 版本并把 agent 部署到输出目录
```

相对于上游 `e8deb51`，修改的已有文件只有 3 个：

- `Extensions/dnSpy.AsmEditor/dnSpy.AsmEditor.csproj`（新增 `Newtonsoft.Json` 包引用）
- `Extensions/dnSpy.AsmEditor/Compiler/Commands.cs`、`EditClassCommands.cs`（放宽两个命令构造函数为 `internal` 供 Agent 复用）

其余为新增的 `Extensions/dnSpy.AsmEditor/Agent/*.cs`、`agent/`、`selftest/`、`build-agent.ps1` 和本 README。

## 环境要求

- Windows 10/11 x64
- .NET SDK 11.0.x（与上游 CI 一致；需能构建 `net48`）
- Python 3.12 内嵌运行时用于 `agent/runtime/`（**不随仓库提交**，需自行准备，见下文）

## 构建

```powershell
# 必须带子模块（dnlib/ILSpy/Images 等 7 个子模块）
git clone --recursive https://github.com/<你的用户名>/dnSpyExWithAgent.git
cd dnSpyExWithAgent

# 如果克隆时忘了 --recursive：
git submodule update --init --recursive

.\build-agent.ps1

# 如果提示“在此系统上禁止运行脚本”，改用：
powershell -ExecutionPolicy Bypass -File .\build-agent.ps1
```

`build-agent.ps1` 会：

1. 执行 `dotnet build -v:m -c Release -p:TargetFrameworks=net48 -p:TargetFramework=net48`；
2. 把 `agent/agent.py`、`agent/tools.py`、`.env.example` 复制到构建输出目录 `dnSpy\dnSpy\bin\Release\net48\agent\`（缺少 `.env` 时用 `.env.example` 生成一份）；
3. 如果 `agent\runtime\` 存在，一并复制到输出目录的 `agent\runtime\`。

- 默认使用 PATH 中的 `dotnet`；找不到时会尝试仓库根目录或上级目录的 `dotnet11\dotnet.exe`，也可以用 `-DotNet C:\path\to\dotnet.exe` 指定。
- 生成后运行：`dnSpy\dnSpy\bin\Release\net48\dnSpy.exe`。

## 准备 Python 运行库（`agent/runtime/`）

`agent/runtime/` 约 23 MB（Python 3.12 embeddable + 依赖），**已被 `.gitignore` 忽略**，克隆后需要自己放进去：

- **方式 A（推荐）**：把原工程中已验证可用的 `agent\runtime\` 整个复制到仓库的 `agent\runtime\`。
- **方式 B（从零搭建）**：
  1. 下载 Python 3.12 embeddable zip 并解压到 `agent\runtime\`；
  2. 编辑 `agent\runtime\python312._pth`，确保包含：
     ```
     python312.zip
     .
     Lib\site-packages
     ```
  3. 安装依赖（`httpx`、`python-dotenv`）：
     ```powershell
     py -3.12 -m pip install --target agent\runtime\Lib\site-packages httpx python-dotenv
     ```

配置好 `.env` 后重新执行 `.\build-agent.ps1`（或手动把 `agent\runtime\` 复制到输出目录的 `agent\` 下）。

## 配置与使用

1. 编辑输出目录下的 `agent\.env`（也即 `.env.example` 的副本）：

   ```ini
   DEEPSEEK_API_KEY=sk-你的密钥
   DEEPSEEK_BASE_URL=https://api.deepseek.com/v1
   DEEPSEEK_MODEL=deepseek-chat
   ```

   | 变量 | 默认值 | 说明 |
   | --- | --- | --- |
   | `DEEPSEEK_API_KEY` | 空 | 必填；OpenAI 兼容端点的 API Key（变量名沿用 DeepSeek） |
   | `DEEPSEEK_BASE_URL` | `https://api.deepseek.com/v1` | 可换成任意 OpenAI 兼容端点（Ollama / vLLM 等） |
   | `DEEPSEEK_MODEL` | `deepseek-chat` | 可选 `deepseek-reasoner`（支持 `reasoning_content`） |
   | `AGENT_MAX_TOOL_TURNS` | `20` | 单次请求最多工具轮数 |
   | `AGENT_REQUIRE_APPROVAL` | `true` | 写操作前弹出审批对话框（强烈建议保持开启） |
   | `AGENT_AUTO_SAVE` | `true` | 编辑校验成功后自动保存程序集 |
   | `AGENT_AUTO_START` | `false` | 启动 dnSpy 时自动启动内嵌 Python Agent |
   | `AGENT_AUTO_FALLBACK_IL` | `false` | C# 编译失败时提示自动改用 IL 补丁 |
   | `AGENT_BRIDGE_PORT` | `0` | 本地桥端口，`0` 表示随机空闲端口 |
   | `AGENT_BRIDGE_TOKEN` | 空 | 留空即可，启动时自动生成 |

2. 启动 `dnSpy.exe`，打开 `View → Agent (DeepSeek / OpenAI Tools)`（`Ctrl+Alt+A`）。
3. 点击 **开始 Agent**，然后输入需求即可。编辑结果会备份在输出目录的 `agent\backups\`，按时间戳命名。

运行目录结构如下：

```
dnSpy.exe
bin\...
agent\
  .env              # 你的密钥，不要提交
  bridge.json       # 运行时生成，不要提交
  agent.py
  tools.py
  runtime\          # Python 3.12 embeddable，不提交
  backups\          # 修改前的程序集备份，不提交（可能很大且含第三方程序集）
```

## 自测

```powershell
# 无需 dnSpy / LLM
agent\runtime\python.exe selftest\loop_guard_check.py
agent\runtime\python.exe selftest\protocol_guard_check.py

# 端到端编辑测试（需要 dnSpy 正在运行、Agent 已就绪，且临时 AGENT_REQUIRE_APPROVAL=false）
dotnet build selftest\TestLib\TestLib.csproj -c Release
agent\runtime\python.exe selftest\e2e.py
agent\runtime\python.exe selftest\e2e_extended.py
```

`e2e*.py` 从仓库根目录读取 `agent\.env` 与 `agent\bridge.json`；在克隆仓库里调试时，需要把输出目录 `agent\` 下的 `bridge.json` 复制到仓库的 `agent\`。

## 安全与隐私

- **绝对不要提交** `agent\.env`、`agent\bridge.json`、`agent\backups\`、`agent\runtime\`；`.gitignore` 已包含这些条目。
- `.env` 中的 API Key 为明文保存；如果曾把 Key 贴到公开位置或提交进仓库，请立刻到控制台吊销并重新生成。
- Agent 会把你的提问及反编译得到的代码片段发送给你配置的模型端点，敏感二进制请勿使用云端模型。
- 默认开启写操作审批；处理来源不明的程序集时，不要随手点“批准执行”。

## 许可与致谢

本项目是 [dnSpyEx](https://github.com/dnSpyEx/dnSpy)（原作者 [de4dot/dnSpy](https://github.com/dnSpy/dnSpy) 及其维护者）的衍生作品，按 **GPL-3.0** 发布，详见仓库根目录 `LICENSE.txt`。内置 Agent 部分同样以 GPL-3.0 授权。
