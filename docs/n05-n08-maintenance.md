# N05–N08 后续维护（2026-10-25）

用户暂时无法实测[选歌调度修正版](import-song-select-responsiveness.md)，授权先处理
其他工作。本轮不启动客户端、不替换已安装的 07DDE71D…，以合成夹具和临时数据库
完成实现验证；选歌卡顿和完整音频听感/设备矩阵保留待验收。

## N05：可取消且有并发边界的共享索引

审查风险已用可阻塞夹具复现：四个不同源均能在释放屏障前启动，超过两个实际索引的
断言失败。失败记录为 `.artifacts/n05-maintenance-20261025/results/baseline-unbounded-indexing.trx`。
该夹具只读合成临时文件，观察启动数量，不是耗时 benchmark 或真实卡顿复现。

复核修正原报告的一点描述：当前 OMC lazy 索引已经只读取推进加密状态所需的单字节，
并不读取整段 WAV。多源索引仍有自己的文件/条目工作，不受四路原生采样准备约束。

`OjmArchiveCache` 保持内容/文件快照和 LRU 政策，使用同一条目的共享完成任务；默认
最多两路实际索引，等待许可使用 .NET SemaphoreSlim.WaitAsync，不占用额外等待线程。
原生 ThreadedTaskScheduler 提供线程数上限，但不能直接移除已取消的排队 Task，也
不拥有每源共享任务的消费者生命周期；因此这里只补消费者计数、异步许可与取消，
不新增线程池或改写原生音频调度器。

- 同一有效缓存条目的消费者共用索引；一个取消只结束自己的等待。
- 最后一个等待者离开时，移除该代缓存并取消其索引；排队工作不再进入 loader。
- 失败或取消的旧代只能移除自身，不能删除已经建立的替代条目。
- 已完成的索引与 lazy 载荷不依赖索引令牌；取消旧包装器不让已加载声音失效。
- 缓存淘汰只撤下缓存所有权，仍有消费者的索引继续受并发限制运行。

Formats 的内部 ReadLazy 接口增加取消接缝，在打开前、各条目之间及索引完成前检查，
原有公开接口保持；同步系统文件读取本身仍不能被即时中断。令牌不传入延迟采样
载荷，源失效、字节预算、加密和缺失采样语义保持。

外部谱面资源拥有可取消等待；没有皮肤时，包装器淘汰直接释放该资源。有皮肤时交给
既有音频播放租约生命周期，等最后一个预览/游玩租约释放后才取消，避免淘汰破坏仍
在播放的消费者。采样/Track 解码仍走原生存储与既有四路准备，BG/KS 音量政策保持。

两路限制针对默认共享缓存的索引，不是全进程内存预算。排队请求的总数仍取决于活跃
消费者；取消会移除弃用等待，不因曲库总量拒绝合法源。包装器生命周期取消没有扩展
成新的全客户端退出钩子，系统同步 I/O 的退出时延与真实快速选歌仍待实机观察。

## N06：清理确认无生产用途的入口

删除无调用的 `RequiresLegacyEncodingMigration`，保留当前编码推断与迁移标记读取。
旧 O2Jam 星数标签生成移入测试夹具，生产保留读取兼容；去掉仅测试使用的
GetO2JamStars 和 CalculatePreprocessed，测试改用真实 ResolveLevel / CalculateAttributes。
移除无赋值的 AutomaticallyPlayKeySounds 和相关默认 false 分支，保留预览、回放
补播和独立 GameplayAutomatic 音频政策测试；没有注册新 Mod 或改变保存枚举。

## N07：难度缓存职责收敛

`O2JamRealmDifficultyCacheStore` 接管已提交源读取、身份复核、缓存校验及批次写入，
提交后继续通过同一个通知队列发布 detached 快照。具体文件预留、guard、模型迁移和
恢复仍由 LibraryWriter 编排，原有难度存储接口保留为真实调用者的适配接缝。
共享的集合所有者与文件 Hash 判定收敛到具体身份辅助类，没有复制验证条件或引入
Repository/UnitOfWork 框架。Writer 从 1,124 行降至 998 行仅是附带结果，不作为验收。

这是首轮职责拆分；元数据投影与历史迁移仍在 Writer 中，N07 的进一步分离保持后续
维护事项，不将此次改动描述成完整存储抽象或所有结构债已清零。

## N08 / N09：现状、历史与宿主依赖

索引页改为记录当前源码、已安装版和待验收项，逐轮安装/耗时保留在专项历史记录。
OJN 契约已有的 R06 安装状态继续保留；本轮候选不覆盖尚未实测的 07DDE71D…。

实际包/宿主仍有 AutoMapper 13.0.1 与 ImageSharp 3.1.11。仅复核三条维护者主公告：
[AutoMapper 递归](https://github.com/LuckyPennySoftware/AutoMapper/security/advisories/GHSA-rvv3-g6hj-g44x)
列出 15.1.1 / 16.1.1 修复；
[ICC](https://github.com/SixLabors/ImageSharp/security/advisories/GHSA-gwg2-r3hj-4w44) 与
[BigTIFF](https://github.com/SixLabors/ImageSharp/security/advisories/GHSA-wmxv-xphr-5c9g)
列出 ImageSharp v3 的 3.2.0 / v4 的 4.1.2 修复。已校正文档遗漏的 v3 分支。
当前版本落入公告范围不等于本项目已经复现具体触发链；未运行攻击样本或完成全依赖
在线扫描。N09 仍需匹配宿主升级及兼容验收，未改只读参考仓库或独立替换共享 DLL。

## 验证与交付

最终使用明确 filter 分进程验证，失败/跳过均为零：

| 组 | 通过 |
|---|---:|
| 宿主缓存、音频准备/音量、预览/回放补播、导入与难度消费者 | 527 |
| 临时 Realm 迁移、恢复与两事务保护 | 198 |
| 正式 Replay / Writer / 等级显示 | 114 |
| 独立 Formats | 261 |
| 架构检查器 | 15 |
| 合计 | **1,115** |

包括 13 项新索引取消/共享/租约及 Formats 用例。三个源码边界与 207 份生产源码语义
检查通过，编译错误、依赖违规、过期例外零；六条精确例外与两个跨层 partial 保持。
前期 236 项聚焦通过不重复计数；基线并发断言失败用于复现风险，不计为通过。
首次索引组另有七项夹具使用精确异常类型断言，拒绝了合法的派生 TaskCanceledException；
调整为接受取消基类后通过，初始结果保留于 `results/history/`。

正式 Release 排除测试桥与可选同步诊断，PE 元数据确认没有 TestSupport/TestBridge。
354 份源码摘要复核，交付、构建与最终测试用 ruleset DLL 摘要一致。候选为
`.artifacts/n05-maintenance-20261025/delivery/osu.Game.Rulesets.O2Lazer.dll`，
3,661,312 字节，SHA-256
`6CC78F42F0CD8543B902B663A4CEE511828A490FCAF08B435F6472949B78AED9`。
同目录清单记录 `Installed=false`，测试/源码/架构/依赖复核证据在同一根目录。

本轮没有运行 benchmark、读取真实谱面库样本、通过 Realm 打开客户端原库或启动
客户端。再次核对已安装 DLL 仍为 07DDE71D…，没有替换、备份恢复或修改其数据库。
工作门和选歌修正包含在候选源码中，选歌实机验收仍使用已安装版本单独追踪。
