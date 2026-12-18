using System;
using System.Collections.Generic;
using UnityEngine;
#if UNITY_ANDROID && !UNITY_EDITOR
using UnityEngine.Android;
using ByteDance.PICO.Platform;
using ByteDance.PICO.Platform.CLIB;
using ByteDance.PICO.Platform.Framework;
using ByteDance.PICO.Platform.Models;
using ByteDance.PICO.Platform.Service;
#endif

namespace SpatialDemo.Runtime
{
    [Serializable]
    public class HoloSightVoiceConfigData
    {
        public string picoAppId = "";
        public bool preferPicoSpeechService = true;
        public int listenWindowMs = 6000;
        public string languageTag = "zh-CN";
    }

    /// <summary>
    /// Multi-Backend Non-Blocking Chinese Voice Command Pipeline for PICO OS 6.3 Spatial Mode:
    ///   - Tier 1: Official PICO Platform SpeechService (streaming Chinese ASR + VAD, activates automatically once picoAppId is set in Resources/HoloSightVoiceConfig.json)
    ///   - Tier 2: Zero-Config Android Native SpeechRecognizer fallback (AndroidJavaObject + RecognitionListener, works even without AppID when ROM speech service is present)
    ///   - Tier 3: Editor / Emulator deterministic voice simulation (press [V] or click Top Island Voice Pill to test the exact same Parser -> CommandBus -> 3D Specimen pipeline!)
    ///   - NEVER blocks or crashes when offline or mic permission is denied (graceful silent degrade).
    /// </summary>
    public class SpatialVoiceController : MonoBehaviour
    {
        [Header("Wiring")]
        public SpatialCommandBus commandBus;

        [Header("Config (or leave empty to auto-load Resources/HoloSightVoiceConfig.json)")]
        public string picoAppIdOverride = "";
        public int listenDurationMs = 6000;

        public bool IsListening { get; private set; }
        public string ActiveBackendName { get; private set; } = "就绪";
        public string LastRecognizedText { get; private set; } = string.Empty;

        private HoloSightVoiceConfigData _cfg;
        private bool _picoAsrReady;
        private bool _picoInitAttempted;
        private float _listenTimeoutAt;
        private readonly Queue<Action> _mainThreadQueue = new Queue<Action>();

        // Simulated voice cycle for Editor / Emulator end-to-end verification
        private static readonly string[] SimVoiceUtterances =
        {
            "把主板拿出来",
            "放大一点",
            "放回去",
            "高危排线",
            "并排拆解",
            "把摇杆拿出来",
            "放回去"
        };
        private int _simUtteranceIdx;
        private float _simFireAt = -1f;
        private string _simPendingText;

#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject _androidRecognizer;
        private AndroidSpeechListenerProxy _androidListener;
#endif

        private bool _voiceReady;
        private void Start()
        {
            if(GetComponent<SpatialWeekendController>()?.PickingDevice!=true) EnsureReady();
        }

        public void EnsureReady()
        {
            if (_voiceReady)return;
            _voiceReady=true;
            LoadConfig();
            InitializeVoiceBackendsAsync();
        }

        private void OnDestroy()
        {
            StopListening();
#if UNITY_ANDROID && !UNITY_EDITOR
            CleanupAndroidRecognizer();
#endif
        }

        private void Update()
        {
            lock (_mainThreadQueue)
            {
                while (_mainThreadQueue.Count > 0)
                    _mainThreadQueue.Dequeue()?.Invoke();
            }

            if (IsListening && _simFireAt > 0f && Time.unscaledTime >= _simFireAt)
            {
                string spoken = _simPendingText;
                _simFireAt = -1f;
                _simPendingText = null;
                IsListening = false;
                HandleTranscript(spoken, isFinal: true);
            }
            else if (IsListening && Time.unscaledTime > _listenTimeoutAt)
            {
                StopListening();
            }
        }

        private void LoadConfig()
        {
            _cfg = new HoloSightVoiceConfigData { listenWindowMs = listenDurationMs };
            try
            {
                TextAsset ta = Resources.Load<TextAsset>("HoloSightVoiceConfig");
                if (ta != null && !string.IsNullOrWhiteSpace(ta.text))
                {
                    var loaded = JsonUtility.FromJson<HoloSightVoiceConfigData>(ta.text);
                    if (loaded != null) _cfg = loaded;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpatialVoice] Failed loading HoloSightVoiceConfig.json: " + ex.Message);
            }

            if (!string.IsNullOrWhiteSpace(picoAppIdOverride))
                _cfg.picoAppId = picoAppIdOverride.Trim();
            if (_cfg.listenWindowMs < 2000) _cfg.listenWindowMs = 6000;
        }

        private void InitializeVoiceBackendsAsync()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                if (!Permission.HasUserAuthorizedPermission(Permission.Microphone))
                    Permission.RequestUserPermission(Permission.Microphone);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpatialVoice] Microphone permission request skipped: " + ex.Message);
            }

            string devModel = (UnityEngine.SystemInfo.deviceModel ?? string.Empty).ToLowerInvariant();
            bool isEmulator = devModel.Contains("swan_x86_64") || devModel.Contains("emulator");
            if (isEmulator)
            {
                ActiveBackendName = "模拟器语音链路";
                return;
            }

            if (_cfg.preferPicoSpeechService && !string.IsNullOrWhiteSpace(_cfg.picoAppId) && !_picoInitAttempted)
            {
                _picoInitAttempted = true;
                try
                {
                    ActiveBackendName = "PICO ASR 初始化中";
                    CoreService.AsyncInitialize(_cfg.picoAppId).OnComplete(msg =>
                    {
                        EnqueueMain(() =>
                        {
                            if (msg == null || msg.IsError)
                            {
                                Debug.LogWarning($"[SpatialVoice] PICO CoreService init failed ({msg?.Error?.Message}); falling back to Android SpeechRecognizer.");
                                ActiveBackendName = "Android 语音兜底";
                                return;
                            }
                            try
                            {
                                var initRes = SpeechService.InitAsrEngine();
                                if (initRes == AsrEngineInitResult.Success || initRes == AsrEngineInitResult.AlreadyInitialized)
                                {
                                    SpeechService.SetOnAsrResultCallback(OnPicoAsrResult);
                                    SpeechService.SetOnSpeechErrorCallback(OnPicoSpeechError);
                                    _picoAsrReady = true;
                                    ActiveBackendName = "PICO 官方流式 ASR";
                                    Debug.Log("[SpatialVoice] PICO SpeechService ASR engine READY!");
                                }
                                else
                                {
                                    Debug.LogWarning($"[SpatialVoice] PICO InitAsrEngine returned {initRes}; using Android fallback.");
                                    ActiveBackendName = "Android 语音兜底";
                                }
                            }
                            catch (Exception ex)
                            {
                                Debug.LogWarning("[SpatialVoice] PICO SpeechService init exception: " + ex.Message);
                                ActiveBackendName = "Android 语音兜底";
                            }
                        });
                    });
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[SpatialVoice] CoreService.AsyncInitialize skipped: " + ex.Message);
                    ActiveBackendName = "Android 语音兜底";
                }
            }
            else
            {
                ActiveBackendName = string.IsNullOrWhiteSpace(_cfg.picoAppId) ? "Android 语音 (待填 AppID)" : "Android 语音兜底";
            }
#else
            ActiveBackendName = "Editor 语音测试链路";
#endif
        }

        public void ToggleListening()
        {
            if (IsListening) StopListening();
            else StartListening();
        }

        public void StartListening()
        {
            EnsureReady();
            if (IsListening) return;

#if UNITY_ANDROID && !UNITY_EDITOR
            string devModel = (UnityEngine.SystemInfo.deviceModel ?? string.Empty).ToLowerInvariant();
            bool isEmulator = devModel.Contains("swan_x86_64") || devModel.Contains("emulator");
            if (isEmulator)
            {
                StartSimulatedListen(SimVoiceUtterances[_simUtteranceIdx++ % SimVoiceUtterances.Length]);
                return;
            }

            if (!Permission.HasUserAuthorizedPermission(Permission.Microphone))
            {
                Permission.RequestUserPermission(Permission.Microphone);
                commandBus?.ShowBanner("请先授权麦克风权限以开启语音指令", new Color(1.00f, 0.72f, 0.24f, 1f), 3.0f);
                return;
            }

            if (_picoAsrReady)
            {
                try
                {
                    int rc = SpeechService.StartAsr(autoStop: true, showPunctual: false, vadMaxDurationInSeconds: _cfg.listenWindowMs);
                    if (rc == 0)
                    {
                        IsListening = true;
                        _listenTimeoutAt = Time.unscaledTime + (_cfg.listenWindowMs / 1000f) + 1.5f;
                        commandBus?.ShowBanner("语音聆听中 · 请说指令（如：把主板拿出来 / 高危排线）", new Color(0.30f, 0.80f, 1.00f, 1f), 6.5f);
                        return;
                    }
                    Debug.LogWarning($"[SpatialVoice] SpeechService.StartAsr returned {rc}, trying Android SpeechRecognizer.");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[SpatialVoice] PICO StartAsr exception: " + ex.Message);
                }
            }

            // Tier 2 Fallback: Native Android SpeechRecognizer (non-blocking)
            if (TryStartAndroidSpeechRecognizer())
            {
                IsListening = true;
                _listenTimeoutAt = Time.unscaledTime + (_cfg.listenWindowMs / 1000f) + 1.5f;
                commandBus?.ShowBanner("语音聆听中 (Android) · 请说拆机指令...", new Color(0.30f, 0.80f, 1.00f, 1f), 6.5f);
                return;
            }

            commandBus?.ShowBanner("离线模式 · 可继续使用眼手点击与裸手手势", new Color(0.32f, 0.80f, 1.00f, 1f), 3.0f);
#else
            StartSimulatedListen(SimVoiceUtterances[_simUtteranceIdx++ % SimVoiceUtterances.Length]);
#endif
        }

        public void StopListening()
        {
            if (!IsListening) return;
            IsListening = false;
            _simFireAt = -1f;
#if UNITY_ANDROID && !UNITY_EDITOR
            if (_picoAsrReady)
            {
                try { SpeechService.StopAsr(); } catch { }
            }
            StopAndroidSpeechRecognizer();
#endif
        }

        /// <summary>
        /// Programmatically runs a real spoken Chinese sentence through the EXACT production parser & CommandBus!
        /// </summary>
        public void SimulateVoiceUtterance(string chineseText, float listenLeadSeconds = 0.0f)
        {
            if (string.IsNullOrWhiteSpace(chineseText)) return;
            if (listenLeadSeconds <= 0.01f)
            {
                IsListening = false;
                HandleTranscript(chineseText, isFinal: true);
            }
            else
            {
                StartSimulatedListen(chineseText, listenLeadSeconds);
            }
        }

        private void StartSimulatedListen(string text, float delaySec = 0.85f)
        {
            IsListening = true;
            _simPendingText = text;
            _simFireAt = Time.unscaledTime + delaySec;
            _listenTimeoutAt = Time.unscaledTime + delaySec + 2.0f;
            commandBus?.ShowBanner($"语音聆听中 · 识别预览：“{text}”...", new Color(0.30f, 0.80f, 1.00f, 1f), delaySec + 0.5f);
        }

        private void HandleTranscript(string rawText, bool isFinal)
        {
            if (string.IsNullOrWhiteSpace(rawText)) return;
            LastRecognizedText = rawText.Trim();

            if (!isFinal)
            {
                commandBus?.ShowBanner($"语音聆听中：“{LastRecognizedText}”", new Color(0.30f, 0.80f, 1.00f, 1f), 3.0f);
                return;
            }

            if (TryParseChineseIntent(LastRecognizedText, out SpatialCommand cmd))
            {
                commandBus?.Dispatch(cmd);
            }
            else
            {
                commandBus?.ShowBanner($"语音未匹配指令：“{LastRecognizedText}”", new Color(1.00f, 0.72f, 0.28f, 1f), 2.5f);
            }
        }

        /// <summary>
        /// Fuzzy Chinese natural-language intent parser for hands-free Joy-Con teardown & 3D Pull-Out Specimens!
        /// </summary>
        public static bool TryParseChineseIntent(string text, out SpatialCommand cmd)
        {
            cmd = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string s = text.Trim().ToLowerInvariant();

            // 1. Return pulled-out 3D part back to Joy-Con
            if (ContainsAny(s, "放回", "归位", "装回", "收回", "合体", "回去"))
            {
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.ReturnPulledPart,
                    source = SpatialCommandSource.VoiceAsr,
                    label = $"语音指令：“{text}” · 零件飞回原位"
                };
                return true;
            }

            // 2. Pull-out / Summon specific 3D part from UI into free air!
            bool wantsPullOut = ContainsAny(s, "拿出", "取出", "揪出", "拖出", "拆出", "单独看", "拎出", "浮出");
            int partIdx = DetectPartIndex(s);
            if (partIdx >= 0)
            {
                string[] pLabels = { "SL/SR 排线模组", "525mAh 锂电池", "HAC-016 主板", "6HLa 摇杆模组" };
                if (wantsPullOut)
                {
                    cmd = new SpatialCommand
                    {
                        kind = SpatialCommandKind.PullOutPart,
                        source = SpatialCommandSource.VoiceAsr,
                        intArg = partIdx,
                        label = $"语音指令：“{text}” · 破窗取出 {pLabels[partIdx]}"
                    };
                    return true;
                }
                if (ContainsAny(s, "看", "聚焦", "高亮", "定位", "找"))
                {
                    cmd = new SpatialCommand
                    {
                        kind = SpatialCommandKind.FocusPart,
                        source = SpatialCommandSource.VoiceAsr,
                        intArg = partIdx,
                        label = $"语音指令：“{text}” · 原位聚焦 {pLabels[partIdx]}"
                    };
                    return true;
                }
            }

            // 3. Scale pulled-out 3D part
            if (ContainsAny(s, "放大", "大一点", "拉近"))
            {
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.ScalePulledPart,
                    source = SpatialCommandSource.VoiceAsr,
                    floatArg = 0.55f,
                    label = $"语音指令：“{text}” · 放大 3D 零件"
                };
                return true;
            }
            if (ContainsAny(s, "缩小", "小一点"))
            {
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.ScalePulledPart,
                    source = SpatialCommandSource.VoiceAsr,
                    floatArg = -0.50f,
                    label = $"语音指令：“{text}” · 缩小 3D 零件"
                };
                return true;
            }

            // 4. High-risk SL/SR ribbon shield
            if (ContainsAny(s, "高危", "预警", "风险", "红灯", "保护"))
            {
                int state = ContainsAny(s, "关", "取消", "停") ? 0 : (ContainsAny(s, "开", "亮", "显") ? 1 : -1);
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.ToggleHighRiskRibbons,
                    source = SpatialCommandSource.VoiceAsr,
                    boolArg = state,
                    label = $"语音指令：“{text}” · 切换高危排线防护"
                };
                return true;
            }

            // 5. View modes (Exploded / FullBody / HeadGaze)
            if (ContainsAny(s, "并排", "拆解", "爆炸", "展开", "摊开"))
            {
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.SetViewMode,
                    source = SpatialCommandSource.VoiceAsr,
                    intArg = (int)SpatialXRayViewMode.SideBySideExploded,
                    label = $"语音指令：“{text}” · 7 层工业 CAD 拆解"
                };
                return true;
            }
            if (ContainsAny(s, "合拢", "全身", "融合", "透视模式"))
            {
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.SetViewMode,
                    source = SpatialCommandSource.VoiceAsr,
                    intArg = (int)SpatialXRayViewMode.FullBodyFusion,
                    label = $"语音指令：“{text}” · 全身虚实融合透视"
                };
                return true;
            }
            if (ContainsAny(s, "头瞄", "焦点", "瞄准"))
            {
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.SetViewMode,
                    source = SpatialCommandSource.VoiceAsr,
                    intArg = (int)SpatialXRayViewMode.HeadGazeFocus,
                    label = $"语音指令：“{text}” · 头瞄焦点透视"
                };
                return true;
            }

            // 6. Layer peel & Opacity
            if (ContainsAny(s, "下一层", "剥层", "切层", "全部显示"))
            {
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.CycleLayerPeel,
                    source = SpatialCommandSource.VoiceAsr,
                    intArg = ContainsAny(s, "全部") ? 0 : -1,
                    label = $"语音指令：“{text}” · 切换内部剖层"
                };
                return true;
            }
            if (ContainsAny(s, "更透明", "淡一点", "降低透明"))
            {
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.AdjustOpacity,
                    source = SpatialCommandSource.VoiceAsr,
                    floatArg = -0.18f,
                    label = $"语音指令：“{text}” · 降低透视融合度"
                };
                return true;
            }
            if (ContainsAny(s, "更清晰", "亮一点", "提高透明"))
            {
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.AdjustOpacity,
                    source = SpatialCommandSource.VoiceAsr,
                    floatArg = 0.18f,
                    label = $"语音指令：“{text}” · 提高透视融合度"
                };
                return true;
            }

            // 7. Panels & Rescan
            if (ContainsAny(s, "面板", "参数", "列表"))
            {
                int st = ContainsAny(s, "关", "隐", "收") ? 0 : 1;
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.SetInspectorVisible,
                    source = SpatialCommandSource.VoiceAsr,
                    boolArg = st,
                    label = $"语音指令：“{text}” · {(st == 1 ? "展开" : "隐藏")}透视与零件面板"
                };
                return true;
            }
            if (ContainsAny(s, "深度", "实测", "诊断"))
            {
                int st = ContainsAny(s, "关", "隐", "收") ? 0 : 1;
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.SetDepthLabVisible,
                    source = SpatialCommandSource.VoiceAsr,
                    boolArg = st,
                    label = $"语音指令：“{text}” · {(st == 1 ? "开启" : "关闭")}深度实测台"
                };
                return true;
            }
            if (ContainsAny(s, "扫描", "校准", "重置"))
            {
                cmd = new SpatialCommand
                {
                    kind = SpatialCommandKind.RescanCalibration,
                    source = SpatialCommandSource.VoiceAsr,
                    label = $"语音指令：“{text}” · 重新扫描校准位姿"
                };
                return true;
            }

            return false;
        }

        private static int DetectPartIndex(string s)
        {
            if (ContainsAny(s, "主板", "pcb", "电路板", "芯片")) return 2;
            if (ContainsAny(s, "摇杆", "6hla", "蘑菇头")) return 3;
            if (ContainsAny(s, "电池", "锂电", "525")) return 1;
            if (ContainsAny(s, "排线", "滑轨", "sl", "sr")) return 0;
            return -1;
        }

        private static bool ContainsAny(string haystack, params string[] needles)
        {
            for (int i = 0; i < needles.Length; i++)
                if (haystack.Contains(needles[i])) return true;
            return false;
        }

        private void EnqueueMain(Action act)
        {
            if (act == null) return;
            lock (_mainThreadQueue) { _mainThreadQueue.Enqueue(act); }
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private void OnPicoAsrResult(Message<AsrResult> msg)
        {
            if (msg == null || msg.IsError || msg.Data == null) return;
            string txt = msg.Data.Text;
            bool final = msg.Data.IsFinalResult;
            EnqueueMain(() =>
            {
                if (final) IsListening = false;
                HandleTranscript(txt, final);
            });
        }

        private void OnPicoSpeechError(Message<SpeechError> msg)
        {
            string err = msg?.Data != null ? $"{msg.Data.Code}:{msg.Data.Message}" : (msg?.Error?.Message ?? "unknown");
            EnqueueMain(() =>
            {
                IsListening = false;
                Debug.LogWarning("[SpatialVoice] PICO SpeechError: " + err);
                commandBus?.ShowBanner($"语音服务暂不可用 ({err})", new Color(1.00f, 0.56f, 0.24f, 1f), 2.8f);
            });
        }

        private bool TryStartAndroidSpeechRecognizer()
        {
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                if (activity == null) return false;

                using var srClass = new AndroidJavaClass("android.speech.SpeechRecognizer");
                bool avail = srClass.CallStatic<bool>("isRecognitionAvailable", activity);
                if (!avail) return false;

                activity.Call("runOnUiThread", new AndroidJavaRunnable(() =>
                {
                    try
                    {
                        if (_androidRecognizer == null)
                        {
                            using var srCls = new AndroidJavaClass("android.speech.SpeechRecognizer");
                            _androidRecognizer = srCls.CallStatic<AndroidJavaObject>("createSpeechRecognizer", activity);
                            _androidListener = new AndroidSpeechListenerProxy(this);
                            _androidRecognizer.Call("setRecognitionListener", _androidListener);
                        }
                        using var intent = new AndroidJavaObject("android.content.Intent", "android.speech.action.RECOGNIZE_SPEECH");
                        intent.Call<AndroidJavaObject>("putExtra", "android.speech.extra.LANGUAGE_MODEL", "free_form");
                        intent.Call<AndroidJavaObject>("putExtra", "android.speech.extra.LANGUAGE", _cfg.languageTag);
                        intent.Call<AndroidJavaObject>("putExtra", "android.speech.extra.PARTIAL_RESULTS", true);
                        intent.Call<AndroidJavaObject>("putExtra", "android.speech.extra.MAX_RESULTS", 1);
                        _androidRecognizer.Call("startListening", intent);
                    }
                    catch (Exception ex)
                    {
                        EnqueueMain(() =>
                        {
                            IsListening = false;
                            Debug.LogWarning("[SpatialVoice] Android SpeechRecognizer start failed: " + ex.Message);
                        });
                    }
                }));
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SpatialVoice] Android SpeechRecognizer unavailable: " + ex.Message);
                return false;
            }
        }

        private void StopAndroidSpeechRecognizer()
        {
            if (_androidRecognizer == null) return;
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                activity?.Call("runOnUiThread", new AndroidJavaRunnable(() =>
                {
                    try { _androidRecognizer?.Call("stopListening"); } catch { }
                }));
            }
            catch { }
        }

        private void CleanupAndroidRecognizer()
        {
            if (_androidRecognizer == null) return;
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                activity?.Call("runOnUiThread", new AndroidJavaRunnable(() =>
                {
                    try { _androidRecognizer?.Call("destroy"); } catch { }
                    _androidRecognizer = null;
                }));
            }
            catch { }
        }

        private class AndroidSpeechListenerProxy : AndroidJavaProxy
        {
            private readonly SpatialVoiceController _owner;
            public AndroidSpeechListenerProxy(SpatialVoiceController owner) : base("android.speech.RecognitionListener") { _owner = owner; }
            public void onReadyForSpeech(AndroidJavaObject b) { }
            public void onBeginningOfSpeech() { }
            public void onRmsChanged(float rmsdB) { }
            public void onBufferReceived(byte[] buffer) { }
            public void onEndOfSpeech() { }
            public void onError(int error)
            {
                _owner.EnqueueMain(() =>
                {
                    _owner.IsListening = false;
                    Debug.LogWarning($"[SpatialVoice] Android SpeechRecognizer error code={error}");
                });
            }
            public void onResults(AndroidJavaObject results) { ExtractAndForward(results, true); }
            public void onPartialResults(AndroidJavaObject partialResults) { ExtractAndForward(partialResults, false); }
            public void onEvent(int eventType, AndroidJavaObject p) { }

            private void ExtractAndForward(AndroidJavaObject bundle, bool isFinal)
            {
                if (bundle == null) return;
                try
                {
                    using var list = bundle.Call<AndroidJavaObject>("getStringArrayList", "results_recognition");
                    if (list != null && list.Call<int>("size") > 0)
                    {
                        string text = list.Call<string>("get", 0);
                        _owner.EnqueueMain(() =>
                        {
                            if (isFinal) _owner.IsListening = false;
                            _owner.HandleTranscript(text, isFinal);
                        });
                    }
                }
                catch { }
            }
        }
#endif
    }
}
