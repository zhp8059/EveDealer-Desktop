# 3.1.0-preview 验收记录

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
