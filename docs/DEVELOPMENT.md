# 整合开发指南

## 源码关系

解决方案为 `EveDealer.sln`。桌面启动项目是 `src/EveDealer.Desktop`，目标系统 Windows x64，统一使用 .NET 10。主窗口版本从原工程 3.0.0 更新至当前 3.5.1，交易与工业工作台保留来源版本 0.9.70。项目在本地独立 Git 仓库管理。

| 项目 | 职责 |
|---|---|
| EveDealer.Desktop | Gemini WPF 外壳、主题与原页面。MainWindow 持有一个工作台窗口，PortalView 提供四个星域情报入口。 |
| EveDealer.Core | 业务、存储和 ESI。Auth/SsoAuthService.cs 已替换为 MaoshaPort 适配层，负责应用配置、按角色串行刷新、过期和 DPAPI。 |
| MaoshaPort | DeepSeek 2.0 的 Auth、Dscan、Incursion、FactionWarfare、Starmap 及共用 HTTP 和模型。原生登录与第三方公开服务客户端分离。 |
| Dealer.Workbench | 原迁移仓库应用提交 `682a9ba` 的 WPF 工作台，保留个人资产、蓝图、工业任务、技能和槽位变更，以及原自检。原独立 Main 改为同进程窗口工厂，旧登录逻辑改为调用统一授权入口。 |
| EveDealer.Tests | xUnit 业务测试、导入和认证适配测试。 |
| MaoshaPort.Tests | 模块离线测试、模拟 EVE 身份服务与回环证书测试。 |

原输入的 SHA256 如下。

- Gemini `EveDealer.CSharp.7z` 为 `10265BDA69EE0D088BDA429F5E778883FFAF4F6674E4A692C5E3DBB66EB5BDD5`。
- DeepSeek `MaoshaReverse-v2.0.0-20261219.zip` 为 `73A55AE0B44099BD8C5CF296373C434DBF521D437E7D345ED5FE3DFD5AE653A0`，与随附清单一致。只使用这一份 v2 分发物，未重复导入 tar.gz。
- 上游登录控制台示例保留在 `samples/EveSsoLogin`。该示例使用独立环境变量配置，手动运行会请求授权并可撤销。桌面程序不调用它。未引入旧构建输出、IDE 缓存、用户数据库或真实账号配置。

## 数据流与边界

1. 主窗口和设置页经 `SsoAuthService.LoginInteractiveAsync` 调用 `AuthorizeOnceAsync`。工作台的身份预览及四种个人同步也走后者。MaoshaPort 处理 PKCE、回调、签名与有效期校验。回调仅支持 HTTPS 本机地址。授权范围由入口明确传入，保留读写权限检查。
2. 主库按角色保存经 DPAPI 保护的两种令牌。刷新前重读目标角色，拒绝错角或过期结果。工作台只把本次凭证传给 ESI，保留取消、到期和事务回读检查。模型和公开服务不共用登录请求头。
3. 目录和图标保留在工作台程序集。主窗口图标服务先查外部图标包，未找到时从程序集读取。统一使用 Microsoft.Data.Sqlite 10.0.1 与打包的 SQLite 引擎，避免同进程初始化两种提供程序。主库和工作台库仍单独存储。
4. 星域情报页复用全局任务及取消功能。方向扫描在本地可分类、去重，外发分享必须经用户确认。其他网络查询由用户点击触发。四个模块的完整服务和分析代码均参与编译。界面覆盖范围见[使用说明](../README.md)，未将每个 SDK 方法都做成按钮。

## 构建与测试

在 Windows 的解决方案根目录运行 PowerShell，安装 .NET 10 SDK 和桌面开发组件。初次还原需要 NuGet 或完整的本地缓存。下面的 SDE 路径须指向官方 JSONL ZIP 的测试副本。

```powershell
dotnet restore EveDealer.sln
dotnet build EveDealer.sln -c Release --no-restore -m:1 -p:UseSharedCompilation=false
$env:EVE_TEST_SDE = 'D:\samples\sde-latest-jsonl.zip'
dotnet test tests/EveDealer.Tests/EveDealer.Tests.csproj -c Release --no-build
dotnet run --project tests/MaoshaPort.Tests -c Release --no-build
# 将 3857798 替换为本地官方 ZIP 对应的构建号。初始库由独立临时目录创建，只写入公开静态数据。
$seed = Join-Path ([IO.Path]::GetTempPath()) ("seed-" + [guid]::NewGuid().ToString("N") + ".zip")
dotnet run --project tools/BuildSeed -c Release -- $env:EVE_TEST_SDE 3857798 $seed
if ($LASTEXITCODE -ne 0) { throw "生成初始库失败" }
dotnet publish src/EveDealer.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=false -p:DebugType=None "-p:DealerSeed=$seed"
```

部署到全新可写目录。检查 `--verify-all-views` 和 `--self-test` 时使用隔离副本，参见[验收记录](TESTING.md)。不要用真实账号跑自动测试。新增版本先手动选择文件提交、本地分包、从源码归档重建并保留旧包。公开推送与 GitHub Releases 发布须由维护者明确授权，发布前检查敏感信息、许可证与校验值；测试与构建过程不上传用户数据。