using System;
using System.Collections.Generic;
using System.Numerics;
using ImGuiNET;
using Veldrid;
using Veldrid.SPIRV;

namespace Cubuild.Renderer
{
    public sealed partial class VeldridRenderer : IRenderer, IDisposable
    {
        public void Resize(int width, int height)
        {
            _sc?.Resize((uint)Math.Max(1, width), (uint)Math.Max(1, height));
            _imguiRenderer?.WindowResized(Math.Max(1, width), Math.Max(1, height));
            RecreateScaleTargets();
        }

        public void SetResolutionScale(float scale)
        {
            scale = Math.Clamp(scale, 0.25f, 1f);
            if (Math.Abs(scale - _resolutionScale) < 0.001f) return;
            _resolutionScale = scale;
            RecreateScaleTargets();
        }

        public void SetPixelatedUpscale(bool pixelated)
        {
            if (_pixelatedUpscale == pixelated) return;
            _pixelatedUpscale = pixelated;
            // Only the resource set binds the sampler, so just rebuild it with the new filter.
            RebuildBlitResourceSet();
        }

        private void RebuildBlitResourceSet()
        {
            if (_blitResourceSet != null) { _blitResourceSet.Dispose(); _blitResourceSet = null; }
            if (_blitLayout == null || _scaleColorView == null || _gd == null) return;
            var sampler = _pixelatedUpscale ? _blitSamplerNearest : _blitSamplerLinear;
            if (sampler != null)
            {
                _blitResourceSet = _gd.ResourceFactory.CreateResourceSet(
                    new ResourceSetDescription(_blitLayout, _scaleColorView, sampler));
            }
        }

        // (Re)creates the offscreen render target used when resolution scale < 1. At full scale
        // the renderer draws straight to the swapchain (zero overhead). Formats must match the
        // swapchain exactly so the existing world pipelines remain valid for the offscreen pass.
        private void RecreateScaleTargets()
        {
            if (_scaleColorTexture != null) { _scaleColorTexture.Dispose(); _scaleColorTexture = null; }
            if (_scaleColorView != null) { _scaleColorView.Dispose(); _scaleColorView = null; }
            if (_scaleDepthTexture != null) { _scaleDepthTexture.Dispose(); _scaleDepthTexture = null; }
            if (_scaleFramebuffer != null) { _scaleFramebuffer.Dispose(); _scaleFramebuffer = null; }
            if (_blitResourceSet != null) { _blitResourceSet.Dispose(); _blitResourceSet = null; }

            if (_sc == null || _gd == null)
            {
                DisposeHzbTargets();
                return;
            }

            var depthFmt = _sc.Framebuffer.OutputDescription.DepthAttachment.Value.Format;
            if (_resolutionScale >= 0.999f)
            {
                RecreateHzbTargets(_sc.Framebuffer.Width, _sc.Framebuffer.Height, depthFmt);
                return;
            }

            uint w = Math.Max(1u, (uint)(_sc.Framebuffer.Width * _resolutionScale));
            uint h = Math.Max(1u, (uint)(_sc.Framebuffer.Height * _resolutionScale));
            var colorFmt = _sc.Framebuffer.OutputDescription.ColorAttachments[0].Format;

            _scaleColorTexture = _gd.ResourceFactory.CreateTexture(TextureDescription.Texture2D(
                w, h, 1, 1, colorFmt, TextureUsage.RenderTarget | TextureUsage.Sampled));
            _scaleColorView = _gd.ResourceFactory.CreateTextureView(_scaleColorTexture);
            _scaleDepthTexture = _gd.ResourceFactory.CreateTexture(TextureDescription.Texture2D(
                w, h, 1, 1, depthFmt, TextureUsage.DepthStencil));
            _scaleFramebuffer = _gd.ResourceFactory.CreateFramebuffer(new FramebufferDescription(
                _scaleDepthTexture, _scaleColorTexture));
            RebuildBlitResourceSet();
            RecreateHzbTargets(w, h, depthFmt);
        }

        // Draws the scaled world texture across the whole swapchain. Sampled with linear filtering
        // so the upscale looks smooth rather than blocky.
        private void BlitScaled(CommandList cl)
        {
            if (_blitPipeline == null || _blitResourceSet == null) return;
            cl.SetPipeline(_blitPipeline);
            cl.SetGraphicsResourceSet(0, _blitResourceSet);
            cl.Draw(3); // fullscreen triangle (no vertex buffer)
        }

        // Survival-mode vignette: darkens screen edges with a radial gradient. Only drawn when
        // the player is in survival mode (not creative, not in menus).
        private void DrawVignette(CommandList cl)
        {
            if (_vignettePipeline == null) return;
            if (_hud.Mode != GameMode.Survival || _hud.ThirdPerson) return;
            var menu = _hud.Menu;
            if (menu != null && menu.Screen != GameScreen.Playing) return;

            cl.SetPipeline(_vignettePipeline);
            cl.Draw(3);
        }

        public void SetHud(HudState hud)
        {
            if (hud.ChatOpen && !_hud.ChatOpen) _chatFocusRequested = true;
            _hud = hud;
            // Any health change (gain OR damage) triggers the outline flash.
            if (hud.PlayerHealth != _lastHudHealth)
            {
                int diff = hud.PlayerHealth - _lastHudHealth;
                _lastHudHealth = hud.PlayerHealth;
                _healthFlashTimer = HealthFlashDuration;
                // Taking damage: kick the camera with a decaying POV shake; bigger hits shake harder.
                if (diff < 0)
                {
                    _damageShakeTime = DamageShakeDuration;
                    _damageShakeElapsed = 0f;
                    _damageShakeMagnitude = Math.Clamp(0.4f + (-diff) * 0.25f, 0f, 1f);
                }
            }
            // Compute night factors here (before Render) so the clear color, sky, fog, clouds and
            // mobs all use the CURRENT frame's time - no one-frame lag at the clear.
            ComputeNightFactors();
        }

        /// <summary>Feeds the active falling-block entities to the renderer (drawn as 3D cubes
        /// using the world pipeline so they depth-test against terrain).</summary>
        public void SetFallingBlocks(IReadOnlyList<Cubuild.FallingBlockData> fallingBlocks)
        {
            _fallingBlocks = fallingBlocks ?? Array.Empty<Cubuild.FallingBlockData>();
        }

        /// <summary>Feeds the survival item drops to the renderer (drawn as small cubes using
        /// the falling-block pipeline so they depth-test against terrain).</summary>
        public void SetItemDrops(IReadOnlyList<Cubuild.ItemDropRenderData> itemDrops)
        {
            _itemDrops = itemDrops ?? Array.Empty<Cubuild.ItemDropRenderData>();
        }

        // Builds cube geometry for all falling blocks into the scratch buffers and draws them.
        // Modeled on DrawParticles but with real 3D cube faces (per-face tile + shading).
        // Instanced draw: the static cube mesh is bound once; only the per-instance buffer
        // (worldPos + tileRect per block) is re-uploaded each frame. For n falling blocks that's
        // 7 floats of instance data vs. 312 floats of full geometry - the cave-in-friendly path.
        private void DrawFallingBlocks(CommandList cl)
        {
            int n = _fallingBlocks.Count;
            if (n == 0 || _fallingPipeline == null) return;
            float atlasW = Math.Max(1f, _atlasWidth);
            float atlasH = Math.Max(1f, _atlasHeight);

            // 7 floats per instance: worldPos (3) + tileRect (4).
            int instFloats = n * 7;
            if (_fallingInstanceScratch.Length < instFloats) _fallingInstanceScratch = new float[instFloats];
            int vf = 0;
            for (int i = 0; i < n; i++)
            {
                var fb = _fallingBlocks[i];
                var def = BlockRegistry.GetById(fb.BlockId);
                var tr = def.FaceTexture(new Point3D(0, 1, 0));
                int atlasPage = def.FaceAtlasPage(new Point3D(0, 1, 0));
                _fallingInstanceScratch[vf++] = (float)((double)fb.X - _renderOriginX);
                _fallingInstanceScratch[vf++] = (float)((double)fb.Y - _renderOriginY);
                _fallingInstanceScratch[vf++] = (float)((double)fb.Z - _renderOriginZ);
                _fallingInstanceScratch[vf++] = atlasPage > 0 ? -(atlasPage + tr.X / atlasW) : tr.X / atlasW;
                _fallingInstanceScratch[vf++] = tr.Y / atlasH;
                _fallingInstanceScratch[vf++] = tr.Width / atlasW;
                _fallingInstanceScratch[vf++] = tr.Height / atlasH;
            }

            EnsureFallingInstanceBuffer((uint)(instFloats * sizeof(float)));
            _gd.UpdateBuffer(_fallingInstanceBuffer, 0, _fallingInstanceScratch);

            cl.SetPipeline(_fallingPipeline);
            cl.SetGraphicsResourceSet(0, _projViewSet);
            if (_textureSet != null) cl.SetGraphicsResourceSet(1, _textureSet);
            cl.SetGraphicsResourceSet(2, _fogSet);
            cl.SetVertexBuffer(0, _fallingVertexBuffer);
            cl.SetVertexBuffer(1, _fallingInstanceBuffer);
            cl.SetIndexBuffer(_fallingIndexBuffer, IndexFormat.UInt16);
            cl.DrawIndexed(FallingCubeIndices, (uint)n, 0, 0, 0);
        }

        private void EnsureFallingInstanceBuffer(uint bytes)
        {
            if (_fallingInstanceBuffer == null || _fallingInstanceCapacity < bytes)
            {
                _fallingInstanceBuffer?.Dispose();
                _fallingInstanceBuffer = _gd.ResourceFactory.CreateBuffer(new BufferDescription(
                    Math.Max(bytes, 512), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
                _fallingInstanceCapacity = Math.Max(bytes, 512);
            }
        }

        // Draw the current immutable Steve blueprint snapshot as textured, tinted cube ghosts.
        // This has its own instance buffer so an upload cannot overwrite falling-block data that
        // has already been recorded in this frame's command list.
        private void DrawBuildGhost(CommandList cl)
        {
            var cells = _hud.BuildGhostCells;
            int n = cells?.Count ?? 0;
            if (n == 0 || _buildGhostPipeline == null || _fallingVertexBuffer == null
                || _fallingIndexBuffer == null || _textureSet == null) return;

            int floats = n * 7;
            if (_buildGhostInstanceScratch.Length < floats) _buildGhostInstanceScratch = new float[floats];
            float atlasW = Math.Max(1f, _atlasWidth);
            float atlasH = Math.Max(1f, _atlasHeight);
            int at = 0;
            for (int i = 0; i < n; i++)
            {
                var cell = cells[i];
                var texture = BlockRegistry.FaceTexture(cell.BlockId, new Point3D(0, 1, 0));
                int atlasPage = BlockRegistry.FaceAtlasPage(cell.BlockId, new Point3D(0, 1, 0));
                _buildGhostInstanceScratch[at++] = (float)(cell.X - _renderOriginX);
                _buildGhostInstanceScratch[at++] = (float)(cell.Y - _renderOriginY);
                _buildGhostInstanceScratch[at++] = (float)(cell.Z - _renderOriginZ);
                _buildGhostInstanceScratch[at++] = atlasPage > 0 ? -(atlasPage + texture.X / atlasW) : texture.X / atlasW;
                _buildGhostInstanceScratch[at++] = texture.Y / atlasH;
                _buildGhostInstanceScratch[at++] = texture.Width / atlasW;
                _buildGhostInstanceScratch[at++] = texture.Height / atlasH;
            }

            uint bytes = (uint)(floats * sizeof(float));
            if (_buildGhostInstanceBuffer == null || _buildGhostInstanceCapacity < bytes)
            {
                _buildGhostInstanceBuffer?.Dispose();
                _buildGhostInstanceCapacity = Math.Max(bytes, 512);
                _buildGhostInstanceBuffer = _gd.ResourceFactory.CreateBuffer(new BufferDescription(
                    _buildGhostInstanceCapacity, BufferUsage.VertexBuffer | BufferUsage.Dynamic));
            }
            _gd.UpdateBuffer(_buildGhostInstanceBuffer, 0, _buildGhostInstanceScratch);

            cl.SetPipeline(_buildGhostPipeline);
            cl.SetGraphicsResourceSet(0, _projViewSet);
            cl.SetGraphicsResourceSet(1, _textureSet);
            cl.SetVertexBuffer(0, _fallingVertexBuffer);
            cl.SetVertexBuffer(1, _buildGhostInstanceBuffer);
            cl.SetIndexBuffer(_fallingIndexBuffer, IndexFormat.UInt16);
            cl.DrawIndexed(FallingCubeIndices, (uint)n, 0, 0, 0);
        }

// Draws survival item drops as small tumbling cubes (same vertex layout as falling
        // Item drops. Passes:
        //   0 = plain BLOCK drops -> tumbling cubes (terrain atlas; the old cube behavior).
        //   1 = genuine items + blocks with items.png art (flint, tools, sap) -> flat
        //       camera-facing sprites from items.png, like the hotbar icons.
        //   2 = CROSSQUAD block drops (saplings, torches) -> flat sprites from the terrain
        //       atlas, because a crossed-quad block tossed around as a cube looks wrong.
        //   3 = SHADOWS for all drops -> small dark circles on the ground below each item.
        private void DrawItemDrops(CommandList cl)
        {
            int n = _itemDrops.Count;
            if (n == 0 || _itemDropSpritePipeline == null || _spriteVertexBuffer == null) return;

            // Veldrid's UpdateBuffer on a BufferUsage.Dynamic buffer writes the CPU side
            // immediately (map path), NOT queued into the command list. Updating one shared
            // instance buffer once per pass would therefore leave every draw reading the LAST
            // pass's data - so a cube pass (block) plus a sprite pass (item) made the items
            // render as random blocks. Build ALL passes into one array, upload once, then draw
            // each pass from its own byte offset within that single instance buffer.
            int[] passCounts = new int[4];
            int totalCount = 0;
            for (int pass = 0; pass < 4; pass++)
            {
                for (int i = 0; i < n; i++)
                {
                    if (DropPassOf(_itemDrops[i].ItemId) == pass) passCounts[pass]++;
                }
                totalCount += passCounts[pass];
            }
            if (totalCount == 0) return;

            // 11 floats per instance: worldPos (3) + tileRect (4) + rotation quat (4).
            int totalFloats = totalCount * 11;
            if (_itemDropInstanceScratch.Length < totalFloats) _itemDropInstanceScratch = new float[totalFloats];

            // Per-pass first-instance offset into the shared scratch array.
            int[] passStart = new int[4];
            passStart[0] = 0;
            passStart[1] = passCounts[0];
            passStart[2] = passCounts[0] + passCounts[1];
            passStart[3] = passCounts[0] + passCounts[1] + passCounts[2];

            const float halfScale = ItemDropScale * 0.5f;
            for (int pass = 0; pass < 4; pass++)
            {
                if (passCounts[pass] == 0) continue;
                bool itemsAtlas = pass == 1;
                float atlasW = Math.Max(1f, itemsAtlas ? _itemsAtlasPixelsW : _atlasWidth);
                float atlasH = Math.Max(1f, itemsAtlas ? _itemsAtlasPixelsH : _atlasHeight);
                int vf = passStart[pass] * 11;
                for (int i = 0; i < n; i++)
                {
                    var it = _itemDrops[i];
                    if (DropPassOf(it.ItemId) != pass) continue;
                    var tr = BlockRegistry.IsCustom(it.ItemId)
                        ? BlockRegistry.GetById(it.ItemId).AllTexture ?? BlockRegistry.FaceTexture(it.ItemId, new Point3D(0, 1, 0))
                        : ItemRegistry.GetTile(it.ItemId, out _);
                    // Rotate around the center, so pass base + half-scale.
                    _itemDropInstanceScratch[vf++] = (float)(it.X + halfScale - _renderOriginX);
                    _itemDropInstanceScratch[vf++] = (float)(it.Y + halfScale - _renderOriginY);
                    _itemDropInstanceScratch[vf++] = (float)(it.Z + halfScale - _renderOriginZ);
                    int customPage = BlockRegistry.IsCustom(it.ItemId)
                        ? BlockRegistry.FaceAtlasPage(it.ItemId, new Point3D(0, 1, 0)) : 0;
                    _itemDropInstanceScratch[vf++] = itemsAtlas
                        ? 4f + tr.X / atlasW
                        : customPage > 0 ? -(customPage + tr.X / atlasW) : tr.X / atlasW;
                    _itemDropInstanceScratch[vf++] = tr.Y / atlasH;
                    _itemDropInstanceScratch[vf++] = tr.Width / atlasW;
                    _itemDropInstanceScratch[vf++] = tr.Height / atlasH;
                    _itemDropInstanceScratch[vf++] = it.RotX;
                    _itemDropInstanceScratch[vf++] = it.RotY;
                    _itemDropInstanceScratch[vf++] = it.RotZ;
                    _itemDropInstanceScratch[vf++] = it.RotW;
                }
            }

            // Buffer sized to the whole scratch array (>= current totalFloats) so the single
            // UpdateBuffer upload below never writes past the allocation.
            if (_itemDropInstanceBuffer == null || _itemDropInstanceCapacity < (uint)(_itemDropInstanceScratch.Length * sizeof(float)))
            {
                _itemDropInstanceBuffer?.Dispose();
                _itemDropInstanceBuffer = _gd.ResourceFactory.CreateBuffer(new BufferDescription(
                    Math.Max((uint)(_itemDropInstanceScratch.Length * sizeof(float)), 512), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
                _itemDropInstanceCapacity = Math.Max((uint)(_itemDropInstanceScratch.Length * sizeof(float)), 512);
            }
            _gd.UpdateBuffer(_itemDropInstanceBuffer, 0, _itemDropInstanceScratch);

            // Pass 0-2: items (cubes, sprites)
            for (int pass = 0; pass < 3; pass++)
            {
                int passCount = passCounts[pass];
                if (passCount == 0) continue;

                bool cube = pass == 0;
                bool itemsAtlas = pass == 1;
                if (!cube && _itemDropSpritePipeline == null) continue;
                if (cube && (_itemDropPipeline == null || _itemDropVertexBuffer == null)) continue;
                var textureSet = itemsAtlas ? _itemsTextureSet : _textureSet;
                if (textureSet == null) continue;

                cl.SetPipeline(cube ? _itemDropPipeline : _itemDropSpritePipeline);
                cl.SetGraphicsResourceSet(0, _projViewSet);
                cl.SetGraphicsResourceSet(1, textureSet);
                cl.SetGraphicsResourceSet(2, _fogSet);
                cl.SetVertexBuffer(0, cube ? _itemDropVertexBuffer : _spriteVertexBuffer);
                cl.SetVertexBuffer(1, _itemDropInstanceBuffer, (uint)(passStart[pass] * 11 * sizeof(float)));
                cl.SetIndexBuffer(cube ? _itemDropIndexBuffer : _spriteIndexBuffer, IndexFormat.UInt16);
                cl.DrawIndexed(cube ? FallingCubeIndices : 6u, (uint)passCount, 0, 0, 0);
            }

            // Pass 3: shadows for all items
            int shadowCount = passCounts[3];
            if (shadowCount > 0 && _itemDropShadowPipeline != null && _shadowVertexBuffer != null &&
                _shadowTextureView != null)
            {
                // Create resource set for shadow texture
                ResourceSet shadowResourceSet = null;
                if (_shadowTextureView != null && _atlasSampler != null)
                {
                    shadowResourceSet = _gd.ResourceFactory.CreateResourceSet(new ResourceSetDescription(_textureLayout, _shadowTextureView, _atlasSampler, _customAtlasView, _atlasSampler));
                }
                if (shadowResourceSet != null)
                {
                    cl.SetPipeline(_itemDropShadowPipeline);
                    cl.SetGraphicsResourceSet(0, _projViewSet);
                    cl.SetGraphicsResourceSet(1, shadowResourceSet);
                    cl.SetGraphicsResourceSet(2, _fogSet);
                    cl.SetVertexBuffer(0, _shadowVertexBuffer);
                    cl.SetVertexBuffer(1, _itemDropInstanceBuffer, (uint)(passStart[3] * 11 * sizeof(float)));
                    cl.SetIndexBuffer(_shadowIndexBuffer, IndexFormat.UInt16);
                    cl.DrawIndexed(6u, (uint)shadowCount, 0, 0, 0);
                    shadowResourceSet?.Dispose();
                }
            }
        }

        // Which drop pass an item belongs to: 0 = plain block (cube), 1 = items.png sprite,
        // 2 = crossquad block (terrain sprite), 3 = shadow (all items).
        private static int DropPassOf(int itemId)
        {
            if (BlockRegistry.IsCustom(itemId)) return 0;
            ItemRegistry.GetTile(itemId, out bool fromItems);
            if (fromItems) return 1;                     // genuine item / block with items.png art
            if (BlockRegistry.IsCross(itemId)) return 2; // crossquad: sprite, never a cube
            return 0;                                    // plain block: tumbling cube
        }

        public void SetEntities(IReadOnlyList<Cubuild.MobRenderData> mobRenderData)
        {
            // Route the unified MobRenderData snapshots to per-model instance lists. DuckInstance
            // carries exactly the fields both models need, so it doubles as the player instance.
            // Duck + player are hand-authored cube models; every OTHER mob type (coyote, zombie,
            // anything discovered in MobEntities/) renders through the generic MobModel entry.
            _allMobRenderData = mobRenderData ?? Array.Empty<Cubuild.MobRenderData>();
            _duckList.Clear();
            _playerList.Clear();
            foreach (var entry in _modelMobs.Values) entry.Instances.Clear();
            if (mobRenderData == null || mobRenderData.Count == 0)
            {
                _duckInstances = Array.Empty<Cubuild.DuckInstance>();
                _playerInstances = Array.Empty<Cubuild.DuckInstance>();
                return;
            }

            // Reuse the backing lists (no per-frame allocation - FPS roadmap #6).
            for (int i = 0; i < mobRenderData.Count; i++)
            {
                var md = mobRenderData[i];
                bool isDuck = string.Equals(md.MobType, "duck", StringComparison.OrdinalIgnoreCase);
                bool isPlayer = !isDuck && string.Equals(md.MobType, "player", StringComparison.OrdinalIgnoreCase);

                var inst = new Cubuild.DuckInstance(
                    md.Position, md.Yaw, md.HeadYawLocal,
                    md.WalkPhase, md.WalkAmount, md.AnimTime, md.AnimBlend, md.FlapPhase,
                    md.VelocityY, md.OnGround,
                    md.IsDead, md.DeathT, md.DeathRollDir, md.HurtTimer,
                    md.HeadPitchLocal, md.RenderScale, md.SitAmount, md.BodyPitch, md.PitchAxisYaw,
                    isLocalPlayer: md.IsLocalPlayer);

                if (isDuck) { _duckList.Add(inst); continue; }
                if (isPlayer) { _playerList.Add(inst); continue; }

                // Generic data-driven path: any other registered mob type.
                string key = md.MobType.ToLowerInvariant();
                if (_modelMobs.TryGetValue(key, out var entry) && entry.Model != null)
                    entry.Instances.Add(inst);
            }

            _duckInstances = _duckList;
            _playerInstances = _playerList;
        }

        public void Render()
        {
            // Process pending removals/uploads on render thread
            while (_pendingRemovals.TryDequeue(out var rem))
            {
                ApplyPendingRemoval(rem);
            }

            // Decay the health-outline flash (1/60s per frame; ImGui is updated at 60Hz).
            if (_healthFlashTimer > 0f) _healthFlashTimer -= 1f / 60f;
            // Decay the damage shake.
            if (_damageShakeTime > 0f)
            {
                _damageShakeTime -= 1f / 60f;
                _damageShakeElapsed += 1f / 60f;
            }

            // Process priority uploads (player edits) first - no limit for instant feedback
            int priorityUploadsThisFrame = System.Threading.Interlocked.Exchange(ref _priorityUploadsSinceRender, 0);
            while (_pendingPriorityUploads.TryDequeue(out var pu))
            {
                if (TryApplyPendingUpload(pu)) priorityUploadsThisFrame++;
            }

            // Stream pending chunk meshes: always take the guaranteed minimum, then keep going
            // while the frame still has spare time (see _maxUploadsPerFrame / UploadBudgetMs).
            // Checked AFTER each write, so the overshoot is bounded by one chunk's cost.
            int uploadsThisFrame = 0;
            long uploadStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            double ticksPerMs = System.Diagnostics.Stopwatch.Frequency / 1000.0;
            while (_pendingUploads.TryDequeue(out var pu))
            {
                if (TryApplyPendingUpload(pu)) uploadsThisFrame++;
                if (uploadsThisFrame >= _maxUploadsPerFrame
                    && (System.Diagnostics.Stopwatch.GetTimestamp() - uploadStartTicks) / ticksPerMs >= UploadBudgetMs)
                {
                    break;
                }
            }
            _lastFramePriorityUploads = priorityUploadsThisFrame;
            _lastFrameStreamUploads = uploadsThisFrame;

            // All currently processed removals and uploads have invalidated their groups. Rebuild
            // each affected patch once, after the final per-frame state is known.
            if (_dirtySurfacePatches.Count > 0)
            {
                RebuildDirtySurfacePatches();
            }

            if (_drawCommandsDirty)
            {
                RebuildDrawCommands();
                _drawCommandsDirty = false;
            }

            TryDumpMirrorTargets();
            var cl = _commandList;
            cl.Begin();

            // Resolution scale: when active, the world renders into an offscreen framebuffer at
            // scale*window and is upscaled to the swapchain afterwards; UI (crosshair, ImGui)
            // still draws at native res so menus stay crisp. At full scale this is a no-op and
            // everything draws straight to the swapchain as before.
            bool scaled = _scaleFramebuffer != null;
            if (HasMirrorFaces)
            {
                var target = scaled ? _scaleFramebuffer! : _sc.Framebuffer;
                var colorFormat = target.OutputDescription.ColorAttachments[0].Format;
                var depthFormat = target.OutputDescription.DepthAttachment!.Value.Format;
                EnsureMirrorTargets(target.Width, target.Height, colorFormat, depthFormat, scaled);
            }
            var worldFramebuffer = scaled ? _scaleFramebuffer!
                : HasMirrorFaces ? _mirrorWorldFramebuffer! : _sc.Framebuffer;
            cl.SetFramebuffer(worldFramebuffer);
            cl.SetFullViewport(0);
            // Clear to the FOG color (0xC0D8FF dimmed by the celestial angle), matching the sky
            // horizon and world fog. This remains the loading/fallback color behind the full-screen
            // sky and keeps uncovered framebuffer areas consistent with the horizon.
            cl.ClearColorTarget(0, new RgbaFloat(
                (192f / 255f) * _nightSkyDim,
                (216f / 255f) * _nightSkyDim,
                1f * _nightSkyDim, 1f));
            cl.ClearDepthStencil(1f);

            // During world LOADING, don't draw the world/sky at all - just a solid dark
            // background + the progress UI. The terrain isn't ready yet, and the user wants
            // nothing visible until loading finishes.
            if (_hud.Menu != null && _hud.Menu.Screen == GameScreen.Loading)
            {
                // Loading is UI-only: draw at native resolution regardless of world scale.
                cl.SetFramebuffer(_sc.Framebuffer);
                cl.SetFullViewport(0);
                cl.ClearColorTarget(0, new RgbaFloat(0.12f, 0.12f, 0.14f, 1f));
                EnsureIconAtlasesCurrent();
                _imguiRenderer.Update(1f / 60f, _uiInputSnapshot ?? NullInputSnapshot.Instance);
                BuildHudUi();
                _imguiRenderer.Render(_gd, cl);
                cl.End();
                _gd.SubmitCommands(cl);
                _gd.SwapBuffers(_sc);
                return;
            }

            // Advance the block-break particle simulation with the real frame delta.
            long now = _particleClock.ElapsedTicks;
            float particleDt = (float)((now - _lastParticleTicks) / (double)System.Diagnostics.Stopwatch.Frequency);
            _lastParticleTicks = now;
            if (particleDt > 0.1f) particleDt = 0.1f;
            if (_particleCount > 0) UpdateParticles(particleDt);

            // Keep cloud geometry and its projected occupancy masks on one scroll state for this
            // frame. Advance first so the world/fog uniforms and the later cloud draw agree.
            UpdateCloudScroll();
            UpdateFog();

            // Buffer growth copies must precede both the HZB depth prepass and the color pass;
            // uploads may have replaced the mega buffers earlier in this frame.
            foreach (var cp in _pendingBufferCopies)
            {
                cl.CopyBuffer(cp.Old, 0, cp.New, 0, cp.SizeBytes);
                _gd.DisposeWhenIdle(cp.Old);
            }
            _pendingBufferCopies.Clear();

            // Explicit GPU mode builds an opaque-only depth source from this frame's active
            // opaque command list (including any selected surface-LOD patches). Auto/CPU remain
            // frustum-only, and every uncertain/resource-failure case fails open.
            bool hzbFrameReady = false;
            if (_cullMode == CullingMode.Gpu && _gpuCullEnabled && _hzbTargetsReady
                && _drawCommands.Count > 0)
            {
                hzbFrameReady = RecordHzbDepthAndPyramid(cl, worldFramebuffer);
            }
            else
            {
                cl.SetFramebuffer(worldFramebuffer);
                cl.SetFullViewport(0);
            }

            DrawSky(cl);
            DrawWorldPlane(cl);

            cl.SetPipeline(_pipeline);
            cl.SetGraphicsResourceSet(0, _projViewSet);
            if (_textureSet != null)
                cl.SetGraphicsResourceSet(1, _textureSet);

            // One draw call for the visible chunk world via multi-draw indirect. Commands are
            // frustum-culled per frame, so chunks behind/off-screen never reach the GPU. Opaque
            // chunks draw first and depth-write; cutout sprites (cross plants / leaves) draw next,
            // alpha-testing and depth-writing so nearer quads occlude farther ones; glass alpha-tests
            // without depth-writing, so its chunks are sorted back-to-front (far first) like
            // Cubuild/THREE does for transparent objects - otherwise a far chunk drawn after a near
            // one would paint its frame on top. Water blends last, with all non-top faces before
            // the globally sorted surface-top ranges.
            if (_megaVertexBuffer != null && _megaIndexBuffer != null)
            {
                DrawWorldPass(cl, _drawCommands, _indirectScratch, _pipeline, ref _opaqueCullData, hzbFrameReady);
                if (_cutoutDrawCommands.Count > 0)
                {
                    DrawWorldPass(cl, _cutoutDrawCommands, _cutoutIndirectScratch, _cutoutPipeline, ref _cutoutCullData);
                }
                if (_glassDrawCommands.Count > 0)
                {
                    SortPassBackToFront(SortPassGlass, _glassDrawCommands);
                    DrawWorldPass(cl, _glassDrawCommands, _glassIndirectScratch, _glassPipeline, ref _glassCullData);
                }
                // Depth-writing entities (falling blocks, item drops, mobs) draw AFTER the opaque
                // world so terrain occludes them, but BEFORE the water pass - water doesn't write
                // depth, so a submerged mob would otherwise paint over the surface. With their
                // depth written first, the nearer water surface tints them correctly.
                DrawFallingBlocks(cl);
                DrawItemDrops(cl);
                DrawDucks(cl);
                DrawPlayers(cl);
                DrawModelMobs(cl);
                DrawBuildGhost(cl);
                if (_transparentNonTopDrawCommands.Count > 0)
                {
                    SortPassBackToFront(SortPassWaterNonTop, _transparentNonTopDrawCommands);
                    DrawWorldPass(cl, _transparentNonTopDrawCommands, _transparentNonTopIndirectScratch,
                        _transparentPipeline, ref _transparentNonTopCullData);
                }
                if (_transparentTopDrawCommands.Count > 0)
                {
                    SortPassBackToFront(SortPassWaterTop, _transparentTopDrawCommands);
                    DrawWorldPass(cl, _transparentTopDrawCommands, _transparentTopIndirectScratch,
                        _transparentPipeline, ref _transparentTopCullData);
                }
                // Translucent tint (colored glass) draws AFTER water so its semi-transparent pixels
                // paint over the water/terrain behind it without depth-blocking anything.
                if (_glassDrawCommands.Count > 0)
                {
                    SortPassBackToFront(SortPassGlassTint, _glassDrawCommands);
                    DrawWorldPass(cl, _glassDrawCommands, _glassIndirectScratch, _translucentPipeline, ref _glassCullData);
                }
                DrawMirrorReflections(cl, scaled);
                // All passes have now had a chance to refill their cull data this frame.
                _gpuCullDataDirty = false;
            }

            // Clouds blend OVER the world (same projection, depth test on / write off) so terrain
            // hides them from below and they blend over the land from above.
            DrawClouds(cl);

            DrawParticles(cl);
            DrawHighlight(cl);
            DrawLinkBeams(cl);
            DrawShrinkCube(cl);
            DrawChunkBorders(cl);

            // Hand is world-space, drawn in the scaled pass. Crosshair + UI are overlay-space,
            // drawn at native resolution AFTER the blit so they stay crisp.
            DrawHand(cl);

            if (scaled)
            {
                cl.SetFramebuffer(_sc.Framebuffer);
                cl.SetFullViewport(0);
                BlitScaled(cl);
            }
            else if (HasMirrorFaces)
            {
                BlitMirrorWorld(cl);
            }
            DrawVignette(cl);
            DrawCrosshair(cl);

            // Rebuild the icon atlases if the registries were swapped (gamemode change). Two
            // integer compares on the common path; the rebuild only runs on an actual switch.
            EnsureIconAtlasesCurrent();
            _imguiRenderer.Update(1f / 60f, _uiInputSnapshot ?? NullInputSnapshot.Instance);
            BuildHudUi();
            _imguiRenderer.Render(_gd, cl);

            cl.End();
            _gd.SubmitCommands(cl);
            _gd.SwapBuffers(_sc);
        }

        // Sorts a no-depth-write pass (glass/water) far-to-near from the camera so the nearest
        // chunk draws last and paints over farther ones - the back-to-front order THREE.js applies
        // to transparent objects in Cubuild.
        // Gated (FPS roadmap #2): only re-sorts when the camera crosses into a new chunk OR the
        // command list changed (streaming added/removed chunks). Within a chunk, the far-to-near
        // order is stable, so the O(n log n) sort doesn't need to run every frame.
    }
}
