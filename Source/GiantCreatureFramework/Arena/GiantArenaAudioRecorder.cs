using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Waylith.Assets;
using Waylith.Audio;

namespace GiantCreatureFramework
{
    public sealed class GiantArenaAudioTelemetry
    {
        public bool AudioEnabled { get; set; }
        public int SampleRate { get; set; } = GiantArenaAudioRecorder.OutputSampleRate;
        public int Channels { get; set; } = GiantArenaAudioRecorder.OutputChannels;
        public string BgmTrack { get; set; } = string.Empty;
        public int MusicEventsCaptured { get; set; }
        public int SfxEventsCaptured { get; set; }
        public int ActiveVoiceCount { get; set; }
        public long MixedStereoFrames { get; set; }
        public float PeakAmplitude { get; set; }
        public float RmsLevel { get; set; }
        public string LastAudioWarning { get; set; } = string.Empty;
    }

    /// <summary>
    /// Lockstep simulation-time audio capture and stereo PCM mixer for Giant Arena recordings.
    /// Captures active BGM from MusicManagerPlay and all in-game 2D/3D AudioSource SFX in exact
    /// video-frame time (48 kHz stereo float32 PCM, linear sum with no audio post-processing filters).
    /// </summary>
    internal static class GiantArenaAudioRecorder
    {
        public const int OutputSampleRate = 48000;
        public const int OutputChannels = 2;
        private const int MaxActiveSfxVoices = 64;
        private const long MaxDecodedSamplesPerClip = 48000L * 2L * 600L;

        private sealed class DecodedClip
        {
            public float[] Samples;
            public int Channels;
            public int SampleRate;
            public int FrameCount;
        }

        private sealed class MixerVoice
        {
            public AudioClip Clip;
            public DecodedClip Decoded;
            public AudioSource BoundSource;
            public bool IsBgm;
            public bool Loop;
            public double PlayheadFrames;
            public float Volume;
            public float Pitch;
            public float SpatialBlend;
            public float MinDistance;
            public float MaxDistance;
            public AudioRolloffMode RolloffMode;
            public float PanStereo;
            public Vector3 WorldPos;
        }

        private static readonly object AudioLock = new object();

        // Reflection accessors for UnityStubs AudioClip / AudioSource backing fields
        private static readonly FieldInfo AudioClipSoundField =
            AccessTools.Field(typeof(AudioClip), "sound");
        private static readonly FieldInfo AudioClipSourcePathField =
            AccessTools.Field(typeof(AudioClip), "sourcePath");

        private static readonly AccessTools.FieldRef<AudioSource, bool> SourceLoopRef =
            AccessTools.FieldRefAccess<AudioSource, bool>("_loop");
        private static readonly AccessTools.FieldRef<AudioSource, bool> SourceMuteRef =
            AccessTools.FieldRefAccess<AudioSource, bool>("_mute");
        private static readonly AccessTools.FieldRef<AudioSource, float> SourcePanRef =
            AccessTools.FieldRefAccess<AudioSource, float>("_panStereo");
        private static readonly AccessTools.FieldRef<AudioSource, float> SourceMinDistRef =
            AccessTools.FieldRefAccess<AudioSource, float>("_minDistance");
        private static readonly AccessTools.FieldRef<AudioSource, float> SourceMaxDistRef =
            AccessTools.FieldRefAccess<AudioSource, float>("_maxDistance");
        private static readonly AccessTools.FieldRef<AudioSource, AudioRolloffMode> SourceRolloffRef =
            AccessTools.FieldRefAccess<AudioSource, AudioRolloffMode>("_rolloffMode");

        // Reflection accessors for RimWorld MusicManagerPlay internal playback state
        private static readonly FieldInfo MusicAudioSourceField =
            AccessTools.Field(typeof(MusicManagerPlay), "audioSource");
        private static readonly FieldInfo MusicFadeoutFactorField =
            AccessTools.Field(typeof(MusicManagerPlay), "fadeoutFactor");
        private static readonly FieldInfo MusicFadeinFactorField =
            AccessTools.Field(typeof(MusicManagerPlay), "fadeinFactor");
        private static readonly FieldInfo MusicOverridenFadeFactorField =
            AccessTools.Field(typeof(MusicManagerPlay), "musicOverridenFadeFactor");
        private static readonly FieldInfo MusicSequenceWorkerField =
            AccessTools.Field(typeof(MusicManagerPlay), "sequenceWorker");

        private static readonly Dictionary<AudioClip, DecodedClip> ClipCache = new Dictionary<AudioClip, DecodedClip>(64);
        private static readonly Dictionary<string, DecodedClip> PathCache = new Dictionary<string, DecodedClip>(64, StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<AudioClip> FailedClipDecodeSet = new HashSet<AudioClip>();

        private static readonly List<MixerVoice> ActiveSfxVoices = new List<MixerVoice>(32);
        private static MixerVoice activeBgmVoice;

        private static bool capturing;
        private static string activePcmPath = string.Empty;
        private static string activeFfmpegPath = string.Empty;
        private static FileStream pcmFileStream;
        private static BufferedStream pcmBufferedStream;
        private static float[] frameMixBuffer = new float[2048];

        private static int musicEventsCaptured;
        private static int sfxEventsCaptured;
        private static long totalMixedStereoFrames;
        private static float peakAmplitude;
        private static double sumSquares;
        private static string activeBgmTrackName = string.Empty;
        private static string lastAudioWarning = string.Empty;
        private static int lastMusicTransitionCheckTick = -999;

        // Saved MusicManagerPlay flags restored on StopArena
        private static bool musicStateSaved;
        private static bool savedMusicDisabled;
        private static bool savedOverrideDangerMode;

        public static bool IsCapturing => capturing;

        public static bool BeginCapture(string pcmOutputPath, string ffmpegPath, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(pcmOutputPath))
            {
                error = "PCM output path is required for mandatory arena audio capture.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(ffmpegPath))
            {
                error = "FFmpeg path is required for audio clip decoding and muxing.";
                return false;
            }

            try
            {
                string dir = Path.GetDirectoryName(pcmOutputPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                FileStream fs = new FileStream(pcmOutputPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536);
                BufferedStream bs = new BufferedStream(fs, 65536);

                lock (AudioLock)
                {
                    CloseStreamsLocked();
                    ActiveSfxVoices.Clear();
                    activeBgmVoice = null;
                    activePcmPath = pcmOutputPath;
                    activeFfmpegPath = ffmpegPath;
                    pcmFileStream = fs;
                    pcmBufferedStream = bs;
                    musicEventsCaptured = 0;
                    sfxEventsCaptured = 0;
                    totalMixedStereoFrames = 0;
                    peakAmplitude = 0f;
                    sumSquares = 0.0;
                    activeBgmTrackName = string.Empty;
                    lastAudioWarning = string.Empty;
                    lastMusicTransitionCheckTick = -999;
                    capturing = true;
                }

                EnsureArenaBattleMusicActive(forceTransitionCheck: true);
                return true;
            }
            catch (Exception ex)
            {
                error = "Failed to initialize arena audio capture: " + ex.Message;
                return false;
            }
        }

        public static void EnsureArenaBattleMusicActive(bool forceTransitionCheck)
        {
            MusicManagerPlay musicMgr = Find.MusicManagerPlay;
            if (musicMgr == null)
            {
                return;
            }

            try
            {
                if (!musicStateSaved)
                {
                    savedMusicDisabled = musicMgr.disabled;
                    savedOverrideDangerMode = musicMgr.OverrideDangerMode;
                    musicStateSaved = true;
                }

                musicMgr.disabled = false;
                musicMgr.OverrideDangerMode = true;

                AudioSource musicSource = MusicAudioSourceField?.GetValue(musicMgr) as AudioSource;
                if (musicSource == null)
                {
                    musicMgr.MusicUpdate();
                    musicSource = MusicAudioSourceField?.GetValue(musicMgr) as AudioSource;
                }

                int nowTick = Find.TickManager?.TicksGame ?? 0;
                if (forceTransitionCheck || Math.Abs(nowTick - lastMusicTransitionCheckTick) >= 60)
                {
                    lastMusicTransitionCheckTick = nowTick;
                    musicMgr.CheckTransitions();
                }

                SongDef song = musicMgr.CurrentSong;
                bool needsCombatSong = !musicMgr.IsPlaying
                    || song?.clip == null
                    || (musicMgr.State == MusicManagerPlay.MusicManagerState.Normal && !song.tense);

                if (needsCombatSong)
                {
                    musicMgr.StartNewSong();
                    song = musicMgr.CurrentSong;
                }

                if (song?.clip != null)
                {
                    AttachOrSyncBgmClip(musicSource, song);
                }
            }
            catch (Exception ex)
            {
                lock (AudioLock)
                {
                    lastAudioWarning = "MusicManagerPlay sync warning: " + ex.Message;
                }
            }
        }

        public static void RestoreMusicManagerState()
        {
            if (!musicStateSaved)
            {
                return;
            }
            musicStateSaved = false;
            try
            {
                MusicManagerPlay musicMgr = Find.MusicManagerPlay;
                if (musicMgr != null)
                {
                    musicMgr.disabled = savedMusicDisabled;
                    musicMgr.OverrideDangerMode = savedOverrideDangerMode;
                }
            }
            catch
            {
            }
        }

        public static void ClearDecodeCaches()
        {
            lock (AudioLock)
            {
                ClipCache.Clear();
                PathCache.Clear();
                FailedClipDecodeSet.Clear();
            }
        }

        internal static void NotifySourcePlay(AudioSource source)
        {
            if (!capturing || source == null)
            {
                return;
            }
            AudioClip clip = source.clip;
            if (clip == null)
            {
                return;
            }

            MusicManagerPlay musicMgr = Find.MusicManagerPlay;
            AudioSource musicSource = musicMgr != null ? MusicAudioSourceField?.GetValue(musicMgr) as AudioSource : null;
            if (musicSource != null && ReferenceEquals(source, musicSource))
            {
                AttachOrSyncBgmClip(source, musicMgr.CurrentSong);
                return;
            }

            bool muted = ReadSourceMute(source);
            float vol = source.volume;
            if (muted || vol <= 0.0005f)
            {
                return;
            }

            DecodedClip decoded = GetOrDecodeClip(clip);
            if (decoded == null || decoded.FrameCount <= 0)
            {
                return;
            }

            bool loop = ReadSourceLoop(source);
            float pitch = Mathf.Clamp(source.pitch, 0.1f, 4.0f);
            float spatialBlend = Mathf.Clamp01(source.spatialBlend);
            float minDist = Math.Max(0.5f, ReadSourceMinDistance(source));
            float maxDist = Math.Max(minDist + 0.1f, ReadSourceMaxDistance(source));
            AudioRolloffMode rolloff = ReadSourceRolloff(source);
            float pan = Mathf.Clamp(ReadSourcePan(source), -1f, 1f);
            Vector3 worldPos = source.transform != null ? source.transform.position : Vector3.zero;
            double startFrame = 0.0;
            try
            {
                if (source.time > 0.001f)
                {
                    startFrame = Math.Clamp((double)source.time * decoded.SampleRate, 0.0, Math.Max(0, decoded.FrameCount - 1));
                }
            }
            catch
            {
            }

            lock (AudioLock)
            {
                if (!capturing)
                {
                    return;
                }

                if (loop)
                {
                    // Replace existing looping voice on the same AudioSource so duplicate Play() calls do not double volume
                    for (int i = ActiveSfxVoices.Count - 1; i >= 0; i--)
                    {
                        if (ActiveSfxVoices[i].Loop && ReferenceEquals(ActiveSfxVoices[i].BoundSource, source))
                        {
                            ActiveSfxVoices.RemoveAt(i);
                        }
                    }
                }
                else if (ActiveSfxVoices.Count >= MaxActiveSfxVoices)
                {
                    DropOldestOneShotLocked();
                }

                ActiveSfxVoices.Add(new MixerVoice
                {
                    Clip = clip,
                    Decoded = decoded,
                    BoundSource = loop ? source : null,
                    IsBgm = false,
                    Loop = loop,
                    PlayheadFrames = startFrame,
                    Volume = vol,
                    Pitch = pitch,
                    SpatialBlend = spatialBlend,
                    MinDistance = minDist,
                    MaxDistance = maxDist,
                    RolloffMode = rolloff,
                    PanStereo = pan,
                    WorldPos = worldPos
                });
                sfxEventsCaptured++;
            }
        }

        internal static void NotifySourcePlayOneShot(AudioSource source, AudioClip clip, float volumeScale)
        {
            if (!capturing || source == null || clip == null)
            {
                return;
            }

            bool muted = ReadSourceMute(source);
            float vol = source.volume * volumeScale;
            if (muted || vol <= 0.0005f)
            {
                return;
            }

            DecodedClip decoded = GetOrDecodeClip(clip);
            if (decoded == null || decoded.FrameCount <= 0)
            {
                return;
            }

            float pitch = Mathf.Clamp(source.pitch, 0.1f, 4.0f);
            float spatialBlend = Mathf.Clamp01(source.spatialBlend);
            float minDist = Math.Max(0.5f, ReadSourceMinDistance(source));
            float maxDist = Math.Max(minDist + 0.1f, ReadSourceMaxDistance(source));
            AudioRolloffMode rolloff = ReadSourceRolloff(source);
            float pan = Mathf.Clamp(ReadSourcePan(source), -1f, 1f);
            Vector3 worldPos = source.transform != null ? source.transform.position : Vector3.zero;

            lock (AudioLock)
            {
                if (!capturing)
                {
                    return;
                }
                if (ActiveSfxVoices.Count >= MaxActiveSfxVoices)
                {
                    DropOldestOneShotLocked();
                }
                ActiveSfxVoices.Add(new MixerVoice
                {
                    Clip = clip,
                    Decoded = decoded,
                    BoundSource = null,
                    IsBgm = false,
                    Loop = false,
                    PlayheadFrames = 0.0,
                    Volume = vol,
                    Pitch = pitch,
                    SpatialBlend = spatialBlend,
                    MinDistance = minDist,
                    MaxDistance = maxDist,
                    RolloffMode = rolloff,
                    PanStereo = pan,
                    WorldPos = worldPos
                });
                sfxEventsCaptured++;
            }
        }

        internal static void NotifySourceStop(AudioSource source)
        {
            if (!capturing || source == null)
            {
                return;
            }

            lock (AudioLock)
            {
                for (int i = ActiveSfxVoices.Count - 1; i >= 0; i--)
                {
                    MixerVoice v = ActiveSfxVoices[i];
                    if (v.Loop && ReferenceEquals(v.BoundSource, source))
                    {
                        ActiveSfxVoices.RemoveAt(i);
                    }
                }
            }
        }

        /// <summary>
        /// Renders and writes the exact number of stereo PCM samples corresponding to the newly
        /// captured video frame so audio duration stays locked to video duration with zero drift.
        /// </summary>
        public static void CaptureVideoFrameAudio(int totalVideoFramesCaptured, int videoFps)
        {
            if (!capturing || totalVideoFramesCaptured <= 0 || videoFps <= 0)
            {
                return;
            }

            EnsureArenaBattleMusicActive(forceTransitionCheck: false);

            Camera cam = Find.Camera;
            Vector3 listenerPos = cam != null
                ? cam.transform.position
                : new Vector3(
                    Find.CurrentMap != null ? Find.CurrentMap.Center.x + 0.5f : 100f,
                    28f,
                    Find.CurrentMap != null ? Find.CurrentMap.Center.z + 0.5f : 100f);
            float rootSize = Find.CameraDriver != null ? Math.Max(8f, Find.CameraDriver.RootSize) : 24f;
            float bgmGain = ComputeCurrentBgmGain();

            lock (AudioLock)
            {
                if (!capturing || pcmBufferedStream == null)
                {
                    return;
                }

                double targetTotal = ((double)totalVideoFramesCaptured * OutputSampleRate) / videoFps;
                long targetInt = (long)Math.Round(targetTotal);
                int samplesThisFrame = (int)Math.Max(0L, targetInt - totalMixedStereoFrames);
                if (samplesThisFrame <= 0)
                {
                    return;
                }

                int requiredFloats = samplesThisFrame * OutputChannels;
                if (frameMixBuffer.Length < requiredFloats)
                {
                    frameMixBuffer = new float[requiredFloats];
                }
                Array.Clear(frameMixBuffer, 0, requiredFloats);

                if (activeBgmVoice != null && activeBgmVoice.Decoded != null && bgmGain > 0.0005f)
                {
                    activeBgmVoice.Volume = bgmGain;
                    MixVoiceIntoBuffer(activeBgmVoice, frameMixBuffer, samplesThisFrame, listenerPos, rootSize);
                }

                for (int i = ActiveSfxVoices.Count - 1; i >= 0; i--)
                {
                    MixerVoice voice = ActiveSfxVoices[i];
                    if (voice.Loop && voice.BoundSource != null)
                    {
                        if (!UpdateLoopingVoiceFromSource(voice))
                        {
                            ActiveSfxVoices.RemoveAt(i);
                            continue;
                        }
                    }

                    bool finished = MixVoiceIntoBuffer(voice, frameMixBuffer, samplesThisFrame, listenerPos, rootSize);
                    if (finished && !voice.Loop)
                    {
                        ActiveSfxVoices.RemoveAt(i);
                    }
                }

                for (int i = 0; i < requiredFloats; i++)
                {
                    float s = Math.Clamp(frameMixBuffer[i], -1f, 1f);
                    frameMixBuffer[i] = s;
                    float abs = MathF.Abs(s);
                    if (abs > peakAmplitude)
                    {
                        peakAmplitude = abs;
                    }
                    sumSquares += (double)s * s;
                }

                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(frameMixBuffer.AsSpan(0, requiredFloats));
                pcmBufferedStream.Write(bytes);
                totalMixedStereoFrames += samplesThisFrame;
            }
        }

        public static string FinishCaptureAndGetPcmPath(out GiantArenaAudioTelemetry telemetry)
        {
            string path;
            lock (AudioLock)
            {
                capturing = false;
                CloseStreamsLocked();
                ActiveSfxVoices.Clear();
                activeBgmVoice = null;
                path = activePcmPath;
                telemetry = BuildTelemetryLocked();
            }
            return path;
        }

        public static void AbortCaptureAndDeleteTemp()
        {
            string pathToDelete;
            lock (AudioLock)
            {
                capturing = false;
                CloseStreamsLocked();
                ActiveSfxVoices.Clear();
                activeBgmVoice = null;
                pathToDelete = activePcmPath;
                activePcmPath = string.Empty;
            }
            TryDeleteFile(pathToDelete);
        }

        public static GiantArenaAudioTelemetry GetTelemetry()
        {
            lock (AudioLock)
            {
                return BuildTelemetryLocked();
            }
        }

        private static GiantArenaAudioTelemetry BuildTelemetryLocked()
        {
            long totalScalars = totalMixedStereoFrames * OutputChannels;
            float rms = totalScalars > 0 ? (float)Math.Sqrt(sumSquares / totalScalars) : 0f;
            return new GiantArenaAudioTelemetry
            {
                AudioEnabled = true,
                SampleRate = OutputSampleRate,
                Channels = OutputChannels,
                BgmTrack = activeBgmTrackName,
                MusicEventsCaptured = musicEventsCaptured,
                SfxEventsCaptured = sfxEventsCaptured,
                ActiveVoiceCount = ActiveSfxVoices.Count + (activeBgmVoice != null ? 1 : 0),
                MixedStereoFrames = totalMixedStereoFrames,
                PeakAmplitude = peakAmplitude,
                RmsLevel = rms,
                LastAudioWarning = lastAudioWarning
            };
        }

        private static void AttachOrSyncBgmClip(AudioSource musicSource, SongDef song)
        {
            AudioClip clip = song?.clip ?? musicSource?.clip;
            if (clip == null)
            {
                return;
            }

            lock (AudioLock)
            {
                if (!capturing)
                {
                    return;
                }
                if (activeBgmVoice != null && ReferenceEquals(activeBgmVoice.Clip, clip))
                {
                    return;
                }
            }

            DecodedClip decoded = GetOrDecodeClip(clip);
            if (decoded == null || decoded.FrameCount <= 0)
            {
                return;
            }

            string trackLabel = !string.IsNullOrWhiteSpace(song?.defName)
                ? song.defName
                : (!string.IsNullOrWhiteSpace(clip.name) ? clip.name : "ArenaBGM");

            lock (AudioLock)
            {
                if (!capturing)
                {
                    return;
                }
                if (activeBgmVoice != null && ReferenceEquals(activeBgmVoice.Clip, clip))
                {
                    return;
                }
                activeBgmVoice = new MixerVoice
                {
                    Clip = clip,
                    Decoded = decoded,
                    BoundSource = musicSource,
                    IsBgm = true,
                    Loop = true,
                    PlayheadFrames = 0.0,
                    Volume = ComputeCurrentBgmGain(),
                    Pitch = 1f,
                    SpatialBlend = 0f,
                    MinDistance = 1f,
                    MaxDistance = 500f,
                    RolloffMode = AudioRolloffMode.Logarithmic,
                    PanStereo = 0f,
                    WorldPos = Vector3.zero
                };
                activeBgmTrackName = trackLabel;
                musicEventsCaptured++;
            }
        }

        private static float ComputeCurrentBgmGain()
        {
            MusicManagerPlay musicMgr = Find.MusicManagerPlay;
            if (musicMgr == null)
            {
                return 0.45f;
            }

            float songVol = musicMgr.CurrentSong?.volume ?? 1f;
            float baseMusicVol = Prefs.VolumeMusic > 0.01f ? Prefs.VolumeMusic : 0.45f;

            try
            {
                object worker = MusicSequenceWorkerField?.GetValue(musicMgr);
                if (worker is MusicSequenceWorker sw && sw.def?.overrideVolume.HasValue == true)
                {
                    baseMusicVol = Mathf.Clamp01(sw.def.overrideVolume.Value);
                }
            }
            catch
            {
            }

            float fadeOut = MusicFadeoutFactorField != null && MusicFadeoutFactorField.GetValue(musicMgr) is float fo ? Mathf.Clamp01(fo) : 1f;
            float fadeIn = MusicFadeinFactorField != null && MusicFadeinFactorField.GetValue(musicMgr) is float fi ? Mathf.Clamp01(fi) : 1f;
            float overridden = MusicOverridenFadeFactorField != null && MusicOverridenFadeFactorField.GetValue(musicMgr) is float ov ? Mathf.Clamp01(ov) : 1f;

            float gain = songVol * baseMusicVol * fadeOut * fadeIn * overridden;
            return Mathf.Clamp(gain, 0.05f, 1.0f);
        }

        private static bool UpdateLoopingVoiceFromSource(MixerVoice voice)
        {
            AudioSource src = voice.BoundSource;
            if (src == null)
            {
                return false;
            }
            try
            {
                if (src.gameObject == null)
                {
                    return false;
                }
                bool muted = ReadSourceMute(src);
                voice.Volume = muted ? 0f : src.volume;
                voice.Pitch = Mathf.Clamp(src.pitch, 0.1f, 4.0f);
                voice.SpatialBlend = Mathf.Clamp01(src.spatialBlend);
                voice.MinDistance = Math.Max(0.5f, ReadSourceMinDistance(src));
                voice.MaxDistance = Math.Max(voice.MinDistance + 0.1f, ReadSourceMaxDistance(src));
                voice.RolloffMode = ReadSourceRolloff(src);
                voice.PanStereo = Mathf.Clamp(ReadSourcePan(src), -1f, 1f);
                if (src.transform != null)
                {
                    voice.WorldPos = src.transform.position;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool MixVoiceIntoBuffer(
            MixerVoice voice,
            float[] dstInterleaved,
            int outFrames,
            Vector3 listenerPos,
            float cameraRootSize)
        {
            DecodedClip clip = voice.Decoded;
            if (clip == null || clip.Samples == null || clip.FrameCount <= 0)
            {
                return true;
            }

            ComputeStereoGains(voice, listenerPos, cameraRootSize, out float gainL, out float gainR);
            double step = ((double)clip.SampleRate * voice.Pitch) / OutputSampleRate;
            if (step <= 1e-6)
            {
                return false;
            }

            if (gainL <= 1e-5f && gainR <= 1e-5f)
            {
                voice.PlayheadFrames += step * outFrames;
                if (voice.Loop)
                {
                    voice.PlayheadFrames %= clip.FrameCount;
                    return false;
                }
                return voice.PlayheadFrames >= clip.FrameCount;
            }

            float[] src = clip.Samples;
            int srcCh = clip.Channels;
            int srcFrames = clip.FrameCount;
            double pos = voice.PlayheadFrames;

            for (int f = 0; f < outFrames; f++)
            {
                int idx0 = (int)pos;
                if (idx0 >= srcFrames)
                {
                    if (voice.Loop)
                    {
                        pos %= srcFrames;
                        idx0 = (int)pos;
                    }
                    else
                    {
                        voice.PlayheadFrames = pos;
                        return true;
                    }
                }

                int idx1 = idx0 + 1;
                if (idx1 >= srcFrames)
                {
                    idx1 = voice.Loop ? 0 : (srcFrames - 1);
                }

                float frac = (float)(pos - idx0);
                float sampleL;
                float sampleR;

                if (srcCh == 1)
                {
                    float s = src[idx0] + (src[idx1] - src[idx0]) * frac;
                    sampleL = s;
                    sampleR = s;
                }
                else
                {
                    int b0 = idx0 * srcCh;
                    int b1 = idx1 * srcCh;
                    sampleL = src[b0] + (src[b1] - src[b0]) * frac;
                    sampleR = src[b0 + 1] + (src[b1 + 1] - src[b0 + 1]) * frac;
                }

                int outIdx = f * 2;
                dstInterleaved[outIdx] += sampleL * gainL;
                dstInterleaved[outIdx + 1] += sampleR * gainR;
                pos += step;
            }

            if (voice.Loop && pos >= srcFrames)
            {
                pos %= srcFrames;
            }
            voice.PlayheadFrames = pos;
            return !voice.Loop && pos >= srcFrames;
        }

        private static void ComputeStereoGains(
            MixerVoice voice,
            Vector3 listenerPos,
            float cameraRootSize,
            out float gainL,
            out float gainR)
        {
            float vol = Mathf.Clamp(voice.Volume, 0f, 1.5f);
            if (vol <= 0.0001f)
            {
                gainL = 0f;
                gainR = 0f;
                return;
            }

            if (voice.IsBgm || voice.SpatialBlend <= 0.001f)
            {
                float pan = Mathf.Clamp(voice.PanStereo, -1f, 1f);
                if (MathF.Abs(pan) <= 0.001f)
                {
                    gainL = vol;
                    gainR = vol;
                    return;
                }
                float angle = (pan + 1f) * (MathF.PI * 0.25f);
                const float Sqrt2 = 1.41421356f;
                gainL = vol * MathF.Cos(angle) * Sqrt2;
                gainR = vol * MathF.Sin(angle) * Sqrt2;
                return;
            }

            float dx = voice.WorldPos.x - listenerPos.x;
            float dy = voice.WorldPos.y - listenerPos.y;
            float dz = voice.WorldPos.z - listenerPos.z;
            float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);

            float minD = Math.Max(0.5f, voice.MinDistance);
            float maxD = Math.Max(minD + 0.1f, voice.MaxDistance);
            float atten;
            if (dist <= minD)
            {
                atten = 1f;
            }
            else if (dist >= maxD)
            {
                atten = 0f;
            }
            else if (voice.RolloffMode == AudioRolloffMode.Linear)
            {
                atten = 1f - (dist - minD) / (maxD - minD);
            }
            else
            {
                atten = minD / dist;
            }

            float effAtten = Mathf.Lerp(1f, atten, voice.SpatialBlend);
            float effVol = vol * effAtten;
            if (effVol <= 0.0001f)
            {
                gainL = 0f;
                gainR = 0f;
                return;
            }

            float panSpan = Math.Max(8f, cameraRootSize * 1.4f);
            float spatialPan = Math.Clamp(dx / panSpan, -0.75f, 0.75f) * voice.SpatialBlend;
            float panAngle = (spatialPan + 1f) * (MathF.PI * 0.25f);
            const float SqrtTwo = 1.41421356f;
            gainL = effVol * MathF.Cos(panAngle) * SqrtTwo;
            gainR = effVol * MathF.Sin(panAngle) * SqrtTwo;
        }

        private static DecodedClip GetOrDecodeClip(AudioClip clip)
        {
            if (clip == null)
            {
                return null;
            }

            lock (AudioLock)
            {
                if (ClipCache.TryGetValue(clip, out DecodedClip cached))
                {
                    return cached;
                }
                if (FailedClipDecodeSet.Contains(clip))
                {
                    return null;
                }
            }

            string sourcePath = AudioClipSourcePathField?.GetValue(clip) as string;
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                lock (AudioLock)
                {
                    if (PathCache.TryGetValue(sourcePath, out DecodedClip byPath))
                    {
                        ClipCache[clip] = byPath;
                        return byPath;
                    }
                }
            }

            DecodedClip decoded = TryReadResidentPcm(clip) ?? TryDecodeViaFfmpeg(clip, sourcePath);

            lock (AudioLock)
            {
                if (decoded != null)
                {
                    ClipCache[clip] = decoded;
                    if (!string.IsNullOrWhiteSpace(sourcePath))
                    {
                        PathCache[sourcePath] = decoded;
                    }
                }
                else
                {
                    FailedClipDecodeSet.Add(clip);
                }
            }
            return decoded;
        }

        private static DecodedClip TryReadResidentPcm(AudioClip clip)
        {
            try
            {
                if (AudioClipSoundField?.GetValue(clip) is not IAudioSound sound)
                {
                    return null;
                }
                if (sound.LengthFrames <= 0 || sound.Channels <= 0 || sound.Frequency <= 0)
                {
                    return null;
                }
                long totalSamples = sound.LengthFrames * sound.Channels;
                if (totalSamples <= 0 || totalSamples > MaxDecodedSamplesPerClip)
                {
                    return null;
                }

                float[] buf = new float[totalSamples];
                if (!sound.TryReadPcm(buf, 0))
                {
                    return null;
                }

                return new DecodedClip
                {
                    Samples = buf,
                    Channels = sound.Channels,
                    SampleRate = sound.Frequency,
                    FrameCount = (int)sound.LengthFrames
                };
            }
            catch
            {
                return null;
            }
        }

        private static DecodedClip TryDecodeViaFfmpeg(AudioClip clip, string sourcePath)
        {
            string ffmpeg = activeFfmpegPath;
            if (string.IsNullOrWhiteSpace(ffmpeg) || string.IsNullOrWhiteSpace(sourcePath))
            {
                return null;
            }

            int expectedCh = clip.channels > 0 ? Math.Clamp(clip.channels, 1, 2) : 2;
            int expectedRate = clip.frequency > 0 ? clip.frequency : OutputSampleRate;

            try
            {
                if (File.Exists(sourcePath))
                {
                    byte[] rawPcm = RunFfmpegDecodeFromFile(ffmpeg, sourcePath, expectedCh, expectedRate);
                    return BuildDecodedClipFromFloatBytes(rawPcm, expectedCh, expectedRate);
                }

                if (ContentPack.TryReadFile(sourcePath, out byte[] packedBytes) && packedBytes != null && packedBytes.Length > 0)
                {
                    byte[] rawPcm = RunFfmpegDecodeFromBytes(ffmpeg, packedBytes, expectedCh, expectedRate);
                    return BuildDecodedClipFromFloatBytes(rawPcm, expectedCh, expectedRate);
                }
            }
            catch (Exception ex)
            {
                lock (AudioLock)
                {
                    lastAudioWarning = $"Audio decode failed for '{sourcePath}': {ex.Message}";
                }
            }
            return null;
        }

        private static byte[] RunFfmpegDecodeFromFile(string ffmpegPath, string filePath, int channels, int sampleRate)
        {
            string args = $"-v error -i \"{filePath}\" -vn -sn -dn -f f32le -ac {channels} -ar {sampleRate} pipe:1";
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using Process proc = Process.Start(psi);
            if (proc == null)
            {
                return null;
            }
            string stderr = string.Empty;
            Thread errThread = new Thread(() =>
            {
                try { stderr = proc.StandardError.ReadToEnd(); } catch { }
            }) { IsBackground = true };
            errThread.Start();

            using var ms = new MemoryStream(65536);
            proc.StandardOutput.BaseStream.CopyTo(ms);
            proc.WaitForExit(30000);
            errThread.Join(2000);

            if (proc.ExitCode != 0)
            {
                lock (AudioLock)
                {
                    lastAudioWarning = $"ffmpeg decode exit {proc.ExitCode} for '{Path.GetFileName(filePath)}': {stderr}";
                }
                return null;
            }
            return ms.ToArray();
        }

        private static byte[] RunFfmpegDecodeFromBytes(string ffmpegPath, byte[] encodedBytes, int channels, int sampleRate)
        {
            string args = $"-v error -i pipe:0 -vn -sn -dn -f f32le -ac {channels} -ar {sampleRate} pipe:1";
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using Process proc = Process.Start(psi);
            if (proc == null)
            {
                return null;
            }

            Thread inThread = new Thread(() =>
            {
                try
                {
                    proc.StandardInput.BaseStream.Write(encodedBytes, 0, encodedBytes.Length);
                    proc.StandardInput.BaseStream.Flush();
                    proc.StandardInput.Close();
                }
                catch
                {
                }
            }) { IsBackground = true };
            inThread.Start();

            string stderr = string.Empty;
            Thread errThread = new Thread(() =>
            {
                try { stderr = proc.StandardError.ReadToEnd(); } catch { }
            }) { IsBackground = true };
            errThread.Start();

            using var ms = new MemoryStream(65536);
            proc.StandardOutput.BaseStream.CopyTo(ms);
            proc.WaitForExit(30000);
            inThread.Join(2000);
            errThread.Join(2000);

            if (proc.ExitCode != 0)
            {
                lock (AudioLock)
                {
                    lastAudioWarning = $"ffmpeg pipe decode exit {proc.ExitCode}: {stderr}";
                }
                return null;
            }
            return ms.ToArray();
        }

        private static DecodedClip BuildDecodedClipFromFloatBytes(byte[] rawBytes, int channels, int sampleRate)
        {
            if (rawBytes == null || rawBytes.Length < channels * 4)
            {
                return null;
            }
            int floatCount = rawBytes.Length / 4;
            int frameCount = floatCount / channels;
            int alignedFloats = frameCount * channels;
            if (frameCount <= 0 || alignedFloats > MaxDecodedSamplesPerClip)
            {
                return null;
            }

            float[] samples = new float[alignedFloats];
            Buffer.BlockCopy(rawBytes, 0, samples, 0, alignedFloats * 4);
            return new DecodedClip
            {
                Samples = samples,
                Channels = channels,
                SampleRate = sampleRate,
                FrameCount = frameCount
            };
        }

        private static void DropOldestOneShotLocked()
        {
            for (int i = 0; i < ActiveSfxVoices.Count; i++)
            {
                if (!ActiveSfxVoices[i].Loop)
                {
                    ActiveSfxVoices.RemoveAt(i);
                    return;
                }
            }
            if (ActiveSfxVoices.Count > 0)
            {
                ActiveSfxVoices.RemoveAt(0);
            }
        }

        private static void CloseStreamsLocked()
        {
            try { pcmBufferedStream?.Flush(); } catch { }
            try { pcmBufferedStream?.Dispose(); } catch { }
            try { pcmFileStream?.Dispose(); } catch { }
            pcmBufferedStream = null;
            pcmFileStream = null;
        }

        private static void TryDeleteFile(string path)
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

        private static bool ReadSourceLoop(AudioSource src) => SourceLoopRef != null && SourceLoopRef(src);
        private static bool ReadSourceMute(AudioSource src) => SourceMuteRef != null && SourceMuteRef(src);
        private static float ReadSourcePan(AudioSource src) => SourcePanRef != null ? SourcePanRef(src) : 0f;
        private static float ReadSourceMinDistance(AudioSource src) => SourceMinDistRef != null ? SourceMinDistRef(src) : 1f;
        private static float ReadSourceMaxDistance(AudioSource src) => SourceMaxDistRef != null ? SourceMaxDistRef(src) : 500f;
        private static AudioRolloffMode ReadSourceRolloff(AudioSource src) => SourceRolloffRef != null ? SourceRolloffRef(src) : AudioRolloffMode.Logarithmic;
    }
}
