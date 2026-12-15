## 未知伤亡音乐盒 v1.3.8

本版适配 **Casualties Unknown V1.1.0**，并修掉一批加载音乐时序 / 液体判定 / 随机池的问题。

### 兼容：Casualties Unknown V1.1.0

- 对照 V1.0.2 与 V1.1.0 的 `Assembly-CSharp.dll`：本模组依赖的补丁目标与反射成员签名**全部未变**（MusicManager、MP3Menu、PreRunScript.Update/StartRun/SelectCharacter、WorldGeneration.Awake/RegenerateWorld、PlayerCamera.Update、Settings/SettingsMenu、Sound.Play 9 参重载等）。
- 用 V1.1.0 程序集重新编译全部源码通过（0 错误）。
- `build.ps1` 自动查找 `D:\Application\*\Casualties Unknown V*` 并取版本号最高的目录。

### 新增：音乐盒探针

启动时、切换音乐盒时、每 3 分钟各打一行：

```
[探针] 音乐盒@定时：配置="理由-Rad Cat" 运行时="理由-Rad Cat" 磁盘存在=True | 事件 11/11 | 当前事件=InMap 引擎声部=1
```

一眼确认「配置里选的是哪个 / 运行时用的是哪个 / 文件夹在不在 / 哪些事件缺文件」。

### 修复：进入地图音乐（in_map）播两次

加载界面关闭时会把 `_inMapTaken[d]` 清掉以「允许这一层播一次 in_map」；但如果 `PlayLayerSong` 比加载界面关得早、已经把 `in_map` 播过了，清标记会让状态机 12 秒后再播一遍（第 10 层实际复现）。

- 加载界面关闭时，若 6 秒内刚播过 `in_map` → **保留标记**，并打印 `加载界面已关闭：本层进入地图音乐刚播过，保留标记`；
- 状态机 in_map 兜底再加一道：8 秒内播过 `in_map` 就不再播。

### 修复：同一趟下降连播两首加载音乐

`RegenerateWorld` 回调时读到的是旧层 `biomeDepth`，层变化检测读到新层，按 depth 去重失效 → 一趟下降播了 `waiting_map_4` 又播 `waiting_map_3`。

- 去重改成「一趟加载只播一次」的状态位：新的加载界面出现（上升沿）才重置，30 秒超时兜底。

### 修复：in_map 播放期间 skipplayer 跳层，新一层没有加载音乐

上一版加的「`in_map` 后 6 秒保护期」会挡住紧接其后的新一趟加载音乐。

- 加载界面**上升沿**时清掉 `_inMapPlayedAt` 与 `_inMapTaken`：加载界面重新出现 = 全新一趟，正常播 waiting / in_map；
- 进图后由 `RegenerateWorld` / 层变化补播的场景没有上升沿，防补播规则仍然有效。

### 修复：液体音乐

- **只泡到身体也算**：原来只看 `Body.inWater`（只有头浸没才是 true）。现在改用流体网格 `FluidManager.GetLiquid(世界坐标)` 判定（身体中心 + 脚下一小段），但：
- **第 7 层多雨环境不再误触发**：之前用「`wetness` 在上涨」判断，下雨会一直涨 `wetness` 导致音乐一直响；现在查的是流体网格，雨水不会误判；
- 离开液体后保留 **2.5 秒余音**（之前是立刻断或拖 10 秒以上）；
- 溺水伤害不再被算成“刚受伤”顶 8 秒窗口。

### 调整：加载音乐随机池

原来的「不放回抽签袋」在池子只有 3 首时一轮必然 2/3/4 各一次，听感像固定顺序循环。改为**真随机 + 最近不重复**：排除最近刚放过的（池子 ≥4 首排除最近 2 首，≤3 首排除最近 1 首）。

### 附件

- `..._v1.3.8_noaudio.zip`：程序本体（不含音频）
- `..._v1.3.8_musicpacks_part1..part6.zip`：22+1 个音乐盒

> 所有音乐包内容均从 B 站搜集，仅供学习参考。

本内容（包含代码本体）含 AI 生成。
