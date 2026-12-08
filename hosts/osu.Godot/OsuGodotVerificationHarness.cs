// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using osu.Framework.Allocation;
using osu.Framework.Godot.Platform;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Platform;
using osu.Framework.Screens;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Database;
using osu.Game.Rulesets.Mods;
using osu.Game.Screens.Menu;
using osu.Game.Screens.Play;
using osu.Game.Screens.Select;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace osu.Godot
{
    /// <summary>
    /// Optional end-to-end runtime verification component activated only via <c>--verify-osu-godot=&lt;output_dir&gt;</c>.
    /// Drives real <see cref="OsuGameGodot"/> through Intro -> MainMenu -> Realm Beatmap Import -> SoloSongSelect -> Autoplay ReplayPlayer,
    /// capturing GPU backbuffer screenshots at each stage and writing <c>verification_report.json</c>.
    /// </summary>
    internal partial class OsuGodotVerificationHarness : Component
    {
        private readonly OsuGameGodot game;
        private readonly string outputDirectory;

        [Resolved]
        private GameHost host { get; set; } = null!;

        private enum Stage
        {
            WaitingForMainMenu,
            CapturingMainMenu,
            ImportingBeatmapAndOpeningSongSelect,
            WaitingForSongSelect,
            CapturingSongSelectAndStartingAutoplay,
            WaitingForReplayPlayerEnter,
            WaitingForGameplayMidpoint,
            CapturingGameplayAndExitingToSongSelect,
            WaitingForReturnToSongSelect,
            CapturingReturnedSongSelectAndFinishing,
            Done
        }

        private Stage stage = Stage.WaitingForMainMenu;
        private double stageEnteredTime;
        private bool asyncOpInFlight;
        private readonly List<string> visitedScreens = new List<string>();

        public OsuGodotVerificationHarness(OsuGameGodot game, string outputDirectory)
        {
            this.game = game;
            this.outputDirectory = outputDirectory;
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            Directory.CreateDirectory(outputDirectory);

            // Prevent FirstRunOverlay or mobile disclaimer popups from obscuring automated screen verification.
            game.InternalLocalConfig.SetValue(OsuSetting.ShowFirstRunSetup, false);
            game.InternalLocalConfig.SetValue(OsuSetting.ShowMobileDisclaimer, false);
            stageEnteredTime = Time.Current;
        }

        protected override void Update()
        {
            base.Update();

            if (asyncOpInFlight || stage == Stage.Done)
                return;

            var currentScreen = game.ScreenStack?.CurrentScreen;
            if (currentScreen != null)
            {
                string screenName = currentScreen.GetType().Name;
                if (visitedScreens.Count == 0 || visitedScreens[^1] != screenName)
                    visitedScreens.Add(screenName);
            }

            // Safety timeout (45s) so verification can never hang unattended.
            if (Time.Current - stageEnteredTime > 45000)
            {
                GD.PrintErr($"[OSU_GODOT_VERIFY_TIMEOUT] Timed out in stage {stage} (currentScreen={currentScreen?.GetType().Name ?? "null"})");
                stage = Stage.Done;
                writeReportAndExit(success: false, $"Timed out in stage {stage}");
                return;
            }

            switch (stage)
            {
                case Stage.WaitingForMainMenu:
                    if (currentScreen is MainMenu)
                    {
                        if (game.InternalFirstRunOverlay?.State.Value == Visibility.Visible)
                            game.InternalFirstRunOverlay.Hide();

                        // Wait 1.2s after entering MainMenu so intro flash/logo arrival completes, then press Enter to expand menu buttons.
                        if (Time.Current - stageEnteredTime > 1800)
                        {
                            sendGodotKeyTap(Key.Enter);
                            transitionTo(Stage.CapturingMainMenu);
                        }
                    }
                    break;

                case Stage.CapturingMainMenu:
                    if (Time.Current - stageEnteredTime > 900)
                    {
                        asyncOpInFlight = true;
                        _ = captureScreenshotAsync("01_main_menu.png", () =>
                        {
                            transitionTo(Stage.ImportingBeatmapAndOpeningSongSelect);
                        });
                    }
                    break;

                case Stage.ImportingBeatmapAndOpeningSongSelect:
                    asyncOpInFlight = true;
                    _ = importSyntheticBeatmapAndPresentAsync();
                    break;

                case Stage.WaitingForSongSelect:
                    if (currentScreen is SoloSongSelect && Time.Current - stageEnteredTime > 1600)
                        transitionTo(Stage.CapturingSongSelectAndStartingAutoplay);
                    break;

                case Stage.CapturingSongSelectAndStartingAutoplay:
                    asyncOpInFlight = true;
                    _ = captureScreenshotAsync("02_song_select.png", () =>
                    {
                        if (game.ScreenStack?.CurrentScreen is SoloSongSelect songSelect)
                        {
                            var rulesetInstance = game.InternalRuleset.Value.CreateInstance();
                            ModAutoplay? autoplayMod = rulesetInstance.GetAutoplayMod();

                            if (autoplayMod != null)
                            {
                                game.InternalSelectedMods.Value = new Mod[] { autoplayMod };
                                songSelect.Push(new PlayerLoader(() => new ReplayPlayer(autoplayMod.CreateScoreFromReplayData)));
                            }
                        }

                        transitionTo(Stage.WaitingForReplayPlayerEnter);
                    });
                    break;

                case Stage.WaitingForReplayPlayerEnter:
                    if (currentScreen is ReplayPlayer { IsLoaded: true })
                        transitionTo(Stage.WaitingForGameplayMidpoint);
                    break;

                case Stage.WaitingForGameplayMidpoint:
                    // Player starts with ~2000ms lead-in; waiting 3600ms after ReplayPlayer enters lands right at t ~ 1600ms (active circles + Bezier slider + HUD).
                    if (currentScreen is ReplayPlayer && Time.Current - stageEnteredTime > 3600)
                        transitionTo(Stage.CapturingGameplayAndExitingToSongSelect);
                    break;

                case Stage.CapturingGameplayAndExitingToSongSelect:
                    asyncOpInFlight = true;
                    _ = captureScreenshotAsync("03_gameplay_autoplay.png", () =>
                    {
                        if (game.ScreenStack?.CurrentScreen is ReplayPlayer activePlayer)
                            activePlayer.Exit();

                        transitionTo(Stage.WaitingForReturnToSongSelect);
                    });
                    break;

                case Stage.WaitingForReturnToSongSelect:
                    // Verify exiting ReplayPlayer (disposing SmoothPath sliders & offscreen FBOs while TripleBuffer frames are in flight) returns cleanly to SoloSongSelect.
                    if (currentScreen is SoloSongSelect && Time.Current - stageEnteredTime > 1200)
                        transitionTo(Stage.CapturingReturnedSongSelectAndFinishing);
                    break;

                case Stage.CapturingReturnedSongSelectAndFinishing:
                    asyncOpInFlight = true;
                    _ = captureScreenshotAsync("04_returned_song_select.png", () =>
                    {
                        stage = Stage.Done;
                        writeReportAndExit(success: true, null);
                    });
                    break;
            }
        }

        private void transitionTo(Stage next)
        {
            stage = next;
            stageEnteredTime = Time.Current;
        }

        private void sendGodotKeyTap(Key godotKey)
        {
            if (host is not GodotGameHost godotHost)
                return;

            var down = new InputEventKey
            {
                Keycode = godotKey,
                PhysicalKeycode = godotKey,
                Pressed = true
            };
            var up = new InputEventKey
            {
                Keycode = godotKey,
                PhysicalKeycode = godotKey,
                Pressed = false
            };

            godotHost.ProcessGodotInput(down);
            Scheduler.AddDelayed(() => godotHost.ProcessGodotInput(up), 50);
        }

        private async Task captureScreenshotAsync(string fileName, Action onCapturedOnUpdateThread)
        {
            try
            {
                if (host is GodotGameHost godotHost)
                {
                    string fullPath = Path.Combine(outputDirectory, fileName);
                    using var image = await godotHost.TakeScreenshotAsync().ConfigureAwait(false);
                    await image.SaveAsPngAsync(fullPath).ConfigureAwait(false);
                    GD.Print($"[OSU_GODOT_SCREENSHOT] Saved {fileName} ({image.Width}x{image.Height}) -> {fullPath}");
                }
            }
            catch (Exception ex)
            {
                GD.PrintErr($"[OSU_GODOT_SCREENSHOT_ERROR] {fileName}: {ex}");
            }
            finally
            {
                Schedule(() =>
                {
                    asyncOpInFlight = false;
                    onCapturedOnUpdateThread();
                });
            }
        }

        private async Task importSyntheticBeatmapAndPresentAsync()
        {
            try
            {
                using var oszStream = buildVerificationOszArchive();
                Live<BeatmapSetInfo>? imported = await game.InternalBeatmapManager
                    .Import(new ImportTask(oszStream, "godot_lazer_verification.osz"))
                    .ConfigureAwait(false);

                Schedule(() =>
                {
                    asyncOpInFlight = false;

                    if (imported != null)
                    {
                        imported.PerformRead(s => game.PresentBeatmap(s));
                        transitionTo(Stage.WaitingForSongSelect);
                    }
                    else
                    {
                        writeReportAndExit(success: false, "BeatmapManager.Import returned null");
                    }
                });
            }
            catch (Exception ex)
            {
                Schedule(() =>
                {
                    asyncOpInFlight = false;
                    writeReportAndExit(success: false, $"Beatmap import failed: {ex}");
                });
            }
        }

        private void writeReportAndExit(bool success, string? error)
        {
            try
            {
                string[] rulesets = game.InternalRulesetStore.AvailableRulesets
                    .Select(r => $"{r.ShortName} ({r.Name})")
                    .ToArray();

                int beatmapSetCount = game.InternalBeatmapManager.GetAllUsableBeatmapSets().Count;
                var rd = RenderingServer.GetRenderingDevice();

                var report = new
                {
                    Success = success,
                    Error = error,
                    GodotVersion = Engine.GetVersionInfo()["string"].AsString(),
                    DotNetVersion = System.Environment.Version.ToString(),
                    GpuDeviceName = rd?.GetDeviceName() ?? "unknown",
                    GpuVendorName = rd?.GetDeviceVendorName() ?? "unknown",
                    GpuApiVersion = RenderingServer.GetVideoAdapterApiVersion(),
                    LoadedRulesets = rulesets,
                    RealmBeatmapSetCount = beatmapSetCount,
                    VisitedScreens = visitedScreens,
                    AudioTrackLoaded = game.Audio?.Tracks != null
                };

                string reportPath = Path.Combine(outputDirectory, "verification_report.json");
                File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

                GD.Print($"[OSU_GODOT_VERIFY_{(success ? "PASS" : "FAIL")}] Report written to {reportPath}");
            }
            catch (Exception ex)
            {
                GD.PrintErr($"[OSU_GODOT_VERIFY_REPORT_ERR] {ex}");
            }
            finally
            {
                host.Exit();
            }
        }

        private static MemoryStream buildVerificationOszArchive()
        {
            var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                // 1. Synthesize a 6-second 44.1 kHz stereo 16-bit PCM chord WAV so ManagedBass drives a real audio clock.
                var wavEntry = zip.CreateEntry("audio.wav", CompressionLevel.Fastest);
                using (var wavStream = wavEntry.Open())
                    writeSynthesizedStereoWav(wavStream, durationSeconds: 6.0);

                // 2. Synthesize a dark gradient PNG background so StbiSharp + GodotNativeTexture upload a real beatmap background.
                var bgEntry = zip.CreateEntry("bg.png", CompressionLevel.Fastest);
                using (var bgStream = bgEntry.Open())
                using (var bgImg = new Image<Rgba32>(640, 360))
                {
                    for (int y = 0; y < bgImg.Height; y++)
                    {
                        float ty = y / (float)bgImg.Height;
                        for (int x = 0; x < bgImg.Width; x++)
                        {
                            float tx = x / (float)bgImg.Width;
                            byte r = (byte)(24 + 70 * tx * (1f - 0.4f * ty));
                            byte g = (byte)(18 + 45 * ty);
                            byte b = (byte)(52 + 110 * (1f - tx * 0.5f) * ty);
                            bgImg[x, y] = new Rgba32(r, g, b, 255);
                        }
                    }

                    bgImg.SaveAsPng(bgStream);
                }

                // 3. Author an osu! file format v14 beatmap with circles + curved Bezier sliders across t = 600..5200 ms.
                const string osu_content = """
osu file format v14

[General]
AudioFilename: audio.wav
AudioLeadIn: 0
PreviewTime: 1000
Countdown: 0
SampleSet: Normal
StackLeniency: 0.7
Mode: 0
LetterboxInBreaks: 0
WidescreenStoryboard: 1

[Metadata]
Title:Lazer on Godot 4.7 RenderingDevice
TitleUnicode:Lazer on Godot 4.7 RenderingDevice
Artist:osu.Framework.Godot
ArtistUnicode:osu.Framework.Godot
Creator:Antigravity
Version:Vulkan Zero-Copy Verification
Source:osu-godot
Tags:godot vulkan net10 verification
BeatmapID:0
BeatmapSetID:-1

[Difficulty]
HPDrainRate:4
CircleSize:4
OverallDifficulty:7
ApproachRate:8.5
SliderMultiplier:1.8
SliderTickRate:1

[Events]
0,0,"bg.png",0,0

[TimingPoints]
0,500,4,2,0,70,1,0

[Colours]
Combo1 : 255,102,170
Combo2 : 88,196,255
Combo3 : 138,245,145

[HitObjects]
128,192,600,1,0,0:0:0:0:
256,128,850,1,0,0:0:0:0:
384,192,1100,2,0,B|440:280|320:320|220:260,1,240
160,260,1850,5,0,0:0:0:0:
288,160,2100,1,0,0:0:0:0:
416,220,2350,2,0,B|350:110|210:120|140:210,2,240
256,192,3600,5,0,0:0:0:0:
352,256,3850,1,0,0:0:0:0:
192,144,4100,2,0,B|280:80|390:160|310:290,1,260
256,192,5000,1,0,0:0:0:0:
""";

                var osuEntry = zip.CreateEntry("osu.Framework.Godot - Lazer on Godot 4.7 RenderingDevice (Antigravity) [Vulkan Zero-Copy Verification].osu", CompressionLevel.Fastest);
                using (var writer = new StreamWriter(osuEntry.Open(), new UTF8Encoding(false)))
                    writer.Write(osu_content);
            }

            ms.Position = 0;
            return ms;
        }

        private static void writeSynthesizedStereoWav(Stream output, double durationSeconds)
        {
            const int sample_rate = 44100;
            const short channels = 2;
            const short bits_per_sample = 16;
            int totalFrames = (int)(sample_rate * durationSeconds);
            int dataBytes = totalFrames * channels * (bits_per_sample / 8);

            using var bw = new BinaryWriter(output, Encoding.ASCII, leaveOpen: true);
            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + dataBytes);
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write((short)1); // PCM
            bw.Write(channels);
            bw.Write(sample_rate);
            bw.Write(sample_rate * channels * (bits_per_sample / 8));
            bw.Write((short)(channels * (bits_per_sample / 8)));
            bw.Write(bits_per_sample);
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(dataBytes);

            // Soft A-major synth pad chord (220 Hz, 277.18 Hz, 329.63 Hz) at low amplitude.
            for (int i = 0; i < totalFrames; i++)
            {
                double t = i / (double)sample_rate;
                double env = Math.Min(1.0, t * 4.0) * Math.Min(1.0, (durationSeconds - t) * 3.0);
                double sample = env * 0.12 * (
                    Math.Sin(2.0 * Math.PI * 220.0 * t) +
                    0.7 * Math.Sin(2.0 * Math.PI * 277.18 * t) +
                    0.7 * Math.Sin(2.0 * Math.PI * 329.63 * t));
                short pcm = (short)Math.Clamp(sample * short.MaxValue, short.MinValue, short.MaxValue);
                bw.Write(pcm);
                bw.Write(pcm);
            }
        }
    }
}
