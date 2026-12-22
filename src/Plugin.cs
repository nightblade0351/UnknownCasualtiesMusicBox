using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace UCMB
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInDependency(CUCoreGuid, BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class MusicBoxPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.everywhere.unknowncasualties.musicbox";
        public const string PluginName = "UnknownCasualtiesMusicBox";
        public const string PluginVersion = "1.3.9";
        public const string CUCoreGuid = "net.cucorelib";

        internal const string ModIdPrefix = "ucmb.";
        internal const string DataFolderName = PluginName;

        /// <summary>
        /// 加载地图音乐「第二层及以后」随机池的上限编号：waiting_map_2 … waiting_map_12。
        /// 文件名里不再叠段号，靠这里的编号区分不同曲目。
        /// </summary>
        internal const int WaitingPoolMax = 12;

        internal static MusicBoxPlugin Instance;

        private ConfigFile _cfg;
        private ConfigEntry<string> _cfgBox;
        private readonly Dictionary<MusicEvent, ConfigEntry<int>> _cfgVolume =
            new Dictionary<MusicEvent, ConfigEntry<int>>();

        internal BoxLibrary Library;
        internal AudioEngine Engine;
        internal MusicBoxHost Host;

        private Harmony _harmony;

        /// <summary>设置变更后置位，下一帧强制重播当前场景音乐（即时生效，无需重启）。</summary>
        internal bool ForceRetrigger;

        /// <summary>Settings.ApplyAll 执行期间为 true：批量应用并不代表用户操作，不应回写配置。</summary>
        internal static bool InApplyAll;

        /// <summary>Settings.LoadSettings 执行期间为 true：加载期间的值来自磁盘，不是用户操作。</summary>
        internal static bool InLoadSettings;

        // ---- 运行时值 ----
        private string _box;
        private readonly Dictionary<MusicEvent, int> _volumes = new Dictionary<MusicEvent, int>();

        private MusicEvent? _currentEvent;
        private bool _currentIsOneShot;

        // ---- 状态去抖 ----
        private MusicEvent? _stableDesired;
        private MusicEvent? _desiredCandidate;
        private float _desiredCandidateSince;

        /// <summary>
        /// 把原始判定结果稳定化：新状态需要持续一小段时间才被采纳；
        /// 退出（回到 null）需要更久，避免“淡出还没结束又重新播放”。
        /// </summary>
        private MusicEvent? Stabilize(MusicEvent? raw)
        {
            if (raw == _stableDesired)
            {
                _desiredCandidate = null;
                return _stableDesired;
            }
            if (raw != _desiredCandidate)
            {
                _desiredCandidate = raw;
                _desiredCandidateSince = Time.unscaledTime;
                return _stableDesired;
            }
            // 进入：0.35 秒；退出：1.2 秒（比 3 秒淡出短，但足以滤掉单帧抖动）
            float need = raw.HasValue ? 0.25f : 1.2f;
            if (Time.unscaledTime - _desiredCandidateSince < need) return _stableDesired;
            _stableDesired = raw;
            _desiredCandidate = null;
            return _stableDesired;
        }

        private float _nextVolumeRefresh;
        private float _nextSettingsPoll;
        private float _inApplyAllSince;
        private float _lastUiApplyAt = -999f;
        private MusicEvent _lastOneShotEvent;
        private string _lastOneShotFile;
        private float _lastOneShotAt = -999f;

        internal static void NoteApplyAllStart()
        {
            InApplyAll = true;
            MusicBoxPlugin p = Instance;
            if (p != null) p._inApplyAllSince = Time.unscaledTime;
        }
        /// <summary>设置系统对账完成的时刻；此前不做 UI 轮询，避免用未对账的旧值覆盖 cfg。</summary>
        private float _settingsSyncedAt = float.MaxValue;

        internal void MarkSettingsSynced()
        {
            _settingsSyncedAt = Time.unscaledTime + 0.3f;
        }

        private bool _applyingSettings;

        /// <summary>关闭设置页前做最后一次 UI → 配置同步，确保快速操作不丢失。</summary>
        internal void FlushSettingsFromUi()
        {
            if (_applyingSettings) return;
            // 刚通过控件操作生效过（apply 已经写进运行时与配置），不要再用可能过期的实例覆盖
            if (Time.unscaledTime - _lastUiApplyAt < 1.5f) return;
            _applyingSettings = true;
            try
            {
                // 只用“被 UI 绑定的那一组实例”，避免 Find 到另一份幽灵实例后把值改回去
                SettingDropdown sd = SettingsUi.LiveBox;
                if (sd != null && Library != null && sd.choices != null && sd.choices.Length > 0)
                {
                    string wanted = Library.BoxAtChoiceIndex(Mathf.Clamp(sd.value, 0, sd.choices.Length - 1));
                    if (!string.Equals(wanted, _box, StringComparison.Ordinal))
                    {
                        Log.Info("[UI] 关闭设置页时补应用：音乐盒 " + (wanted ?? "游戏默认"));
                        SetMusicBox(wanted, true);
                    }
                }
                for (int i = 0; i < EventDef.All.Length; i++)
                {
                    MusicEvent ev = EventDef.All[i].Id;
                    SettingFloat sf = SettingsUi.LiveVolume(ev);
                    if (sf == null) continue;
                    int ui = ClampVolume(Mathf.RoundToInt(sf.value));
                    if (ui != VolumeOf(ev)) SetVolumePercent(ev, ui, true);
                }
            }
            catch (Exception ex) { Log.Error("保存设置页改动失败：", ex); }
            finally { _applyingSettings = false; }
        }

        // ---------------------------------------------------------------
        // 设置控件即时生效（由 Setting.apply 回调驱动，等价于原版设置项的响应路径）
        // ---------------------------------------------------------------
        /// <summary>
        /// 用户点选音乐盒。uiIndex 来自**被点击的那个 SettingDropdown 自身**，
        /// 不再回头 Find 列表（列表可能在 LoadSettings 后被替换，Find 会拿到另一份实例）。
        /// </summary>
        internal void ApplyBoxFromUi(int uiIndex)
        {
            if (_applyingSettings) return;
            if (!UserInteractionAllowed("音乐盒")) return;
            _lastUiApplyAt = Time.unscaledTime;
            _applyingSettings = true;
            try
            {
                if (Library == null)
                {
                    Log.Warn("[UI] 应用音乐盒失败：Library 未初始化");
                    return;
                }
                if (uiIndex < 0 || uiIndex > Library.Boxes.Count)
                {
                    Log.Warn("[UI] 音乐盒下拉索引越界：" + uiIndex + "（共 " + (Library.Boxes.Count + 1) + " 项），已忽略");
                    return;
                }
                string wanted = Library.BoxAtChoiceIndex(uiIndex);
                Log.Info("[UI] 下拉索引 " + uiIndex + " -> " + (wanted ?? "游戏默认")
                    + "（切换前=" + (_box ?? "游戏默认") + "）");
                SetMusicBox(wanted, true);
                Log.Info("[UI] 切换后运行时=" + (_box ?? "游戏默认"));
            }
            catch (Exception ex) { Log.Error("应用音乐盒选择失败：", ex); }
            finally { _applyingSettings = false; }
        }

        internal void ApplyVolumeFromUi(MusicEvent ev, float uiValue)
        {
            if (_applyingSettings) return;
            if (!UserInteractionAllowed("音量")) return;
            _lastUiApplyAt = Time.unscaledTime;
            _applyingSettings = true;
            try
            {
                int pct = ClampVolume(Mathf.RoundToInt(uiValue));
                SetVolumePercent(ev, pct, true);
                Log.Info("[UI] 音量 " + ev + " -> " + pct + "%（运行时=" + VolumeOf(ev) + "%）");
            }
            catch (Exception ex) { Log.Error("应用事件音量失败：", ex); }
            finally { _applyingSettings = false; }
        }

        /// <summary>
        /// 判断这次 apply 是否真的来自用户操作：启动加载、批量应用、刚完成配置对账
        /// 这几个阶段里控件值并不代表用户选择，必须忽略，否则会出现音乐盒选择反复跳变。
        /// </summary>
        private bool UserInteractionAllowed(string what)
        {
            if (InApplyAll || InLoadSettings)
            {
                Log.Info("[UI] 忽略 " + what + " 变更：批量应用/加载中（InApplyAll="
                    + InApplyAll + " InLoadSettings=" + InLoadSettings + "）");
                return false;
            }
            if (SettingsMenu.instance == null)
            {
                Log.Info("[UI] 忽略 " + what + " 变更：设置页未打开");
                return false;
            }
            return true;
        }

        /// <summary>
        /// 从 Setting 对象反向同步到运行值与配置（用于“重置为默认”等由游戏本体发起的批量变更）。
        /// </summary>
        internal void SyncFromSettings()
        {
            if (_applyingSettings) return;
            _applyingSettings = true;
            try
            {
                SettingDropdown sd = SettingsUi.FindBoxSetting();
                if (sd != null && Library != null)
                {
                    int idx = Mathf.Clamp(sd.value, 0, sd.choices.Length - 1);
                    SetMusicBox(Library.BoxAtChoiceIndex(idx), true);
                }
                for (int i = 0; i < EventDef.All.Length; i++)
                {
                    MusicEvent ev = EventDef.All[i].Id;
                    SettingFloat sf = SettingsUi.FindVolumeSetting(ev);
                    if (sf == null) continue;
                    SetVolumePercent(ev, ClampVolume(Mathf.RoundToInt(sf.value)), true);
                }
            }
            catch (Exception ex) { Log.Error("从设置项反向同步失败：", ex); }
            finally { _applyingSettings = false; }
        }

        internal float LastDamageTime = -999f;
        internal bool Mp3Active;
        private float _mp3ActiveAt;

        /// <summary>MP3 播放器当前正在放的那首歌（用于认出“原版音乐源上放的是玩家的歌”）。</summary>
        internal AudioClip Mp3Clip;

        internal void MarkMp3Active(bool active)
        {
            Mp3Active = active;
            if (active) _mp3ActiveAt = Time.unscaledTime;
        }

        /// <summary>
        /// MP3 播放器开始播放：本模组整体让位。
        /// 玩家的歌是走 MusicManager.PlaySong 播在原版音乐源上的，之前会被
        /// “接管时淡出原版音乐 / 暂停时压长音源”当成原版 BGM 处理掉，
        /// 结果就是按暂停后歌被我们顶掉、暂停结束后也回不来。
        /// </summary>
        internal void BeginMp3Request()
        {
            try
            {
                Mp3RequestAt = Time.unscaledTime;
                MarkMp3Active(true);
                if (Engine != null) Engine.FadeOutAll(null);
                _currentEvent = null;
                _currentIsOneShot = false;
            }
            catch (Exception ex) { Log.Warn("处理 MP3 播放让位失败：" + ex.Message); }
        }

        /// <summary>
        /// PlaySong 已经执行完：直接把“原版音乐源上真正的那个 clip”当作玩家的歌。
        /// 不依赖 MP3Menu.clips[dropdown.value] 的下标（那个索引和下拉列表未必一一对应，
        /// 之前就是因此认错歌，导致让位失效、音乐盒音乐盖到玩家自己的歌上）。
        /// </summary>
        internal void AdoptMp3Clip()
        {
            try
            {
                AudioSource src = VanillaMusicSource();
                if (src == null || src.clip == null) return;
                Mp3Clip = src.clip;
                _mp3AdoptAt = Time.unscaledTime;
                MarkMp3Active(true);
                Log.Info("MP3 播放器开始播放：" + Mp3Clip.name + "（音乐盒让位）");
            }
            catch (Exception ex) { Log.Warn("识别 MP3 曲目失败：" + ex.Message); }
        }

        /// <summary>MP3Menu.Play 触发的时刻（用来区分“Play 内部调用的 Exit”和“玩家真的关掉播放器”）。</summary>
        internal float Mp3RequestAt = -999f;

        /// <summary>原版音乐源上当前放的这首歌是否就是 MP3 播放器的歌。</summary>
        internal bool Mp3OwnsVanillaSource()
        {
            try
            {
                if (!Mp3Busy) return false;
                AudioSource src = VanillaMusicSource();
                if (src == null || Mp3Clip == null) return false;
                return src.clip == Mp3Clip;
            }
            catch { return false; }
        }

        private bool _mp3WasPaused;
        private float _mp3ResumeTime;
        private float _mp3EndedSince = -1f;
        private float _mp3AdoptAt;
        private float _mp3PauseStart;

        /// <summary>
        /// 暂停 / 继续游戏时保住玩家的 MP3 歌曲。
        ///
        /// 原版暂停会把音乐源停掉（或者被我们的压制逻辑压掉），而恢复后没有任何代码
        /// 会把它重新 Play 起来——表现就是“点继续游戏后歌没了”。
        /// 这里在暂停瞬间记住播放进度，解除暂停时如果发现音源停了就接着放。
        ///
        /// 同时负责“歌播完了就交还控制权”：歌一旦自然结束（音源停了且已经放到末尾，
        /// 或原版把 clip 清空了），立刻清掉 MP3 占用状态。
        /// 否则 Mp3Busy 会一直为 true（最长 20 分钟），暂停音乐、战斗音乐全都放不出来。
        /// </summary>
        private void UpdateMp3KeepAlive()
        {
            try
            {
                bool paused = IsPaused();
                AudioSource src = VanillaMusicSource();
                if (Mp3Clip == null)
                {
                    // 不是原版 MP3 菜单，而是联机模组的播放器道具：只管别让它被暂停弄没声
                    KeepItemMp3Alive(paused);
                    _mp3WasPaused = paused;
                    return;
                }
                if (src == null) { _mp3WasPaused = paused; return; }

                if (paused && !_mp3WasPaused)
                {
                    _mp3ResumeTime = src.clip == Mp3Clip ? src.time : 0f;
                    _mp3PauseStart = Time.unscaledTime;
                    _mp3WasPaused = true;
                    return;                       // 暂停期间不做“播完”判定
                }
                if (paused) { _mp3WasPaused = true; return; }

                if (_mp3WasPaused)
                {
                    _mp3WasPaused = false;
                    // 暂停的时间不算进“播放时长”，否则暂停久了会被误判成播完
                    _mp3AdoptAt += Mathf.Max(0f, Time.unscaledTime - _mp3PauseStart);
                    float len0 = Mp3Clip.length;
                    // 暂停期间歌已经放到结尾：直接交还控制权，不要从头再放一遍
                    if (_mp3ResumeTime >= len0 - 1.5f)
                    {
                        FinishMp3("歌曲在暂停期间已经放完");
                        return;
                    }
                    if (!src.isPlaying)
                    {
                        if (src.clip != Mp3Clip) src.clip = Mp3Clip;
                        float len = Mp3Clip.length;
                        src.time = Mathf.Clamp(_mp3ResumeTime, 0f, Mathf.Max(0f, len - 0.05f));
                        src.Play();
                        Log.Info("继续游戏：恢复 MP3 播放器歌曲 " + Mp3Clip.name
                            + "（从 " + _mp3ResumeTime.ToString("F1") + "s 接着放）");
                    }
                    return;
                }

                // 没在暂停：判断歌是不是已经自然播完
                bool same = src.clip == Mp3Clip;
                if (src.isPlaying && same) { _mp3EndedSince = -1f; return; }

                // 兜底：有的曲子时长读取不准/自带淡出尾巴，按累计播放时长也收一次
                if (Time.unscaledTime - _mp3AdoptAt > Mp3Clip.length + 5f)
                {
                    FinishMp3("播放时长已超过曲目长度");
                    return;
                }

                bool finished = !same || src.time >= Mp3Clip.length - 0.75f;
                if (!finished) { _mp3EndedSince = -1f; return; }

                if (_mp3EndedSince < 0f) _mp3EndedSince = Time.unscaledTime;
                if (Time.unscaledTime - _mp3EndedSince < 0.5f) return;
                FinishMp3("歌曲已播放结束");
            }
            catch { }
        }

        /// <summary>
        /// 联机模组 MP3 播放器道具的“暂停不丢歌”保护：
        /// 暂停时记下位置，解除暂停后若音源被停掉就接着放。
        /// </summary>
        private void KeepItemMp3Alive(bool paused)
        {
            try
            {
                AudioSource s = _mp3ItemSource;
                if (s == null || s.clip == null) { _mp3ItemWasPlaying = false; return; }
                if (paused)
                {
                    _mp3ItemWasPlaying = s.isPlaying;
                    if (s.isPlaying) _mp3ItemResumeTime = s.time;
                    return;
                }
                if (!_mp3ItemWasPlaying) return;
                if (s.isPlaying) return;
                float len = s.clip.length;
                if (s.time <= 0.05f || s.time >= len - 1.0f) return;   // 已经播完/还没开始，别硬续
                s.Play();
                Log.Info("继续游戏：恢复联机模组 MP3 播放器道具的歌曲（从 "
                    + s.time.ToString("F1") + "s 接着放）");
            }
            catch { }
        }

        /// <summary>MP3 歌曲结束：清掉占用状态，把控制权交回音乐盒（下一帧 ForceRetrigger 会立刻接管）。</summary>
        private void FinishMp3(string reason)
        {
            if (!Mp3Active && Mp3Clip == null) return;
            Log.Info("MP3 播放器让位结束（" + reason + "）：音乐盒恢复接管");
            MarkMp3Active(false);
            Mp3Clip = null;
            _mp3EndedSince = -1f;
            _mp3WasPaused = false;
            ForceRetrigger = true;
        }

        /// <summary>
        /// MP3 播放器是否仍在占用。加 20 分钟上限：万一 Exit 没被调用（切场景、异常退出），
        /// 不能让它永久压制 in_map / waiting_map。
        /// </summary>
        internal bool Mp3Busy
        {
            get
            {
                if (Mp3Active && Time.unscaledTime - _mp3ActiveAt < 1200f) return true;
                // 联机模组的 MP3 播放器道具：音源挂在名为 "mp3play" 的 GameObject 上，
                // 不走原版 MP3Menu，必须单独探测（否则暂停音乐会把它顶掉）。
                return Mp3ItemPlaying();
            }
        }

        private AudioSource _mp3ItemSource;
        private float _mp3ItemScanAt;
        private float _mp3ItemResumeTime;
        private bool _mp3ItemWasPlaying;

        /// <summary>联机模组 MP3 播放器道具是否正在出声。</summary>
        internal bool Mp3ItemPlaying()
        {
            try
            {
                // 必须“真的在出声”才算占用：道具的音源可能一直 isPlaying 但音量为 0
                // （暂停中/待机），只按 isPlaying 判断会让整个模组永久让位 → 全游戏没音乐。
                if (_mp3ItemSource != null && _mp3ItemSource.isPlaying && _mp3ItemSource.volume > 0.001f)
                    return true;
                if (Time.unscaledTime < _mp3ItemScanAt) return false;
                // 0.15 秒扫一次：道具是暂停瞬间才刚开始放的，扫太慢会让 suspend 抢在前面响一下
                _mp3ItemScanAt = Time.unscaledTime + 0.15f;
                AudioSource[] all = UnityEngine.Object.FindObjectsOfType<AudioSource>();
                for (int i = 0; i < all.Length; i++)
                {
                    if (!IsMp3ItemSource(all[i])) continue;
                    if (!all[i].isPlaying) continue;
                    if (all[i].volume <= 0.001f) continue;      // 静音的不算在放
                    if (_mp3ItemSource != all[i])
                    {
                        _mp3ItemSource = all[i];
                        Log.Info("检测到联机模组的 MP3 播放器道具在播放（" + PathOf(all[i].transform)
                            + "）：音乐盒让位");
                    }
                    return true;
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>识别 MP3 播放器道具的音源：GameObject 名或 clip 名里带 mp3play。</summary>
        internal static bool IsMp3ItemSource(AudioSource s)
        {
            if (s == null || s.clip == null) return false;
            try
            {
                string n = s.gameObject != null ? s.gameObject.name : null;
                if (!string.IsNullOrEmpty(n) && n.IndexOf("mp3play", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                string c = s.clip.name;
                return !string.IsNullOrEmpty(c)
                    && c.IndexOf("mp3play", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }
        internal bool PatchingFailed;
        internal bool FallbackMuteMode;

        // ---- 原版音乐淡出（接管时不能硬 Stop，否则会出现“原版与音乐盒叠在一起/没有淡出”） ----
        private float _vanillaFadeLeft;

        internal bool VanillaFading { get { return _vanillaFadeLeft > 0f; } }

        internal void FadeOutVanillaMusic()
        {
            _vanillaFadeLeft = AudioEngine.FadeSeconds;
        }

        /// <summary>返回当前淡出比例（1→0）。归零表示应当真正停止原版音源。</summary>
        internal float StepVanillaFade()
        {
            if (_vanillaFadeLeft <= 0f) return 0f;
            _vanillaFadeLeft -= Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            float m = Mathf.Clamp01(_vanillaFadeLeft / AudioEngine.FadeSeconds);
            if (_vanillaFadeLeft <= 0f) _vanillaFadeLeft = 0f;
            return m;
        }

        private float _painSpikeUntil = -999f;
        private float _lastPain = -1f;
        private float _lastPainCheck;

        private readonly Dictionary<int, bool> _inMapTaken = new Dictionary<int, bool>();
        private float _inMapFailBackoff = -999f;

        /// <summary>
        /// 由 BepInEx 的 Manager 组件驱动（比自建 MonoBehaviour 的 Update 可靠：
        /// 之前宿主对象被创建但 Update 从未被 Unity 调用，导致状态机完全不运行）。
        /// </summary>
        private int _lastTickFrame = -1;

        /// <summary>
        /// 每帧驱动。由游戏自身的 MonoBehaviour（PreRunScript.Update / PlayerCamera.Update）
        /// 的 Harmony 后置补丁调用，而不是依赖自建 MonoBehaviour 的 Update ——
        /// 实测在本环境里自建组件的 Update 不会被调用，会导致状态机完全不运行。
        /// </summary>
        internal void Tick()
        {
            if (_lastTickFrame == Time.frameCount) return;
            _lastTickFrame = Time.frameCount;
            try
            {
                if (!_loggedPluginTick)
                {
                    _loggedPluginTick = true;
                    Log.Info("[DIAG] 状态机已接管驱动（source=" + _tickSource + "，Engine=" + (Engine != null) + "）");
                }
                if (Engine != null) Engine.Tick(Time.unscaledDeltaTime);
                if (Engine != null) Engine.Duck = ComputeDuckFactor();
                if (Engine != null) Engine.CutoffCap = InWorld() ? ComputeVanillaCutoff() : 0f;
                Poll();
                SettingsUi.Tick();
                Diag.Tick();
                MusicBoxSelector.Tick();
#if SELFTEST
                SelfTest.Tick(this);
#endif
            }
            catch (Exception ex) { Log.Error("Tick 异常：", ex); }
        }

        private static bool _loggedPluginTick;
        private static string _tickSource = "?";

        internal void TickFrom(string source)
        {
            _tickSource = source;
            Tick();
        }

        private void Awake()
        {
            Instance = this;
            Log.Source = Logger;
            Log.Info("正在加载 " + PluginName + " v" + PluginVersion + " …");
            for (int i = 0; i < EventDef.All.Length; i++) _volumes[EventDef.All[i].Id] = 100;

            try
            {
                SetupConfig();
                string dataRoot = Path.Combine(Path.Combine(Paths.PluginPath, DataFolderName), "data");
                Library = new BoxLibrary(dataRoot);
                Library.Refresh();
                ValidateSavedBox();
            }
            catch (Exception ex)
            {
                Log.Error("初始化 data/配置失败：", ex);
                if (Library == null) Library = new BoxLibrary(Paths.PluginPath);
            }

            EnsureHost();

            try
            {
                SettingsUi.EnsureInjected(this);
                SettingsUi.ReconcileFromCfg(this);
            }
            catch (Exception ex) { Log.Error("注入设置项失败（音乐功能仍可用）：", ex); }

            try
            {
                _harmony = new Harmony(PluginGuid);
                Patches.ApplyAll(_harmony);
            }
            catch (Exception ex)
            {
                PatchingFailed = true;
                FallbackMuteMode = true;
                Log.Error("Harmony 补丁应用失败，已切换到“音量压制”回退模式：", ex);
            }

            Log.Info("加载完成。data 目录：" + (Library == null ? "(未初始化)" : Library.Root));
            Log.Info("启动状态：cfg 音乐盒=“" + (_cfgBox == null ? "?" : _cfgBox.Value) + "”"
                + "，运行时音乐盒=“" + (_box ?? "游戏默认") + "”"
                + "，扫描到 " + (Library == null ? 0 : Library.Boxes.Count) + " 个音乐盒");
            ProbeMusicBox("启动");

#if SELFTEST
            try { SelfTest.Install(_harmony); }
            catch (Exception ex) { Log.Error("[SELFTEST] 安装自检钩子异常：", ex); }
#endif
        }

        // ===============================================================
        // 配置
        // ===============================================================
        private void SetupConfig()
        {
            _cfg = new ConfigFile(Path.Combine(Paths.ConfigPath, PluginGuid + ".cfg"), true);
            _cfgBox = _cfg.Bind("General", "MusicBox", string.Empty,
                "全局音乐盒：填写 data 下的音乐盒文件夹名称；留空表示“游戏默认”（不接管任何音乐）。");

            for (int i = 0; i < EventDef.All.Length; i++)
            {
                EventDef def = EventDef.All[i];
                _cfgVolume[def.Id] = _cfg.Bind("Volume", def.Key, 100,
                    "「" + def.Display + "」音量（0-100 整数百分比，1% 步进；0 表示静音但保留所选音乐盒）。");
                _volumes[def.Id] = ClampVolume(_cfgVolume[def.Id].Value);
            }

            MigrateLegacyConfig();
            _cfg.Save();
            _box = string.IsNullOrEmpty(_cfgBox.Value) || _cfgBox.Value == BoxLibrary.DefaultChoiceKey
                ? null : _cfgBox.Value;
        }

        /// <summary>清理 v1.0.0（每事件含 Selection）与 v1.1.0（单一 Volume）遗留键。</summary>
        private void MigrateLegacyConfig()
        {
            try
            {
                string migratedBox = null;
                bool migratedVolume = false;
                List<ConfigDefinition> dead = new List<ConfigDefinition>();

                foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> kv in _cfg)
                {
                    string section = kv.Key.Section;
                    string key = kv.Key.Key;
                    if (section == "General" && key == "Volume")
                    {
                        // v1.1.0 的全局音量 → 作为所有事件的初始音量
                        object v = kv.Value.BoxedValue;
                        if (v is int && (int)v != 100) migratedVolume = true;
                        dead.Add(kv.Key);
                        continue;
                    }
                    if (key != "Selection") continue;
                    string sel = kv.Value.BoxedValue as string;
                    if (migratedBox == null && !string.IsNullOrEmpty(sel)) migratedBox = sel;
                    dead.Add(kv.Key);
                }

                if (!string.IsNullOrEmpty(migratedBox) && string.IsNullOrEmpty(_cfgBox.Value))
                {
                    _cfgBox.Value = migratedBox;
                    Log.Info("已从旧版配置迁移音乐盒选择：" + migratedBox);
                }
                if (migratedVolume)
                {
                    for (int i = 0; i < EventDef.All.Length; i++) _volumes[EventDef.All[i].Id] = 100;
                    Log.Info("旧版全局音量已废弃，各事件音量重置为默认 100%。");
                }
                for (int i = 0; i < dead.Count; i++) _cfg.Remove(dead[i]);
                if (dead.Count > 0) Log.Info("已清理旧版配置项 " + dead.Count + " 条。");
            }
            catch (Exception ex)
            {
                Log.Warn("旧配置迁移失败（不影响使用）：" + ex.Message);
            }
        }

        private void ValidateSavedBox()
        {
            if (string.IsNullOrEmpty(_box)) return;
            if (Library == null) return;
            string real = Library.ResolveBoxName(_box);
            if (real != null)
            {
                if (!string.Equals(real, _box, StringComparison.Ordinal))
                {
                    Log.Info("已保存的音乐盒名称已按磁盘实际名称校正：“" + _box + "” -> “" + real + "”");
                    _box = real;
                    try { _cfgBox.Value = real; } catch { }
                }
                return;
            }
            // 注意：这里**不清空** _box。
            // 之前清空会导致“设置里仍显示音乐盒、实际却按游戏默认播放”的不一致；
            // 现在保留用户选择，播放时按事件逐个回退原版并打日志（LogMissingOnce 去重）。
            Log.Warn("已保存的音乐盒在当前 data 目录中不存在：“" + _box + "”。"
                + "本次运行会逐事件回退游戏默认；把文件夹放回 data 后无需任何操作即可恢复。");
        }

        internal static int ClampVolume(int v)
        {
            if (v < 0) return 0;
            if (v > 100) return 100;
            return v;
        }

        internal string MusicBox { get { return _box; } }

        internal int VolumeOf(MusicEvent ev)
        {
            int v;
            return _volumes.TryGetValue(ev, out v) ? v : 100;
        }

        internal void SetMusicBox(string boxName, bool writeCfg)
        {
            if (boxName != null && Library != null)
            {
                string real = Library.ResolveBoxName(boxName);
                if (real == null)
                {
                    Log.Warn("选择的音乐盒在 data 中不存在：“" + boxName + "”，已视为“游戏默认”。");
                    boxName = null;
                }
                else boxName = real;
            }
            string old = _box;
            bool same = string.Equals(old, boxName, StringComparison.Ordinal);
            _box = boxName;
            // 先置重播标志，再写配置：写盘异常不应该让“切换”失效
            ForceRetrigger = true;
            if (same)
                Log.Info("音乐盒未变化（" + (boxName == null ? "游戏默认" : boxName)
                    + "），按用户操作重播当前音乐 <- " + Caller());
            else
                Log.Info("音乐盒选择：" + (boxName == null ? "游戏默认" : boxName)
                    + "（原=" + (old ?? "游戏默认") + "） <- " + Caller());
            if (writeCfg)
            {
                try { _cfgBox.Value = boxName == null ? string.Empty : boxName; }
                catch (Exception ex) { Log.Warn("写入音乐盒配置失败（本次选择仍生效）：" + ex.Message); }
            }
            if (boxName == null) RestoreVanillaInWorld();

            // 立刻重播，不等下一帧轮询：用户点完马上就能听到结果
            LogBoxCoverage(boxName);
            ProbeMusicBox("切换");
            ForceReplayNow("设置变更（立即重播）");
        }

        private float _nextBoxProbeAt;

        /// <summary>
        /// 音乐盒探针：把“配置里写的是什么 / 运行时用的什么 / 磁盘上有没有这个文件夹 /
        /// 哪些事件文件可用”打成一行日志，方便确认玩家到底选中的是哪个音乐盒。
        /// </summary>
        internal void ProbeMusicBox(string reason)
        {
            try
            {
                string cfg = _cfgBox != null ? _cfgBox.Value : "(null)";
                bool exists = Library != null && !string.IsNullOrEmpty(_box) && Library.HasBox(_box);
                string detail;
                if (Library == null)
                {
                    detail = "音乐盒库未初始化";
                }
                else if (string.IsNullOrEmpty(_box))
                {
                    detail = "未选择（游戏默认）";
                }
                else if (!exists)
                {
                    detail = "文件夹不存在！";
                }
                else
                {
                    List<string> missing = new List<string>();
                    int ok = 0;
                    for (int i = 0; i < EventDef.All.Length; i++)
                    {
                        EventDef def = EventDef.All[i];
                        string why;
                        if (Library.ResolveFile(_box, def.Files[0], out why) != null) ok++;
                        else missing.Add(def.Files[0]);
                    }
                    detail = "事件 " + ok + "/" + EventDef.All.Length
                        + (missing.Count > 0 ? "，缺：" + string.Join(",", missing.ToArray()) : "");
                }
                Log.Info("[探针] 音乐盒@" + reason
                    + "：配置=\"" + cfg + "\""
                    + " 运行时=\"" + (_box ?? "游戏默认") + "\""
                    + " 磁盘存在=" + exists
                    + " | " + detail
                    + " | 当前事件=" + (_currentEvent.HasValue ? _currentEvent.Value.ToString() : "无")
                    + " 引擎声部=" + (Engine == null ? -1 : Engine.VoiceCount));
            }
            catch (Exception ex) { Log.Warn("音乐盒探针失败：" + ex.Message); }
        }

        /// <summary>切换音乐盒时打印一次文件覆盖情况，缺哪个事件一眼可见。</summary>
        private void LogBoxCoverage(string boxName)
        {
            if (string.IsNullOrEmpty(boxName) || Library == null) return;
            try
            {
                List<string> missing = new List<string>();
                int ok = 0, total = 0;
                for (int i = 0; i < EventDef.All.Length; i++)
                {
                    EventDef def = EventDef.All[i];
                    total++;
                    string why;
                    string path = Library.ResolveFile(boxName, def.Files[0], out why);
                    if (path != null) ok++;
                    else missing.Add(def.Files[0] + "(" + why + ")");
                }
                if (missing.Count == 0)
                    Log.Info("音乐盒“" + boxName + "”文件检查：" + ok + "/" + total + " 个事件可用");
                else
                    Log.Warn("音乐盒“" + boxName + "”文件检查：" + ok + "/" + total
                        + " 个事件可用；缺失：" + string.Join("、", missing.ToArray()));
            }
            catch (Exception ex) { Log.Warn("音乐盒文件检查失败：" + ex.Message); }
        }

        /// <summary>立刻按当前状态重播（切换音乐盒/音量后调用）。</summary>
        private MusicEvent? _pendingEvent;
        private int _pendingVariant;
        private float _pendingAt;
        private string _pendingReason;

        /// <summary>延迟触发事件：用于“按钮已按下但目标界面还没出现”的场合。</summary>
        internal void PlayEventDelayed(MusicEvent ev, int variant, float delay, string reason,
            bool requireStartRun = false)
        {
            _pendingEvent = ev;
            _pendingVariant = variant;
            _pendingAt = Time.unscaledTime + Mathf.Max(0f, delay);
            _pendingDeadline = _pendingAt + 3f;   // 最多再等 3 秒，等不到就取消
            _pendingReason = reason;
            _pendingRequireStartRun = requireStartRun;
            Log.Info("已安排延迟播放 " + ev + "（" + delay.ToString("F2") + "s 后，" + reason + "）");
        }

        private bool _pendingRequireStartRun;
        private float _pendingDeadline;

        /// <summary>
        /// 是否真的进入了加载流程：角色选择/运行设置界面已经关闭。
        /// 联机模组未开主机时 StartRun 会被拦下，界面不会关闭，这时不该放加载音乐。
        /// </summary>
        private static bool StartRunActuallyBegan()
        {
            try
            {
                // ① 新世界已经开始生成
                WorldGeneration w = WorldGeneration.world;
                if (w != null && w.generatingWorld) return true;
                // ② 加载界面已经出现
                MusicBoxPlugin p = Instance;
                if (p != null && p.IsLoadingScreenVisible()) return true;
                // ③ 角色选择界面已经关闭
                PreRunScript pr = PreRunScript.instance;
                if (pr != null && pr.runSettingsScreen != null && !pr.runSettingsScreen.activeSelf) return true;
                return false;
            }
            catch { return false; }
        }

        private void TickPendingEvent()
        {
            if (!_pendingEvent.HasValue) return;
            if (Time.unscaledTime < _pendingAt) return;
            if (_pendingRequireStartRun && !StartRunActuallyBegan())
            {
                // 条件还没满足：先等（正常开局每个信号都可能晚半帧出现）
                if (Time.unscaledTime < _pendingDeadline) return;
                Log.Info("取消延迟播放：等不到“开始加载”信号（可能是联机未开主机等原因，未真正开始加载）");
                _pendingEvent = null;
                _pendingReason = null;
                _pendingRequireStartRun = false;
                return;
            }
            MusicEvent ev = _pendingEvent.Value;
            int variant = _pendingVariant;
            string reason = _pendingReason;
            _pendingEvent = null;
            _pendingReason = null;
            _pendingRequireStartRun = false;
            PlayEvent(ev, variant, reason);
        }

        internal void ForceReplayNow(string reason)
        {
            try
            {
                if (Engine == null || Library == null) return;
                MusicEvent? target = ResolveDesired();
                if (!target.HasValue) target = _currentEvent;
                ForceRetrigger = false;
                if (!target.HasValue)
                {
                    // 当前没有任何事件在放（世界内且无战斗/濒死等）：只淡出旧声音
                    Engine.FadeOutAll(null);
                    _currentEvent = null;
                    return;
                }
                SwitchTo(target, reason);
            }
            catch (Exception ex) { Log.Error("立即重播失败：", ex); }
        }

        /// <summary>切回“游戏默认”时，让原版层 BGM 重新开始（否则要等到中场间隔结束）。</summary>
        private static void RestoreVanillaInWorld()
        {
            try
            {
                if (!InWorld()) return;
                MusicManager mm = MusicManager.main;
                if (mm == null) return;
                MethodInfo mi = AccessTools.Method(typeof(MusicManager), "PlayLayerSong");
                if (mi == null) return;
                mi.Invoke(mm, null);
            }
            catch (Exception ex) { Log.Warn("恢复原版层音乐失败（不影响游戏）：" + ex.Message); }
        }

        private static string Caller()
        {
            try
            {
                System.Diagnostics.StackTrace st = new System.Diagnostics.StackTrace();
                for (int i = 2; i < st.FrameCount && i < 6; i++)
                {
                    System.Diagnostics.StackFrame fr = st.GetFrame(i);
                    if (fr == null) continue;
                    System.Reflection.MethodBase m = fr.GetMethod();
                    if (m == null) continue;
                    if (m.DeclaringType == typeof(MusicBoxPlugin)) continue;
                    return (m.DeclaringType == null ? "?" : m.DeclaringType.Name) + "." + m.Name;
                }
            }
            catch { }
            return "?";
        }

        internal void SetVolumePercent(MusicEvent ev, int percent, bool writeCfg)
        {
            percent = ClampVolume(percent);
            int old = VolumeOf(ev);
            _volumes[ev] = percent;
            if (writeCfg)
            {
                ConfigEntry<int> ce;
                if (_cfgVolume.TryGetValue(ev, out ce)) ce.Value = percent;
            }
            if (old == percent) return;
            if (Engine != null && _currentEvent.HasValue && _currentEvent.Value == ev)
                Engine.SetVolumeForTag(TagOf(ev), ComputeVolume(ev));
        }

        private float GameMusicVolume()
        {
            try
            {
                SettingFloat f = Settings.Get<SettingFloat>("musicvolume");
                if (f != null) return Mathf.Clamp01(f.value);
            }
            catch { }
            return 1f;
        }

        internal float ComputeVolume(MusicEvent ev)
        {
            float pct = VolumeOf(ev) / 100f;
            if (pct <= 0f) return 0f;
            return Mathf.Clamp01(pct * GameMusicVolume());
        }

        internal static string TagOf(MusicEvent ev)
        {
            EventDef d = EventDef.Get(ev);
            return "ucmb:" + (d == null ? ev.ToString() : d.Key);
        }

        // ===============================================================
        // 宿主 / 混音组
        // ===============================================================
        internal void EnsureHost()
        {
            try
            {
                if (Host != null && Engine != null) return;
                GameObject go = new GameObject("UC-MusicBox-Host");
                UnityEngine.Object.DontDestroyOnLoad(go);
                Host = go.AddComponent<MusicBoxHost>();
                Engine = new AudioEngine(go.transform);
                Host.Engine = Engine;
                Host.Plugin = this;
                Log.Info("音频宿主已创建（" + Host.name + "）");
            }
            catch (Exception ex)
            {
                Log.Error("创建音频宿主失败：", ex);
            }
        }

        internal void EnsureMixerGroup()
        {
            // 故意不把音乐盒挂到游戏的音乐混音组。
            //
            // 原版 mixer 的 "Volume" 参数 = PlayerCamera.muteTimeVolume
            //   = Clamp(-globalMuteTime * 15, -80, 0) dB
            // 交易、对话、过场都会把 globalMuteTime 抬高，从而把整条音乐总线压到 -80dB。
            // 一旦音乐盒也走这个组，就会在交易界面被一起压低甚至静音——这正是
            // “交易时音乐声音被压低”的原因。
            //
            // 音量本身已由 ComputeVolume() 乘上游戏「音乐音量」设置，不需要再依赖 mixer。
        }

        private static System.Reflection.FieldInfo _sourceField;

        internal static AudioSource VanillaMusicSource()
        {
            try
            {
                MusicManager mm = MusicManager.main;
                if (mm == null) return null;
                if (_sourceField == null) _sourceField = AccessTools.Field(typeof(MusicManager), "source");
                if (_sourceField == null) return null;
                return _sourceField.GetValue(mm) as AudioSource;
            }
            catch { return null; }
        }

        // ===============================================================
        // 播放
        // ===============================================================
        private static bool Mp3Suppressible(MusicEvent ev)
        {
            // 只让“加载 / 进入地图”这类场景音乐给 MP3 播放器让位。
            // 战斗、濒死、结局、死亡必须由音乐盒接管——否则玩家用过一次内置 MP3 播放器
            // （Mp3Active 没被复位）就会永远听不到战斗音乐。
            return ev == MusicEvent.InMap || ev == MusicEvent.WaitingMap;
        }

        /// <summary>
        /// 事件驱动的即时触发（例如点击角色进入选择界面）。用于在状态机轮询之外
        /// 立刻把音乐切到对应事件，避免“进界面没声音、点一下才有”的观感。
        /// </summary>
        internal void KickIfNotPlaying(MusicEvent ev, string reason)
        {
            try
            {
                EnsureHost();
                if (Library == null || Engine == null) return;
                if (string.IsNullOrEmpty(_box)) return;
                if (Mp3Busy) return;                  // 玩家在用 MP3 播放器：不抢
                if (Engine.IsTagPlaying(TagOf(ev))) return;
                PlayEvent(ev, 0, reason);
            }
            catch (Exception ex) { Log.Warn("即时触发 " + ev + " 失败：" + ex.Message); }
        }

        internal bool PlayEvent(MusicEvent ev, int variant, string reason)
        {
            try
            {
                EnsureHost();
                if (Library == null || Engine == null) return false;
                if (string.IsNullOrEmpty(_box)) return false;
                // 玩家在用 MP3 播放器：只放玩家自己的歌，本模组完全让位
                // （包括暂停音乐在内，任何事件都不播）。
                if (Mp3Busy) return false;

                EventDef def = EventDef.Get(ev);
                if (def == null) return false;

                // 濒死音乐分两段：
                //   articulos   = 辐射线出现
                //   articulos_2 = 濒死
                // variant < 0 时按当前状态自动选；只有一个 articulos 时下面的回退链会共用它。
                if (ev == MusicEvent.Articulos && variant < 0)
                    variant = IsRadiatingNow() ? 0 : 1;

                string fileName = def.Files[(variant >= 0 && variant < def.Files.Length) ? variant : 0];
                // 一次性音乐正在播放时，忽略重复触发。
                // 原版在结局分支里会反复 PlaySong(同一 clip)，仅靠 3 秒窗口不够，
                // 会表现为“结局音乐播完又从头上”——听感就是循环。
                if (def.OneShot && _currentEvent.HasValue && _currentEvent.Value == ev
                    && Engine != null && Engine.IsTagPlaying(TagOf(ev)))
                {
                    return true;   // 视为已接管，保持当前播放
                }
                string why = null;
                string path = null;

                if (ev == MusicEvent.WaitingMap)
                {
                    // ---- 加载地图界面音乐 ----
                    // 规则（与命名文档一致）：
                    //   waiting_map_1        = 第一层专属，固定这一首
                    //   waiting_map_2..N     = 第二层及以后的随机池，每次加载随机抽一首
                    // 这样文件名里不会再出现 waiting_map_1_1 这种“两个数字”的情况。
                    // 注意：这里**不能**再去看 CurrentDepth()——调用点的世界深度和
                    // 这里读到的往往不是同一个时刻的值（跳层时甚至是 -1），
                    // 之前就因为“调用方判定第二层、这里判定第一层”而播成 waiting_map_1。
                    // 现在完全由调用方用 variant 指定：0 = 第一层，其它（-1/1..）= 随机池。
                    bool usePool = variant != 0;
                    if (!usePool)
                    {
                        path = Library.ResolveFile(_box, "waiting_map_1", out why);
                        if (path != null) fileName = "waiting_map_1";
                        else usePool = true;      // 第一层没专属曲目 → 借用第二层池兜底
                    }
                    if (usePool)
                    {
                        string picked;
                        path = Library.ResolveRandomVariant(_box, "waiting_map", 2,
                            WaitingPoolMax, out picked, out why);
                        if (path != null) fileName = picked;
                        else
                        {
                            // 池里一首都没有 → 退回第一层那首
                            path = Library.ResolveFile(_box, "waiting_map_1", out why);
                            if (path != null) fileName = "waiting_map_1";
                        }
                    }
                    if (path == null) { Library.LogMissingOnce(_box, "waiting_map", why); return false; }
                }
                else
                {
                    // 一次性音乐的防重：同事件同文件在 3 秒内被再次触发时不再重播。
                    // 例如第一层加载可能同时被 StartRun 与 RegenerateWorld 触发。
                    if (def.OneShot && _lastOneShotEvent == ev && _lastOneShotFile == fileName
                        && Time.unscaledTime - _lastOneShotAt < 3f)
                    {
                        Log.Throttled("dup_" + ev, 5f, "跳过重复的一次性音乐 " + ev + "（" + fileName + "），距上次 "
                            + (Time.unscaledTime - _lastOneShotAt).ToString("F2") + "s");
                        return true;   // 视为已接管，避免原版插进来
                    }
                    // 多文件事件（如 articulos / articulos_2）从首选位往下回退：
                    int startVariant = (variant >= 0 && variant < def.Files.Length) ? variant : 0;
                    for (int v = startVariant; v >= 0; v--)
                    {
                        fileName = def.Files[v];
                        path = Library.ResolveFile(_box, fileName, out why);
                        if (path != null) break;
                    }
                    if (path == null)
                    {
                        // 首选缺失时向上补（例如只有 articulos_2 时，辐射线场景也能用它）
                        for (int v = startVariant + 1; v < def.Files.Length; v++)
                        {
                            fileName = def.Files[v];
                            path = Library.ResolveFile(_box, fileName, out why);
                            if (path != null) break;
                        }
                    }
                    if (path == null) { Library.LogMissingOnce(_box, def.Files[0], why); return false; }
                }
                // 一次性音乐给裁切点补淡出；循环曲不能补（否则每圈都会掉音量）
                AudioClip clip = Library.LoadClip(path, !def.Loop);
                if (clip == null) return false;

                EnsureMixerGroup();
                float vol = ComputeVolume(ev);
                bool wasPlaying = Engine.IsTagPlaying(TagOf(ev));
                Engine.Play(clip, def.Loop, vol, TagOf(ev));
                _currentEvent = ev;
                _currentIsOneShot = def.OneShot;
                if (def.OneShot)
                {
                    _lastOneShotEvent = ev;
                    _lastOneShotFile = fileName;
                    _lastOneShotAt = Time.unscaledTime;
                }

                // 进入地图音乐：只要成功播过一次，就把本层标记为“已被本模组接管”，
                // 这样原版层 BGM 不会再插进来，同时避免同一次进图被 PlaySong / PlayLayerSong
                // 两条路径各播一遍（后者会把前者从头打断）。
                if (ev == MusicEvent.InMap)
                {
                    MarkInMapTaken(CurrentDepth());
                    _inMapPlayedAt = Time.unscaledTime;
                    // 进图后的 8 秒独占期：这段刚进地图时异常多（入水、边缘敌人、辐射读数），
                    // 不设保护会被 attack_hurt 反复打断，听起来就是 in_map 被“顶掉”。
                    _inMapGuardUntil = Time.unscaledTime + 8f;
                }
                if (ev == MusicEvent.WaitingMap)
                {
                    _lastWaitingAt = Time.unscaledTime;
                    _lastWaitingDepth = CurrentDepth();
                    _waitingPlayedSince = Time.unscaledTime;
                    _waitingPlayedThisLoad = true;
                    // 给加载音乐 3 秒独占期：它先响，3 秒后才允许 in_map 接管，
                    // 否则会出现“进入地图音乐先播、随后被加载音乐打断”。
                    _waitingGuardUntil = Time.unscaledTime + 3f;
                }
                if (ev == MusicEvent.Suspend) OnEnterSuspend();

                // 结局 / MVP 一响，就把“战斗态”清掉：
                // 击杀长老后放 final_result_2，播完还会因为 8 秒内的“刚受伤”重新接回战斗音乐。
                // 这里把旧的受伤时间戳和退出保持都作废；如果之后真的又被打，会重新计时正常播。
                if (ev == MusicEvent.Result1 || ev == MusicEvent.Result2 || ev == MusicEvent.Result3)
                {
                    LastDamageTime = -999f;
                    _hurtHoldUntil = -999f;
                    _lastDamageInWater = false;
                }

                // 世界内接管：原版音乐 3 秒淡出后停止（不硬切），避免与原版层 BGM 叠加。
                // MP3 播放器占用时绝不淡出原版音源——那正是玩家自己的歌。
                if (InWorld() && !Mp3Busy) FadeOutVanillaMusic();

                // 菜单类事件接管后停掉原版菜单音乐，避免叠加
                if (ev == MusicEvent.Hall || ev == MusicEvent.ChoosePart)
                {
                    try
                    {
                        PreRunScript pr = PreRunScript.instance;
                        if (pr != null && pr.menuSource != null && pr.menuSource.isPlaying) pr.menuSource.Stop();
                    }
                    catch { }
                }

                // 每帧都可能被 MusicManager.Update 反复请求同一首（例如 dyingClip），
                // 已在播时不重复打印，避免日志被刷爆。
                if (!wasPlaying)
                    Log.Info("播放 " + ev + "（" + def.Display + "）-> " + Path.GetFileName(path)
                        + " 循环=" + def.Loop + " 音量=" + Mathf.RoundToInt(vol * 100f) + "% ["
                        + reason + "][" + VolumeOf(ev) + "%]");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("播放事件 " + ev + " 失败：", ex);
                return false;
            }
        }

        // ===============================================================
        // 设置值轮询（不依赖 CUCoreLib apply 回调，保证改动一定生效）
        // ===============================================================
        private void PollSettings()
        {
            if (Time.unscaledTime < _nextSettingsPoll) return;
            _nextSettingsPoll = Time.unscaledTime + 0.2f;

            // 防御：任何原因导致 InApplyAll 卡住（批量应用中途抛异常），2 秒后强制复位，
            // 否则设置改动会永久失效（“改了没反应”）。
            if (InApplyAll && Time.unscaledTime - _inApplyAllSince > 2f) InApplyAll = false;

            // 这里**不再**用控件值反向覆盖运行时状态。
            // 原因：原版设置页每次打开都会重建控件，而 Setting 实例可能被 LoadSettings 换成
            // 新的一份；一旦“控件绑定的实例”和这里 Find 到的实例不是同一个，轮询就会每隔
            // 0.2 秒把用户刚选好的音乐盒改回旧值——表现正是“切换无效 / 选完又跳回游戏默认”。
            // 真正生效只走两条路：① 用户操作控件触发的 Setting.apply；② 关闭设置页时的 Flush。
        }

        // ===============================================================
        // 状态机
        // ===============================================================
        internal void Poll()
        {
            // 先尝试自愈：音频宿主可能因为场景重载/异常被销毁，一旦 Engine 变 null
            // 就永远进不来状态机了（表现：某一层之后所有音乐彻底安静）。
            // 这里把 EnsureHost 放到最前面，并在 Library 丢失时重建。
            try
            {
                EnsureHost();
                if (Library == null)
                {
                    string root = Path.Combine(Path.Combine(Paths.PluginPath, DataFolderName), "data");
                    Library = new BoxLibrary(root);
                    Library.Refresh();
                    Log.Warn("音乐盒库丢失，已重建：" + root);
                }
            }
            catch (Exception ex) { Log.Warn("重建音频宿主失败：" + ex.Message); }

            if (Engine == null || Library == null)
            {
                Log.Throttled("poll_blocked", 30f,
                    "[DIAG] 状态机无法运行：Engine=" + (Engine == null) + " Library=" + (Library == null));
                return;
            }
            try
            {
                EnsureMixerGroup();
                PollSettings();
                TickPendingEvent();
                TrackWorldDwell();
                TrackDepthChange();
                TrackLoadingEdge();
                TrackWorldEdge();
                SuppressVanillaMenuMusic();

                // 定时探针：每 3 分钟打一行“现在到底在用哪个音乐盒”，方便事后核对
                if (Time.unscaledTime >= _nextBoxProbeAt)
                {
                    _nextBoxProbeAt = Time.unscaledTime + 180f;
                    ProbeMusicBox("定时");
                }

                // 暂停看门狗：暂停状态位如果因为状态机停摆/异常没被解除，
                // MutePauseSources 会把所有长音源停在 mute=true，表现就是
                // “连原版和 MP3 播放器都没声音”。这里强制兜底解除。
                if (_pauseActive && Time.unscaledTime - _lastPauseSeenAt > 2f)
                {
                    Log.Warn("暂停状态残留已超过 2 秒，强制解除（恢复被压制的音源）");
                    EndSuspend();
                    ClearPauseSources();
                }

                // MP3 播放器占用期间：不跑状态机。否则暂停/进图这些事件会把
                // 玩家的歌当成“原版 BGM”淡出掉（歌被顶掉且再也不会回来）。
                if (Mp3Busy)
                {
                    UpdateMp3KeepAlive();
                    Log.Throttled("mp3_yield", 60f,
                        "[DIAG] MP3 让位中：菜单曲目=" + (Mp3Clip != null ? Mp3Clip.name : "无")
                        + " 道具音源=" + (_mp3ItemSource != null ? _mp3ItemSource.gameObject.name : "无"));
                    // MP3 播放器播放期间“只放歌”：连暂停音乐也不播，避免两条音轨叠在一起。
                    if (_currentEvent.HasValue || _currentIsOneShot)
                    {
                        Engine.FadeOutAll(null);
                        _currentEvent = null;
                        _currentIsOneShot = false;
                    }
                    return;
                }

#if SELFTEST
                DiagState();
#endif

                if (Time.unscaledTime >= _nextVolumeRefresh)
                {
                    _nextVolumeRefresh = Time.unscaledTime + 1f;
                    if (_currentEvent.HasValue && Engine.IsTagPlaying(TagOf(_currentEvent.Value)))
                        Engine.SetVolumeForTag(TagOf(_currentEvent.Value), ComputeVolume(_currentEvent.Value));
                }

                if (_currentEvent.HasValue && _currentIsOneShot
                    && !Engine.IsTagPlaying(TagOf(_currentEvent.Value)))
                {
                    _currentEvent = null;
                    _currentIsOneShot = false;
                }

                MusicEvent? desired = ResolveDesired();

                // 状态去抖：进入快（0.35s）、退出慢（1.2s）。
                // 原版 threatMusicTime / earthquakeIntensity / 疼痛骤增这类信号会在边界反复抖，
                // 不去抖就会出现“泡一下水→播放→离开水→淡出→还没淡完又重播”。
                desired = Stabilize(desired);

                if (ForceRetrigger)
                {
                    ForceRetrigger = false;
                    // 世界内打开设置时 ResolveDesired 可能为 null（没有正在进行的战斗/濒死等），
                    // 此时要重播“当前正在放的那一首”，否则用户改完音量/换完音乐盒后是一片安静，
                    // 看起来就像“设置没生效”。
                    MusicEvent? target = desired.HasValue ? desired : _currentEvent;
                    SwitchTo(target, "设置变更（即时生效）");
                    return;
                }

                // 一次性音乐（加载 / 进入地图 / 死亡 / 结局）播放期间不被同级或更低优先级的
                // 持续状态覆盖；但更高优先级（例如结局、死亡）必须能打断它，并按 3 秒淡出切换，
                // 否则会出现“结局音乐放不出来”“切换时音乐被硬切”的现象。
                if (_currentEvent.HasValue && _currentIsOneShot
                    && Engine.IsTagPlaying(TagOf(_currentEvent.Value)))
                {
                    EventDef cur = EventDef.Get(_currentEvent.Value);
                    if (!desired.HasValue) return;
                    EventDef next = EventDef.Get(desired.Value);

                    // in_map 的 8 秒独占期：刚进图的入水/边缘敌人/辐射读数会误触发战斗音乐，
                    // 这段内一律不让它把 in_map 顶掉。
                    if (_currentEvent.Value == MusicEvent.InMap && desired.Value != MusicEvent.InMap
                        && InMapGuardActive)
                    {
                        Log.Throttled("inmap_guard", 3f,
                            "in_map 独占期内忽略 " + desired.Value);
                        return;
                    }

                    if (cur != null && next != null && next.Priority <= cur.Priority)
                    {
                        // 交易界面是强交互态，进入时要立刻切音乐，不能等 in_map 播完
                        if (!(desired.Value == MusicEvent.ChoosePart && IsTrading())) return;
                    }
                    SwitchTo(desired, "更高优先级打断一次性音乐");
                    return;
                }

                if (desired.HasValue)
                {
                    if (_currentEvent.HasValue && _currentEvent.Value == desired.Value
                        && Engine.IsTagPlaying(TagOf(desired.Value))) return;
                    SwitchTo(desired, "状态机");
                }
                else if (_currentEvent.HasValue && !_currentIsOneShot)
                {
                    Engine.FadeOutAll(null);
                    _currentEvent = null;
                    Log.Info("状态结束，音乐淡出。");
                }
                // 暂停结束时不要硬恢复：标记淡出结束，让 MutePauseSources 把音量淡回来
                if (!_currentEvent.HasValue || _currentEvent.Value != MusicEvent.Suspend)
                    EndSuspend();
            }
            catch (Exception ex)
            {
                Log.Error("状态轮询异常：", ex);
            }
        }

        private float _nextStateDiag;

        private float _nextBlockDiag;

        private void DiagBlocked(string why)
        {
            if (Time.unscaledTime < _nextBlockDiag) return;
            _nextBlockDiag = Time.unscaledTime + 3f;
            Log.Warn("[DIAG] 状态机被跳过：" + why
                + " host=" + (Host == null)
                + " hostEnabled=" + (Host != null && Host.enabled));
        }

        /// <summary>每 5 秒打印一次状态机判定依据，便于定位“该播却没播”。</summary>
        private void DiagState()
        {
            if (Time.unscaledTime < _nextStateDiag) return;
            _nextStateDiag = Time.unscaledTime + 5f;
            string pr = "null", world = "null", cam = "null", body = "null", pause = "?";
            try
            {
                pr = PreRunScript.instance == null ? "null" : "ok";
                world = WorldGeneration.world == null ? "null" : "ok";
                cam = PlayerCamera.main == null ? "null" : "ok";
                Body b = LocalBody();
                body = b == null ? "null" : ("alive=" + b.alive);
                pause = IsPaused() + "/" + (PauseHandler.main == null ? "noHandler" : PauseHandler.main.isPaused.ToString());
            }
            catch (Exception ex) { Log.Warn("[DIAG] 状态读取失败：" + ex.Message); }

            MusicEvent? d = null;
            try { d = ResolveDesired(); } catch { }
            Log.Info("[DIAG] t=" + Time.unscaledTime.ToString("F1")
                + " pr=" + pr + " world=" + world + " cam=" + cam + " body=" + body
                + " pause=" + pause
                + " box=" + (_box ?? "游戏默认")
                + " cur=" + (_currentEvent.HasValue ? _currentEvent.Value.ToString() : "null")
                + " voices=" + (Engine == null ? -1 : Engine.VoiceCount)
                + " desired=" + (d.HasValue ? d.Value.ToString() : "null"));
        }

        private void SwitchTo(MusicEvent? desired, string reason)
        {
            if (!desired.HasValue)
            {
                Engine.FadeOutAll(null);
                _currentEvent = null;
                _currentIsOneShot = false;
                RestoreVanillaMenuMusic();
                return;
            }
            if (PlayEvent(desired.Value, -1, reason)) return;   // -1 = 由事件自行决定分段

            // 播放失败（例如缺文件）：给 3 秒退避，避免每帧重试；
            // 成功路径不设退避，否则会与状态去抖互相锁死（一直判定 InMap 但永远不被采纳）。
            if (desired.Value == MusicEvent.InMap) _inMapFailBackoff = Time.unscaledTime;

            if (_currentEvent.HasValue && !_currentIsOneShot)
            {
                Engine.FadeOutAll(null);
                _currentEvent = null;
            }
            RestoreVanillaMenuMusic();
        }

        /// <summary>
        /// 菜单场景下持续压制原版菜单音乐。
        ///
        /// 之前只在“切到 hall / choose_part 的那一刻”Stop 一次，问题是：
        /// 联机模组返回主菜单/回大厅时会重载菜单场景，<c>PreRunScript.Start()</c>
        /// 会把 <c>menuSource</c> 重新 Play 起来；而此时状态机认为
        /// “当前事件 == desired 且本模组音乐还在响”，直接 return，不会再去 Stop，
        /// 于是原版菜单音乐就和音乐盒音乐叠在一起——正是“有时莫名其妙插进来一段原版音乐”。
        ///
        /// 这里改成每帧兜底：只要本模组的菜单音乐在响、且玩家选了音乐盒，就把原版菜单音源停掉。
        /// 选择“游戏默认”（_box 为空）时完全不干预。
        /// </summary>
        internal void SuppressVanillaMenuMusic()
        {
            try
            {
                if (string.IsNullOrEmpty(_box)) return;   // 游戏默认：保持原版
                if (InWorld()) return;
                if (Engine == null) return;
                // 只要音乐盒还有任意一首在出声（包括刚从世界回菜单时还没播完的 in_map），
                // 就把原版菜单音乐压掉。之前只看 hall/choose_part，
                // 于是“点退出回主菜单”时原版菜单音乐会和 in_map 一起响。
                if (!Engine.AnyAudible()) return;
                PreRunScript pr = PreRunScript.instance;
                if (pr == null) return;
                AudioSource ms = pr.menuSource;
                if (ms == null || !ms.isPlaying) return;
                ms.Stop();
                Log.Throttled("menu_vanilla_stop", 5f,
                    "压制原版菜单音乐（场景重载后原版会重新开播，避免与音乐盒叠加）");
            }
            catch { }
        }

        /// <summary>
        /// 切回“游戏默认”时，让原版菜单音乐重新开始。
        /// 只在玩家确实选择“游戏默认”时调用；选了音乐盒但缺文件时保持安静，
        /// 避免“缺文件 → 原版插进来”这种观感。
        /// </summary>
        private static void RestoreVanillaMenuMusic()
        {
            try
            {
                MusicBoxPlugin p = Instance;
                if (p != null && !string.IsNullOrEmpty(p._box)) return;
                PreRunScript pr = PreRunScript.instance;
                if (pr == null || pr.menuSource == null) return;
                if (pr.menuSource.clip != null && !pr.menuSource.isPlaying) pr.menuSource.Play();
            }
            catch { }
        }

        // ---- 联机模组把「选择角色」拆成独立面板后的状态探测 ----
        // 联机模组（Together / CasualtiesMP）会用 Together.LobbyCharacterPanel 替换原版
        // 角色选择界面；此时 PreRunScript.runSettingsScreen 可能处于 inactive，
        // 只按它判断就会误判成“大厅”，从而切错音乐。
        private static FieldInfo _mpPanelInstanceField;
        private static FieldInfo _mpPanelShownField;
        private static float _mpPanelProbeAt;
        private static bool _mpPanelResolved;

        private static bool IsMpLobbyChoosing()
        {
            try
            {
                if (!_mpPanelResolved)
                {
                    if (Time.unscaledTime < _mpPanelProbeAt) return false;
                    _mpPanelProbeAt = Time.unscaledTime + 1f;
                    Type type = null;
                    Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                    for (int i = 0; i < asms.Length; i++)
                    {
                        try { type = asms[i].GetType("Together.LobbyCharacterPanel", false); }
                        catch { type = null; }
                        if (type != null) break;
                    }
                    if (type == null) return false;   // 联机模组没装/还没加载：稍后重试
                    _mpPanelInstanceField = type.GetField("instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    _mpPanelShownField = type.GetField("shown",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _mpPanelResolved = _mpPanelInstanceField != null && _mpPanelShownField != null;
                    if (!_mpPanelResolved) return false;
                }
                object inst = _mpPanelInstanceField.GetValue(null);
                if (inst == null) return false;
                object shown = _mpPanelShownField.GetValue(inst);
                return shown is bool && (bool)shown;
            }
            catch { return false; }
        }

        private MusicEvent? ResolveDesired()
        {
            if (IsPaused()) return MusicEvent.Suspend;

            if (InWorld())
            {
                Body b = LocalBody();
                if (b != null && !b.alive) return null;      // 死亡由一次性音乐处理
                if (IsArticulosActive()) return MusicEvent.Articulos;
                if (IsAttackHurtActive()) return MusicEvent.AttackHurt;
                // 交易界面：原版在交易时也会切音乐主题，这里对应“角色选择界面音乐”这一项。
                if (IsTrading()) return MusicEvent.ChoosePart;
                // 进图兜底：原版只在特定协程里调 PlayLayerSong，若那次调用没发生/被跳过，
                // 这里补一次“进入地图音乐”。PlayEvent 成功后会立刻标记本层已接管，
                // 因此只会播一次，不会反复重播。
                int depth = CurrentDepth();
                // 注意：这里**不能**因为 waiting_map 还在播就放弃。
                // 加载界面音乐是不循环的整首（十几秒），如果等它播完，进图后要空十几秒
                // 才听到 in_map，玩家会以为“进图没有音乐”。进图窗口一出现就该切换。
                // 注意：不在这里“一次性置位”。去抖可能丢弃本次判定，
                // 若提前置位就会永久丢掉这一层的 in_map（表现为“进图没有音乐”）。
                // 改为 2 秒重试闸门，真正播放成功后由 PlayEvent 里的 MarkInMapTaken 收口。
                if (!IsInMapTaken(depth) && !string.IsNullOrEmpty(_box)
                    && Time.unscaledTime - _inMapFailBackoff > 3f)
                {
                    // 加载音乐独占期内不抢：先让 waiting_map 响，再换成 in_map
                    if (WaitingGuardActive) return null;
                    // 加载界面还在的时候也不能抢（否则加载音乐只响一瞬间）
                    if (IsLoadingScreenVisible()) return null;
                    // 刚刚已经播过 in_map（同一次进图）：别再播第二遍
                    if (Time.unscaledTime - _inMapPlayedAt < 8f) return null;
                    DiagInMapAttempt(depth);
                    // 等“第一层窗口”（层标题）出现后再播；地图仍在生成时不播。
                    if (IsBiomeIntroReady())
                    {
                        return MusicEvent.InMap;
                    }
                    return null;
                }
                return null;
            }

            PreRunScript pr = PreRunScript.instance;
            if (pr != null)
            {
                GameObject rs = pr.runSettingsScreen;
                bool choosing = rs != null && rs.activeSelf;
                // 联机模组把角色选择拆成独立面板（Together.LobbyCharacterPanel）时，
                // runSettingsScreen 可能是 inactive，但玩家其实正在选角色。
                if (!choosing && IsMpLobbyChoosing()) choosing = true;
                LogMenuState(pr, rs, choosing);
                if (choosing) return MusicEvent.ChoosePart;
                return MusicEvent.Hall;
            }
            return null;
        }

        private string _lastMenuState;

        /// <summary>菜单态切换时打一行日志，便于定位“进了角色选择却没切音乐”这类问题。</summary>
        private void LogMenuState(PreRunScript pr, GameObject rs, bool choosing)
        {
            string now = (choosing ? "ChoosePart" : "Hall")
                + " rs=" + (rs == null ? "null" : (rs.activeSelf ? "active" : "inactive"));
            if (now == _lastMenuState) return;
            _lastMenuState = now;
            string detail = "";
            try
            {
                detail = " runSettingsScreen='"
                    + (rs == null ? "(null)" : rs.name) + "'"
                    + " menuSourcePlaying=" + (pr.menuSource != null && pr.menuSource.isPlaying)
                    + " mpLobbyChoosing=" + IsMpLobbyChoosing();
            }
            catch { }
            Log.Info("菜单状态：" + now + detail);
        }

        private static bool IsPaused()
        {
            try
            {
                if (PauseHandler.main == null) return false;
                if (WorldGeneration.world == null) return false;   // 菜单场景无真暂停
                // 必须真的进入暂停（淡入完成），避免暂停动画中途或状态残留导致暂停音乐误播
                // 注意：一旦 suspend 已经在放，就不再要求 pauseProgress，
                // 否则进度值抖一下就会判定成“没暂停”→ 音乐淡出 → 又重播（听感是“抖一下”）。
                if (PauseHandler.main.isPaused
                    && (PauseHandler.main.pauseProgress > 0.1f
                        || (Instance != null && Instance.IsPauseMusicActive()))) return true;

                // 打开设置页时，暂停本身没被解除；这里要让“暂停音乐”继续播，
                // 否则一进设置页就会判定成“不在暂停”，suspend 被淡出（表现为点设置后音乐停）。
                MusicBoxPlugin p = Instance;
                if (SettingsMenu.instance != null && p != null) return p.IsPauseMusicActive();
                return false;
            }
            catch { return false; }
        }

        /// <summary>暂停音乐是否正在播放（用于设置页遮挡暂停界面时保持状态）。</summary>
        internal bool IsPauseMusicActive()
        {
            return _currentEvent.HasValue && _currentEvent.Value == MusicEvent.Suspend
                && Engine != null && Engine.IsTagInUse(TagOf(MusicEvent.Suspend));
        }

        /// <summary>暂停音乐正在播：此时主音源也必须压到 0，避免与原版残留 BGM 叠加。</summary>
        internal bool IsSuspendMusicPlaying()
        {
            return _currentEvent.HasValue && _currentEvent.Value == MusicEvent.Suspend
                && Engine != null && Engine.IsTagPlaying(TagOf(MusicEvent.Suspend));
        }

        /// <summary>
        /// 暂停时压制“不在 drone 数组里”的原版环境音源。
        /// 猩红之地这类场景会挂 caveAudio / underWaterSource / genPodSource 等独立音源，
        /// 它们不受 DuckVanillaDrones 管，暂停时会和 suspend 叠在一起。
        /// </summary>
        internal void MuteLooseVanillaSources()
        {
            try
            {
                WorldGeneration w = WorldGeneration.world;
                if (w != null)
                {
                    if (w.caveAudio != null) w.caveAudio.volume = 0f;
                    if (w.genPodSource != null) w.genPodSource.volume = 0f;
                }
                PlayerCamera pc = PlayerCamera.main;
                if (pc != null && pc.underWaterSource != null) pc.underWaterSource.volume = 0f;
            }
            catch (Exception ex) { Log.Warn("暂停压制环境音失败：" + ex.Message); }
        }

        // ---- 暂停期间的“全量长音源”压制 ----
        // 有些原版音乐/环境音既不在 MusicManager.source，也不在 droneSources，
        // 也不在 caveAudio 这些固定字段上（例如 Sound.Play 生成的音源）。
        // 进入暂停时把场景里所有“非本模组、且时长>5秒”的音源缓存下来，逐帧压 0，
        // 短音效（UI 点击等）不受影响。
        private List<AudioSource> _pauseSources;
        private List<float> _pauseVolumes;
        private float _pauseRescanAt;
        private bool _pauseActive;
        private float _lastPauseSeenAt = -999f;
        private float _pauseFade = 1f;
        private bool _lastLoadingVisible;

        private bool _lastInWorld;

        /// <summary>
        /// 世界 ⇄ 菜单 的切换边沿。
        ///
        /// 从世界退回主菜单时（游戏内点「退出」/联机返回大厅），游戏会重载菜单场景，
        /// <c>PreRunScript.Start()</c> 重新播放原版菜单音乐；而本模组的 in_map 一次性音乐
        /// 因为优先级 31 &gt; 大厅 10，还会继续放着——于是两者叠在一起，
        /// 等 in_map 播完才轮到大厅音乐，听起来就是“原版音乐被大厅音乐顶掉”。
        ///
        /// 修法：跨出世界的那一刻把世界内的事件状态全部作废（音频交给 FadeOutAll 淡出），
        /// 让大厅/角色选择音乐立刻接管，同时顺手停掉原版菜单音源。
        /// </summary>
        private void TrackWorldEdge()
        {
            try
            {
                bool now = InWorld();
                if (now) { _lastInWorld = true; _outOfWorldSince = -1f; return; }
                if (!_lastInWorld) return;                        // 本来就在菜单
                if (PreRunScript.instance == null) return;         // 菜单场景还没加载出来（层间切换的空档）
                if (_outOfWorldSince < 0f) _outOfWorldSince = Time.unscaledTime;
                // 防抖：层间重新生成时也可能短暂丢失 world/camera，别把它当成“回菜单”
                if (Time.unscaledTime - _outOfWorldSince < 0.3f) return;

                Log.Info("已离开世界（回到菜单）：重置世界内事件状态，交给主菜单音乐接管");
                _currentEvent = null;
                _currentIsOneShot = false;
                _inMapTaken.Clear();
                _waitingGuardUntil = -999f;
                _inMapGuardUntil = -999f;
                _inMapFailBackoff = -999f;
                _lastDepth = -1;
                _pauseActive = false;
                _lastMenuState = null;
                _waitingPlayedThisLoad = false;
                PreRunScript pr = PreRunScript.instance;
                if (pr != null && pr.menuSource != null && pr.menuSource.isPlaying) pr.menuSource.Stop();
                _lastInWorld = false;
                _outOfWorldSince = -1f;
            }
            catch { }
        }

        private float _outOfWorldSince = -1f;

        /// <summary>
        /// 加载界面关闭的那一刻：重置本层的 in_map 标记，确保“进入地图音乐”一定播一次。
        /// </summary>
        private void TrackLoadingEdge()
        {
            try
            {
                bool loading = IsLoadingScreenVisible();
                if (!_lastLoadingVisible && loading)
                {
                    // 只有“离上次播加载音乐已经过去一会儿”才当成新的一趟。
                    // 否则同一趟下降里 RegenerateWorld / 层变化 刚播过 waiting_map，
                    // 加载界面才刚冒出来（上升沿）就又把标记清掉 → 同一趟连播两首
                    //（waiting_map_6 和 waiting_map_5 这种成对出现就是这么来的）。
                    if (Time.unscaledTime - _lastWaitingAt > 3.5f)
                    {
                        // 新的加载界面出现 = 新的一趟加载：解锁“已播过加载音乐”标记
                        _waitingPlayedThisLoad = false;
                        // 同时清掉上一趟的 in_map 记录：上一层的 in_map 还在响时就用指令 skipplayer
                        // 跳层，这 6 秒的 in_map 保护期会把新一层的加载音乐挡掉。
                        _inMapPlayedAt = -999f;
                        _inMapTaken.Clear();
                    }
                    // 加载界面刚出现 = 真的开始加载了。用这条边沿驱动“等待地图音乐”，
                    // 不再依赖 StartRun（联机未开主机时 StartRun 会被拦，界面不会出现）。
                    int d = CurrentDepth();
                    if (!ShouldSkipWaiting(d))
                    {
                        PlayWaitingForNewLayer("加载界面出现（biomeDepth=" + d + "）");
                    }
                }
                if (_lastLoadingVisible && !loading)
                {
                    int d = CurrentDepth();
                    // 加载界面关闭时“清标记”是为了允许这一层播一次进入地图音乐；
                    // 但如果 in_map 已经先播过了（PlayLayerSong 比加载界面关得早），
                    // 这里再清掉标记就会让状态机 12 秒后再播第二遍
                    // —— 第 10 层“进图音乐响两次”就是这么来的。
                    if (Time.unscaledTime - _inMapPlayedAt < 6f)
                    {
                        Log.Info("加载界面已关闭：本层进入地图音乐刚播过，保留标记（biomeDepth=" + d + "）");
                    }
                    else
                    {
                        _inMapTaken.Remove(d);
                        Log.Info("加载界面已关闭：允许 biomeDepth=" + d + " 播放进入地图音乐");
                    }
                    _inMapFailBackoff = -999f;
                    _layerEnteredAt = Time.unscaledTime;      // 给“刚受伤”留缓冲
                    // 上一层残留的战斗状态不要带进新层
                    _hurtHoldUntil = -999f;
                    LastDamageTime = -999f;
                }
                _lastLoadingVisible = loading;
            }
            catch { }
        }

        internal void OnEnterSuspend()
        {
            // 只在“这次暂停第一次收集”时打印完整列表，避免抖动时反复刷屏
            CollectPauseSources(_pauseSources == null);
            _pauseActive = true;
            _lastPauseSeenAt = Time.unscaledTime;
            _pauseFade = 1f;                    // 从当前音量开始淡出，避免硬切
            _pauseRescanAt = Time.unscaledTime + 0.5f;
        }

        /// <summary>解除暂停：不要立刻恢复原音量，先淡回来。</summary>
        internal void EndSuspend()
        {
            _pauseActive = false;
        }

        private void CollectPauseSources(bool log)
        {
            try
            {
                // 重扫时不能覆盖已记录的音量：那会把“已经被我们压小的音量”当成新的基准，
                // 暂停结束后恢复回去的还是小的，反复几次就永久变小
                // （联机语音“越听越小”就是这么来的）。
                bool first = _pauseSources == null;
                if (first)
                {
                    _pauseSources = new List<AudioSource>();
                    _pauseVolumes = new List<float>();
                }
                AudioSource[] all = UnityEngine.Object.FindObjectsOfType<AudioSource>();
                System.Text.StringBuilder sb = log ? new System.Text.StringBuilder() : null;
                for (int i = 0; i < all.Length; i++)
                {
                    AudioSource s = all[i];
                    if (s == null || s.clip == null) continue;
                    if (s.clip.length < 1.5f) continue;    // 过滤枪声/点击等短音效
                    if (IsOurSource(s)) continue;
                    // MP3 播放器的歌也在原版音乐源上：压它等于把玩家的歌弄没了
                    if (Mp3OwnsVanillaSource() && s == VanillaMusicSource()) continue;
                    // 联机模组 MP3 播放器道具的音源：绝对不能压，否则暂停后歌就没了
                    if (IsMp3ItemSource(s)) continue;
                    // 联机语音：3D 定位音源 / 名字带 voice 的一律不碰，
                    // 否则压过一次就再也回不到原音量（表现为队友声音越来越小）。
                    if (IsVoiceLike(s)) continue;
                    if (!first)
                    {
                        bool known = false;
                        for (int k = 0; k < _pauseSources.Count; k++)
                        {
                            if (_pauseSources[k] == s) { known = true; break; }
                        }
                        if (known) continue;               // 保留最初的基准音量
                    }
                    _pauseSources.Add(s);
                    _pauseVolumes.Add(s.volume);
                    if (sb != null && _pauseSources.Count <= 10)
                        sb.Append("\n    ").Append(PathOf(s.transform))
                          .Append(" len=").Append(s.clip.length.ToString("F1"))
                          .Append(" loop=").Append(s.loop)
                          .Append(" vol=").Append(s.volume.ToString("F2"))
                          .Append(" 3d=").Append(s.spatialBlend.ToString("F2"))
                          .Append(" play=").Append(s.isPlaying);
                }
                if (log)
                    Log.Info("暂停：已锁定 " + _pauseSources.Count + " 条原版长音源" + (sb == null ? "" : sb.ToString()));
            }
            catch (Exception ex) { Log.Warn("收集暂停音源失败：" + ex.Message); }
        }

        /// <summary>
        /// 是否像“玩家语音”：语音通常是 3D 定位音源，或者是名字里带 voice/mic/chat 的对象。
        /// 这类音源一旦被我们压过音量就再也调不回来（脚本不会每帧重设），
        /// 表现就是联机队友的麦克风声音越来越小，所以一律不碰。
        /// </summary>
        private static bool IsVoiceLike(AudioSource s)
        {
            try
            {
                if (s.spatialBlend > 0.5f) return true;      // 明显的 3D 定位音（语音/怪物脚步等）
                string n = PathOf(s.transform);
                if (string.IsNullOrEmpty(n)) return false;
                string low = n.ToLowerInvariant();
                return low.Contains("voice") || low.Contains("mic") || low.Contains("chat")
                    || low.Contains("speaker") || low.Contains("remoteplayer");
            }
            catch { return false; }
        }

        private static string PathOf(Transform t)
        {
            try
            {
                string p = t.name;
                Transform cur = t.parent;
                int guard = 0;
                while (cur != null && guard++ < 6) { p = cur.name + "/" + p; cur = cur.parent; }
                return p;
            }
            catch { return "?"; }
        }

        internal void MutePauseSources()
        {
            if (_pauseSources == null) return;
            if (_pauseActive) _lastPauseSeenAt = Time.unscaledTime;   // 心跳：还处在暂停中
            float dt = Time.unscaledDeltaTime;
            float target = _pauseActive ? 0f : 1f;
            // 1.2 秒淡出 / 1.2 秒淡入，和音乐盒自身的 1.5 秒交叉过渡接近
            _pauseFade = Mathf.MoveTowards(_pauseFade, target, dt / 1.2f);
            float f = Mathf.Clamp01(_pauseFade);

            for (int i = 0; i < _pauseSources.Count; i++)
            {
                AudioSource s = _pauseSources[i];
                if (s == null) continue;
                if (f <= 0.002f)
                {
                    s.mute = true;                 // 已经完全淡出，用 mute 兜底防止被推回
                    continue;
                }
                s.mute = false;
                // 用“暂停开始时记录的原音量 × 系数”，而不是 s.volume * f：
                // 后者对那些“只设置一次音量”的音源（MP3 播放器、部分环境音）会
                // 每帧累积衰减，暂停结束后变成 0，听起来就是“歌被顶掉且再也不响”。
                float baseVol = i < _pauseVolumes.Count ? _pauseVolumes[i] : 1f;
                if (baseVol > 0.001f) s.volume = baseVol * f;   // 基准本来就是 0 的别去写
            }
            if (!_pauseActive && f >= 0.999f) { ClearPauseSources(); return; }

            // 暂停期间可能有新音源被创建（过场/环境），定期重扫一次
            if (Time.unscaledTime >= _pauseRescanAt)
            {
                _pauseRescanAt = Time.unscaledTime + 1f;
                CollectPauseSources(false);
            }
        }

        internal void ClearPauseSources()
        {
            // 解除暂停时必须恢复 mute，否则原版音乐会被永久静音
            if (_pauseSources != null)
            {
                for (int i = 0; i < _pauseSources.Count; i++)
                {
                    AudioSource s = _pauseSources[i];
                    if (s != null) s.mute = false;
                    // 还原到最初的基准音量，避免中途取消暂停时留下一个被压小的值
                    if (s != null && i < _pauseVolumes.Count && _pauseVolumes[i] > 0.001f)
                        s.volume = _pauseVolumes[i];
                }
            }
            _pauseSources = null;
            _pauseVolumes = null;
        }

        private static bool IsOurSource(AudioSource s)
        {
            Transform t = s.transform;
            int guard = 0;
            while (t != null && guard++ < 16)
            {
                if (t.name.StartsWith("UC-MusicBox", StringComparison.Ordinal)) return true;
                t = t.parent;
            }
            return false;
        }

        private static bool InWorld()
        {
            try { return WorldGeneration.world != null && PlayerCamera.main != null; }
            catch { return false; }
        }

        private static Body LocalBody()
        {
            try { if (PlayerCamera.main != null) return PlayerCamera.main.body; }
            catch { }
            return null;
        }

        private bool IsAttackHurtActive()
        {
            Body b = LocalBody();
            if (b == null || WorldGeneration.world == null) return false;
            try
            {
                // 世界仍在生成（加载界面阶段）时不做战斗判定：
                // 此时身体/敌人刚初始化，threatMusicTime、疼痛值都会出现瞬时跳变，
                // 会把刚响起的加载音乐当成“低优先级一次性音乐”直接打断。
                if (WorldGeneration.world.generatingWorld) return false;

                // 只认“真的挨打/真的被怪盯上”，避免长期高疼痛值或残留辐射读数导致
                // 没有战斗也在放战斗音乐（例如靠近尸体时的环境音）。
                string src = null;
                // 离开液体：只保留一小段余音（2.5 秒），既不会“一出来就断”，
                // 也不会像之前那样被 8 秒受伤窗口拖十几秒。
                // “泡在液体里”的判定：
                //   inWater 只有头浸没时才是 true（玩家反馈：只泡到身体不算）；
                //   之前用 wetness 上升判断，结果第 7 层“多雨”环境也会一直涨 wetness，
                //   导致音乐一直响。现在改成直接查流体网格 FluidManager.GetLiquid(世界坐标)，
                //   下雨不会再误判。
                bool inLiquid = b.inWater || InLiquidAt(b);
                if (_wasInWater && !inLiquid) _hurtHoldUntil = Time.unscaledTime + 2.5f;
                _wasInWater = inLiquid;
                // 刚进一层（加载界面刚关）时游戏会播一次“受伤音”（落地/世界放置），
                // 那会把 attack_hurt 误当成战斗打断加载/进图音乐——听感就是
                // “加载音乐和进图音乐之间多出几段”。这里给 4 秒缓冲。
                bool justEnteredLayer = Time.unscaledTime - _layerEnteredAt < 4f;
                // 离开液体后，溺水造成的“刚受伤”不该再顶 8 秒（否则水里的音乐拖很久）。
                // _lastDamageInWater 记录最近一次受伤是不是在液体里发生的。
                bool damageWasInWater = _lastDamageInWater && !inLiquid;
                if (!justEnteredLayer && !damageWasInWater && Time.unscaledTime - LastDamageTime < 8f) src = "刚受伤";
                // 泡在液体里：溺水伤害是间歇性的（有时十几秒才掉一次血），
                // 只靠“刚受伤”窗口会出现“放一段→淡出→过一会又从头放”。
                // Body.inWater 只要还在液体里就是 true，能保证这一段音乐连续。
                else if (inLiquid) src = "在液体中";
                else if (PlayerCamera.main != null && PlayerCamera.main.threatMusicTime > 0f)
                    src = "原版威胁音乐(threat=" + PlayerCamera.main.threatMusicTime.ToString("F1") + ")";
                else if (PainSpikeDetected(b))
                    src = "疼痛骤增(pain=" + b.averagePain.ToString("F1") + ")";
                // 地震：原版强度在 0.05 附近来回抖，阈值太低会让战斗音乐反复淡出/重播
                else if (WorldGeneration.world.earthquakeIntensity > 0.15f)
                    src = "地震(" + WorldGeneration.world.earthquakeIntensity.ToString("F2") + ")";
                else if (InLabEscape())
                    src = "实验室逃逸（替代原版警报音乐）";

                if (src != null)
                {
                    // 退出保持：战斗/受伤这类状态在边界会抖，短空档不该让音乐淡出重来
                    _hurtHoldUntil = Time.unscaledTime + 4f;
                    Log.Throttled("attack_hurt_src", 3f, "attack_hurt 触发源：" + src);
                    return true;
                }
                if (Time.unscaledTime < _hurtHoldUntil) return true;
            }
            catch (Exception ex) { Log.Error("攻击/受伤状态判定异常：", ex); }
            return false;
        }

        private float _hurtHoldUntil = -999f;

        /// <summary>最近一次受伤是否发生在液体里（溺水）。离开液体后不再算“刚受伤”。</summary>
        private bool _lastDamageInWater;
        private bool _wasInWater;
        private float _lastWetness;

        /// <summary>
        /// 身体是否真的泡在液体里：直接查 FluidManager 的流体网格（按世界坐标）。
        /// 用躯干（DownTorso）所在格有没有液体来判断——水淹到腰/腿才算“泡在液体里”；
        /// 之前还额外检查了脚下一小格，结果浅水坑/薄积水层也会触发（第 9 层战斗音乐一直响）。
        /// 头浸没的情况由原生 Body.inWater 覆盖。
        /// </summary>
        private static bool InLiquidAt(Body b)
        {
            try
            {
                if (b == null) return false;
                FluidManager fm = FluidManager.main;
                if (fm == null) return false;
                Limb[] limbs = null;
                try
                {
                    if (_bodyLimbsField == null) _bodyLimbsField = AccessTools.Field(typeof(Body), "limbs");
                    if (_bodyLimbsField != null) limbs = _bodyLimbsField.GetValue(b) as Limb[];
                }
                catch { }
                bool torso = false, feet = false;
                if (limbs != null && limbs.Length > 2 && limbs[2] != null)
                {
                    torso = fm.GetLiquid(limbs[2].transform.position) > 0;
                }
                if (limbs != null && limbs.Length > 6 && limbs[6] != null)
                {
                    feet = fm.GetLiquid(limbs[6].transform.position) > 0;
                }
                if (torso)
                {
                    Log.Throttled("liquid_diag", 10f, "液体判定：躯干在液体中（inWater=" + b.inWater + " 脚=" + feet + "）");
                    return true;
                }
                return false;
            }
            catch { return false; }
        }

        private static FieldInfo _bodyLimbsField;

        /// <summary>由 HearDamageSound 后置补丁调用：记录受伤时间，并区分是不是液体里的溺水伤害。</summary>
        internal void NoteDamage()
        {
            LastDamageTime = Time.unscaledTime;
            try
            {
                Body b = LocalBody();
                _lastDamageInWater = b != null && (b.inWater || InLiquidAt(b));
            }
            catch { _lastDamageInWater = false; }
        }

        /// <summary>最近一次“进入新一层/新关卡”的时刻（加载界面关闭或层号变化）。</summary>
        private float _layerEnteredAt = -999f;

        /// <summary>
        /// 地球实验室（大白褂被杀之后）进入逃逸流程：原版会放一段很吵的“警报”音乐，
        /// 这段时间战斗音乐要常驻，不管还有没有敌人在打你。
        /// </summary>
        private static bool InLabEscape()
        {
            try
            {
                EndLabScript lab = EndLabScript.instance;
                return lab != null && lab.doingEscape;
            }
            catch { return false; }
        }


        private static bool IsTrading()
        {
            try
            {
                PlayerCamera pc = PlayerCamera.main;
                return pc != null && pc.tradeMenu != null && pc.tradeMenu.activeSelf;
            }
            catch { return false; }
        }

        private float _worldSince = -1f;
        private int _lastDepth = -1;
        private float _lastWaitingAt = -999f;
        private int _lastWaitingDepth = int.MinValue;
        private float _waitingGuardUntil = -999f;
        private float _inMapGuardUntil = -999f;

        /// <summary>in_map 播放后的一小段独占期，避免刚进图就被战斗音乐顶掉。</summary>
        internal bool InMapGuardActive
        {
            get { return Time.unscaledTime < _inMapGuardUntil; }
        }

        /// <summary>加载音乐刚开始播时给它一段独占期，避免 in_map 立刻抢走。</summary>
        internal bool WaitingGuardActive
        {
            get { return Time.unscaledTime < _waitingGuardUntil; }
        }

        /// <summary>同一层在短时间内只播一次加载音乐（RegenerateWorld 与层变化检测互斥）。</summary>
        internal bool ShouldSkipWaiting(int depth)
        {
            // 已经有“进入地图音乐”响过了，说明这一趟下降已经结束：
            // 此时再来的加载音乐都是迟到的重复（RegenerateWorld 在图层生成结束后才回调，
            // 读到的 depth 已经是新层，跟加载界面那次的 depth 对不上，只能靠这条挡）。
            if (Time.unscaledTime - _inMapPlayedAt < 6f) return true;
            // 一趟下降只播一次加载音乐。
            // 注意不能按 depth 去重：同一趟下降里各条路径读到的 biomeDepth 会变
            //（RegenerateWorld 用旧层深度、层变化检测用新层深度），
            // 实测第 5 层就被播了两首（waiting_map_4 然后 waiting_map_3）。
            // 改成“本次加载是否已播过”的状态位：新的加载界面出现（上升沿）才重置，
            // 30 秒超时兜底（纯传送类跳层没有加载界面时也能恢复）。
            if (_waitingPlayedThisLoad)
            {
                if (Time.unscaledTime - _waitingPlayedSince < 30f) return true;
                _waitingPlayedThisLoad = false;
            }
            return false;
        }

        /// <summary>本次“加载/传送”流程里是否已经播过加载音乐。</summary>
        private bool _waitingPlayedThisLoad;
        private float _waitingPlayedSince;
        private float _inMapPlayedAt = -999f;

        /// <summary>
        /// 按“即将进入的层”选择加载音乐：
        /// 从菜单/新开一局（world 还不存在或 depth ≤ 0）→ waiting_map_1；
        /// 已经在世界里继续下降（depth ≥ 1）→ waiting_map_2..12 随机池。
        /// 之前用 depth ≤ 1 判断，第二层下降时 depth 还是 1，于是错播了第一层那首。
        /// </summary>
        internal void PlayWaitingForNewLayer(string reason)
        {
            bool firstLayer = true;
            try
            {
                WorldGeneration w = WorldGeneration.world;
                firstLayer = w == null || w.biomeDepth <= 0;
            }
            catch { }
            // 显式传 0 / 1：0 = 第一层（waiting_map_1），1 = 从 waiting_map_2 开始的随机池
            PlayEvent(MusicEvent.WaitingMap, firstLayer ? 0 : 1,
                reason + (firstLayer ? "（第一层）" : "（第二层及以后）"));
        }

        /// <summary>
        /// 兜底层级切换检测：指令传送/开发者跳层不一定走 RegenerateWorld，
        /// 这里直接盯 biomeDepth 变化，确保每换一层都有“加载地图界面音乐”。
        /// </summary>
        private void TrackDepthChange()
        {
            try
            {
                // 用 world 是否存在判断，而不是 InWorld()（后者还要求 PlayerCamera，
                // 传送瞬间可能为空，导致漏掉一次层变化）。
                if (WorldGeneration.world == null) { _lastDepth = -1; return; }
                int d = CurrentDepth();

                // 重建世界（指令传送/读档）后 _lastDepth 会归 -1：
                // 这时也要按“刚进入该层”处理，否则深处会一直没有加载音乐。
                if (_lastDepth < 0)
                {
                    if (d > 1)
                    {
                        _inMapTaken.Remove(d);
                        _inMapFailBackoff = -999f;
                        if (!ShouldSkipWaiting(d))
                        {
                            PlayWaitingForNewLayer("进入已有世界（biomeDepth=" + d + "）");
                        }
                    }
                    _lastDepth = d;
                    return;
                }

                if (_lastDepth >= 0 && d != _lastDepth)
                {
                    // 换层（含指令传送）时允许这一层重新播一次“进入地图音乐”
                    _inMapTaken.Remove(d);
                    _inMapFailBackoff = -999f;
                    _layerEnteredAt = Time.unscaledTime;          // 换层同样给“刚受伤”缓冲
                    if (!ShouldSkipWaiting(d))
                    {
                        PlayWaitingForNewLayer("层变化（biomeDepth=" + d + "）");
                    }
                    Log.Info("检测到层级变化：" + _lastDepth + " -> " + d);
                }
                _lastDepth = d;
            }
            catch (Exception ex) { Log.Warn("层级变化检测失败：" + ex.Message); }
        }
        private float _nextInMapDiag;
        private static FieldInfo _loadingObjectField;

        /// <summary>in_map 迟迟不播时，每 3 秒打印一次卡在哪一步，便于一次定位。</summary>
        private void DiagInMapAttempt(int depth)
        {
            if (Time.unscaledTime < _nextInMapDiag) return;
            _nextInMapDiag = Time.unscaledTime + 3f;
            try
            {
                WorldGeneration w = WorldGeneration.world;
                Log.Info("[DIAG] in_map 等待中：depth=" + depth
                    + " generating=" + (w != null && w.generatingWorld)
                    + " loading=" + IsLoadingScreenVisible()
                    + " sinceFinished=" + (w == null ? -1f : w.timeSinceFinishedGeneration).ToString("F1")
                    + " worldSince=" + (_worldSince > 0f ? (Time.unscaledTime - _worldSince) : -1f).ToString("F1")
                    + " introReady=" + IsBiomeIntroReady()
                    + " cur=" + (_currentEvent.HasValue ? _currentEvent.Value.ToString() : "null"));
            }
            catch { }
        }

        internal bool IsLoadingScreenVisible()
        {
            try
            {
                WorldGeneration w = WorldGeneration.world;
                if (w == null) return false;
                if (_loadingObjectField == null)
                    _loadingObjectField = AccessTools.Field(typeof(WorldGeneration), "loadingObject");
                if (_loadingObjectField == null) return false;
                GameObject lo = _loadingObjectField.GetValue(w) as GameObject;
                return lo != null && lo.activeInHierarchy;
            }
            catch { return false; }
        }

        /// <summary>
        /// “第一层窗口”是否已经出现。三个信号任一成立即可：
        ///   1. 层标题（biomeTitle）已激活 —— 这就是玩家看到的那个窗口；
        ///   2. 生成完成且过了 1.5 秒；
        ///   3. 进入世界超过 4 秒（兜底：generatingWorld 这个标志在某些流程里可能一直是 true）。
        /// </summary>
        private bool IsBiomeIntroReady()
        {
            try
            {
                WorldGeneration w = WorldGeneration.world;
                if (w == null) return false;

                // ① 世界还在生成：绝不播 in_map
                if (w.generatingWorld) return false;

                // ② 加载界面还开着：视为还没进入地图。
                //    之前这里用“进世界 N 秒”强制放行，结果 in_map 在等待界面就响了，
                //    随后被 waiting_map 打断，进图后反而不再播。
                if (IsLoadingScreenVisible())
                {
                    // 仅在明显卡住（生成早已结束、加载界面 >10 秒还没关）时才放行兜底
                    bool stuck = w.timeSinceFinishedGeneration > 0f
                        && w.timeSinceFinishedGeneration < 999f
                        && _worldSince > 0f
                        && Time.unscaledTime - _worldSince > 10f;
                    return stuck;
                }

                if (w.biomeTitle != null && w.biomeTitle.gameObject.activeInHierarchy) return true;
                // timeSinceFinishedGeneration 初始占位值是 1000，必须排除
                if (w.timeSinceFinishedGeneration > 2f && w.timeSinceFinishedGeneration < 999f) return true;
                if (_worldSince > 0f && Time.unscaledTime - _worldSince > 4f) return true;
            }
            catch { }
            return false;
        }

        /// <summary>每帧维护“进入世界”的起始时间，供兜底判断使用。</summary>
        private void TrackWorldDwell()
        {
            if (InWorld())
            {
                if (_worldSince < 0f) _worldSince = Time.unscaledTime;
            }
            else _worldSince = -1f;
        }

        private bool IsArticulosActive()
        {
            Body b = LocalBody();
            if (b == null || WorldGeneration.world == null) return false;
            try
            {
                if (WorldGeneration.world.generatingWorld) return false;
                if (b.brainDying) return true;
                if (b.isDying) return true;                      // 濒临死亡
                if (RadiationLine.line != null && RadiationLine.line.active)
                {
                    float dy = Mathf.Abs(RadiationLine.line.transform.position.y - b.transform.position.y);
                    if (dy < 75f) return true;
                }
            }
            catch (Exception ex) { Log.Error("濒死状态判定异常：", ex); }
            return false;
        }

        /// <summary>辐射线是否正在接近（用于区分 articulos / articulos_2 两段）。</summary>
        private static bool IsRadiatingNow()
        {
            try
            {
                Body b = LocalBody();
                if (b == null) return false;
                if (RadiationLine.line == null || !RadiationLine.line.active) return false;
                float dy = Mathf.Abs(RadiationLine.line.transform.position.y - b.transform.position.y);
                return dy < 75f;
            }
            catch { return false; }
        }

        private bool PainSpikeDetected(Body b)
        {
            float now = Time.unscaledTime;
            if (now - _lastPainCheck < 0.25f) return now < _painSpikeUntil;
            _lastPainCheck = now;
            float pain = b.averagePain;
            // 只在已经有明显疼痛时才算“突发”，避免 0→5 这种噪音级波动触发战斗音乐
            if (_lastPain >= 0f && pain > 25f && pain - _lastPain > 8f) _painSpikeUntil = now + 4f;
            _lastPain = pain;
            return now < _painSpikeUntil;
        }

        // ===============================================================
        // 回退压制 / 层记录
        // ===============================================================
        // ===============================================================
        // 压制原版“战斗威胁音轨”（drone）
        // 虫子/守卫/蜘蛛等触发的是 MusicManager 的 droneSources，而不是主 source，
        // 只拦截 PlaySong 压不住它们，会听到原版战斗音乐叠在音乐盒上。
        // ===============================================================
        private static FieldInfo _droneSourcesField;

        /// <summary>
        /// 统一处理原版 drone 音轨：
        /// 只压“原版音乐”——战斗主题（currentThreatTheme）与交易主题（索引 16）。
        /// 环境/身体状态类音轨不碰，交还原版自己控制（用户要的是“音乐变闷”，不是环境音）。
        /// </summary>
        /// <summary>过场/结局类原版音轨：即使选了音乐盒也放行（剧情演出需要）。</summary>
        internal static bool IsCutsceneClip(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.StartsWith("surfacebreach", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("escapeend", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("levelup", StringComparison.OrdinalIgnoreCase);
        }

        internal void DuckVanillaDrones()
        {
            try
            {
                // 什么时候才压原版音乐层：
                //   ① 本模组事件音乐正在放；
                //   ② 玩家在用 MP3 播放器（原版菜单或联机模组的 mp3play 道具）。
                // 之前只看 ①，于是“用 MP3 播放器时 _currentEvent 被清空”→ 直接 return，
                // 原版中场音乐就压不住了（正是这次反馈的现象）。
                bool busy = _currentEvent.HasValue || Mp3Busy;
                if (!busy) return;                        // 既没有我们的音乐也没有 MP3：交给原版自己管
                MusicManager mm = MusicManager.main;
                PlayerCamera pc = PlayerCamera.main;
                if (mm == null) return;
                if (_droneSourcesField == null)
                    _droneSourcesField = AccessTools.Field(typeof(MusicManager), "droneSources");
                if (_droneSourcesField == null) return;
                List<AudioSource> drones = _droneSourcesField.GetValue(mm) as List<AudioSource>;
                if (drones == null) return;

                int threat = pc != null ? pc.currentThreatTheme : -1;
                for (int i = 0; i < drones.Count; i++)
                {
                    AudioSource s = drones[i];
                    if (s == null || !s.isPlaying) continue;
                    // 选了音乐盒 = 原版音乐全部让位：droneSources 是 MusicManager 的
                    // “音乐层”总线（疼痛/濒死/辐射/威胁/交易/地震/层 BGM…都在这里），
                    // 之前只压了几个下标，剩下的（例如第 5~9 层的中场层）就会漏出来，
                    // 听起来就是“时不时冒一下原版中场音乐”。
                    // 真正的环境音（caveAudio / underWaterSource / genPodSource）不在这条总线上，
                    // 不受影响。
                    bool isVanillaMusic = !string.IsNullOrEmpty(_box);
                    if (i == threat || i == TradeDroneIndex || i == EarthquakeDroneIndex) isVanillaMusic = true;

                    // 疼痛(0)/濒死(1)/辐射(14) 这几条是“原版情绪音乐”，
                    // 在对应事件下必须让位，否则会与音乐盒叠在一起（受伤时最明显）。
                    if (_currentEvent == MusicEvent.AttackHurt && (i == 0 || i == 1)) isVanillaMusic = true;
                    if (_currentEvent == MusicEvent.Articulos && (i == 0 || i == 1 || i == 14)) isVanillaMusic = true;
                    if (_currentEvent == MusicEvent.Die && (i == 0 || i == 1)) isVanillaMusic = true;

                    // 暂停：整屏都被暂停界面盖住，此时只应听到 suspend，
                    // 所有原版 drone（疼痛/水下/辐射/体力…）一律压掉。
                    if (_currentEvent == MusicEvent.Suspend) isVanillaMusic = true;

                    if (isVanillaMusic) s.volume = 0f;
                }

                DiagDrones(drones);
            }
            catch (Exception ex) { Log.Error("处理原版 drone 音轨失败：", ex); }
        }

        /// <summary>每 20 秒打印一次 drone 列表，便于核对哪条是漏出来的原版音乐。</summary>
        private float _nextDroneDiag;
        private void DiagDrones(List<AudioSource> drones)
        {
            if (Time.unscaledTime < _nextDroneDiag) return;
            _nextDroneDiag = Time.unscaledTime + 20f;
            if (drones == null) return;
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < drones.Count; i++)
            {
                AudioSource s = drones[i];
                if (s == null) continue;
                sb.Append("\n    #").Append(i)
                  .Append(" play=").Append(s.isPlaying)
                  .Append(" vol=").Append(s.volume.ToString("F2"))
                  .Append(" len=").Append(s.clip != null ? s.clip.length.ToString("F1") : "-")
                  .Append(" clip=").Append(s.clip != null ? s.clip.name : "-");
            }
            Log.Info("[DIAG] drone 列表（" + drones.Count + " 条）" + sb.ToString());
        }

        /// <summary>
        /// 原版的“闷音”程度：PlayerCamera.muteTimeVolume = Clamp(-globalMuteTime*15, -80, 0) dB。
        /// 对话/交易/过场会把它拉低。这里映射成 0.45~1 的系数：
        /// 音乐会明显变闷、变小，但不会像原版那样被压到 -80dB 直接消失。
        /// </summary>
        private static FieldInfo _lowCutoffField;

        /// <summary>
        /// 读取原版音乐总线的低通截止频率（MusicManager.lowCutoff）。
        /// 这是原版真正用来表现“闷”的变量：活着时它一路降到约 300Hz，
        /// 进图后 BGM 会明显变闷；死亡时才回到 30000Hz。
        /// 我们把它同步到音乐盒的低通滤波器上，听感就与原版一致。
        /// </summary>
        internal float ComputeVanillaCutoff()
        {
            try
            {
                MusicManager mm = MusicManager.main;
                if (mm == null) return 0f;
                if (_lowCutoffField == null)
                    _lowCutoffField = AccessTools.Field(typeof(MusicManager), "lowCutoff");
                if (_lowCutoffField == null) return 0f;
                object raw = _lowCutoffField.GetValue(mm);
                if (!(raw is float)) return 0f;
                float v = (float)raw;
                if (v < 120f || v > 21000f) return 0f;
                // 原版活着时它会降到 250~300，如果完全照搬会把音乐压成只剩低频，
                // 这里设一个 700Hz 下限：保留明显的“闷”，但仍听得清旋律。
                if (v < 700f) v = 700f;
                return v;
            }
            catch { return 0f; }
        }

        /// <summary>交易界面固定的闷音系数（越小越闷、越小声）。0.55 ≈ 音量 −5dB。</summary>
        private const float TradeDuck = 0.55f;

        internal float ComputeDuckFactor()
        {
            float duck = 1f;
            try
            {
                PlayerCamera pc = PlayerCamera.main;
                if (pc != null)
                {
                    // 注意：muteTimeVolume 只有“声音炮/致聋”这类效果才会把 globalMuteTime 抬高，
                    // 交易与对话并不会改它（globalMuteTime 平时只是 MoveTowards 回 0）。
                    // 所以交易必须单独给一个固定值，否则永远 duck=1，听不出闷。
                    float db = pc.muteTimeVolume;
                    if (db < -0.5f) duck = Mathf.Clamp(Mathf.Pow(10f, db / 20f), 0.25f, 1f);
                }
            }
            catch { }
            if (IsTrading()) duck = Mathf.Min(duck, TradeDuck);
            // 刚进入世界的前 3 秒给一点“闷”的过渡（原版进图时也是从闷到通透），
            // 让 in_map 淡入时不至于太亮、太突然。
            if (_worldSince > 0f)
            {
                float t = Time.unscaledTime - _worldSince;
                if (t < 3f) duck = Mathf.Min(duck, Mathf.Lerp(0.8f, 1f, t / 3f));
            }
            return duck;
        }

        /// <summary>
        /// 原版交易界面的 drone 索引（MusicManager.Update 里 tradeMenu.activeSelf 时激活的那条）。
        /// 不压它就会听到原版交易音乐混在 choose_part 上。
        /// </summary>
        private const int TradeDroneIndex = 16;
        /// <summary>地震氛围音轨（earthquakeIntensity > 0 时激活的那条）。</summary>
        private const int EarthquakeDroneIndex = 13;


        internal bool ShouldMuteVanilla()
        {
            if (!FallbackMuteMode && !PatchingFailed) return false;
            if (!_currentEvent.HasValue) return false;
            return Engine != null && Engine.IsTagPlaying(TagOf(_currentEvent.Value));
        }

        internal void MarkInMapTaken(int depth) { _inMapTaken[depth] = true; }
        internal bool IsInMapTaken(int depth) { return _inMapTaken.ContainsKey(depth); }
        internal void ClearInMapTaken()
        {
            _inMapTaken.Clear();
            _inMapFailBackoff = -999f;
            RegenCount = 0;
            FirstLoadingPlayed = false;
        }

        /// <summary>本局世界生成的次数（第一层 = 1，第二层 = 2 …）。</summary>
        internal int RegenCount;

        /// <summary>第一层的“加载地图音乐”是否已经播过（由 StartRun 负责）。</summary>
        internal bool FirstLoadingPlayed;

        internal static int CurrentDepth()
        {
            try { return WorldGeneration.world != null ? WorldGeneration.world.biomeDepth : 0; }
            catch { return 0; }
        }

        /// <summary>
        /// 原版 StopSong 是否应该连带停掉本模组的音乐。
        /// 一次性音乐（加载/进入地图/死亡/结局）必须独立播完：原版在进图协程里会多次
        /// StopSong，如果跟着停，就会出现“刚进地图音乐响一下就没了，而且之后不再重播”。
        /// </summary>
        internal bool ShouldStopWithVanilla()
        {
            if (!_currentEvent.HasValue) return true;
            return !_currentIsOneShot;
        }

        // ===============================================================
        // 原版音轨 -> 事件
        // ===============================================================
        internal static MusicEvent? EventForClip(AudioClip clip)
        {
            if (clip == null) return null;
            try
            {
                MusicManager mm = MusicManager.main;
                if (mm != null)
                {
                    if (clip == mm.dyingClip) return MusicEvent.Articulos;
                    if (clip == mm.deadClip) return MusicEvent.Die;
                }
                string n = clip.name;
                if (string.IsNullOrEmpty(n)) return null;
                if (string.Equals(n, EventDef.ClipFreedom, StringComparison.OrdinalIgnoreCase)) return MusicEvent.Result3;
                if (string.Equals(n, EventDef.ClipEndLabDrone, StringComparison.OrdinalIgnoreCase)) return MusicEvent.Result2;
                if (string.Equals(n, EventDef.ClipBiopod, StringComparison.OrdinalIgnoreCase)) return MusicEvent.Result1;
                if (string.Equals(n, EventDef.ClipWhatHaveIDone, StringComparison.OrdinalIgnoreCase)) return MusicEvent.Die;
                if (string.Equals(n, EventDef.ClipThornbackDefeat, StringComparison.OrdinalIgnoreCase)) return MusicEvent.Result2;
                if (n.IndexOf(EventDef.ClipTutorial, StringComparison.OrdinalIgnoreCase) >= 0) return MusicEvent.InMap;
            }
            catch (Exception ex) { Log.Error("音频剪辑识别异常：", ex); }
            return null;
        }
    }

    /// <summary>每帧驱动音频引擎与状态机。</summary>
    public sealed class MusicBoxHost : MonoBehaviour
    {
        internal AudioEngine Engine;
        internal MusicBoxPlugin Plugin;
        // 说明：驱动逻辑已挪到 MusicBoxPlugin.Update（BepInEx Manager 组件必定收到
        // Unity 消息）。这个宿主只作为 AudioEngine 的父节点与音量源容器存在，
        // 不再承担每帧驱动，避免“宿主被创建但 Update 不被调用”导致状态机静默失效。
    }
}
