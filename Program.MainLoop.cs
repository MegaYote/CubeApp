using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using Cubuild.Renderer;
using Cubuild.World;
using Veldrid;
using Veldrid.Sdl2;
using Veldrid.StartupUtilities;
using static Cubuild.ChunkManager;
using Cubuild;

namespace Cubuild
{
    public sealed partial class Program : IDisposable
    {
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

        // Optional manual override so a machine whose preferred backend is broken can still run:
        //   Cubuild.exe --backend=opengl   (or d3d11 / vulkan)
        // CUBUILD_BACKEND=opengl in the environment works too. Unknown names fall back to auto.
        private static GraphicsBackend? ReadForcedBackend()
        {
            string? value = null;
            foreach (var arg in Environment.GetCommandLineArgs())
            {
                const string prefix = "--backend=";
                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    value = arg.Substring(prefix.Length);
                    break;
                }
            }
            if (string.IsNullOrWhiteSpace(value))
                value = Environment.GetEnvironmentVariable("CUBUILD_BACKEND");

            if (string.IsNullOrWhiteSpace(value))
                return null;

            switch (value.Trim().ToLowerInvariant())
            {
                case "d3d11":
                case "dx11":
                case "direct3d11":
                    return GraphicsBackend.Direct3D11;
                case "opengl":
                case "gl":
                    return GraphicsBackend.OpenGL;
                case "vulkan":
                case "vk":
                    return GraphicsBackend.Vulkan;
                default:
                    return null;
            }
        }

        public void Run()
        {
            var windowCreateInfo = new WindowCreateInfo(100, 100, 900, 720, WindowState.Normal, baseTitle);
            var graphicsDeviceOptions = new GraphicsDeviceOptions(
                debug: false, swapchainDepthFormat: PixelFormat.D24_UNorm_S8_UInt,
                syncToVerticalBlank: false, resourceBindingModel: ResourceBindingModel.Improved,
                preferDepthRangeZeroToOne: true, preferStandardClipSpaceYDirection: true);

            // Try graphics backends in order of preference: Direct3D11 first (best driver support
            // and matching behavior), then OpenGL, then Vulkan. This automatically selects the best
            // available backend for the current hardware.
            //
            // Each attempt gets its own fresh window: Veldrid has no out-parameter for the window
            // when device creation throws, so the old code leaked a dead window on every failed
            // backend and could upset the next attempt. Closing it ourselves keeps the retry clean.
            // Every attempt is also appended to Cubuild-backend.log so a machine that can't start
            // any backend reports WHY instead of dying silently.
            GraphicsBackend? selectedBackend = null;
            GraphicsDevice? gd = null;
            window = null;

            var backendsToTry = new List<GraphicsBackend>
            {
                GraphicsBackend.Direct3D11,
                GraphicsBackend.OpenGL,
                GraphicsBackend.Vulkan
            };

            var forcedBackend = ReadForcedBackend();
            if (forcedBackend.HasValue)
                backendsToTry = new List<GraphicsBackend> { forcedBackend.Value };

            string backendLogPath = UserDataPaths.GetLogFilePath("Cubuild-backend.log");
            void LogBackend(string line)
            {
                try
                {
                    System.IO.File.AppendAllText(backendLogPath,
                        DateTime.Now.ToString("u") + " " + line + Environment.NewLine);
                }
                catch { }
            }

            LogBackend("--- startup; forced backend = " + (forcedBackend?.ToString() ?? "(auto)") + " ---");

            var failures = new List<string>();
            foreach (var backend in backendsToTry)
            {
                Sdl2Window? attemptWindow = null;
                try
                {
                    attemptWindow = VeldridStartup.CreateWindow(windowCreateInfo);
                    var attemptDevice = VeldridStartup.CreateGraphicsDevice(
                        attemptWindow, graphicsDeviceOptions, backend);

                    window = attemptWindow;
                    gd = attemptDevice;
                    selectedBackend = backend;
                    LogBackend("OK " + backend);
                    break;
                }
                catch (Exception ex)
                {
                    failures.Add(backend + ": " + ex.GetType().Name + ": " + ex.Message);
                    LogBackend("FAIL " + backend + ": " + ex);
                    try { attemptWindow?.Close(); } catch { }
                }
            }

            if (gd == null || window == null)
            {
                string details = string.Join(Environment.NewLine, failures);
                LogBackend("All backends failed.");
                try
                {
                    MessageBoxW(IntPtr.Zero,
                        "Cubuild could not create a graphics device on this PC.\n\n" +
                        (details.Length > 0 ? details : "(no device errors were reported)") +
                        "\n\nFull log:\n" + backendLogPath,
                        "Cubuild", 0x10 /* MB_ICONERROR */);
                }
                catch { }

                throw new Exception("No supported graphics backend found on this system." +
                    (details.Length > 0 ? Environment.NewLine + details : ""));
            }

            LogBackend("Selected backend: " + selectedBackend + ", vendor: " + gd.VendorName);

            graphicsDevice = gd;
            InitializeGpuRenderer(graphicsDevice, graphicsDevice.MainSwapchain);
            RunMainLoop();
        }

        private void RunMainLoop()
        {
            if (window == null) return;
            var activeWindow = window;
            var timer = Stopwatch.StartNew();
            long lastTicks = timer.ElapsedTicks;
            int lastWidth = activeWindow.Width;
            int lastHeight = activeWindow.Height;
            fpsStopwatch.Restart();
            frameCount = 0;
            while (activeWindow.Exists)
            {
                try
                {
                    input.BeginFrame();
                    var snapshot = activeWindow.PumpEvents();
                    if (!activeWindow.Exists) break;
                    if (activeWindow.Width != lastWidth || activeWindow.Height != lastHeight)
                    {
                        lastWidth = activeWindow.Width;
                        lastHeight = activeWindow.Height;
                        gpuRenderer?.Resize(lastWidth, lastHeight);
                    }
                    input.ProcessSnapshot(snapshot, mouseLook, MouseSensitivity);

                    // Sync mouse capture state with window focus.
                    // If window lost focus while mouse look was active, SDL auto-releases capture
                    // but our internal state gets out of sync. Disable to re-sync.
                    if (!activeWindow.Focused && mouseLook)
                    {
                        DisableMouseLook();
                    }

                    ProcessMenuActions();
                    ApplyFrameInput(input.CaptureFrameInput());
                    ApplyLookInput(input.CaptureLookDelta());
                    if (!IsSingleplayerSession()
                        || screen == GameScreen.Title || screen == GameScreen.WorldSelect
                        || screen == GameScreen.CreateWorld || screen == GameScreen.Multiplayer
                        || screen == GameScreen.Loading)
                        _fastForwardEnabled = false;
                    long nowTicks = timer.ElapsedTicks;
                    double deltaSeconds = (nowTicks - lastTicks) / (double)Stopwatch.Frequency;
                    lastTicks = nowTicks;
                    if (deltaSeconds > MaxFrameDeltaSeconds) deltaSeconds = MaxFrameDeltaSeconds;
                    UpdateMusic((float)deltaSeconds);
                    stageStopwatch.Restart();
                    frameCount++;
                    if (fpsStopwatch.ElapsedMilliseconds >= 1000)
                    {
                        lastFps = frameCount * 1000f / fpsStopwatch.ElapsedMilliseconds;
                        frameCount = 0;
                        fpsStopwatch.Restart();
                    }
                    var t0 = stageStopwatch.ElapsedTicks;
                    if (screen == GameScreen.Loading)
                    {
                        UpdateLoading((float)deltaSeconds);
                    }
                    else
                    {
                        float realDeltaSeconds = (float)deltaSeconds;
                        var tickInput = input.CaptureTickInput(World?.NoclipMode ?? false, World?.CreativeFlightMode ?? false);
                        if (_fastForwardEnabled)
                            StepFastForwardSimulation(tickInput, realDeltaSeconds);
                        else
                            StepSimulation(tickInput, realDeltaSeconds);
                        // Autosave and toast timers use wall-clock time, not accelerated sim time.
                        MaybeAutosave(realDeltaSeconds);
                    }
                    var t1 = stageStopwatch.ElapsedTicks;
                    lastUpdateMs = (t1 - t0) * 1000f / Stopwatch.Frequency;
                    var t2 = stageStopwatch.ElapsedTicks;
                    if (_lastMeshPosition.HasValue)
                    {
                        var delta = World != null ? World.PlayerPosition - _lastMeshPosition.Value : Point3D.Zero;
                        double posDelta = delta.X * delta.X + delta.Y * delta.Y + delta.Z * delta.Z;
                        if (posDelta > 4.0)
                        {
                            _lastMeshPosition = World?.PlayerPosition ?? _lastMeshPosition.Value;
                        }
                    }
                    else if (World != null)
                    {
                        _lastMeshPosition = World.PlayerPosition;
                    }

                    // Drain the mesher whenever it says it has pending work. This used to be
                    // gated on the player having travelled >2 blocks, which meant a block edit
                    // could sit unmeshed while you stood still - and in creative flight the
                    // edit only appeared once you moved horizontally. Pending work is now the
                    // trigger, so it is serviced on the very next frame regardless of movement.
                    if (World?.Mesher != null && World.Mesher.NeedsMeshUpdate)
                    {
                        World.Mesher.Update();
                    }
                    var t3 = stageStopwatch.ElapsedTicks;
                    lastMeshMs = (t3 - t2) * 1000f / Stopwatch.Frequency;
                    lastUploadMs = 0f;
                    var t4 = stageStopwatch.ElapsedTicks;
                    if (gpuRenderer != null)
                    {
                        // Refresh the camera before BuildHud captures F3's CPU frustum
                        // prediction, so the diagnostic and this rendered frame use the same view.
                        if (World != null)
                        {
                            var lp = World.LocalPlayer;
                            gpuRenderer.UpdateCamera(thirdPersonView ? GetThirdPersonCameraPosition() : lp.Position,
                                lp.Yaw, lp.Pitch, lp.WalkPhase, lp.WalkAmount, !thirdPersonView, lp.Grounded);
                        }
                        // Always push the HUD (even without a world: menu-only state). On the title
                        // screen the renderer MUST operate on Program's real MenuState instance, not
                        // HudState.Empty's detached copy - otherwise button clicks set flags nobody
                        // reads. BuildHud handles the null-world case safely.
                        var hud = BuildHud();
                        if (World != null)
                            World.Entities.CollectMiningTargets(_zombieMiningScratch);
                        hud.ZombieMiningTargets = _zombieMiningScratch;
                        gpuRenderer.SetHud(hud);
                        _chatJustOpened = false;
                        if (World != null)
                        {
                            _entityRenderScratch.Clear();
                            _entityRenderScratch.AddRange(World.Entities.MobRenderData);
                            if (thirdPersonView) _entityRenderScratch.Add(BuildLocalPlayerRenderData());
                            AddRemotePlayersToRender(_entityRenderScratch);
                            gpuRenderer.SetEntities(_entityRenderScratch);
                            gpuRenderer.SetFallingBlocks(BuildFallingBlockRenderData());
                            gpuRenderer.SetItemDrops(World.ItemDropRenderData);
                        }
                        gpuRenderer.ProcessPendingPriorityMeshes();
                        gpuRenderer.SetUiInputSnapshot(snapshot);
                        gpuRenderer.Render();

                        while (gpuRenderer.TryTakeChatCommand(out string chatCommand))
                        {
                            try
                            {
                                var response = _commandDispatcher.Execute(chatCommand,
                                    World == null ? null : new CommandContext(World, _netClient != null,
                                        _netClient != null || _netHost != null, WorldBoundaryLimit));
                                _chatResult = response.Message;
                                _chatResultIsError = !response.Success;
                            }
                            catch (Exception commandError)
                            {
                                _chatResult = "Command failed: " + commandError.Message;
                                _chatResultIsError = true;
                            }
                        }

                        while (gpuRenderer.TryTakeInventorySelection(out int invBlock))
                        {
                            if (World == null || invBlock <= 0 || invBlock >= ItemRegistry.Count) continue;

                            if (World.IsCreative)
                            {
                                // Creative palette: the pick goes on the CURSOR. Blocks come out
                                // as a single unit; stackable non-block items keep their normal
                                // stack size. If something is already on the cursor, replace it
                                // (creative is infinite - don't shuffle the old pick into a slot).
                                int pickCount = invBlock < BlockRegistry.Count
                                    ? 1
                                    : Math.Min(GameWorld.MaxStackSize, ItemRegistry.StackSizeOf(invBlock));
                                World.HeldStack = (invBlock, pickCount);
                            }
                            else
                            {
                                World.Hotbar[World.SelectedSlot] = invBlock;
                                World.HotbarCounts[World.SelectedSlot] = Math.Min(GameWorld.MaxStackSize, ItemRegistry.StackSizeOf(invBlock));
                                World.SelectedBlock = invBlock;
                            }
                        }
                        // Survival drag/drop clicks (cursor stacks) + workbench crafting clicks.
                        while (gpuRenderer.TryTakeInventoryClick(out var click))
                        {
                            if (World == null) continue;
                            if (click.Kind == 7)
                            {
                                World.OreCartCursorClickSlot(_openOreCart, click.Target, click.Button == 1);
                                continue;
                            }
                            // Crafting grid/result clicks work in both modes (the survival
                            // cursor just never gets populated in creative, so no-op there).
                            if (click.Kind == 4 || click.Kind == 5)
                            {
                                if (click.Kind == 4) World.CraftingClickSlot(click.Target, click.Button == 1);
                                // The result well used to act only on left click, so right-click
                                // was enqueued by the UI and then silently thrown away here.
                                else World.TryCraft();
                                continue;
                            }
                            // Kiln cells: 0 = input, 1 = fuel, 2 = output (collect).
                            if (click.Kind == 6)
                            {
                                World.SmeltClickSlot(click.Target, click.Button == 1);
                                continue;
                            }
                            if (click.Kind == 8)
                            {
                                World.LoadSmeltInputFromNearbyOreCart();
                                continue;
                            }
                            if (click.Kind == 9)
                            {
                                World.StoreSmeltOutputInNearbyOreCart();
                                continue;
                            }
                            switch (click.Kind)
                            {
                                case 0: // bag slot (target = slot index 0..39)
                                    World.CursorClickSlot(click.Target, click.Button == 1);
                                    break;
                                case 1: // hotbar slot (target = unified 40+i)
                                    World.CursorClickSlot(click.Target, click.Button == 1);
                                    break;
                                case 3: // shift-click quick move (target = unified slot index)
                                    World.QuickMoveSlot(click.Target);
                                    break;
                                case 2: // clicked outside the window: throw items
                                    // Creative is infinite, so throwing just discards the stack.
                                    // Spawning a real drop would litter the floor with items the
                                    // player can never pick back up (creative drops don't magnetise).
                                    if (World.IsCreative) World.HeldStack = null;
                                    else if (click.Button == 0) World.DropFromCursor(int.MaxValue);
                                    else World.DropFromCursor(1);
                                    break;
                            }
                        }
                        while (gpuRenderer.TryTakeBiomeSelection(out string biomeName))
                        {
                            if (World != null)
                            {
                                if (biomeName == "The Great Pyramid")
                                    World.TeleportToPyramid();
                                else
                                    World.TeleportToNearestBiome(biomeName);
                            }
                            biomeMenuOpen = false;
                            EnableMouseLook();
                        }
                    }
                    var t5 = stageStopwatch.ElapsedTicks;
                    lastRenderMs = (t5 - t4) * 1000f / Stopwatch.Frequency;
                    if (window != null)
                    {
                        window.Title = baseTitle;
                    }
                }
                catch (Exception ex)
                {
                    try { System.IO.File.AppendAllText(UserDataPaths.GetLogFilePath("app_error.log"), DateTime.Now + " Tick error: " + ex + Environment.NewLine); } catch { }
                }
            }

            SaveWorld();
        }

        private const int FastForwardMultiplier = 6;
        private const float FastForwardSubstepSeconds = 1f / 30f;
        private const int MaxFastForwardSubsteps = 48;

        private bool IsSingleplayerSession()
            => World != null && World.IsAuthoritative && _netHost == null && _netClient == null;

        private bool CanFastForwardSimulation()
            => IsSingleplayerSession()
                && (screen == GameScreen.Playing || screen == GameScreen.Dead)
                && (menu.Screen == GameScreen.Playing || menu.Screen == GameScreen.Dead);

        private bool CanToggleFastForward()
            => CanFastForwardSimulation() && !chatOpen;

        private void StepFastForwardSimulation(TickInputState tickInput, float realDeltaSeconds)
        {
            double remaining = Math.Max(0f, realDeltaSeconds) * FastForwardMultiplier;
            int steps = 0;
            while (remaining > 0.000001 && steps < MaxFastForwardSubsteps && CanFastForwardSimulation())
            {
                float substep = (float)Math.Min(remaining, FastForwardSubstepSeconds);
                // JumpPressed is a one-shot frame edge. Preserve it only on the first sim step;
                // held movement/mining/place input stays active for every step.
                StepSimulation(steps == 0 ? tickInput : tickInput.WithoutJumpPressed(), substep,
                    advanceRealTimeEffects: false);
                remaining -= substep;
                steps++;
            }

            if (!IsSingleplayerSession()) _fastForwardEnabled = false;
            // Audio ambience and hand animations remain tied to the real frame clock. The normal
            // 1x path still updates them in StepSimulation exactly as before.
            if (steps > 0 && World != null && screen != GameScreen.Dead)
                AdvanceRealTimeEffects(realDeltaSeconds);
        }

    }
}
