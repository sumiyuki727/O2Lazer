# O2Lazer 1.0.0

**Final release for archival and offline development. Do not load the DLL in a client you use with an osu! account.** O2Lazer uses reflection and Harmony for chart loading, local score and replay handling, and song select. On 10 July 2026, peppy said that reflection in a custom ruleset is prohibited and may lead to account restrictions. These dependencies are why we are ending maintenance. Future client compatibility and security fixes are outside the scope of this final release. [Peppy's reply on the osu! forum](https://osu.ppy.sh/community/forums/posts/10246901).

**这是最后一个版本，供归档与离线开发使用。请勿在用于登录 osu! 账号的客户端加载。** O2Lazer 使用反射和 Harmony 接入宿主。peppy 已明确提醒，在规则集中使用反射可能导致账号受限。由于谱面与回放等功能依赖这些机制，项目决定停止维护。[中文公告](https://github.com/sumiyuki727/O2Lazer/blob/1.0.0/README.zh-CN.md)

## Compatibility

The reference is the official Windows **2026.1117.0-lazer** release at commit `078f5a226368e62fd2974f8eb167303b41d71cab`. Game, Mania and Framework are all assembly version `2026.1117.0.0`. The Windows full package SHA-256 is `e0f0cc9ccf13a72f7220dc0b7252997e9a46b5d9c3509d5903d23b8bc98fa824`. [Upstream release and binaries](https://github.com/ppy/osu/releases/tag/2026.1117.0-lazer).

- Local O2Jam result statistics follow the host's new score-display extension. Saved skins can still load legacy HUD components. The skin editor's new placement and selection permissions keep these retired components out of its toolbox.
- Since test3, library refresh can reconnect local scores after clearing and re-importing charts. Import file checks, queries and difficulty work have also been revised. Chart IDs, replay schema v5 and the ruleset assembly identity remain compatible.
- Sparse measures use the visible bar-line window without imposing a total measure limit. OJM indexing shares work between consumers and bounds concurrent indexing. Playback leases protect audio in use.

## Verification and limits

The release checks cover 2,117 filtered cases on the matched host and standalone modules. They cover 1,449 routine host cases, 198 library migration and recovery cases, 73 replay imports, 8 legacy settings cases, 261 format cases, 113 core cases and 15 architecture checker cases. The host tests include installation of all 26 compatibility patches. Benchmarks are excluded.

The release checks cover 2,117 filtered cases on the matched host and standalone modules. They cover 1,449 routine host cases, 198 library migration and recovery cases, 73 replay imports, 8 legacy settings cases, 261 format cases, 113 core cases and 15 architecture checker cases. The host tests include installation of all 26 compatibility patches. Benchmarks are excluded.

Real-device audio, gameplay and song-select responsiveness during a full library import have not been verified on this host. The matched host still includes AutoMapper 13.0.1 and ImageSharp 3.1.11 for which NuGet reports security advisories. Back up the entire lazer data directory with the client closed, and keep the external O2Jam library separately.

For an isolated offline development installation, verify `osu.Game.Rulesets.O2Lazer.dll` against the attached `SHA256SUMS.txt`. With the client closed, place only that DLL in its data directory's `rulesets` folder. To remove it, close the client and move the DLL out of that folder. The local test bridge and optional sync diagnostics are disabled in this build.
