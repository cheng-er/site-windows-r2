# 移交包（tools\移交包）

本目录是**可交付移交包的唯一组装依据**，随仓库版本控制。脚本与文档入库；exe、数据库、真实凭据配置**永不入库**（见 `.gitignore`）。

## 如何组装一个可交付的包

1. 把本目录整个复制出去（例如 U 盘或局域网共享），得到一份「移交包」。
2. 在复制出来的包里：
   - 把当前发布版本的 `工程管理-v*.exe` 放进 `app\`（**只能有一个**，`install.ps1` 会自动发现；出现两个会拒绝安装）；
   - 把 `app\config.模板.json` 复制为 `app\config.json` 并**填入真实凭据**（`webdav` 段的 url/username/password、`ai` 段的 base_url/api_key 等；`webdav.enabled`/`ai.enabled` 按需设为 true）——**这份带真实凭据的 config.json 只在包内、绝不入库**；
   - 把移交当天的 `console.db` 放进 `data\`（`data\数据库备份移交时放入.txt` 有说明）。
3. 组装完成后的目录结构：

```
移交包\
  ├─ install.ps1            ← 安装主脚本（test 模式只演练，不写注册表、不启动进程）
  ├─ 安装.bat               ← 双击启动 install.ps1
  ├─ 使用说明.txt           ← 笔记本侧安装步骤
  ├─ 笔记本准备说明.md      ← 笔记本准备（Tailscale / 电源 / 更新）
  ├─ app\
  │    ├─ 工程管理-v*.exe   ← 当前版本（只放一个）
  │    ├─ config.json       ← 真实凭据配置（不入库）
  │    └─ config.模板.json  ← 脱敏模板（webdav/ai 段留空）
  └─ data\
       ├─ console.db        ← 移交当天放入（不入库）
       └─ 数据库备份移交时放入.txt
```

## 安装与自测

- 正式安装：双击 `安装.bat`（目标 `C:\工程管理`；目标已存在时改名备份而非删除，然后 robocopy 覆盖，写 `HKCU\...\Run` 并回读校验）。
- 自测（**不写注册表、不启动进程**）：`安装.bat test <临时目标目录>`，输出会打印自动发现的 exe 名与「将要执行的命令行」。

## 安全红线

包内 `config.json` 含真实 WebDAV/AI 凭据，且移交时 `data\console.db` 是真实数据库——**两者与所有 `*.exe` 一样，禁止提交进 git**。`.gitignore` 已结构性排除；每次提交前用 `git diff --cached --name-only` 自查。
