# 3.8.0 R29 跨星域历史补齐和装货

- InstantManifestRequiresVerifiedHistoryAndExpiresWithIt 对五种装货策略检查历史缺失、过期、有效、到期边界和两站不同步。没有有效历史时保留即时撮合结果，禁止装货。
- RouteHistoryInterruptionKeepsSavedItemsAcrossNavigationAndRestart 在两种模式分别模拟 4 件商品，保存 1 项后切页再返回，取消或模拟服务维护后重开同一临时库。下一次扫描只请求余下 3 项，核对日均量和占用天数。
- RouteHistorySeparatesRetryAttemptsFromPendingProducts 模拟限流。实际请求数与重试次数分别核对。结合已有多批、单件错误和排队复用用例验证队列剩余、仍需补齐和已写入数量。
- 测试只使用本地模拟响应。吉他和静寂谷的双向路线仍由 ValeRouteUsesOnlyTheActivePilotsCentralStationInBothDirections 复核。

# 3.8.0 R28 行星列表恢复与页签切换

- PlanetFilterReusesRowsAcrossTabsButReleasesThemWithPage 使用 12 个模拟产物，核对加工链和加工方案的只读列、页签切换、主题变更、行复用、显示与复制值。整个页面卸载后重新挂载，验证旧备用行已经释放。
- PlanetFilterCommitsCompositionOnceAndClearsWithUndo 增加取消组词、恢复原查询的模拟。真实输入法和读屏软件仍需在相应环境实测。
- 计时对比应加载应用的浅色、深色主题。固定 1200×840 窗口并展开方案设置，分别测清空前无结果及一项、清空后 12、80、128 项，记录切换页签与原页操作。测试无主题窗口时另计列数和只读状态。

# 3.8.0 R27 行星搜索与选中状态

- PlanetFilterCommitsCompositionOnceAndClearsWithUndo 在加工链和加工方案使用相同的 12 个模拟产物。模拟多步输入法事件，核对临时拼音、同项提交、不同项提交、失焦收尾、方向键、回车、Esc 和撤销重做。实际候选窗和读屏软件需另行实测。
- PlanetFilteringKeepsSelectedCellsWhenRowsMove 核对排序、选中单元格与复制值。计时复测要区分输入无匹配文本和删除全部字符，分开统计事件前、事件内、事件返回后及布局耗时。

# 3.8.0 R26 已排序列表的改价与筛选

- BlueprintRepricingKeepsSortedSelectionAndCopy 覆盖单价和名称升降序，材料价格由 2 改为 5、3、2，另一种材料价格固定为 3。每次更新只重置一次，核对同价时选中身份、价格、技能、复制及采购数量。
- BlueprintMaterialsKeepIconsAndQuantitiesAfterScrollAndScale 在滚动和缩放后切换图纸，确认旧材料不再选中，新材料的图标、数量和技能正确。RefiningFilterKeepsSortAndDropsAbsentSelection 另外覆盖有结果但原矿种消失的筛选。
- 行星筛选测试在同一模拟库中写入配方和对应的物品名称，避免内置静态目录影响排序、选中行和显示值。分别用常规构建和指定 DealerSeed 的构建复测。

# 3.8.0 R25 列表刷新和蓝图提示

- BlueprintRefreshKeepsMissingRecipeNoticeStable 检查缺少配方时连续刷新，标题、费用和底部提示不应来回变化。
- RefiningFilterKeepsSortAndDropsAbsentSelection 检查倒序筛选到空表再恢复时，每次只有一次列表重置，选中项已清除，列头与首行排序一致。
- BlueprintRepricingKeepsSortedSelectionAndCopy 覆盖改价、无结果、恢复、非法输入和复制状态。行星方案继续保留辅助功能选中事件。

# 3.8.0 R24 蓝图与精炼列表

- BlueprintRepricingKeepsSortedSelectionAndCopy 在材料单价倒序时提高第二行单价，核对选中项移至首行、复制值更新、技能仍选中。流程数无效时，清空材料和技能并停用复制。
- RefiningFilterKeepsSortAndDropsAbsentSelection 按矿物名称倒序筛选，检查选中项在过滤后的位置、空列表及重新匹配后的行序。
- 同时运行 R23 行星重算用例，保证三个页面共用的排序恢复逻辑一致。

# 3.8.0 R23 行星排序与内容区对照

运行 PlanetFilterKeepsOrderAndSelectionAcrossRepricedNavigation，按产物倒序排列并选中中间一条，依次访问蓝图计算和精炼后返回。价格不变与已更新两种情形都检查搜索词、顺序、列头方向、选中行及复制值。价格变动后验证详情使用新利润。

在下面 R22 的时间线命令后加 --verify-idle-empty-page 或 --verify-idle-blueprint，可在物品表预热后清空中间内容区或切到蓝图计算，均保留主窗口外框和导航。每个副本只选一种对照。用 page 检查内容区，blank 仅指整个窗口清空。行加载监测只连接物品表，其他组的零值不表示其他页面没有加载行。

# 3.8.0 R22 窗口还原与行星筛选

在独立的模拟库副本中执行 `EveDealer.Desktop.exe --verify-all-views views.log --verify-workspace --verify-idle-repeat --verify-idle-grid --verify-idle-timeline`。对照组将 `--verify-idle-repeat` 换为 `--verify-idle-control`。各自再加一次 `--verify-idle-blank` 可在相同的物品表预热后清空窗口内容，保留原窗口及已加载的页面对象。每次测试使用全新副本，测试结束会自动退出。

时间线仅用于反复还原和保持原状自检。每轮还原的首段约 500 毫秒，之后观察约 16 秒。LAYOUT 的 offsetsMs 逐项记录该段 LayoutUpdated 事件距本轮还原起点的毫秒数。两段使用同一起点，对照组也按相同的时间点计时。保留同一毫秒内的多次事件。事件可以来自同一界面线程上的其他控件，次数不代表实际重绘帧数。未启用时间线时保留原有时长。

运行 PlanetFilterReusesRowsWithoutStaleValues 和 PlanetFilteringKeepsSelectedCellsWhenRowsMove，核对原选中项保留、改选、无匹配、恢复单行、排序、详情、复制和读屏名称。

# 3.8.0 R21 界面线程与进程计时

使用下方的 R20 物品表检查命令，将同一份模拟库复制到独立目录。交替运行还原组与保持原状组，测量时暂停编译和输入测试。对照组按 state 判断实际状态。

每段日志的 uiCpuMs 表示窗口所属线程在区间内累计的内核和用户 CPU 毫秒数。cpuMs 仍为整个进程的 CPU 时间，包含界面线程。两次读取的边界及系统计时粒度有差异，短区间可能显示零。不能把二者相加或把差值直接归因于某项后台任务。

运行 IdleCheckCountsVisibleRowsAndTimerTicksOnlyWhileAttached 的两个用例，分别验证显式释放和关闭窗口后停止监听，确认非界面线程无法采集该窗口的线程时间。

# 3.8.0 R20 还原窗口和重复构建

沿用 R19 的两条反复还原和对照命令，各自可加 `--verify-idle-grid` 打开物品表并清空测试查询。仅在隔离测试目录中执行。默认保留最后访问的页面。对照用的两个实例应使用相同目录内容及同一页面。窗口自检在透明窗口中运行，不能代替真实显示设备的帧时间测试。

每个进程预热后记录三轮。每轮有两个 TRANSITION 区间，覆盖发起最小化与还原后分别约 500 毫秒，随后是约 2 秒和 8 秒的 IDLE 区间。以 state 判断实际状态。layouts 统计 WPF LayoutUpdated 通知，rowLoads 与 rowUnloads 统计被测表加载及卸载行的事件，rows 为表内总行数。ticks 只统计主窗口和缓存页面直接持有的 DispatcherTimer 触发次数，enabled 为区间末启用数，不能据此推断后台任务总量。运行 IdleCheckCountsVisibleRowsAndTimerTicksOnlyWhileAttached 检查监听与释放。

用同一份源码包、.NET SDK、依赖和种子在两个新目录分别构建。为每次 dotnet publish 传入 `-p:PathMap=该次解压目录的绝对路径=/_/src`，逐项对比托管程序集、ReadyToRun 文件、单文件 EXE。ZIP 内的程序条目沿用源码中桌面项目文件的归档时间。分别检查条目内容、时间和整个 ZIP 的 SHA-256。

# 3.8.0 R19 行星筛选和反复还原

运行 PlanetFilterReusesRowsWithoutStaleValues，检查降序时从单行切到无匹配再恢复另一行。核对排序、选中单元格、复制内容、辅助功能名称与详情。保留多行滚动、重算和自定义价格变化的回归。

在两个相同的隔离目录分别运行 `EveDealer.Desktop.exe --verify-all-views views.log --verify-workspace --verify-idle-repeat` 和把最后一项替换为 `--verify-idle-control` 的命令。两者预热过程相同，之后各测三轮。每轮先测约 2 秒，再测约 8 秒，两个区间前各留 500 毫秒过渡。toggle 组最小化再还原，visible 组保持原窗口状态。phase 表示对照时段，实际状态见 state。记录值是整个进程在观测区间内的差量，包含后台工作，不含切换后首 500 毫秒。保留原有短测与长测。

# 3.8.0 R18 蓝图材料、行星详情与空闲复测

使用隔离的全新目录和模拟升级库交替运行 `EveDealer.Desktop.exe --verify-all-views views.log --verify-workspace --verify-idle-long`。保留切页后和等待 4 秒后各约 1.5 秒的观测，再分别观察静置、最小化、还原各约 8 秒。对照进程 CPU 时间、运行时编译用时、GC 暂停和线程池完成数。各项有重叠，不能相加或据此判定原因。短测仍使用 `--verify-idle`。

运行 BlueprintMaterialsKeepIconsAndQuantitiesAfterScrollAndScale，检查 47 项材料在三档缩放下的首尾、图标、需求量和技能，回到顶部时末行应释放。运行 PlanetFilterReusesRowsWithoutStaleValues，检查只读详情可选中、无匹配时清空、恢复时显示当前方案。正向和反向浏览时检查焦点、复制和辅助功能行名。

# 3.8.0 R17 行星滚动与星图图层

运行 PlanetFilteringKeepsSelectedCellsWhenRowsMove，核对加工链和方案按名称倒序后从末行返回首行时显示、选中、复制与详情一致。交替查看 2 条与 256 条方案，分别记录选中、滚动调用、行加载与布局。无匹配和恢复匹配时分别检查慢操作。

使用内置星图样例运行 VerifySamples，核对路线复用底图，旋转后复用战况标记与着色，关闭图层后移除标记。分开统计首次路线、切换图层、旋转和搜索。交替检查全新目录和 3.7.6 模拟库的蓝图首次布局及回访。

# 3.8.0 R16 行星筛选与高负载复测

运行 PlanetFilteringKeepsSelectedCellsWhenRowsMove，核对加工链与方案经过单条、空结果、单条后自动选中、复制、排序及键盘导航。运行 PlanetFilterReusesRowsWithoutStaleValues，核对价格更新、行名和详情。分别记录恢复与清空时的分配、选中及布局时间。按进程单列常规与采样结果，保留超过 100 毫秒的操作。

比较轮换 2 条与 256 条方案时的详情、分配、内存和旧行释放。用同源模拟库交替复测空闲和有负载的首次打开、回访与最小化后 CPU。编译和打包与常规输入计时分开。

# 3.8.0 R15 行星加工详情与资源释放

运行 PlanetFilterRepricesAfterBrowsingAllPlans 和 PlanetSwitchRepricesAutomaticFeesAndKeepsManualOverride。逐条核对 128 个方案的目标名，搜索无匹配时改价，恢复后核对小时利润。改税后先清空旧结果，再重新计算。分别核对跟随角色费率与手动覆盖。

在隔离模拟库中拆出行星开发，逐条浏览 256 个方案，合回主窗后切换价格、角色和手动税率。检查首行选中、中文输入焦点、辅助功能行名、旧行与旧详情引用。诊断时可用弱引用与垃圾回收观察可达性，产品逻辑不主动触发垃圾回收。将缓存条数、托管内存和进程峰值分别记录。

# 3.8.0 R14 行星方案与蓝图材料

运行 PlanetFilterReusesRowsWithoutStaleValues 和 PlanetFilteringKeepsSelectedCellsWhenRowsMove。交替输入中英文、无匹配和空查询，确认恢复后详情与选中项一致。检查排序、键盘、复制和行名，修改价格后重新计算并比对利润。连续输入和切页后输入各自统计，采样结果单列。只有进程、线程、循环号和操作一致时才将调用栈与慢操作关联。

运行 BlueprintMaterialsKeepIconsAndQuantitiesAfterScrollAndScale。在 100%、125%、150% 下检查 47 项材料的首行、末行及中间行，再切换至另一张蓝图，核对 3 流程共 12 件、图标和技能等级。图标首次读取与缓存命中分开测量，预热时间单列。

# 3.8.0 R13 工业系数搜索、蓝图首次布局、技能状态与行星筛选

运行 IndustryCostSearchSuggestsRegionsAndKeepsSystemAndSecurityFilters。使用五个星系的模拟系数，核对「伏尔」、The Forge 和 10000002 的匹配。用方向键和回车选中伏尔戈，应有三个星系，其中两个高安、一个低安。保留高安条件切换静寂谷时清空结果和图表，切换零安后显示 4-HWWF。核对吉他中英文和编号搜索，取消安等条件并清空输入后恢复五行。

运行 BlueprintSkillsRespectSnapshotAndMultibuyFollowsRuns、BlueprintRefreshKeepsUnchangedRowsAndClearsInvalidResults、BlueprintStockKeepsWholeRecipeAndRejectsPartialOrRevokedScope。模拟角色依次经历未选择角色、已授权无快照、成功同步空快照、有技能、失去权限，核对表内文字、页脚和重新计算。材料基数 4，三流程需求 12，有库存 5 时净采购 7。失效结果不能继续复制。

运行 ResultPanesOccupySeparateCellsBeforeFirstLayout。横向与纵向结果表在首次测量前即分开，缩小窗口、选择单表和恢复尺寸时核对可见性。检查蓝图计算、蓝图库、生产规划、设施研究、价格对比、宏观经济的手动切换。相同模拟库和窗口交替运行两个版本，分别从主页直接进入和从物品页进入。分开记录导航、布局、离屏绘制、主动读取辅助功能行名和回访。不得将布局返回时间作为真实显示器出帧时间。

运行 PlanetFilterReusesRowsWithoutStaleValues 与其他行星筛选测试。无匹配后恢复一个结果，核对行、选中单元格、详情、朗读文本与复制内容。输入相同含义的中英文关键词时不重复触发选中和详情更新。使用模拟角色交替重复操作，普通运行与采样分别统计。调用栈必须与同一进程、同一轮次、同一步的记录对应。保留输入法、辅助功能和键盘焦点。

# 3.8.0 R12 物品目录排序与首次布局

更新 market-groups.json 时，将整份数组按分组名首字符为 ASCII 字母或数字优先、zh-CN 忽略大小写的名称、分组 ID 升序排列。保持每个分组的内容完整。运行 BundledMarketGroupsFollowCatalogDisplayOrder，核对全量顺序和 ID 唯一性。再运行 MarketTreeSortsVisibleSiblingsByNameThenId、MarketTreeUsesFullPathsAndPagesAllDescendants 及图标按需加载用例。

用相同隔离库逐层展开目录，对照上版的分组 ID、父级、完整路径、物品数量与后代分组。额外在无 market_groups 的数据库副本上验证内置目录。检查中英文筛选、同名点选、清空恢复、翻页、滚动、键盘查找与独立窗口回合。

运行 BlueprintRefreshKeepsUnchangedRowsAndClearsInvalidResults。检查材料行读出名称、需求量、来源，不触发图标加载。无技能要求时只读出提示。刷新前后仍保持选中和数据复用。

性能验证分开记录物品树、物品列表、蓝图材料与技能表。交替运行两版，在同一窗口尺寸下对比首次打开与回访。区分目录等待、控件测量与排列、最后一次 LayoutUpdated 回调之后的时间。行星筛选先在关闭快照的进程测试，再单独采样，快照组的耗时不作为正常性能结论。

# 3.8.0 R11 旧工作台启动自检

使用独立目录下的同一份运行包连续启动 12 次，每次执行 `EveDealer.Desktop.exe --self-test`，保留各自的退出码、标准输出和错误流。错误流的进度标记应先出现 `catalog load` 和 `catalog rows=`，再出现 `icon 1002 decode` 和 `icon 1002 size=`。目录应超过 50,000 行，图标宽高均应大于零。最后核对退出码为 0 且标准输出有单独一行 `PASS`。保留每一次失败，不用重试覆盖原始记录。

运行 WorkbenchAutomaticSyncTests 中的 CatalogFailureKeepsRowsAndReportsOriginalErrorToSelfTest。空的临时数据库缺少表，交互模式应提示错误并保留原列表，自检模式应抛出原始 SQLite 异常，二者都应恢复按钮。使用隔离样本，避免向自检传入私人数据库。

# 3.8.0 R10 目录分组与页面计时

运行 MarketTreeSortsVisibleSiblingsByNameThenId 和 MarketTreeUsesFullPathsAndPagesAllDescendants。核对顶层和子分组的显示顺序，折叠后用英文筛选出两个同名分组，按顺序选中时应分别显示物品 105 和 106。确认原有跨分支搜索、分页、路径恢复和静态数据更新仍有效。

复跑下方行星筛选用例。原选中项被过滤时按表格当前排序选中首行，无匹配时清空详情。用发布包执行 `--verify-all-views`，每个通过的常规入口都应有一条 `PHASE` 和一条 `OK` 记录。核对 `navigateMs`、`firstLayoutMs`、`otherMs` 之和与原总耗时，考虑小数舍入。导航含同步刷新，首次布局只计第一次 UpdateLayout 调用，其他耗时包含样例验证、异步等待及后续布局。实际操作时异步内容就绪时间需要另测。

# 3.8.0 R9 行星筛选与键盘切换

运行 PlanetFilteringKeepsSelectedCellsWhenRowsMove。两张表在默认顺序下从 1 行展开到 80 行，保留原产物时不应重置列表。按名称倒序后，1 行与 80 行之间的每次切换都应只触发一次列表更新。保留同一产物时，选中单元格不重复通知。

空结果恢复后，从产物 79 的名称单元格按方向键向下，确认选中产物 78，并收到真实选择变更。核对详情、复制文本和选中行一致。另跑 PlanetFilterReusesRowsWithoutStaleValues 检查重算、滚动、读屏名称和亏损色。

对照测试使用相同配方、窗口和运行参数，交替执行基线与候选版。分别统计小范围增删、大范围变化、清空和重新命中，逐轮保留耗时与界面线程分配量。

# 3.8.0 R8 行星筛选与选中项

运行 PlanetFilteringKeepsSelectedCellsWhenRowsMove 和以下 R7 回归。用 80 份模拟配方分别检查加工链和加工方案。

1. 选中产物 01，按产物名降序排列。在 1 行、10 行和全部 80 行之间切换，核对该产物在表格中的索引依次为 0、8、0、78、0。
2. 核对原记录仍选中，每个选中单元格都属于它。只移动行时，SelectedCellsChanged 计数应为 0。
3. 切换到无匹配，确认选中单元格被清空且收到通知。清空关键词后应恢复 80 行，选中降序的首项产物 79 并收到通知。
4. 用相同主题和窗口大小比较往返筛选。将保留原商品、换成其他商品与无匹配分开统计。SelectedCellsChanged 表示表格事件，无法直接推算读屏软件收到的通知数。

# 3.8.0 R7 行星表格的行名称和复制内容

运行 PlanetFilterReusesRowsWithoutStaleValues。复用行控件时，用 WPF 的 DataGridItemAutomationPeer 核对两张表的行名称。每次都应只得到当前产物名。用 OnCopyingCellClipboardContent 核对加工方案的产物列和改价后的利润列，不写系统剪贴板。

重跑下列筛选与换角用例。对照长序列时使用相同的测试程序集、模拟数据和进程参数，轮换版本顺序。分别记录切页、命中、无匹配的耗时和界面线程分配量，同时保留最大值及对应操作期间的运行时暂停时间。对比前核对垃圾回收模式，避免把不同模式的读数混在一起。

# 3.8.0 R6 行星表格筛选

运行 PlanetFilterReusesRowsWithoutStaleValues。在浅色主题下加载 80 个模拟产物，确认加工方案表只读且有 11 列。

1. 在单行结果与无匹配之间切换 6 次。检查同一个行控件依次显示盈利、亏损和缺价商品。检查名称、利润符号、选中状态、取消选择后的亏损色和详情。空结果不能残留旧行和详情。
2. 清除筛选后按产物名降序排列，在首行、末行和中间滚动。确认显示名称、选择和排序一致。
3. 在没有匹配时更新自定义价并重新核算。恢复搜索后，表格和详情都应显示每小时利润 34,200.00 ISK。
4. 切到加工链，连续搜索两个单行结果。确认复用行控件且显示新产物名称。

继续运行 R5 的导航用例和 5、10、20 角色模拟。R5 和 R6 使用同一个测试程序集交替运行，记录切页、筛选和分段耗时。短测每轮各 10 次命中和无匹配，加长对照每轮各 50 次。区分样本最大值与 P95。

# 3.8.0 R5 工业页面切换

| 桌面用例 | 验收标准 |
| --- | --- |
| IndustryNavigationKeepsOnlyLocalCalculatorsMounted | 加载浅色主题。在蓝图、精炼、行星之间切换，隐藏页面仍加载但不可见，页内搜索只在当前页面可用。返回时核对输入、手工税率和化矿标签。离开角色殖民地时卸载该页，拆出蓝图后主窗可单独导航，合回后保留原实例。返回驾驶舱时卸载三页。 |
| HiddenIndustryPagesUseTheNewPilotOnReturn | 模拟角色在精炼页切换。隐藏的行星页暂不重算，正常导航返回后每小时利润从 34,200 变为 36,450 ISK，返回蓝图页后销售税为 3.375%。 |

继续运行 5、10 和 20 角色负载。用同一测试程序集分别加载 R4 和 R5 桌面程序，比较三轮切页和加工方案筛选的 P95、模拟任务总耗时、进程 CPU 时间和工作集。另用打包后的程序复测所有可用页面、缩放与独立窗口，受限页面使用离线模拟。

# 3.8.0 R4 行星开发筛选与详情

| 桌面用例 | 验收标准 |
| --- | --- |
| PlanetChainFilteringKeepsTreeAndResetsEmptySelection | 排序后输入英文片段，折叠当前树，再切换到命中多个产物的中文查询。排序、选中行和折叠节点应保留。切换层级直至没有匹配，继续输入无匹配内容时不重置列表。恢复命中、取消选择、替换相同数量的新配方，依次核对标题、用途、加工树和周期。 |
| Preview96PlanetSearchReusesPlansAndKeepsMissingPricesOutOfProfit | 同一加工方案仍在搜索结果中时保留选中文本。取消选择后清空旧详情。有效价格变化时重新核算利润。 |

继续运行下列 R3 用例及相同的 5、10、20 角色模拟负载。独立对比时使用同一套主题、测试代码、进程参数及静态数据，区分筛选结果变化和命中集合保持不变的操作。

# 3.8.0 R3 行星方案与切页

在隔离测试库运行桌面测试中的 Planet 和 PilotSyncDuringDetachedNavigation 用例。

| 用例 | 验收标准 |
| --- | --- |
| PlanetSwitchRepricesAutomaticFeesAndKeepsManualOverride | 同一配方每小时产出 40 件，每件售价 1,000 ISK、出口关税 40 ISK。自动税费随模拟技能改变，每小时利润从 34,200 变为 36,450 ISK。手工填写销售税 2% 后切回原角色仍保留 2%。 |
| Preview96PlanetSearchReusesPlansAndKeepsMissingPricesOutOfProfit | 同一组有效数据保留方案列表、表格和选择。中英文查询命中同一集合时不重置视图。取消选择清空详情。补全物料价格后重算，修改参数使旧结果失效。 |
| PlanetSellModeCannotFallbackToAverageOrExpiredOrders | 缺少可用订单时不以其他价格替代。订单或日价过期时撤下旧利润。 |
| Preview96PlanetReplacesSameSizeRecipesAndRejectsInvalidCycles | 替换同数量的不同配方后重算，拒绝无效周期。 |
| PilotSyncDuringDetachedNavigation | 用 5、10、20 个模拟角色同步工业任务，测试取消、缓存复用与拆窗归位。使用内置浅色主题，归位前后核对 11 列。循环 22 次，去掉前 2 次预热。分开计时蓝图计算、精炼配矿和行星开发，以及搜索命中和清空结果。 |

计时中 workP95 包括切页或更改搜索文本时的同步工作，layoutP95 为随后 UpdateLayout 的时间，totalP95 直接从总耗时计算。三个分位数不能相加。syncObservedMs 表示释放模拟响应到界面循环观察到同步完成的间隔，受切页时机影响。planRebinds 记录预热后返回行星页时更换表格数据源的次数。比较两版时使用相同测试程序集和主题，单独运行 20 角色场景并交替顺序，保留至少三轮原始结果。

# 3.8.0 R2 角色切换与缓存恢复

用 tests/EveDealer.Desktop.Tests/ModuleRefreshTests.cs 的隔离临时数据库和模拟 HTTP 响应运行。所有故障只在临时库制造，测试结束恢复表名。不得用用户数据库做故障注入。

| 回归用例 | 复现步骤 | 验收标准 |
| --- | --- | --- |
| ScopeFailureClearsStaleDetailsAndRecoversAfterRetry | 角色一有数据，角色二为空。分别在库存、资产定位、蓝图实物明细、工业任务选中记录。模拟切换时归属表不可用，或重读时业务表不可用。 | 旧数据和选择清空，归属表不可用时清除旧选项，费用和活动汇总不得残留。筛选后仍可识别读取失败。恢复后重读本地数据，切回角色一仍能选中原记录。共 8 个场景。 |
| IndustryMissingScopeDoesNotKeepTotals | 从正常空列表切到未选归属，再选全部归属。 | 区分有效的 0 项和未选归属，后者不显示零费用。 |
| ScopeSwitchDuringReadsKeepsOnlyLastPilot | 暂停库存读取。连续切换到角色二、角色一、角色二，同时重复读取资产定位和蓝图。 | 释放等待后，三个页面均只显示角色二的记录，不触发 ESI 请求。 |

# 3.8.0 R1 表格、搜索与独立窗口

在独立目录运行 EveDealer.Desktop.exe --verify-all-views views.log --verify-workspace。该项复用页面检查的离线模式。另用桌面测试覆盖没有权限时的导航行为和六个受限入口的模拟布局。

| 场景 | 预期结果 |
| --- | --- |
| 对同名列、无标题列、隐藏列连续两次按内容调整并恢复 | 每列按原宽度和单位恢复，隐藏列保持原状。手动调整后再次操作，以新的宽度为准。 |
| 在搜索框输入关键词，按 Enter、Esc，或先由联想框处理 Enter | 每次只执行一次操作。已由联想处理的按键不得重复筛选。禁用的输入框不接收搜索命令。 |
| 资产定位选中或取消选中，蓝图实例切换到空归属或缓存读取失败 | 资产快照时间及异常状态仍可见。蓝图旧行清空，恢复缓存后可重新读取。 |
| 模拟 HTTP 401、403、404、420、429、503 和 SQLite 1、5、6 | 提示下一步操作。HTTP 保留状态码，省略请求标识、响应正文和 SQL 内容。 |
| 在主窗、640 × 520 独立窗口及合回后执行页内搜索 | 有搜索绑定的页面聚焦并选中当前输入。模拟 125% 和 150% 布局缩放，页面尺寸有效。除驾驶舱外，关闭独立窗口应合回同一页面实例。 |

支持 Ctrl+F 的页面包括物品、蓝图计算、蓝图库、蓝图实例、研究模拟、生产规划、跨星域交易与挂单、商品分析、利润排行、价格对比、合同分析、市场挂单、忠诚点商店、自定义价格、库存和资产定位。

# 3.7.9 R1 多角色、军团与资产联动

以下用例位于 tests/EveDealer.Desktop.Tests/ModuleRefreshTests.cs，使用临时数据库和模拟 HTTP 响应。页面切换不得触发联网刷新。

| 场景 | 预期结果 |
| --- | --- |
| P1、P2 属于同一军团，P3 属于另一军团且只有公共授权 | 选 P2 只请求 P2 资产。全部个人各读 P1、P2 一次。全部归属还读取第一个军团的资产及部门各一次。P3 和第二个军团的旧数据保留，跳过的记录不新增失败标志。 |
| P2 返回损坏的资产列表，P1 返回有效空列表 | P2 保留旧库存 13 件并标记失败，P1 不受影响。P2 后续返回有效空列表时清空记录和失败标志。 |
| P1 取消后仍有 17 件，P2 成功同步空库存，军团另有 6 件且快照不完整 | 两页切换归属后数量依次为 17、0、6，全部归属共 23 件。取消和不完整提示随归属变化，取消选择后不再显示旧行。 |
| 同一数字分别用作角色和军团编号 | 两份快照分别保留 2 和 5 件。角色刷新失败不影响军团记录。 |
| 工业项目选择 P2，再选择全部个人 | 只请求选定范围内的个人工业任务，不刷新资产、钱包、蓝图或个人资料。 |
| 同一军团在完整授权、仅公共授权之间切换，再撤销完整授权 | 未授权角色看不到原有产线、建筑、月矿及卡片数字。切回有授权的角色可看到 91 条工业记录、2 栋建筑和 1 条提取周期。撤销后再次清空，不产生新请求。 |

上次失败或取消时，库存页和资产定位保留本地记录用于核对。同步时间指上次保存该库存的时间。多归属的时间仅统计有时间记录的归属。单独查询各归属可以核对具体时间。军团缺少实际职位、账号过期及重新授权后的线上响应仍需在具备相应权限的环境下核验。

# 3.7.8 R1 工业成本复算

以下为临时数据库中的固定样例，全部金额以 ISK 计。指数、单价和税率均为测试输入。真实游戏账单仍需单独核对。

## 蓝图、生产规划与采购

测试 BlueprintCostReconcilesWithProcurementAndDisclosesRepricing 使用 3 流程，每流程消耗 10 单位原料、产出 2 件。材料效率 10%，原料调整价 100，卖一价 6。全单需要 27 单位，产出 6 件。未减免的计费基数 EIV 为 30 × 100 = 3,000。

| 费用 | 星系 30000142 | 星系 30002187 |
| --- | ---: | ---: |
| 星系费用 | 4% 得 120 | 6% 减免 25% 得 135 |
| 设施税 1.25% | 37.50 | 37.50 |
| SCC 4% | 120 | 120 |
| Alpha 0.25% | 7.50 | 7.50 |
| 安装费合计 | 285 | 300 |
| 材料按单价估算 | 162 | 162 |
| 单件成本 | 447 ÷ 6 = 74.50 | 462 ÷ 6 = 77.00 |

生产规划按设置重新计算，启用星系费用时使用吉他指数。蓝图页临时指定的星系、星系费用减免和手填税率不随计划传递。

在第一列条件下，库存抵扣 7 单位，按 6 计价，价值 42。剩余 20 单位需采购，前 10 单位单价 6，其余单价 8。

- 卖一估算为 20 × 6 = 120。逐档采购为 10 × 6 + 10 × 8 = 140。整单预算按最高所需档位计算，为 20 × 8 = 160。
- 运费为 5 时，现金需求为 160 + 285 + 5 = 450。总投入为 450 + 42 = 492。单件成本为 492 ÷ 6 = 82。
- 两种单件成本相差 7.50，其中采购预算比卖一估算多 40，另有运费 5，合计 45 分摊至 6 件。批次含多个不同成品或无法确认总投入时不显示统一单件成本。

## 发明费用与预览

InventionCostShowsRoundedComponentsAcrossSystemsAndPreview 使用目标 EIV 400,600，计费基数 JCB 为 8,012。建筑减免为零，耗材为 20。发明按各项金额分别取整后相加。

| 星系指数 | 星系费 | 设施税 1.25% | SCC 4% | Alpha 0.25% | 安装费 | 加耗材后单次合计 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 4% | 320 | 100 | 320 | 20 | 760 | 780 |
| 6% | 481 | 100 | 320 | 20 | 921 | 941 |

输入含税预览 701 时，单次合计为 701 + 20 = 721。切换星系时清除旧预览。源蓝图和解码器不计入该栏，解码器另在方案表中计价。ME / TE 研究沿用独立 SCC 默认值 2%，可手工填写。

## 费用变更

ProfitRankingRepricesOnFacilityTaxChange 使用单流程，EIV 为 1,000，材料为 60。把设施税从 1.25% 改成 2.25%，其他条件不变。重新进入排行，总成本应从 155 变为 165，合同分析同步显示新的税率。

# 3.7.7 R1 市场回归

使用隔离的临时数据库、模拟响应和桌面主窗口的任务队列。

1. 写入过期的非空历史。只读本地时提示过期。自动更新收到损坏的数据时保留原记录，下一次请求成功后显示新成交量。再次查询复用缓存，手动刷新和未来时间戳都触发请求。
2. 同一目的星域排队 4 项。等待期间另一个任务确认 1 项没有成交，点击「取消当前」应提示仍需 3 项，且未发出下载请求。
3. 再次扫描，在等待期间写入 1 份有效成交历史、1 份确认无成交的历史。第三项仅起点有历史。放行后只请求第三项，前两项显示为复用。第三项若失败，仅重试这一项，检查表中日均量。
4. 写入时间在未来的公开行情，确认本地有提示，正常读取重新请求。切换角色后验证玩家建筑名称和站内订单可见范围，撤权后不沿用受限缓存。
5. 保留 5,749 项中断后重开数据库续传、即时成交筛选、后台补齐及 4-HWWF 单站方向切换测试。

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
