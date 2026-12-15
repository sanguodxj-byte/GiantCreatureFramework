using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using RimWorld;
using UnityEngine;
using UnityStubs.Rendering;
using Verse;

namespace GiantCreatureFramework
{
    public sealed class GiantArenaRecordingRequest
    {
        public string OutputPath { get; set; } = string.Empty;
        public string FfmpegPath { get; set; } = string.Empty;
        public int Fps { get; set; } = 60;
        public int TicksPerFrame { get; set; } = 1;
        public float IntroSeconds { get; set; } = 1.5f;
        public float MaxMatchSeconds { get; set; } = 120f;
        public float PostKoSeconds { get; set; } = 5.0f;
        public bool TrackCamera { get; set; } = true;
        public float CameraSmooth { get; set; } = 0.07f;
        public float CameraPadding { get; set; } = 10.5f;
        public float CameraMinSize { get; set; } = 16f;
        public float CameraMaxSize { get; set; } = 44f;
        public int Crf { get; set; } = 17;
    }

    public sealed class GiantArenaRecordingStatus
    {
        public bool MandatoryRecording { get; set; } = true;
        public bool Recording { get; set; }
        public bool Finished { get; set; }
        public bool Succeeded { get; set; }
        public string OutputPath { get; set; } = string.Empty;
        public int Fps { get; set; }
        public int TicksPerFrame { get; set; }
        public float PlaybackSpeed { get; set; }
        public int FrameWidth { get; set; }
        public int FrameHeight { get; set; }
        public int FramesCaptured { get; set; }
        public int FramesEncoded { get; set; }
        public float RecordedSeconds { get; set; }
        public int PostKoFramesRemaining { get; set; }
        public string MatchStatus { get; set; } = string.Empty;
        public string WinnerSide { get; set; } = string.Empty;
        public float SideAHp { get; set; }
        public float SideBHp { get; set; }
        public bool AudioEnabled { get; set; } = true;
        public int AudioSampleRate { get; set; } = GiantArenaAudioRecorder.OutputSampleRate;
        public int AudioChannels { get; set; } = GiantArenaAudioRecorder.OutputChannels;
        public string AudioBgmTrack { get; set; } = string.Empty;
        public int AudioMusicEvents { get; set; }
        public int AudioSfxEvents { get; set; }
        public float AudioPeakAmplitude { get; set; }
        public float AudioRmsLevel { get; set; }
        public string AudioWarning { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
    }

    /// <summary>
    /// Mandatory lockstep Vulkan/Waylith framebuffer + BGM/SFX audio-to-FFmpeg recorder for
    /// Giant Arena matches. Reads raw top-down RGBA directly from ScreenCaptureBackend.Current
    /// and mixes lockstep stereo PCM (music + sound effects) for exact A/V muxing into MP4.
    /// </summary>
    public static class GiantArenaVideoRecorder
    {
        private static readonly object StateLock = new object();

        private static bool recording;
        private static bool finished;
        private static bool succeeded;
        private static string lastError = string.Empty;

        private static GiantArenaRecordingRequest activeReq;
        private static GiantArenaRecordingRequest pendingMandatoryReq;
        private static int pendingMandatoryMatchId = -1;
        private static int recordedMatchId = -1;
        private static string tempVideoMp4Path = string.Empty;
        private static string tempAudioPcmPath = string.Empty;
        private static GiantArenaAudioTelemetry lastFinishedAudioTelemetry = new GiantArenaAudioTelemetry();

        private static bool waitingForReadback;
        private static int missedReadbackFrames;
        private static int introFramesRemaining;
        private static int battleFramesCaptured;
        private static int maxBattleFrames;
        private static int postKoFramesRemaining = -1;
        private static int totalFramesCaptured;
        private static int totalFramesEncoded;

        private static int frameWidth;
        private static int frameHeight;
        private static int expectedFrameBytes;

        private static BlockingCollection<byte[]> frameQueue;
        private static Thread encoderThread;
        private static Process ffmpegProc;
        private static string ffmpegStderrTail = string.Empty;

        public static bool IsRecording => recording;
        public static event Action<int, float, Map> OnRecorderFrameStepped;

        private static bool waylithBindAttempted;
        private static PropertyInfo waylithInstanceProp;
        private static PropertyInfo waylithWindowProp;
        private static FieldInfo waylithRedrawField;
        private static MethodInfo waylithWinShowMethod;
        private static MethodInfo waylithWinRestoreMethod;
        private static MethodInfo waylithWinReqRedrawMethod;
        private static PropertyInfo waylithWinVisibleProp;

        /// <summary>
        /// Ensures Waylith's Vulkan render loop continues capturing &amp; presenting frames during native recording
        /// even when the game window is occluded behind another window or the display is idle.
        /// </summary>
        private static void EnsureWaylithRenderWakeForCapture(bool restoreWindow = false)
        {
            try
            {
                if (!waylithBindAttempted)
                {
                    waylithBindAttempted = true;
                    Type appType = GenTypes.GetTypeInAnyAssembly("Waylith.EngineApplication");
                    if (appType != null)
                    {
                        waylithInstanceProp = appType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                        waylithWindowProp = appType.GetProperty("Window", BindingFlags.Public | BindingFlags.Instance);
                        waylithRedrawField = appType.GetField("_redrawRequested", BindingFlags.NonPublic | BindingFlags.Instance);
                    }
                    Type winType = GenTypes.GetTypeInAnyAssembly("Waylith.Windowing.IWindow");
                    if (winType != null)
                    {
                        waylithWinShowMethod = winType.GetMethod("Show", Type.EmptyTypes);
                        waylithWinRestoreMethod = winType.GetMethod("Restore", Type.EmptyTypes);
                        waylithWinReqRedrawMethod = winType.GetMethod("RequestRedraw", Type.EmptyTypes);
                        waylithWinVisibleProp = winType.GetProperty("IsVisible", BindingFlags.Public | BindingFlags.Instance);
                    }
                }

                object app = waylithInstanceProp?.GetValue(null);
                if (app == null)
                {
                    return;
                }

                object win = waylithWindowProp?.GetValue(app);
                if (win != null)
                {
                    if (restoreWindow)
                    {
                        waylithWinRestoreMethod?.Invoke(win, null);
                        if (waylithWinVisibleProp?.GetValue(win) is false)
                        {
                            waylithWinShowMethod?.Invoke(win, null);
                        }
                    }
                    waylithWinReqRedrawMethod?.Invoke(win, null);
                }

                waylithRedrawField?.SetValue(app, true);
            }
            catch
            {
            }
        }

        private static string ResolveFfmpegPath(string requestedPath)
        {
            string[] candidates =
            {
                requestedPath,
                Environment.GetEnvironmentVariable("GCF_FFMPEG_PATH"),
                Environment.GetEnvironmentVariable("FFMPEG_PATH"),
                "ffmpeg.exe",
                "ffmpeg"
            };
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] pathDirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

            foreach (string raw in candidates)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }
                string candidate = raw.Trim().Trim('"');
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
                if (candidate.IndexOf(Path.DirectorySeparatorChar) < 0 && candidate.IndexOf(Path.AltDirectorySeparatorChar) < 0)
                {
                    foreach (string dir in pathDirs)
                    {
                        try
                        {
                            string full = Path.Combine(dir.Trim(), candidate);
                            if (File.Exists(full))
                            {
                                return full;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            return string.Empty;
        }

        public static bool ValidateRecordingPrerequisites(string requestedFfmpegPath, out string resolvedFfmpegPath, out string error)
        {
            resolvedFfmpegPath = string.Empty;
            error = string.Empty;
            if (ScreenCaptureBackend.Current == null)
            {
                error = "Mandatory arena recording requires an active ScreenCaptureBackend (headless backend cannot capture battle video).";
                return false;
            }
            resolvedFfmpegPath = ResolveFfmpegPath(requestedFfmpegPath);
            if (string.IsNullOrEmpty(resolvedFfmpegPath))
            {
                error = string.IsNullOrWhiteSpace(requestedFfmpegPath)
                    ? "Mandatory arena recording requires ffmpeg. Pass RecordingFfmpegPath, set GCF_FFMPEG_PATH or FFMPEG_PATH, or add ffmpeg to PATH."
                    : $"Mandatory arena recording requires ffmpeg, but executable was not found at '{requestedFfmpegPath}'.";
                return false;
            }
            return true;
        }

        public static string ResolveDefaultOutputPath(GiantArenaMatchConfig cfg)
        {
            string baseDir = ResolveDefaultOutputDirectory();
            string sideA = SanitizePathToken(string.IsNullOrWhiteSpace(cfg?.SideAKind) ? "SideA" : cfg.SideAKind);
            string sideB = SanitizePathToken(string.IsNullOrWhiteSpace(cfg?.SideBKind) ? "SideB" : cfg.SideBKind);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            return Path.Combine(baseDir, $"Arena_{sideA}_vs_{sideB}_{stamp}.mp4");
        }

        private static string ResolveDefaultOutputDirectory()
        {
            string envDir = Environment.GetEnvironmentVariable("GCF_ARENA_VIDEO_DIR");
            if (!string.IsNullOrWhiteSpace(envDir))
            {
                return Path.GetFullPath(envDir.Trim().Trim('"'));
            }

            string saveData = GenFilePaths.SaveDataFolderPath;
            if (!string.IsNullOrWhiteSpace(saveData) && !IsSystemCDrivePath(saveData))
            {
                return Path.Combine(saveData, "ArenaVideos");
            }

            try
            {
                string asmLoc = typeof(GiantArenaVideoRecorder).Assembly.Location;
                if (!string.IsNullOrWhiteSpace(asmLoc) && !IsSystemCDrivePath(asmLoc))
                {
                    DirectoryInfo dir = Directory.GetParent(asmLoc);
                    while (dir != null && !string.Equals(dir.Name, "Mods", StringComparison.OrdinalIgnoreCase))
                    {
                        dir = dir.Parent;
                    }
                    if (dir?.Parent != null)
                    {
                        return Path.Combine(dir.Parent.FullName, "ArenaVideos");
                    }
                    string asmDir = Path.GetDirectoryName(asmLoc);
                    if (!string.IsNullOrEmpty(asmDir))
                    {
                        return Path.Combine(asmDir, "ArenaVideos");
                    }
                }
            }
            catch
            {
            }

            if (!string.IsNullOrWhiteSpace(Application.dataPath) && !IsSystemCDrivePath(Application.dataPath))
            {
                return Path.Combine(Application.dataPath, "ArenaVideos");
            }

            return Path.Combine(string.IsNullOrWhiteSpace(saveData) ? Environment.CurrentDirectory : saveData, "ArenaVideos");
        }

        private static bool IsSystemCDrivePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }
            string root = Path.GetPathRoot(path.Trim());
            return !string.IsNullOrEmpty(root) && root.StartsWith("C:", StringComparison.OrdinalIgnoreCase);
        }

        private static string SanitizePathToken(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return "Unit";
            }
            char[] invalid = Path.GetInvalidFileNameChars();
            var chars = new char[raw.Length];
            int count = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                bool bad = char.IsWhiteSpace(c) || c == ':' || c == '/' || c == '\\';
                if (!bad)
                {
                    for (int j = 0; j < invalid.Length; j++)
                    {
                        if (c == invalid[j])
                        {
                            bad = true;
                            break;
                        }
                    }
                }
                chars[count++] = bad ? '_' : c;
            }
            string clean = new string(chars, 0, count).Trim('_');
            return string.IsNullOrEmpty(clean) ? "Unit" : clean;
        }

        internal static void ArmMandatoryRecordingForMatch(int matchId, GiantArenaMatchConfig cfg, string resolvedFfmpegPath)
        {
            string outPath = !string.IsNullOrWhiteSpace(cfg?.RecordingOutputPath)
                ? Path.GetFullPath(cfg.RecordingOutputPath.Trim().Trim('"'))
                : ResolveDefaultOutputPath(cfg);

            var armed = new GiantArenaRecordingRequest
            {
                OutputPath = outPath,
                FfmpegPath = resolvedFfmpegPath ?? cfg?.RecordingFfmpegPath ?? string.Empty,
                Fps = cfg?.RecordingFps ?? 60,
                TicksPerFrame = cfg?.RecordingTicksPerFrame ?? 1,
                IntroSeconds = cfg?.RecordingIntroSeconds ?? 1.5f,
                MaxMatchSeconds = cfg?.RecordingMaxMatchSeconds ?? 180f,
                PostKoSeconds = cfg?.RecordingPostKoSeconds ?? 5.0f,
                TrackCamera = true,
                CameraSmooth = 0.07f,
                CameraPadding = 10.5f,
                CameraMinSize = 16f,
                CameraMaxSize = 44f,
                Crf = cfg?.RecordingCrf ?? 17
            };

            lock (StateLock)
            {
                pendingMandatoryMatchId = matchId;
                pendingMandatoryReq = armed;
                if (recordedMatchId == matchId)
                {
                    recordedMatchId = -1;
                }
            }
        }

        internal static bool IsMandatoryRecordingPendingForMatch(int matchId)
        {
            lock (StateLock)
            {
                return matchId > 0
                    && !recording
                    && pendingMandatoryMatchId == matchId
                    && pendingMandatoryReq != null
                    && recordedMatchId != matchId;
            }
        }

        internal static bool EnsureMandatoryRecordingStarted(out string error)
        {
            error = string.Empty;
            GiantArenaRecordingRequest reqToStart;
            lock (StateLock)
            {
                if (recording)
                {
                    return true;
                }
                if (pendingMandatoryReq == null || pendingMandatoryMatchId != GiantArenaService.ActiveMatchId || recordedMatchId == GiantArenaService.ActiveMatchId)
                {
                    return false;
                }
                reqToStart = pendingMandatoryReq;
            }
            return StartRecording(reqToStart, out error);
        }

        public static bool StartRecording(GiantArenaRecordingRequest req, out string error)
        {
            error = string.Empty;
            if (recording)
            {
                error = "A native arena recording is already in progress.";
                return false;
            }
            if (!GiantArenaService.IsArenaActive)
            {
                error = "Giant Arena is not active. Call setup_match before start_native_recording.";
                return false;
            }

            req ??= new GiantArenaRecordingRequest();
            if (string.IsNullOrWhiteSpace(req.OutputPath))
            {
                lock (StateLock)
                {
                    if (!string.IsNullOrWhiteSpace(pendingMandatoryReq?.OutputPath))
                    {
                        req.OutputPath = pendingMandatoryReq.OutputPath;
                    }
                }
                if (string.IsNullOrWhiteSpace(req.OutputPath))
                {
                    req.OutputPath = ResolveDefaultOutputPath(GiantArenaService.LastConfig);
                }
            }

            if (!ValidateRecordingPrerequisites(req.FfmpegPath, out string ffmpegPath, out error))
            {
                return false;
            }

            req.OutputPath = Path.GetFullPath(req.OutputPath.Trim().Trim('"'));
            string outDir = Path.GetDirectoryName(req.OutputPath);
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            req.FfmpegPath = ffmpegPath;
            req.Fps = Mathf.Clamp(req.Fps <= 0 ? 60 : req.Fps, 15, 60);
            req.TicksPerFrame = Mathf.Clamp(req.TicksPerFrame <= 0 ? 1 : req.TicksPerFrame, 1, 12);
            req.IntroSeconds = Mathf.Clamp(req.IntroSeconds, 0f, 10f);
            req.MaxMatchSeconds = Mathf.Clamp(req.MaxMatchSeconds <= 0f ? 180f : req.MaxMatchSeconds, 5f, 600f);
            req.PostKoSeconds = Mathf.Clamp(req.PostKoSeconds, 0f, 30f);
            req.CameraSmooth = Mathf.Clamp(req.CameraSmooth <= 0f ? 0.07f : req.CameraSmooth, 0.01f, 1.0f);
            req.Crf = Mathf.Clamp(req.Crf <= 0 ? 17 : req.Crf, 12, 28);

            string uniqueTag = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            string videoTmp = req.OutputPath + $".gcf_v_{uniqueTag}.mp4";
            string audioTmp = req.OutputPath + $".gcf_a_{uniqueTag}.pcm";

            // Pause RimWorld's realtime tick loop so we advance strictly ticksPerFrame per rendered frame
            if (Find.TickManager != null)
            {
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            }
            GiantBossHealthBarHUD.ManualStepMode = true;

            // Snap initial camera cleanly on both fighters
            GiantArenaService.PurgeArenaSpeechBubblesNow();
            GiantArenaService.ResetCameraSmoothing();
            GiantArenaService.FrameMatchCamera(
                smoothFactor: 1.0f,
                paddingCells: req.CameraPadding,
                minRootSize: req.CameraMinSize,
                maxRootSize: req.CameraMaxSize,
                dtSeconds: 1f / Mathf.Max(1, req.Fps));

            if (!GiantArenaAudioRecorder.BeginCapture(audioTmp, ffmpegPath, out string audioErr))
            {
                GiantBossHealthBarHUD.ManualStepMode = false;
                error = audioErr;
                return false;
            }

            lock (StateLock)
            {
                activeReq = req;
                recordedMatchId = GiantArenaService.ActiveMatchId;
                tempVideoMp4Path = videoTmp;
                tempAudioPcmPath = audioTmp;
                lastFinishedAudioTelemetry = new GiantArenaAudioTelemetry();
                recording = true;
                finished = false;
                succeeded = false;
                lastError = string.Empty;
                ffmpegStderrTail = string.Empty;
                waitingForReadback = false;
                missedReadbackFrames = 0;
                introFramesRemaining = Mathf.RoundToInt(req.IntroSeconds * req.Fps);
                battleFramesCaptured = 0;
                maxBattleFrames = Mathf.Max(1, Mathf.RoundToInt(req.MaxMatchSeconds * req.Fps));
                postKoFramesRemaining = -1;
                totalFramesCaptured = 0;
                totalFramesEncoded = 0;
                frameWidth = 0;
                frameHeight = 0;
                expectedFrameBytes = 0;
                frameQueue = new BlockingCollection<byte[]>(boundedCapacity: 24);
                encoderThread = null;
                ffmpegProc = null;
            }

            float speed = (req.TicksPerFrame * req.Fps) / 60f;
            EnsureWaylithRenderWakeForCapture(restoreWindow: true);
            GiantArenaAudioTelemetry audioInit = GiantArenaAudioRecorder.GetTelemetry();
            Log.Message(
                $"[GCF_ARENA_REC] Started mandatory audio+video recording -> '{req.OutputPath}' " +
                $"({req.Fps}fps, {req.TicksPerFrame} tick/frame = {speed:F2}x real-time, " +
                $"audio={audioInit.SampleRate}Hz/{audioInit.Channels}ch bgm='{audioInit.BgmTrack}', " +
                $"intro={req.IntroSeconds:F1}s, postKO={req.PostKoSeconds:F1}s, max={req.MaxMatchSeconds:F0}s)");
            return true;
        }

        public static void StopRecording(bool waitForFlush = true)
        {
            if (!recording && encoderThread == null)
            {
                return;
            }
            FinishRecordingInternal(markSuccess: string.IsNullOrEmpty(lastError), waitForFlush: waitForFlush);
        }

        public static void ForceAbortForReset()
        {
            if (recording || encoderThread != null)
            {
                if (totalFramesCaptured > 0)
                {
                    FinishRecordingInternal(markSuccess: string.IsNullOrEmpty(lastError), waitForFlush: true);
                }
                else
                {
                    FinishRecordingInternal(markSuccess: false, waitForFlush: false);
                }
            }
            lock (StateLock)
            {
                pendingMandatoryMatchId = -1;
                pendingMandatoryReq = null;
            }
        }

        internal static void PopulateMatchStateRecordingFields(GiantArenaMatchState state)
        {
            if (state == null)
            {
                return;
            }
            GiantArenaAudioTelemetry audio = recording ? GiantArenaAudioRecorder.GetTelemetry() : lastFinishedAudioTelemetry;
            lock (StateLock)
            {
                state.MandatoryRecording = true;
                state.RecordingActive = recording;
                state.RecordingFinished = finished;
                state.RecordingSucceeded = succeeded;
                state.RecordingOutputPath = activeReq?.OutputPath ?? pendingMandatoryReq?.OutputPath ?? string.Empty;
                state.RecordingBgmTrack = audio?.BgmTrack ?? string.Empty;
                state.RecordingMusicEvents = audio?.MusicEventsCaptured ?? 0;
                state.RecordingSfxEvents = audio?.SfxEventsCaptured ?? 0;
                state.RecordingError = lastError;
            }
        }

        public static GiantArenaRecordingStatus GetStatus()
        {
            GiantArenaMatchState match = GiantArenaService.GetMatchState();
            GiantArenaAudioTelemetry audio = recording ? GiantArenaAudioRecorder.GetTelemetry() : lastFinishedAudioTelemetry;
            lock (StateLock)
            {
                int fps = activeReq?.Fps ?? pendingMandatoryReq?.Fps ?? 60;
                int tpf = activeReq?.TicksPerFrame ?? pendingMandatoryReq?.TicksPerFrame ?? 1;
                return new GiantArenaRecordingStatus
                {
                    MandatoryRecording = true,
                    Recording = recording,
                    Finished = finished,
                    Succeeded = succeeded,
                    OutputPath = activeReq?.OutputPath ?? pendingMandatoryReq?.OutputPath ?? string.Empty,
                    Fps = fps,
                    TicksPerFrame = tpf,
                    PlaybackSpeed = (tpf * fps) / 60f,
                    FrameWidth = frameWidth,
                    FrameHeight = frameHeight,
                    FramesCaptured = totalFramesCaptured,
                    FramesEncoded = totalFramesEncoded,
                    RecordedSeconds = fps > 0 ? (float)totalFramesCaptured / fps : 0f,
                    PostKoFramesRemaining = postKoFramesRemaining,
                    MatchStatus = match.Status,
                    WinnerSide = match.WinnerSide,
                    SideAHp = match.SideATotalHealthPercent,
                    SideBHp = match.SideBTotalHealthPercent,
                    AudioEnabled = true,
                    AudioSampleRate = audio?.SampleRate ?? GiantArenaAudioRecorder.OutputSampleRate,
                    AudioChannels = audio?.Channels ?? GiantArenaAudioRecorder.OutputChannels,
                    AudioBgmTrack = audio?.BgmTrack ?? string.Empty,
                    AudioMusicEvents = audio?.MusicEventsCaptured ?? 0,
                    AudioSfxEvents = audio?.SfxEventsCaptured ?? 0,
                    AudioPeakAmplitude = audio?.PeakAmplitude ?? 0f,
                    AudioRmsLevel = audio?.RmsLevel ?? 0f,
                    AudioWarning = audio?.LastAudioWarning ?? string.Empty,
                    Error = lastError
                };
            }
        }

        /// <summary>
        /// Called once per Unity Update frame from GameComponent_GiantArena.GameComponentUpdate().
        /// Advances simulation lockstep by exactly ticksPerFrame, smoothly tracks camera,
        /// and requests GPU swapchain capture for the current rendered frame.
        /// </summary>
        internal static void OnUpdateFrame()
        {
            if (!recording || activeReq == null)
            {
                return;
            }

            if (!GiantArenaService.IsArenaActive || Find.CurrentMap == null)
            {
                FailRecording("Arena became inactive during recording.");
                return;
            }

            // Ensure RimWorld stays paused between our lockstep ticks
            if (Find.TickManager != null && Find.TickManager.CurTimeSpeed != TimeSpeed.Paused)
            {
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            }

            if (waitingForReadback)
            {
                EnsureWaylithRenderWakeForCapture(restoreWindow: missedReadbackFrames >= 4);
                missedReadbackFrames++;
                if (missedReadbackFrames >= 2)
                {
                    // Re-arm capture request if a render frame skipped swapchain readback
                    missedReadbackFrames = 0;
                    ScreenCaptureBackend.Current?.RequestCapture();
                }
                return;
            }

            // Check if we already finished all intro + battle + post-KO frames
            if (postKoFramesRemaining == 0 || (postKoFramesRemaining < 0 && battleFramesCaptured >= maxBattleFrames))
            {
                FinishRecordingInternal(markSuccess: true, waitForFlush: true);
                return;
            }

            // Advance HUD animations smoothly by exact 1/fps seconds
            float frameDt = 1f / Mathf.Max(1, activeReq.Fps);
            Find.CurrentMap?.GetComponent<GiantFootprintMapComponent>()?.BossHealthBarHud?.QueueManualStepSeconds(frameDt);

            if (introFramesRemaining > 0)
            {
                // Hold dramatic opening face-off while Versus Boss Health Bar unfolds smoothly
                if (activeReq.TrackCamera)
                {
                    GiantArenaService.FrameMatchCamera(
                        smoothFactor: 1.0f,
                        paddingCells: activeReq.CameraPadding,
                        minRootSize: activeReq.CameraMinSize,
                        maxRootSize: activeReq.CameraMaxSize,
                        dtSeconds: frameDt);
                }
            }
            else
            {
                // Lockstep simulation advance: exactly ticksPerFrame ticks per rendered frame
                TickManager tm = Find.TickManager;
                if (tm != null)
                {
                    for (int t = 0; t < activeReq.TicksPerFrame; t++)
                    {
                        tm.DoSingleTick();
                    }
                }
                GiantArenaService.SyncPawnTweenersForLockstepFrame(Find.CurrentMap, activeReq.TicksPerFrame);
                try
                {
                    OnRecorderFrameStepped?.Invoke(
                        totalFramesCaptured,
                        (float)totalFramesCaptured / Mathf.Max(1, activeReq.Fps),
                        Find.CurrentMap);
                }
                catch
                {
                }

                if (activeReq.TrackCamera)
                {
                    GiantArenaService.FrameMatchCamera(
                        smoothFactor: activeReq.CameraSmooth,
                        paddingCells: activeReq.CameraPadding,
                        minRootSize: activeReq.CameraMinSize,
                        maxRootSize: activeReq.CameraMaxSize,
                        dtSeconds: frameDt);
                }
            }

            IScreenCaptureBackend backend = ScreenCaptureBackend.Current;
            if (backend == null)
            {
                FailRecording("ScreenCaptureBackend.Current became null.");
                return;
            }

            if (backend.RequestCapture())
            {
                waitingForReadback = true;
                missedReadbackFrames = 0;
                EnsureWaylithRenderWakeForCapture();
            }
        }

        /// <summary>
        /// Called from Harmony Postfix on UnityEngine.ScreenCapture.WritePendingScreenshots
        /// right after Waylith finishes rendering the current frame (world + giants + Versus HUD).
        /// </summary>
        internal static void OnEndOfRenderFrame()
        {
            if (!recording || !waitingForReadback || activeReq == null)
            {
                return;
            }
            EnsureWaylithRenderWakeForCapture();

            IScreenCaptureBackend backend = ScreenCaptureBackend.Current;
            if (backend == null)
            {
                FailRecording("ScreenCaptureBackend.Current became null during readback.");
                return;
            }

            if (!backend.TryReadScreen(out byte[] rgba, out int width, out int height))
            {
                return;
            }

            waitingForReadback = false;
            missedReadbackFrames = 0;

            if (rgba == null || width <= 0 || height <= 0)
            {
                return;
            }

            if (encoderThread == null)
            {
                if (!StartEncoderProcessAndThread(width, height, out string encErr))
                {
                    FailRecording(encErr);
                    return;
                }
            }

            if (rgba.Length != expectedFrameBytes)
            {
                if (frameWidth > 0 && frameHeight > 0 && rgba.Length == width * height * 4)
                {
                    byte[] resized = new byte[expectedFrameBytes];
                    for (int y = 0; y < frameHeight; y++)
                    {
                        int sy = (y * height) / frameHeight;
                        int srcRow = sy * width * 4;
                        int dstRow = y * frameWidth * 4;
                        for (int x = 0; x < frameWidth; x++)
                        {
                            int sx = (x * width) / frameWidth;
                            Buffer.BlockCopy(rgba, srcRow + sx * 4, resized, dstRow + x * 4, 4);
                        }
                    }
                    rgba = resized;
                }
                else
                {
                    return;
                }
            }

            try
            {
                frameQueue?.Add(rgba);
            }
            catch (Exception ex)
            {
                FailRecording("Encoder queue failed: " + ex.Message);
                return;
            }

            totalFramesCaptured++;
            GiantArenaAudioRecorder.CaptureVideoFrameAudio(totalFramesCaptured, activeReq.Fps);

            if (introFramesRemaining > 0)
            {
                introFramesRemaining--;
            }
            else
            {
                battleFramesCaptured++;
                GiantArenaMatchState st = GiantArenaService.GetMatchState();
                if (postKoFramesRemaining < 0 && (st.Status == nameof(GiantArenaMatchStatus.Finished) || st.Status == nameof(GiantArenaMatchStatus.Draw)))
                {
                    postKoFramesRemaining = Mathf.RoundToInt(activeReq.PostKoSeconds * activeReq.Fps);
                    Log.Message(
                        $"[GCF_ARENA_REC] Match concluded (status={st.Status}, winner={st.WinnerSide}) at frame {totalFramesCaptured}; " +
                        $"recording {postKoFramesRemaining} post-KO frames ({activeReq.PostKoSeconds:F1}s)...");
                }
                else if (postKoFramesRemaining > 0)
                {
                    postKoFramesRemaining--;
                }
            }
        }

        private static bool StartEncoderProcessAndThread(int width, int height, out string error)
        {
            error = string.Empty;
            try
            {
                frameWidth = width;
                frameHeight = height;
                expectedFrameBytes = width * height * 4;

                string args =
                    $"-y -f rawvideo -pix_fmt rgba -s {width}x{height} -r {activeReq.Fps} -i - " +
                    $"-vf \"scale=trunc(iw/2)*2:trunc(ih/2)*2\" " +
                    $"-c:v libx264 -preset fast -crf {activeReq.Crf} -pix_fmt yuv420p -movflags +faststart " +
                    $"\"{tempVideoMp4Path}\"";

                var psi = new ProcessStartInfo
                {
                    FileName = activeReq.FfmpegPath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                ffmpegProc = Process.Start(psi);
                if (ffmpegProc == null)
                {
                    error = "Failed to start ffmpeg process.";
                    return false;
                }

                // Drain stderr asynchronously so ffmpeg never deadlocks on a full stderr pipe
                ffmpegProc.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        ffmpegStderrTail = e.Data;
                    }
                };
                ffmpegProc.BeginErrorReadLine();

                BlockingCollection<byte[]> localQueue = frameQueue;
                Process localProc = ffmpegProc;

                encoderThread = new Thread(() =>
                {
                    try
                    {
                        Stream stdin = localProc.StandardInput.BaseStream;
                        foreach (byte[] frame in localQueue.GetConsumingEnumerable())
                        {
                            stdin.Write(frame, 0, frame.Length);
                            Interlocked.Increment(ref totalFramesEncoded);
                        }
                        stdin.Flush();
                        localProc.StandardInput.Close();
                    }
                    catch (Exception ex)
                    {
                        lock (StateLock)
                        {
                            if (string.IsNullOrEmpty(lastError))
                            {
                                lastError = "FFmpeg pipe write error: " + ex.Message;
                            }
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = "GCF_ArenaFFmpegEncoder"
                };
                encoderThread.Start();
                return true;
            }
            catch (Exception ex)
            {
                error = "Failed starting native FFmpeg encoder: " + ex.Message;
                return false;
            }
        }

        private static void FailRecording(string reason)
        {
            lock (StateLock)
            {
                lastError = reason;
            }
            Log.Error("[GCF_ARENA_REC] " + reason);
            FinishRecordingInternal(markSuccess: false, waitForFlush: false);
        }

        private static void FinishRecordingInternal(bool markSuccess, bool waitForFlush)
        {
            BlockingCollection<byte[]> qToClose;
            Thread threadToWait;
            Process procToWait;
            string videoTmp;
            string audioTmp;
            string finalOutPath;
            string ffmpegExe;
            int capturedFrames;

            lock (StateLock)
            {
                recording = false;
                waitingForReadback = false;
                qToClose = frameQueue;
                threadToWait = encoderThread;
                procToWait = ffmpegProc;
                videoTmp = tempVideoMp4Path;
                audioTmp = tempAudioPcmPath;
                finalOutPath = activeReq?.OutputPath ?? string.Empty;
                ffmpegExe = activeReq?.FfmpegPath ?? string.Empty;
                capturedFrames = totalFramesCaptured;
                frameQueue = null;
                encoderThread = null;
                ffmpegProc = null;
                tempVideoMp4Path = string.Empty;
                tempAudioPcmPath = string.Empty;
            }

            GiantBossHealthBarHUD.ManualStepMode = false;

            try { qToClose?.CompleteAdding(); } catch { }

            if (waitForFlush)
            {
                try { threadToWait?.Join(TimeSpan.FromSeconds(60)); } catch { }
                try
                {
                    if (procToWait != null && !procToWait.HasExited)
                    {
                        procToWait.WaitForExit(60000);
                    }
                }
                catch { }
            }
            else
            {
                try
                {
                    if (procToWait != null && !procToWait.HasExited)
                    {
                        procToWait.Kill();
                    }
                }
                catch { }
            }

            GiantArenaAudioTelemetry audioTel;
            if (waitForFlush && capturedFrames > 0)
            {
                string finishedPcm = GiantArenaAudioRecorder.FinishCaptureAndGetPcmPath(out audioTel);
                if (!string.IsNullOrEmpty(finishedPcm))
                {
                    audioTmp = finishedPcm;
                }
            }
            else
            {
                GiantArenaAudioRecorder.AbortCaptureAndDeleteTemp();
                audioTel = GiantArenaAudioRecorder.GetTelemetry();
            }

            bool ok = markSuccess && string.IsNullOrEmpty(lastError) && capturedFrames > 0;
            if (procToWait != null && procToWait.HasExited && procToWait.ExitCode != 0 && ok)
            {
                ok = false;
                lock (StateLock)
                {
                    lastError = $"ffmpeg video pass exited with code {procToWait.ExitCode}: {ffmpegStderrTail}";
                }
            }

            try { procToWait?.Dispose(); } catch { }
            try { qToClose?.Dispose(); } catch { }

            if (ok && waitForFlush)
            {
                if (!MuxVideoAndAudioToMp4(ffmpegExe, videoTmp, audioTmp, finalOutPath, out string muxErr))
                {
                    ok = false;
                    lock (StateLock)
                    {
                        lastError = muxErr;
                    }
                }
            }

            TryDeleteTempFile(videoTmp);
            TryDeleteTempFile(audioTmp);

            lock (StateLock)
            {
                lastFinishedAudioTelemetry = audioTel ?? new GiantArenaAudioTelemetry();
                succeeded = ok;
                finished = true;
            }

            Log.Message(
                $"[GCF_ARENA_REC] Finished mandatory audio+video recording: ok={ok} frames={capturedFrames} " +
                $"encoded={totalFramesEncoded} bgm='{audioTel?.BgmTrack}' musicEvents={audioTel?.MusicEventsCaptured ?? 0} " +
                $"sfxEvents={audioTel?.SfxEventsCaptured ?? 0} audioPeak={audioTel?.PeakAmplitude ?? 0f:F3} " +
                $"audioRms={audioTel?.RmsLevel ?? 0f:F4} file='{finalOutPath}' err='{lastError}'");
        }

        private static bool MuxVideoAndAudioToMp4(
            string ffmpegPath,
            string videoTmpPath,
            string audioPcmPath,
            string finalOutputPath,
            out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(videoTmpPath) || !File.Exists(audioPcmPath))
            {
                error = $"Missing mux input (videoExists={File.Exists(videoTmpPath)}, audioExists={File.Exists(audioPcmPath)}).";
                return false;
            }

            try
            {
                // Pure container copy + AAC encode with zero -af signal processing filters
                string muxArgs =
                    $"-y -i \"{videoTmpPath}\" " +
                    $"-f f32le -ar {GiantArenaAudioRecorder.OutputSampleRate} -ac {GiantArenaAudioRecorder.OutputChannels} -i \"{audioPcmPath}\" " +
                    $"-map 0:v:0 -map 1:a:0 -c:v copy -c:a aac -b:a 192k -shortest -movflags +faststart " +
                    $"\"{finalOutputPath}\"";

                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = muxArgs,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using Process muxProc = Process.Start(psi);
                if (muxProc == null)
                {
                    error = "Failed to start ffmpeg mux process.";
                    return false;
                }

                string muxErrTail = string.Empty;
                muxProc.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        muxErrTail = e.Data;
                    }
                };
                muxProc.BeginErrorReadLine();
                muxProc.WaitForExit(60000);

                if (muxProc.ExitCode != 0)
                {
                    error = $"ffmpeg audio+video mux exited with code {muxProc.ExitCode}: {muxErrTail}";
                    return false;
                }
                if (!File.Exists(finalOutputPath) || new FileInfo(finalOutputPath).Length <= 0)
                {
                    error = $"ffmpeg mux succeeded without producing output file '{finalOutputPath}'.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "Failed muxing video and audio tracks: " + ex.Message;
                return false;
            }
        }

        private static void TryDeleteTempFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }
}
