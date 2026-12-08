# StackTrace

Windows 串口与 Android `logcat` 离线监控工具。两路日志各自采集、各自分析，不关联故障；ADB 不可用时，串口可独立运行。

## 使用

1. 启动 `StackTrace.exe`，在「设置」刷新设备，选择 COM 口并填写板子的实际波特率。预填的 `1500000` 只是初始值，不是自动识别结果。
2. 需要 `logcat` 时，在「设置」选择已授权设备。`adb.exe` 路径留空使用内置 ADB；手动填写的路径优先。使用两路前确认它们属于同一块板。串口绑定依赖 USB 拓扑和硬件型号：换 USB 口要重新选择；在原位置换上同型号且无独立编号的适配器时，软件无法识别这种替换。
3. 在「实时监控」开始采集。异常自动出现在下方；双击异常可跳到对应窗口。Logcat 读取 `main`、`system`、`crash` 和 `events` 缓冲区。「应用无响应（ANR）」默认在实时 Logcat 和定向分析生效，近时间内同进程的 `ANR in` 与 `am_anr` 作为同一次无响应的两条证据，不归为进程崩溃。关闭随日志滚动后，可选择一段文本再点「分析回看」，不选文本则分析该路缓存。
4. 「定向分析」可选本地或 ADB 文件、目录，图标区分文件夹、文件和压缩包。「ADB 设备目录」可双击进入子目录，或者选中后点「添加所选」递归添加。只有勾选「只显示匹配的目录」才按设置中的关键词筛选。文本日志不要求扩展名，支持 UTF-8、Unicode 和 GB18030。
5. 添加 `ZIP`、`TAR`、`TAR.GZ` / `TGZ` 或 `GZ` 后，用箭头展开包内条目。复选框只控制分析范围；双击文件名打开全文，或按住 `Ctrl` / `Shift` 选中多行后点「预览文件」打开多个标签。右侧 `Ctrl+F` 搜索当前文件全文（包括未显示的分段）；用上下箭头或 `Shift+Enter` / `Enter` 找上一处或下一处。行末图标及「移除所选」只移除分析清单中的项目，不删除原文件。
6. 「历史分析」可重新读取原文或重新发起定向任务。压缩包条目从原压缩包重新读取；原包不在原位置或 ADB 设备离线时，无法重新读取。设置内可按入口启停每条规则。报告中的人工复核可修改类别；只引用同规则、同对象的已确认案例，不自动修改规则。

定向分析支持 Android DropBox 的 `data_app_anr`、`system_app_anr`、`data_app_crash`、`system_app_crash` 报告，包括普通文件和压缩包条目。每份经正文验证的报告只计一次，可查看进程名、可用的 PID 和关键证据行。改名后需要正文提供更完整的验证证据；仅有文件名或普通超时不会触发。

定向清单最多 3,000 项；每个压缩包最多读取 512 MB、解压 2 GB。递归扫描 ADB 目录时按受支持的后缀查找压缩包；直接添加时可识别无后缀的压缩包。ADB 源文件只读，临时压缩包副本用后删除。全文预览最多同时打开 128 个标签，单文件上限 512 Mi 字符，所有预览临时空间合计最多 2 GiB。点到标签时才开始读取该文件；临时内容在关闭标签或应用后删除，不写入历史。超过上限、无法解码或读取中断时会明确提示。

默认文件放在 `%LOCALAPPDATA%\StackTrace`，原始日志与报告摘要分别控制。原始文件按大小滚动，按天数、容量及数量清理；摘要默认不复制证据原文。已保存的案例不超过 500 项。工具不上传日志、不调用云模型，也不会向调试串口发送命令。「样例回放」使用内置文本，不访问硬件。

## 构建与验收

开发机需要 Windows 和 .NET 10 SDK。`Portable` 发布生成一个 Windows x64 `StackTrace.exe`，可单独双击运行，无需先安装 .NET 或下载 ADB。CH340 等适配器仍依赖 Windows 驱动，Android 设备仍需开启并授权 USB 调试。内置 ADB 与许可声明按版本缓存到 `%LOCALAPPDATA%\StackTrace\adb`，桌面不生成 DLL；程序会尽量清理未被使用的旧版本。已有自定义 ADB 路径会保留，清空并保存即可改用内置版本。

```powershell
dotnet run --project tests/StackTrace.Smoke/StackTrace.Smoke.csproj
dotnet run --project tests/StackTrace.Smoke/StackTrace.Smoke.csproj -- --adb
dotnet run --project tests/StackTrace.Smoke/StackTrace.Smoke.csproj -p:AdbToolsDirectory=C:/sdk/platform-tools -- --bundled-adb
dotnet publish src/StackTrace.App/StackTrace.App.csproj -c Release -p:PublishProfile=Portable -p:AdbToolsDirectory=C:/sdk/platform-tools -o artifacts/StackTrace-win-x64-portable
```

常规测试不访问设备，覆盖本地压缩包展开和历史回看；`--adb` 额外核对设备只读接口及可用的 GZ 样本，不保存设备日志；`--ui` 验证定向分析树，和 `--adb` 一起使用时也验证设备目录窗口。`--serial` 在开发机核对 COM3 的标识及打开行为。真机验收时先打开软件监听串口，再启动设备；验证 ADB 尚未接入时能看到开机日志，拔插原 USB 口后能恢复且显示采集缺口。改插其他 USB 口时应等待重新选择。

工具栏图标来自 [Lucide](https://lucide.dev/license)。
