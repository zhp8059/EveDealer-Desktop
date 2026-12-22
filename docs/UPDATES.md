# EVE Dealer 桌面更新与回滚

## 发布者操作

本版使用单文件 win-x64 程序，更新器入口也编译在同一文件中。安装时启动独立进程。无需另发脚本、额外的安装器或私钥。

1. 从发布提交构建自包含单文件。更新目标的程序集版本和 GitHub 标签需一致，例如程序集 3.6.0 对应标签 v3.6.0。支持可选 v 前缀和数字预览后缀，例如 v3.6.0-preview.65。
2. 对最终的 EXE 使用受 Windows 信任的代码签名证书和时间戳签名。用 SignTool verify /pa 检查成品。签名之后再计算 SHA-256。初次分发的程序与后续更新都要签名且使用同一张证书。更换证书时需先手工安装新签名版本。
3. 在 [指定的公开仓库](https://github.com/zhp8059/EveDealer-Desktop-Releases) 发布最新版。给 Release 附上名为 EveDealer-3.6.0-win-x64.exe 的已签名文件，按实际版本替换 3.6.0。ZIP 可以另外附上供手动安装。自动更新只取单文件 EXE，上限 512 MiB。
4. 检查 [GitHub 最新发布接口](https://api.github.com/repos/zhp8059/EveDealer-Desktop-Releases/releases/latest) 中 tag_name、assets 的 name、size、digest 和 browser_download_url。digest 须为 sha256 加冒号及 64 位十六进制。正式版只读取 latest 选中的正式发布。从 preview.67 起，预览版使用 [最近 30 条发布](https://api.github.com/repos/zhp8059/EveDealer-Desktop-Releases/releases?per_page=30)，跳过草稿和不支持的标签，按数字版本选择更新，同一版本号下正式版高于预览版。
5. 先在独立可写目录用两个正式签名版本做一次升级及回滚。核对版本号、启动、数据保留和备份可读性。个人数据、签名私钥和本地配置均不进入安装包。

## 预览版更新

将预览版标记为 GitHub Pre-release，附上与标签版本一致的 EveDealer-3.6.0-preview.67-win-x64.zip 和 SHA-256 校验文件。预览版仅自动检测，点击新版本提示并确认后打开对应的 GitHub 发布页。ZIP 不会交给安装器。正式版之间使用签名 EXE 的验签规则保持不变。

preview.66 及更早的客户端只查正式版，首次升级需从[发布列表](https://github.com/zhp8059/EveDealer-Desktop-Releases/releases)手动下载。校验压缩包后解压到新目录，先备份数据并退出原程序，保留旧 EXE 副本，仅将新 EXE 放入原目录，不替换 data 和配置文件。

## 正式版用户操作

常规启动只检查一次更新，失败不阻塞使用。也可在设置的「数据与缓存」页点击「检查更新」。检查和下载访问 GitHub 公共服务，不带 EVE 令牌。下载时显示进度，可以取消。文件长度、SHA-256、内嵌产品版本和 [Windows Authenticode](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.security/get-authenticodesignature) 校验通过后，程序会询问是否退出并安装。

请先保存工作并关闭其他运行中的副本。安装目录须允许当前用户写入。更新器等待原进程退出后复核文件，使用同目录原子替换，保留一份 .previous.exe 及其 .sha256 文件。下次成功替换会更新这一份备份。新版本启动失败或启动后五秒内异常退出时尝试自动恢复，另可在设置中点击「回滚上一版」。回滚会再次验证摘要和签名，仅回滚程序文件。数据变更不会随程序一起回滚，升级前可在设置里备份数据库。

下载未完成、摘要不一致、未签名、签名不受信任或不属于同一证书时均拒绝安装。首次使用未签名预览包的用户须手工换成发布者签名版本，才能启用覆盖安装。系统缺少 Windows PowerShell 或不可运行签名检查时也会停止安装。若替换阶段出错，程序目录中的 .update-error.txt 可协助定位。
