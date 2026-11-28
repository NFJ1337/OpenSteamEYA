# OpenSteamEYA 项目约定（本地）

> 本文件只记录用户明确要求的协作约定，不包含任何托管注入区块（握手/路由/完整性标记由用户级配置负责，勿在此重复）。

## 更新日志排序（2026-11-29 用户明确要求）
- 每次生成更新日志、Release 正文或 `release-notes-<版本>.txt` 时，按用户实际提出/开始修改的时间顺序排列：
  **最先修改的内容放第一行，之后修改的内容依次往下排**。
- 例如某一轮里 CS2 相关功能是最先开始修的，就必须把 CS2 条目放在第一行；后续再修主题、表格、代理等，按实际发生顺序追加。
- 此规则只用于以后的更新日志；已经发布的版本日志不追溯调整，除非用户当次明确要求。

## 触发词：裸回复「1」= 只给免安装版路径（2026-09-16 用户重新定义）
- 用户消息就是单个数字 `1`（前后无其它文字）时：**不打包安装包、不动版本号**，
  只把免安装版刷新到最新（跑 `scripts\run-portable.ps1`），然后回报它的绝对路径：
  `artifacts\publish\win-x64\SteamEyaWinUI.exe`。
- 只回报这一个可点击链接；不罗列体积/哈希/目录清单，也不自动打开或运行它。

## 触发词：裸回复「2」= 版本 +1 → 打包 → 发布新版本 Release → 推送源码（2026-11-23 用户更新）
- 用户消息就是单个数字 `2`（前后无其它文字）时，按顺序做完这四步：
  1. **版本号 +1**：`scripts\bump-version.ps1`（末位 0~9 递增、满 10 进位：1.6.3 → 1.6.4），
     新版本号会同时写进 csproj 与安装包信息，也作为发布正文的版本号。
  2. **打包**：`scripts\build-installer.ps1 -Version <新版本>`。
  3. **精简更新日志并发布到新的 GitHub Release**：把最近一轮改动浓缩成 3~6 条中文说明（用户视角、不写代码细节），
     交给 `scripts\publish-release.ps1 -Version <新版本> -Commit -NotesFile <说明文件>`。
     每个版本创建独立标签 `v<新版本>` 和独立 Release；正文首行 `SteamEYA v<新版本>`，
     说明逐条排在它下面。安装包、`latest.json` 只上传到该新 Release，**不再修改旧标签、旧 Release 或旧资产**。
  4. **发布源码到 GitHub**：`scripts\publish-source.ps1 -Version <新版本>`（打源码 zip → 提交 →
     `git push origin main` → 确认新标签 `v<新版本>` → 把源码包上传到同一个新 Release）。
- **版本号只在收到 `2` 时 +1（2026-09-17 用户确认）**：其它任何情况——包括 `1`、用户口头说「打包 / 重新打包」、
  或没提版本号时——都**不自动改动版本号**；只有用户当次明确要求 +1（或给出目标版本号）才 bump。
  （版本号被别人手动 +1 过也属正常，不用据此推断规则。）
- 回报：安装包链接 + 一行确认（新 Release/标签已发布 / 安装包和 latest.json 已上传 / 源码与标签已推送）。
  只有失败或需要用户决策时才多解释几句。

## 触发词：裸回复「3」= 把最近几次更新同步到最新版本并重新发布（2026-11-25 用户定义）
- 用户消息就是单个数字 `3`（前后无其它文字）时：**版本号不 +1，也不创建新版本**。
- 以 `SteamEyaWinUI.csproj` 当前版本为本次要重新发布的最新版本，先确认对应的 `v<版本>`
  GitHub Release 和标签已经存在；不存在时停止并说明，不能自行换成新版本。
- 把最近这几次尚未写入该版本发布说明的更新，按用户视角浓缩合并到现有
  `artifacts\release-notes-<版本>.txt`。保留原版本已有说明，去重后追加，不反复重复同一条。
- 用同一版本重新执行 `scripts\build-installer.ps1 -Version <版本>`。
- `裸回复 3` 属于用户明确要求的“重新发布同一个最新版本”：
  提交当前改动并将现有 `v<版本>` 标签更新到当前提交；先打包源码 zip，再更新该标签对应 Release 的正文，
  用 `gh release upload <标签> <文件> --clobber` 覆盖安装包、`latest.json` 和源码 zip，
  并确保该 Release 仍为 latest。不得改动其它旧 Release。
- 完成后只回报安装包的单链接，并简短确认：最近更新已合并、同一版本的 Release/标签已重新发布，
  安装包、latest.json 和源码包已更新。

## 版本号与打包脚本（用法备查；何时调用由用户当次明确说明）
- `scripts\bump-version.ps1`：同步 `SteamEyaWinUI.csproj`（Version/FileVersion/AssemblyVersion/InformationalVersion）、
  `scripts\build-installer.ps1` 的默认 `$Version`、`build\installer\SteamEYA.iss` 的默认 AppVersion，输出 `NewVersion=x.y.z`；`-DryRun` 只算不写。
- `scripts\build-installer.ps1 -Version <x.y.z>`：Native AOT + Inno Setup，产物在 `artifacts\`。
- `scripts\publish-release.ps1 -Version <x.y.z> [-Commit] [-Notes …|-NotesFile …]`：为 `v<x.y.z>` 创建全新的 Release，
  上传当前版本的安装包与 latest.json；正文只包含本版本说明，不覆盖旧 Release；`-Commit` 会先本地提交并推送 main 与该版本标签。
- `scripts\publish-source.ps1 -Version <x.y.z>`：打源码 zip → 提交 → `git push origin main` → 确认 `v<x.y.z>` 标签 →
  上传源码包到该版本 Release；不移动标签、不覆盖旧源码包。
- 以上都只在用户明确要求时执行；版本号要不要 +1 也由用户当次说明决定。
- **本地发布产物仅保留最近 3 个版本**：`artifacts\release-notes-<版本>.txt`、
  `artifacts\release-notes-v<版本>.md`、`artifacts\SteamEYANFJ-<版本>-source.zip`、
  `artifacts\SteamEYANFJ-<版本>-win-x64-setup.exe` 四类文件分别只保留版本号最高的 3 个；
  打包、发布 Release、上传源码后均自动运行 `scripts\prune-release-artifacts.ps1 -Keep 3`。

## 符号留档（用户明确要求）
- 每次打包 `build-installer.ps1` 会自动调用 `scripts\archive-symbols.ps1`，把本次 Native AOT 构建的
  `SteamEyaWinUI.exe` + `SteamEyaWinUI.pdb` 归档到 `artifacts\symbols\<版本>\`（含 manifest.json：PE 时间戳与 sha256）。
- 目的：崩溃/卡死 dump 只要模块 PE 时间戳对得上，就能用同目录的 exe+pdb 还原符号。
- 还原命令（AOT 堆栈可直接看到方法名，用法示例见 manifest.json 的 usage 字段）：
  `DumpScan <dump 路径> D:\GithubProgram\OpenSteamEYA-main\artifacts\symbols\<版本> --frames 60`
  （DumpScan 工具在本次会话的 viz 目录 `tools\DumpScan`，不在仓库内）
- 归档失败只告警、不影响出包；`artifacts\symbols` 超过 2 GB 会提醒清理旧版本目录（不自动删）。

## 打包交付方式（用户明确要求）
- 打包成功后，**只回传一个东西**：安装包的**单个可点击链接**（Markdown 链接，绝对路径）。
- **不要自动打开 / 点击查看**：不要调用「在面板中打开文件」（open_in_codex 之类）的动作，也不要替用户打开窗口或资源管理器——只给链接，用户自己决定何时打开。
  - 例：`[SteamEYANFJ-<版本>-win-x64-setup.exe](D:\GithubProgram\OpenSteamEYA-main\artifacts\SteamEYANFJ-<版本>-win-x64-setup.exe)`
- **不要再罗列**目录清单、体积、文件数、哈希、发布目录明细等。
- 只有以下情况才额外说明：打包**失败**、需要用户决策（版本号、AOT 回退、是否覆盖已有产物）、或产物与用户最近一次改动不一致。

## 每轮改动后更新免安装 exe，只回报路径（用户明确要求）
- 每轮代码改动完成（编译 0 警告 0 错误、冒烟无 `crash.log`）之后，执行 `scripts\run-portable.ps1`：
  把当前代码 publish 成免安装版（Native AOT Release → `artifacts\publish\win-x64`，刷新其中的 `版本.txt`）。
- **不要自动打开它**（用户明确要求：「不用自动打开免安装版本，告诉我路径就行」）：
  脚本默认只发布，完成后把 `artifacts\publish\win-x64\SteamEyaWinUI.exe` 的绝对路径回报给用户，由用户自己决定何时运行。
- 只有本机需要立刻验证时才加 `-Launch`（会先温和结束旧实例再启动）；`-NoPublish` 只回报现有产物路径；
  `-Version <x.y.z>` 覆盖版本号（默认读 csproj）。
- 这与触发词 `1`/`2`/`3` 无关：免安装 exe 只供本机验证，**不做版本号自增、不上传、不发布**。

## 验证时不要弹出软件界面（2026-09-18 用户明确要求）
- 验证改动**不要启动 GUI 程序**（弹窗会打扰用户）：默认只做编译 + 代码/数据层面的核对，
  界面行为如实标注「未实跑验证」，不要为了截图/点按钮把窗口弹出来。
- 确实必须跑界面才能确认时（例如只能靠 UI 复现的问题），**先问用户**，得到同意再跑；
  跑完立刻关闭，并回报「已关闭、无残留进程」。
- 无界面也能验的优先用无界面手段：临时控制台探针、直接读日志/数据文件、算哈希等。
## 改动范围
- 不做用户未要求的重构；**既有代码路径保持原样**，新功能集中放在用户指定的模块内（例如「账号核验」模块）。
- 需要动到共享文件时，优先采用「新增文件 + 一行挂钩」的方式，并在完成后说明改了什么。
- 交付前必须：编译 0 警告 0 错误、启动冒烟无 `crash.log`、临时自检代码全部删除。

## 选项配置页新增模块的默认位置（2026-11-28 用户明确要求）
- 以后在「选项配置」页新增任何模块时，默认放在「数据」模块**前**；
  用户当次明确指定其它位置时，以用户指定位置为准。

## 排查提示
- 界面文字显示成键名/英文（如 `Login_Btn_ClearAll`）：通常是语言包缺键（`Loc.T` 取不到会回落成键名）。修法：比对 `SteamEyaWinUI\Languages\*.json` 三份键集，补齐缺失键并保持三语一致。
- 打包命令：`scripts\build-installer.ps1 -Version <x.y.z>`（Native AOT + Inno Setup，产物在 `artifacts\`）。
