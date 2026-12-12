## 未知伤亡音乐盒 v1.3.7

本版主要修「某一层之后全游戏没声音」和「MP3 播放器期间原版音乐压不住」。

### 修复：某一层之后所有音乐彻底静音（含原版与 MP3 播放器）

日志证据：出问题的时段里只有 `[DIAG] drone 列表`（来自 `MusicManager.Update`），状态机一条日志都没有——说明 `Poll()` 整个没在跑；如果那段时间是从暂停界面开始的，`MutePauseSources()` 打上的 `mute = true` 就再也没人解除，于是音乐盒、原版音乐、MP3 播放器一起哑掉。

三道保险：

1. **兜底驱动**：`MusicManager.Update` 后置补丁末尾也调用一次 `Tick()`（内部按 `frameCount` 去重，不会双跑）。即使 `PreRunScript.Update` / `PlayerCamera.Update` 都不执行，状态机也不会停摆。
2. **宿主自愈**：`Poll()` 开头先 `EnsureHost()`；`Library` 丢失时自动重建。之前 `Engine == null` 就直接 return，永远回不来。
3. **暂停看门狗**：`_pauseActive` 超过 2 秒没有心跳就强制 `EndSuspend()` + `ClearPauseSources()`，把残留的 `mute = true` 解除。同时 `MutePauseSources()` 也挂到 `MusicManager.Update` 上，不再只依赖 `PlayerCamera.Update`。

日志关键字：`暂停状态残留已超过 2 秒，强制解除（恢复被压制的音源）`、`[DIAG] 状态机无法运行：Engine=… Library=…`。

### 修复：用 MP3 播放器时原版中场音乐压不住

`DuckVanillaDrones()` 原来第一行是「没有本模组事件音乐就直接 return」，而 MP3 播放时我们主动清空了 `_currentEvent`，于是整条 `droneSources` 音乐层无人管理。

- 触发条件放宽为「本模组事件音乐在播 **或** MP3 播放器占用中」；
- 主音源兜底淡出也加上 `Mp3Busy` 条件，MP3 期间冒出来的原版层曲/中场曲照淡；
- MP3 道具判定增加 `volume > 0.001` 要求（避免道具待机时 `isPlaying=true` 但静音，导致整个模组永久让位）；
- 新增 `[DIAG] MP3 让位中：菜单曲目=… 道具音源=…`（每 60 秒），便于排查「没音乐是不是被 MP3 让位卡住」。

### 修复：进图之后又补播一次加载音乐

`RegenerateWorld` 的回调发生在世界生成结束之后，那时 `biomeDepth` 已变成新层，与加载界面那次读到的旧层对不上，去重失效。

- `ShouldSkipWaiting()` 新增一条：**6 秒内已经播过 `in_map` 就跳过加载音乐**（一趟下降的加载音乐必定在进图之前）。

> 注：连续快速跳层/传送时仍可能看到「进图音乐 → 加载音乐 → 层变化」的交错，属于 `biomeDepth` 滞后的边角情况，正常逐层下降不会出现；彻底修需要改用 `RegenCount` 计数，留待后续。

### 已确认正常的部分

- drone 列表全程 20 条 `play=False vol=0.00`，原版音乐层压制正常；
- 本模组 0 条 Error / 0 条 Warning（这局选中的音乐盒文件齐全）。

### 附件

- `..._v1.3.7_noaudio.zip`：程序本体（不含音频）
- `..._v1.3.7_musicpacks_part1..part6.zip`：22 个音乐盒

> 所有音乐包内容均从 B 站搜集，仅供学习参考。

本内容（包含代码本体）含 AI 生成。
