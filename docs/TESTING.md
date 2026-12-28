# 3.7.6 正式版回归

在隔离目录中确认 3.7.5 和 3.7.6-R3 都能识别正式版，3.7.6 不重复提示。核对下载地址、包大小、SHA-256、压缩包根目录和 EXE 的产品版本。

## 资产与库存

- AssetSuggestionsRespectScopeAndFilterBySelectedType 使用模拟个人和军团资产验证中英文和类型 ID 联想、物品与星系同时命中、Tab 和方向键加回车选择、精准过滤和修改输入后恢复普通搜索。
- InventoryAndLocationKeepBoxIdsOutOfPathsButSearchable 验证同名容器、数量汇总、位置列与独立 ID 列，确保定位仍能按容器编号筛选。
- LocationsUseOwnerAndPreserveCustomNamesWithoutRepeatingSystem 同时检查简洁路径与其他页面的原有路径，覆盖军团分区、嵌套容器、未缓存地点和容器循环。

## 萨沙入侵与精炼

- EndedIncursionsResolveRecordedAlliancesWithoutBlockingOrChangingSovereignty 使用模拟公开资料，检查本机入侵历史缺名、同页重复编号、旧名称、单条失败、详情补名、旧页迟到和重新打开缓存。不得按当前星系主权替换已记录的联盟编号。
- RefiningKeepsEligibleOresScrollableAndFiltersBeforeAdding 验证普通矿、冰矿及无市场分组的可精炼矿种，排除随机产出和非矿种。从 312 行滚动到末行，筛选后将该矿种按每份数量加入配矿。
- 首次打开对照使用两个解压目录和相同静态数据，R1、R2、R2、R1、R1、R2 各次启动都用新目录。保留全部页面验证步骤，星图样本操作也计入入口耗时。

## 市场交易与行星加工

在 Windows x64 使用 .NET 10 SDK，沿用 [开发指南](DEVELOPMENT.md) 中的静态数据与模拟环境。以下用例可独立筛选运行。

- `RouteCountsOnlyItsOwnHubsAndStillRejectsPartialBooks` 建立三个星域，核对全部、单站和两站计数。删除测试库中的一笔目的地订单后，扫描必须提示缺少完整订单。
- `ListingScanSeparatesSingleUnitPreviewsFromLoadableOrdersAndRefreshesInBatches` 分别验证切离页面和保持窗口可见但未激活。26 件商品分两批处理，首屏后只重绑一次，同时核对错误、取消、进度、已选商品与装货清单。
- `Preview96PlanetSearchReusesPlansAndKeepsMissingPricesOutOfProfit` 依次筛选英文、无匹配、中文，检查复用表格和行对象、重算更新价格、改参数后清空结果并保留提示。
- `PilotSyncDuringDetachedNavigation` 在同一设备的两个独立目录交替测试，记录 5、10、20 个模拟角色的同步请求数、切页及筛选 P95、CPU 时间、工作集和空闲采样。桌面空闲另用解压到新目录的单文件程序执行 `--verify-all-views views.log --verify-idle`。

## 历史记录 · 3.1.0-preview

仅限本地整合预览。Windows x64、SDK 10.0.405，单文件自包含。受测 `EveDealer.Desktop.exe` 为 86,817,283 字节，SHA256 为 `CC6F3863D547DDF3E14468BF6A819DEB771CF8784C2EF2A3739106415D9272FD`。

| 检查 | 实测结果 | 证据范围 |
|---|---|---|
| Release 构建 | 6 项目，0 警告、0 错误 | 另行编译登录示例成功，未运行示例 |
| EveDealer.Tests | 15/15 | 官方 SDE 样本、制造与星门计算、存储、DPAPI、权限、不同角色缓存与失效隔离 |
| MaoshaPort.Tests | 45/45 | 四种数据模块、HTTP 模拟、PKCE、JWT 验证、HTTPS 回调、刷新和模拟交互 |
| WPF | 33 个导航入口 | 包含原精炼和估价共用页面。另验证工作台窗口、30,299 项图标索引及两种主题 |
| 新页面 | 4/4 | 本地扫描、分享结果、入侵列表、战区列表、星图绘制及样本星门路线 |
| 工作台 | 基础自检通过，完整自检 10/10 | 同一 EXE 在十个新目录分别运行，每轮退出 0、末行 PASS，47 条样本交易全部匹配，前后输入摘要相同 |

首轮沙箱测试因测试宿主无法连接而中止，另有 3 项本机临时证书测试失败。正常 Windows 用户环境中，模块套件 45 项全部通过。原主工程的真实 SDE 测试初次找不到旧 Debug 目录中的样本，改为显式提供 EVE_TEST_SDE 后 14 项通过。新增角色令牌隔离测试后，最终 15 项全部通过。

原工作台 0.9.70 独立构建在原环境仅通过 3/10。第 2、5 轮在解析物品时退出，第 3、6 轮写入配方技能失败，第 7 至 9 轮在精炼导入时出错。整合版使用不同 SQLite 引擎和构建环境。不能以整合版十轮通过认定原故障已经根治。

## 如何复测

跨星域交易回归可用桌面测试筛选 `RouteSortingCoversAllRows`、`RouteInputsReject`、`InstantScanFills`、`ListingScanSeparates`、`ValeRouteUses`。分别核对单表滚动和排序、图表坐标与缺日、即时成交历史补齐、挂单分批与取消、静寂谷双向单站行情。滚动用例使用 26、105 和 5,749 条模拟结果，检查末行可见、重算后仍选中以及切换目的地时清空数据。

3.7.5 增加可选的空闲测量。请在独立的全新副本中运行 `EveDealer.Desktop.exe --verify-all-views views.log --verify-idle`。自检结束前会依次记录切页后、再等待 4 秒后、最小化后的进程 CPU 时间和工作集。每次采样约 1.5 秒。CPU 时间是所有线程消耗的毫秒数，包含运行时编译开销，不能直接视作百分比。普通启动和未加 `--verify-idle` 的页面自检不会额外等待。

仅对全新的程序副本运行。WPF 验收会生成测试数据库和配置，正常浏览不需要下列参数。若要检查四个新增页面，先将 EVE_VERIFY_FIXTURES 设为源码包中 tests/MaoshaPort.Tests/Fixtures 的绝对路径。

```powershell
$env:EVE_VERIFY_FIXTURES = (Resolve-Path tests/MaoshaPort.Tests/Fixtures).Path
$exe = 'D:\isolated\EveDealer.Desktop.exe'
Start-Process -FilePath $exe -ArgumentList '--verify-all-views','views.log' -WorkingDirectory (Split-Path $exe) -WindowStyle Hidden -PassThru -Wait
Start-Process -FilePath $exe -ArgumentList '--self-test' -WorkingDirectory (Split-Path $exe) -WindowStyle Hidden -RedirectStandardOutput 'basic.log' -RedirectStandardError 'stages.log' -PassThru -Wait
```

完整自检在 `--self-test` 后依次传入只读行情样本、SDE ZIP、公开价格和历史 JSON 的路径。使用新的输出目录，检查退出码和末行 PASS。与 oldtrade.json 比较 47 个不同 ID 的数量、投入和净利润，数量完全一致，两项金额各自误差低于 0.005 ISK。样本库、凭证和原始日志不随包分发。

## 本次样本 SHA256

- oldtrade.json  `6C8644364838038BC2A683D4F5BBC97B53766607C7D931DA3992A396BE2E7343`
- live-market.db  `0E1FAFB0C577BAEC3B2AE9C167B381D85862F1F40CB7C487D0ECD0DEEB4F7B42`
- sde-latest-jsonl.zip  `59F2B8B3452B09B52667289E84ECDD883664DCC61355BDB7B308F8D3EB4C973B`
- public-prices093.json  `18FF7251760652218417BA01B76DC6A69907BB4B7CBF1FF50A76BAA6B1C985D0`
- history095.json  `2C3BB15BCEA5B5304C985307AAAA800A9D73051A7D6F3170572293DA4ECD7063`

## 未验收

未使用真实账号登录，未访问真实个人或军团数据，未上传扫描内容，未实测第三方线上数据、长期刷新、生产库迁移、跨机器稳定性或高 DPI 人工操作。
