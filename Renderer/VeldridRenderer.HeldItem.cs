using System;
using System.Numerics;
using Veldrid;

namespace Cubuild.Renderer
{
    /// <summary>
    /// First-person held item / block viewmodel.
    ///
    /// Whatever the player has selected in the hotbar is drawn in the fist:
    ///  - a plain block renders as a TEXTURED CUBE (terrain atlas), tilted so the top and the
    ///    left faces read in 3D;
    ///  - a genuine item (tools, raw ore, ...) renders as a flat CARD (items.png) angled the
    ///    same way - extruded into a thin slab (one sprite pixel by default, like Minecraft's
    ///    extruded items) so it reads as a physical object instead of a decal.
    ///
    /// The grip point is derived from the ARM MESH itself - the far end of the arm cube - and
    /// pushed through the exact same pose transform the arm vertices use, so the item stays in
    /// the fist no matter how the arm is tuned (F8 sliders), and it inherits the mining chop and
    /// the walk bob for free.
    ///
    /// Everything is drawn in CAMERA space with depth testing OFF (like the arm), so terrain can
    /// never swallow the held item and the world fog (which measures world-space distances) can
    /// never wash it out.
    /// </summary>
    public sealed partial class VeldridRenderer : IRenderer, IDisposable
    {
        /// <summary>Fist position in the arm's local space (pivot at the origin).</summary>
        private void ComputeGripPoint()
        {
            if (_gripComputed || _handMesh.Length < 9) return;

            // The arm is a box hanging off the shoulder pivot: the fist is the centre of its far
            // (local -Y) face. The mesh is unwelded (6 faces x 4 verts), so the far face's verts
            // are found by taking every vertex at the minimum Y.
            float minY = float.MaxValue;
            for (int i = 0; i < _handMesh.Length; i += 9)
            {
                if (_handMesh[i + 1] < minY) minY = _handMesh[i + 1];
            }
            float sumX = 0f, sumZ = 0f;
            int count = 0;
            const float eps = 1e-5f;
            for (int i = 0; i < _handMesh.Length; i += 9)
            {
                if (_handMesh[i + 1] > minY + eps) continue;
                sumX += _handMesh[i];
                sumZ += _handMesh[i + 2];
                count++;
            }
            _gripX = count > 0 ? sumX / count : 0f;
            _gripY = minY;
            _gripZ = count > 0 ? sumZ / count : 0f;
            _gripComputed = true;
        }

        /// <summary>
        /// The arm's pose transform, shared by the arm vertices and the held item so the item
        /// rides the exact same motion (flip -> pitch -> yaw -> roll -> shoulder anchor).
        /// </summary>
        private static Vector3 ArmToCamera(float x, float y, float z, float scale,
            float cp, float sp, float cy, float syy, float cr, float sr,
            float ox, float oy, float oz)
        {
            x *= scale; y *= scale; z *= scale;
            float xf = -x;
            float yf = -y;
            float zf = z;
            float y1 = yf * cp - zf * sp;
            float z1 = yf * sp + zf * cp;
            float x2 = xf * cy + z1 * syy;
            float z2 = -xf * syy + z1 * cy;
            float x3 = x2 * cr - y1 * sr;
            float y3 = x2 * sr + y1 * cr;
            return new Vector3(x3 + ox, y3 + oy, z2 + oz);
        }

        /// <summary>
        /// Draws the selected hotbar stack at the transformed fist. The item inherits the
        /// shoulder-anchored arm aim rotation so it stays attached and points down the same
        /// view-center ray as the punching hand.
        /// </summary>
        private void DrawHeldItem(CommandList cl, Vector3 grip, Quaternion qArm)
        {
            var hotbar = _hud.Hotbar;
            if (hotbar == null || hotbar.Count == 0) return;
            int sel = _hud.SelectedSlot;
            if (sel < 0 || sel >= hotbar.Count) return;
            int id = hotbar[sel];
            if (id <= 0) return;

            bool blockDisplay = ItemRegistry.IsBlockItem(id);
            bool customAtlas = blockDisplay && BlockRegistry.IsCustom(id);
            var tile = ItemRegistry.GetTile(id, out bool fromItems);
            // A block may define only per-face tiles and omit a shared inventory tile. Use its
            // top face as the validity/placeholder tile; cube faces below select their own.
            if (tile.Width <= 0 && blockDisplay)
                tile = BlockRegistry.FaceTexture(id, new Point3D(0, 1, 0));
            if (tile.Width <= 0 || tile.Height <= 0) return;

            // A stack can be a block item even when its model is rendered as a flat sprite
            // (cross plants/torches). Pick its display transform from the stack's identity,
            // not from which GPU mesh happens to draw it.

            // Genuine items (and blocks that ship their own items.png art) are flat sprites;
            // cross-quad blocks (saplings, torches) are sprites too - a cube would look wrong.
            bool itemsAtlas = fromItems && !customAtlas;
            bool cross = !fromItems && BlockRegistry.IsCross(id);
            bool sprite = itemsAtlas || cross;

            var textureSet = itemsAtlas ? _itemsTextureSet : _textureSet;
            if (textureSet == null) return;
            var pipeline = sprite ? _heldItemPipeline : _heldBlockPipeline;
            if (pipeline == null || _heldInstanceBuffer == null) return;
            if (sprite && (_heldCardVertexBuffer == null || _heldCardIndexBuffer == null)) return;
            if (!sprite && (_itemDropVertexBuffer == null || _itemDropIndexBuffer == null)) return;

            float atlasW = Math.Max(1f, itemsAtlas ? _itemsAtlasPixelsW : _atlasWidth);
            float atlasH = Math.Max(1f, itemsAtlas ? _itemsAtlasPixelsH : _atlasHeight);

            // Vanilla has different first-person displays for block models and item models.
            // Don't let the shared items.json item display accidentally tip/translate a block.
            // Blocks: yaw 45 degrees, zero display translation, 0.4-block model size.
            // Items: their firstperson_righthand transform from items.json (usually
            // rotation 0,-90,25; translation 1.13,3.2,1.13 / 16; scale 0.68).
            var dRot = blockDisplay ? (x: 0f, y: 45f, z: 0f) : ItemRegistry.HeldRotationOf(id);
            var dTrans = blockDisplay ? (x: 0f, y: 0f, z: 0f) : ItemRegistry.HeldTranslationOf(id);
            float dScale = blockDisplay ? 1f : ItemRegistry.HeldScaleOf(id);

            // Display rotation, degrees -> radians (CreateFromYawPitchRoll wants yaw,pitch,roll).
            Quaternion qDisplay = Quaternion.Identity;
            if (dRot != (0, 0, 0))
            {
                const float Deg2Rad = MathF.PI / 180f;
                qDisplay = Quaternion.CreateFromYawPitchRoll(
                    dRot.y * Deg2Rad, dRot.x * Deg2Rad, dRot.z * Deg2Rad);
            }

            // Arm aim rotation wraps the vanilla display transform: the object follows the
            // fist's shoulder-anchored motion instead of receiving an independent screen-space
            // swipe/thrust.
            Quaternion q = Quaternion.Multiply(qArm, qDisplay);
            q = Quaternion.Multiply(
                Quaternion.CreateFromYawPitchRoll(_heldYaw, _heldPitch, _heldRoll), q);

            // The cube mesh is 0.3 units wide and uses heldBlockScale=1.3334 for vanilla's
            // 0.4-block display. A sprite quad spans +/-1, so a block rendered as a cross-card
            // uses half of that same 0.4 width; true items keep vanilla's 0.68 width.
            float scale = blockDisplay
                ? (sprite ? 0.15f : 1f) * _heldBlockScale
                : _heldItemScale * dScale;

            // ---- Position ----------------------------------------------------------------
            // Both GPU meshes are already CENTERED on their local origin (the cube vertex
            // shader subtracts 0.15; the sprite quad spans -1..1). Therefore the fist is their
            // center anchor: add only the display translation. Adding a second half-extents
            // offset here moved the object out of the grip and made it look perched above the
            // hand rather than held by it.
            var dVec = new Vector3(dTrans.x, dTrans.y, dTrans.z);
            Vector3 pos = grip + Vector3.Transform(dVec, Matrix4x4.CreateFromQuaternion(q));
            // F8 nudge stays raw in screen space, on top of everything.
            pos += new Vector3(_heldOffsetX, _heldOffsetY, _heldOffsetZ);

            cl.SetPipeline(pipeline);
            cl.SetGraphicsResourceSet(0, _handProjSet);
            cl.SetGraphicsResourceSet(1, textureSet);
            // Disco Block switch for the held surface: mirror blocks in hand paint the animated
            // pattern (gated by the Advanced Disco Mechanics setting) instead of the atlas tile.
            _heldDiscoParams[0] = BlockRegistry.IsMirror(id) && _hud.AdvancedDiscoMechanics ? 1f : 0f;
            _heldDiscoParams[1] = (float)_mirrorColorClock.Elapsed.TotalSeconds;
            _heldDiscoParams[2] = (float)id * 0.6180339887f;
            _heldDiscoParams[2] -= (float)Math.Floor(_heldDiscoParams[2]);
            _heldDiscoParams[3] = _hud.AdvancedDiscoMechanics ? 1f : 0f;
            cl.UpdateBuffer(_heldDiscoBuffer, 0, _heldDiscoParams);
            cl.SetGraphicsResourceSet(2, _heldDiscoSet);
            cl.SetVertexBuffer(0, sprite ? _heldCardVertexBuffer : _itemDropVertexBuffer);
            cl.SetIndexBuffer(sprite ? _heldCardIndexBuffer : _itemDropIndexBuffer, IndexFormat.UInt16);

            // The cube pipeline has one tile rect per instance. Draw its six quads separately
            // so top/bottom/side overrides from blocks.json are respected, just as they are in
            // the world mesher (for example, logs use end-grain on top and bark on the sides).
            // Sprites and single-texture blocks keep the single batched path.
            bool perFaceBlockTiles = !sprite && blockDisplay;
            int faceDraws = perFaceBlockTiles ? 6 : 1;
            for (int face = 0; face < faceDraws; face++)
            {
                var drawTile = perFaceBlockTiles
                    ? BlockRegistry.FaceTexture(id, FallingFaceNormals[face])
                    : tile;
                int dataBase = perFaceBlockTiles ? face * 13 : 0;
                int f = dataBase;
                _heldInstanceScratch[f++] = pos.X;
                _heldInstanceScratch[f++] = pos.Y;
                _heldInstanceScratch[f++] = pos.Z;
                _heldInstanceScratch[f++] = itemsAtlas
                    ? 4f + drawTile.X / atlasW
                    : customAtlas ? -(BlockRegistry.FaceAtlasPage(id, FallingFaceNormals[face]) + drawTile.X / atlasW) : drawTile.X / atlasW;
                _heldInstanceScratch[f++] = drawTile.Y / atlasH;
                _heldInstanceScratch[f++] = drawTile.Width / atlasW;
                _heldInstanceScratch[f++] = drawTile.Height / atlasH;
                _heldInstanceScratch[f++] = q.X;
                _heldInstanceScratch[f++] = q.Y;
                _heldInstanceScratch[f++] = q.Z;
                _heldInstanceScratch[f++] = q.W;
                _heldInstanceScratch[f++] = scale;
                // Flat items are extruded into a thin slab (1 sprite pixel by default) so they
                // read as physical objects instead of decals.
                _heldInstanceScratch[f++] = sprite ? _heldThickness : 0f;
                // Each sprite slice needs the same instance data at its own stride.
                if (sprite)
                {
                    for (int sl = 1; sl < HeldSlices; sl++)
                        Array.Copy(_heldInstanceScratch, 0, _heldInstanceScratch, 13 * sl, 13);
                }
            }

            // Upload once before recording the draws; updating the same instance memory between
            // recorded draws can make every face observe only the last tile rect.
            _gd.UpdateBuffer(_heldInstanceBuffer, 0, _heldInstanceScratch);

            for (int face = 0; face < faceDraws; face++)
            {
                if (perFaceBlockTiles)
                {
                    cl.SetVertexBuffer(1, _heldInstanceBuffer, (uint)(face * 13 * sizeof(float)));
                    cl.DrawIndexed(6, 1, (uint)(face * 6), 0, 0);
                }
                else
                {
                    cl.SetVertexBuffer(1, _heldInstanceBuffer, 0);
                    // A flat item is a STACK of its own sprite through the slab's depth; the
                    // front slice is drawn last and wins with depth testing disabled.
                    cl.DrawIndexed(sprite ? 6u : (uint)FallingCubeIndices,
                        sprite ? (uint)HeldSlices : 1u, 0, 0, 0);
                }
            }
        }
    }
}
