// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using Godot;
using osu.Framework.Godot.Graphics.Buffers;
using osu.Framework.Godot.Graphics.Pipelines;
using osu.Framework.Godot.Graphics.Shaders;
using osu.Framework.Godot.Graphics.Textures;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;

namespace osu.Framework.Godot.Graphics.Commands
{
    internal readonly record struct BoundBufferSetEntry(int SetIndex, int Binding, Rid BufferRid, bool IsStorageBuffer);

    internal readonly record struct BoundTextureSetEntry(int SetIndex, int TexBinding, Rid TextureRid, int SampBinding, Rid SamplerRid);

    internal enum CommandKind : byte
    {
        SetTarget,
        Clear,
        SetViewport,
        SetScissor,
        Draw
    }

    internal struct RecordedCommand
    {
        public CommandKind Kind;
        public RenderTargetDescriptor Target;
        public ClearInfo Clear;
        public RectangleI Rect;
        public bool ScissorEnabled;

        // Draw payload
        public Rid ShaderRid;
        public ulong ShaderVertexInputMask;
        public Type? VertexType;
        public uint VertexStride;
        public uint VertexByteOffset;
        public int VertexCount;
        public GodotIndexLayout IndexLayout;
        public int IndexCount;
        public PrimitiveTopology Topology;
        public BlendingParameters Blend;
        public BlendingMask BlendMask;
        public DepthInfo Depth;
        public StencilInfo Stencil;
        public int BufferBindingsStart;
        public int BufferBindingsCount;
        public int TextureBindingsStart;
        public int TextureBindingsCount;
    }

    /// <summary>
    /// Two-phase command recorder for Godot's <see cref="RenderingDevice"/>:
    /// <list type="number">
    ///   <item><b>Phase 1 (Pre-Pass Uploads, outside any <c>DrawList</c>)</b>: Bulk-uploads the frame's dynamic vertex arena once,
    ///   uploads each content-hashed pooled UBO RID at most once, and uploads dirty SSBOs — eliminating <c>RenderingDeviceGraph</c>
    ///   <c>BufferUpdate</c> reordering hazards.</item>
    ///   <item><b>Phase 2 (<c>DrawList</c> Replay)</b>: Encodes render passes cleanly with <c>DrawFlags.DefaultAll</c> load-preserve semantics,
    ///   viewport region splitting, clamped dynamic scissor, and <c>DrawListBindVertexBuffersFormat</c> byte offsets.</item>
    /// </list>
    /// </summary>
    internal sealed class FrameCommandBuffer : IDisposable
    {
        private static readonly int[] ubo_bucket_sizes = { 64, 256, 512, 1024, 4096, 16384, 65536 };

        private readonly RenderingDevice rd;

        // Dynamic vertex byte arena
        private byte[] vertexArena = new byte[4 * 1024 * 1024];
        private int vertexArenaUsed;
        private Rid dynamicVbRid;
        private int dynamicVbCapacity;

        // Content-hashed UBO pool per bucket
        private readonly List<Rid>[] uboBucketPools;
        private readonly int[] uboBucketUsedCounts;
        private readonly Dictionary<(int Bucket, ulong Hash), Rid> frameUboDedup = new Dictionary<(int, ulong), Rid>();
        private readonly List<(Rid BufferRid, int Offset, int Length)> pendingUboUploads = new List<(Rid, int, int)>();
        private byte[] uboUploadArena = new byte[512 * 1024];
        private int uboUploadArenaUsed;

        // SSBO updates & transient versioned SSBO pool
        private readonly List<Rid> transientSsboPool = new List<Rid>();
        private readonly List<int> transientSsboCapacities = new List<int>();
        private int transientSsboUsedCount;
        private readonly List<(Rid BufferRid, int Offset, int Length)> pendingSsboUploads = new List<(Rid, int, int)>();
        private byte[] ssboUploadArena = new byte[256 * 1024];
        private int ssboUploadArenaUsed;

        // Recorded command stream
        private readonly List<RecordedCommand> commands = new List<RecordedCommand>(2048);
        private readonly List<BoundBufferSetEntry> bufferBindingArena = new List<BoundBufferSetEntry>(4096);
        private readonly List<BoundTextureSetEntry> textureBindingArena = new List<BoundTextureSetEntry>(4096);

        private readonly global::Godot.Collections.Array<Rid> singleVbArray = new global::Godot.Collections.Array<Rid> { default };
        private readonly long[] singleOffsetArray = new long[1];
        private readonly Color[] singleClearColorArray = new Color[1];

        public FrameCommandBuffer(RenderingDevice rd)
        {
            this.rd = rd;
            uboBucketPools = new List<Rid>[ubo_bucket_sizes.Length];
            uboBucketUsedCounts = new int[ubo_bucket_sizes.Length];
            for (int i = 0; i < ubo_bucket_sizes.Length; i++)
                uboBucketPools[i] = new List<Rid>();
        }

        public void BeginFrame()
        {
            vertexArenaUsed = 0;
            uboUploadArenaUsed = 0;
            ssboUploadArenaUsed = 0;
            transientSsboUsedCount = 0;

            frameUboDedup.Clear();
            pendingUboUploads.Clear();
            pendingSsboUploads.Clear();
            commands.Clear();
            bufferBindingArena.Clear();
            textureBindingArena.Clear();

            for (int i = 0; i < uboBucketUsedCounts.Length; i++)
                uboBucketUsedCounts[i] = 0;
        }

        public uint AppendVertices(ReadOnlySpan<byte> bytes, uint alignment)
        {
            int align = (int)Math.Max(4, alignment);
            int alignedOffset = ((vertexArenaUsed + align - 1) / align) * align;
            int required = alignedOffset + bytes.Length;

            if (required > vertexArena.Length)
            {
                int newCap = Math.Max(required, vertexArena.Length * 2);
                Array.Resize(ref vertexArena, newCap);
            }

            bytes.CopyTo(vertexArena.AsSpan(alignedOffset, bytes.Length));
            vertexArenaUsed = required;
            return (uint)alignedOffset;
        }

        public Rid AcquireUniformBuffer(ReadOnlySpan<byte> data, ulong contentHash)
        {
            int bucketIdx = selectUboBucket(data.Length);
            int bucketSize = bucketIdx >= 0 ? ubo_bucket_sizes[bucketIdx] : ((data.Length + 255) & ~255);

            var dedupKey = (bucketSize, contentHash);
            if (frameUboDedup.TryGetValue(dedupKey, out Rid existingRid))
                return existingRid;

            Rid uboRid;
            if (bucketIdx >= 0)
            {
                var pool = uboBucketPools[bucketIdx];
                int idx = uboBucketUsedCounts[bucketIdx]++;
                if (idx < pool.Count)
                {
                    uboRid = pool[idx];
                }
                else
                {
                    uboRid = rd.UniformBufferCreate((uint)bucketSize);
                    pool.Add(uboRid);
                }
            }
            else
            {
                uboRid = rd.UniformBufferCreate((uint)bucketSize);
                // Track oversized UBO in highest bucket if <= 65536 else dispose via transient list.
                uboBucketPools[^1].Add(uboRid);
            }

            int arenaOffset = appendToArena(ref uboUploadArena, ref uboUploadArenaUsed, data);
            pendingUboUploads.Add((uboRid, arenaOffset, data.Length));
            frameUboDedup[dedupKey] = uboRid;
            return uboRid;
        }

        public Rid AllocatePersistentOrTransientStorageBuffer(ReadOnlySpan<byte> initialBytes, out bool queuedUpload)
        {
            uint size = (uint)Math.Max(16, (initialBytes.Length + 15) & ~15);
            Rid rid = rd.StorageBufferCreate(size);
            QueueStorageBufferUpdate(rid, initialBytes);
            queuedUpload = true;
            return rid;
        }

        public void QueueStorageBufferUpdate(Rid ssboRid, ReadOnlySpan<byte> bytes)
        {
            int offset = appendToArena(ref ssboUploadArena, ref ssboUploadArenaUsed, bytes);
            pendingSsboUploads.Add((ssboRid, offset, bytes.Length));
        }

        public Rid AcquireTransientStorageBuffer(ReadOnlySpan<byte> bytes)
        {
            int requiredSize = Math.Max(16, (bytes.Length + 15) & ~15);
            int slot = transientSsboUsedCount++;
            Rid rid;

            if (slot < transientSsboPool.Count)
            {
                if (transientSsboCapacities[slot] < requiredSize)
                {
                    rd.FreeRid(transientSsboPool[slot]);
                    rid = rd.StorageBufferCreate((uint)requiredSize);
                    transientSsboPool[slot] = rid;
                    transientSsboCapacities[slot] = requiredSize;
                }
                else
                {
                    rid = transientSsboPool[slot];
                }
            }
            else
            {
                rid = rd.StorageBufferCreate((uint)requiredSize);
                transientSsboPool.Add(rid);
                transientSsboCapacities.Add(requiredSize);
            }

            QueueStorageBufferUpdate(rid, bytes);
            return rid;
        }

        public void RecordSetTarget(in RenderTargetDescriptor target)
        {
            commands.Add(new RecordedCommand
            {
                Kind = CommandKind.SetTarget,
                Target = target
            });
        }

        public void RecordClear(ClearInfo clearInfo)
        {
            commands.Add(new RecordedCommand
            {
                Kind = CommandKind.Clear,
                Clear = clearInfo
            });
        }

        public void RecordSetViewport(RectangleI viewport)
        {
            commands.Add(new RecordedCommand
            {
                Kind = CommandKind.SetViewport,
                Rect = viewport
            });
        }

        public void RecordSetScissor(bool enabled, RectangleI scissor)
        {
            commands.Add(new RecordedCommand
            {
                Kind = CommandKind.SetScissor,
                ScissorEnabled = enabled,
                Rect = scissor
            });
        }

        public void RecordDraw(
            GodotShader shader,
            Type vertexType,
            uint vertexStride,
            uint vertexByteOffset,
            int vertexCount,
            GodotIndexLayout indexLayout,
            int indexCount,
            PrimitiveTopology topology,
            BlendingParameters blend,
            BlendingMask blendMask,
            DepthInfo depth,
            StencilInfo stencil,
            ReadOnlySpan<BoundBufferSetEntry> buffers,
            ReadOnlySpan<BoundTextureSetEntry> textures)
        {
            int bufStart = bufferBindingArena.Count;
            for (int i = 0; i < buffers.Length; i++)
                bufferBindingArena.Add(buffers[i]);

            int texStart = textureBindingArena.Count;
            for (int i = 0; i < textures.Length; i++)
                textureBindingArena.Add(textures[i]);

            commands.Add(new RecordedCommand
            {
                Kind = CommandKind.Draw,
                ShaderRid = shader.ShaderRid,
                ShaderVertexInputMask = shader.VertexInputMask,
                VertexType = vertexType,
                VertexStride = vertexStride,
                VertexByteOffset = vertexByteOffset,
                VertexCount = vertexCount,
                IndexLayout = indexLayout,
                IndexCount = indexCount,
                Topology = topology,
                Blend = blend,
                BlendMask = blendMask,
                Depth = depth,
                Stencil = stencil,
                BufferBindingsStart = bufStart,
                BufferBindingsCount = buffers.Length,
                TextureBindingsStart = texStart,
                TextureBindingsCount = textures.Length
            });
        }

        public void Flush(
            GodotRenderer renderer,
            GodotVertexLayoutCache vertexLayoutCache,
            GodotPsoCache psoCache,
            GodotUniformSetCache uniformSetCache,
            in RenderTargetDescriptor defaultBackbufferTarget)
        {
            if (commands.Count == 0)
                return;

            // =========================================================================
            // PHASE 1: Pre-Pass GPU Buffer Uploads (strictly outside any DrawListBegin)
            // =========================================================================
            if (vertexArenaUsed > 0)
            {
                ensureDynamicVertexBufferCapacity(vertexArenaUsed);
                rd.BufferUpdate(dynamicVbRid, 0, (uint)vertexArenaUsed, vertexArena.AsSpan(0, vertexArenaUsed));
            }

            for (int i = 0; i < pendingUboUploads.Count; i++)
            {
                var (uboRid, offset, len) = pendingUboUploads[i];
                if (len > 0)
                    rd.BufferUpdate(uboRid, 0, (uint)len, uboUploadArena.AsSpan(offset, len));
            }

            for (int i = 0; i < pendingSsboUploads.Count; i++)
            {
                var (ssboRid, offset, len) = pendingSsboUploads[i];
                if (len > 0)
                    rd.BufferUpdate(ssboRid, 0, (uint)len, ssboUploadArena.AsSpan(offset, len));
            }

            // =========================================================================
            // PHASE 2: Render Pass & DrawList Replay
            // =========================================================================
            RenderTargetDescriptor activeTarget = defaultBackbufferTarget;
            RectangleI activeViewport = new RectangleI(0, 0, activeTarget.Width, activeTarget.Height);
            bool scissorEnabled = false;
            RectangleI activeScissor = activeViewport;

            bool hasPendingClear = false;
            ClearInfo pendingClear = default;

            bool drawListOpen = false;
            long drawList = 0;
            Rid boundPso = default;

            void closeDrawListIfOpen()
            {
                if (!drawListOpen)
                    return;

                rd.DrawListEnd();
                drawListOpen = false;
                boundPso = default;
            }

            void flushPendingClearAloneIfNeeded()
            {
                if (!hasPendingClear || !activeTarget.FramebufferRid.IsValid)
                    return;

                closeDrawListIfOpen();
                openDrawList(forStandaloneClear: true);
                closeDrawListIfOpen();
            }

            bool openDrawList(bool forStandaloneClear = false)
            {
                if (!activeTarget.FramebufferRid.IsValid)
                    return false;

                RectangleI targetBounds = new RectangleI(0, 0, activeTarget.Width, activeTarget.Height);
                RectangleI clampedVp = forStandaloneClear ? targetBounds : activeViewport.Intersect(targetBounds);
                if (clampedVp.Width <= 0 || clampedVp.Height <= 0)
                    return false;

                RenderingDevice.DrawFlags flags = RenderingDevice.DrawFlags.DefaultAll;
                Color[] clearColors = Array.Empty<Color>();
                float clearDepth = 1.0f;
                uint clearStencil = 0;

                if (hasPendingClear)
                {
                    flags = RenderingDevice.DrawFlags.ClearColor0;
                    singleClearColorArray[0] = new Color(
                        pendingClear.Colour.R,
                        pendingClear.Colour.G,
                        pendingClear.Colour.B,
                        pendingClear.Colour.A);
                    clearColors = singleClearColorArray;

                    if (activeTarget.HasDepth)
                    {
                        flags |= RenderingDevice.DrawFlags.ClearDepth;
                        clearDepth = (float)Math.Clamp(pendingClear.Depth, 0.0, 1.0);
                    }

                    if (activeTarget.HasStencil)
                    {
                        flags |= RenderingDevice.DrawFlags.ClearStencil;
                        clearStencil = (uint)(pendingClear.Stencil & 0xFF);
                    }

                    hasPendingClear = false;
                }

                drawList = rd.DrawListBegin(
                    activeTarget.FramebufferRid,
                    flags,
                    clearColors,
                    clearDepth,
                    clearStencil,
                    new Rect2(clampedVp.X, clampedVp.Y, clampedVp.Width, clampedVp.Height));

                drawListOpen = true;
                boundPso = default;

                applyScissorToOpenDrawList(clampedVp);
                return true;
            }

            void applyScissorToOpenDrawList(RectangleI clampedVp)
            {
                if (!drawListOpen)
                    return;

                if (scissorEnabled)
                {
                    RectangleI clampedScissor = activeScissor.Intersect(clampedVp);
                    if (clampedScissor.Width < 0) clampedScissor.Width = 0;
                    if (clampedScissor.Height < 0) clampedScissor.Height = 0;
                    rd.DrawListEnableScissor(drawList, new Rect2(clampedScissor.X, clampedScissor.Y, clampedScissor.Width, clampedScissor.Height));
                }
                else
                {
                    rd.DrawListDisableScissor(drawList);
                }
            }

            for (int i = 0; i < commands.Count; i++)
            {
                ref readonly RecordedCommand cmd = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(commands)[i];

                switch (cmd.Kind)
                {
                    case CommandKind.SetTarget:
                        if (cmd.Target.FramebufferRid != activeTarget.FramebufferRid)
                        {
                            flushPendingClearAloneIfNeeded();
                            closeDrawListIfOpen();
                            activeTarget = cmd.Target;
                        }

                        break;

                    case CommandKind.Clear:
                        closeDrawListIfOpen();
                        hasPendingClear = true;
                        pendingClear = cmd.Clear;
                        break;

                    case CommandKind.SetViewport:
                        if (cmd.Rect != activeViewport)
                        {
                            flushPendingClearAloneIfNeeded();
                            closeDrawListIfOpen();
                            activeViewport = cmd.Rect;
                        }

                        break;

                    case CommandKind.SetScissor:
                        scissorEnabled = cmd.ScissorEnabled;
                        activeScissor = cmd.Rect;
                        if (drawListOpen)
                        {
                            RectangleI clampedVp = activeViewport.Intersect(new RectangleI(0, 0, activeTarget.Width, activeTarget.Height));
                            applyScissorToOpenDrawList(clampedVp);
                        }

                        break;

                    case CommandKind.Draw:
                    {
                        if (!cmd.ShaderRid.IsValid || cmd.VertexType == null || cmd.VertexCount <= 0 || cmd.IndexCount <= 0 || !dynamicVbRid.IsValid)
                            break;

                        if (!drawListOpen && !openDrawList())
                            break;

                        long vertexFormatId = vertexLayoutCache.GetOrCreateVertexFormat(
                            rd,
                            cmd.VertexType,
                            cmd.VertexStride,
                            cmd.ShaderVertexInputMask);

                        var psoKey = new GodotPsoKey(
                            cmd.ShaderRid,
                            activeTarget.FramebufferFormatId,
                            vertexFormatId,
                            GodotPsoCache.MapPrimitive(cmd.Topology),
                            cmd.Blend,
                            cmd.BlendMask,
                            cmd.Depth,
                            cmd.Stencil,
                            activeTarget.HasDepth,
                            activeTarget.HasStencil);

                        Rid psoRid = psoCache.GetOrCreatePipeline(psoKey);
                        if (psoRid != boundPso)
                        {
                            rd.DrawListBindRenderPipeline(drawList, psoRid);
                            boundPso = psoRid;
                        }

                        // Bind uniform & storage buffer descriptor sets.
                        for (int b = 0; b < cmd.BufferBindingsCount; b++)
                        {
                            var entry = bufferBindingArena[cmd.BufferBindingsStart + b];
                            Rid setRid = uniformSetCache.GetOrCreateBufferSet(
                                cmd.ShaderRid,
                                (uint)entry.SetIndex,
                                entry.Binding,
                                entry.BufferRid,
                                entry.IsStorageBuffer);
                            rd.DrawListBindUniformSet(drawList, setRid, (uint)entry.SetIndex);
                        }

                        // Bind texture + sampler descriptor sets (preventing simultaneous RT read/write hazard).
                        for (int t = 0; t < cmd.TextureBindingsCount; t++)
                        {
                            var entry = textureBindingArena[cmd.TextureBindingsStart + t];
                            Rid texRid = entry.TextureRid;
                            if (!texRid.IsValid || texRid == activeTarget.ColorTextureRid)
                                texRid = renderer.FallbackWhiteTextureRid;

                            Rid sampRid = entry.SamplerRid.IsValid
                                ? entry.SamplerRid
                                : renderer.GetOrCreateSampler(osu.Framework.Graphics.Textures.TextureFilteringMode.Linear, 0f, 0f);

                            Rid setRid = uniformSetCache.GetOrCreateTextureSamplerSet(
                                cmd.ShaderRid,
                                (uint)entry.SetIndex,
                                entry.TexBinding,
                                texRid,
                                entry.SampBinding,
                                sampRid);
                            rd.DrawListBindUniformSet(drawList, setRid, (uint)entry.SetIndex);
                        }

                        // Bind interleaved vertex slice at byte offset + shared 16-bit index array.
                        singleVbArray[0] = dynamicVbRid;
                        singleOffsetArray[0] = cmd.VertexByteOffset;
                        rd.DrawListBindVertexBuffersFormat(drawList, vertexFormatId, (uint)cmd.VertexCount, singleVbArray, singleOffsetArray);

                        Rid indexArrayRid = renderer.GetOrCreateIndexArray(cmd.IndexLayout, cmd.IndexCount);
                        rd.DrawListBindIndexArray(drawList, indexArrayRid);

                        rd.DrawListDraw(drawList, useIndices: true, instances: 1);
                        break;
                    }
                }
            }

            flushPendingClearAloneIfNeeded();
            closeDrawListIfOpen();
        }

        private void ensureDynamicVertexBufferCapacity(int requiredBytes)
        {
            if (dynamicVbRid.IsValid && dynamicVbCapacity >= requiredBytes)
                return;

            if (dynamicVbRid.IsValid)
                rd.FreeRid(dynamicVbRid);

            dynamicVbCapacity = Math.Max(4 * 1024 * 1024, NextPowerOfTwo(requiredBytes));
            dynamicVbRid = rd.VertexBufferCreate((uint)dynamicVbCapacity);
        }

        private static int selectUboBucket(int byteLength)
        {
            for (int i = 0; i < ubo_bucket_sizes.Length; i++)
            {
                if (byteLength <= ubo_bucket_sizes[i])
                    return i;
            }

            return -1;
        }

        private static int appendToArena(ref byte[] arena, ref int used, ReadOnlySpan<byte> bytes)
        {
            int offset = used;
            int required = offset + bytes.Length;
            if (required > arena.Length)
            {
                int newCap = Math.Max(required, arena.Length * 2);
                Array.Resize(ref arena, newCap);
            }

            bytes.CopyTo(arena.AsSpan(offset, bytes.Length));
            used = required;
            return offset;
        }

        public static int NextPowerOfTwo(int v)
        {
            int p = 1;
            while (p < v && p < (1 << 30))
                p <<= 1;
            return Math.Max(p, v);
        }

        public static ulong ComputeFnv1A64(ReadOnlySpan<byte> data)
        {
            const ulong offset_basis = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;

            ulong hash = offset_basis;
            for (int i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= prime;
            }

            return hash;
        }

        public void Dispose()
        {
            if (dynamicVbRid.IsValid)
            {
                rd.FreeRid(dynamicVbRid);
                dynamicVbRid = default;
            }

            foreach (var pool in uboBucketPools)
            {
                foreach (Rid rid in pool)
                {
                    if (rid.IsValid)
                        rd.FreeRid(rid);
                }

                pool.Clear();
            }

            foreach (Rid rid in transientSsboPool)
            {
                if (rid.IsValid)
                    rd.FreeRid(rid);
            }

            transientSsboPool.Clear();
        }
    }
}
