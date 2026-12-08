// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Godot;
using Godot.Collections;
using osu.Framework.Development;
using osu.Framework.Godot.Graphics.Commands;
using osu.Framework.Godot.Graphics.Textures;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Vertices;
using osu.Framework.Graphics.Textures;
using osuTK;
using OsuTexture = osu.Framework.Graphics.Textures.Texture;
using OsuVector2 = osuTK.Vector2;

namespace osu.Framework.Godot.Graphics.Buffers
{
    internal interface IGodotBufferResource : IUniformBuffer
    {
        bool IsStorageBuffer { get; }
        Rid ResolveGpuBuffer(FrameCommandBuffer commandBuffer);
    }

    /// <summary>
    /// Uniform buffer backed by content-hashed pooled <see cref="RenderingDevice.UniformBufferCreate"/> RIDs in <see cref="FrameCommandBuffer"/>,
    /// avoiding any dynamic-offset descriptor requirement or RDG <c>BufferUpdate</c> reordering corruption.
    /// </summary>
    internal sealed class GodotUniformBuffer<TData> : IUniformBuffer<TData>, IGodotBufferResource
        where TData : unmanaged, IEquatable<TData>
    {
        private TData data;
        private readonly byte[] rawBytes;
        private ulong contentHash;

        public GodotUniformBuffer()
        {
            rawBytes = new byte[Unsafe.SizeOf<TData>()];
            syncBytesAndHash();
        }

        public bool IsStorageBuffer => false;

        public TData Data
        {
            get => data;
            set
            {
                if (data.Equals(value))
                    return;

                data = value;
                syncBytesAndHash();
            }
        }

        public Rid ResolveGpuBuffer(FrameCommandBuffer commandBuffer)
            => commandBuffer.AcquireUniformBuffer(rawBytes, contentHash);

        private void syncBytesAndHash()
        {
            MemoryMarshal.Write(rawBytes.AsSpan(), in data);
            contentHash = FrameCommandBuffer.ComputeFnv1A64(rawBytes);
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Shader Storage Buffer Object (<c>SSBO</c>) backed by versioned <see cref="RenderingDevice.StorageBufferCreate"/> RIDs
    /// so multiple mid-frame mutations across distinct draw calls never overwrite earlier draws during RDG <c>BufferUpdate</c> reordering.
    /// </summary>
    internal sealed class GodotShaderStorageBufferObject<TData> : IShaderStorageBufferObject<TData>, IGodotBufferResource
        where TData : unmanaged, IEquatable<TData>
    {
        private readonly GodotRenderer renderer;
        private readonly TData[] items;
        private readonly int byteSize;
        private bool dirty = true;
        private Rid currentGpuBuffer;
        private ulong lastUploadedFrame;
        private bool usedInCurrentFrame;
        private bool isDisposed;

        public int Size { get; }

        public bool IsStorageBuffer => true;

        public GodotShaderStorageBufferObject(GodotRenderer renderer, int ssboSize)
        {
            this.renderer = renderer;
            Size = Math.Max(1, ssboSize);
            items = new TData[Size];
            byteSize = Math.Max(16, Size * Unsafe.SizeOf<TData>());
        }

        public TData this[int index]
        {
            get => items[index];
            set
            {
                if (items[index].Equals(value))
                    return;

                items[index] = value;
                dirty = true;
            }
        }

        public Rid ResolveGpuBuffer(FrameCommandBuffer commandBuffer)
        {
            ulong frame = renderer.FrameIndex;
            if (lastUploadedFrame != frame)
            {
                usedInCurrentFrame = false;
                lastUploadedFrame = frame;
            }

            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(items.AsSpan());

            if (!currentGpuBuffer.IsValid)
            {
                currentGpuBuffer = commandBuffer.AllocatePersistentOrTransientStorageBuffer(bytes, out bool queuedUpload);
                dirty = !queuedUpload;
                usedInCurrentFrame = true;
                return currentGpuBuffer;
            }

            if (dirty)
            {
                if (usedInCurrentFrame)
                {
                    // Mid-frame mutation after an earlier draw already bound currentGpuBuffer:
                    // lease a transient versioned StorageBuffer RID for this snapshot so RDG BufferUpdate doesn't clobber the earlier draw.
                    dirty = false;
                    return commandBuffer.AcquireTransientStorageBuffer(bytes);
                }

                commandBuffer.QueueStorageBufferUpdate(currentGpuBuffer, bytes);
                dirty = false;
            }

            usedInCurrentFrame = true;
            return currentGpuBuffer;
        }

        public void Dispose()
        {
            if (isDisposed)
                return;

            isDisposed = true;
            renderer.ScheduleDisposal(static s =>
            {
                if (!s.renderer.IsGpuDisposed && s.currentGpuBuffer.IsValid)
                {
                    s.renderer.NotifyBufferDisposed(s.currentGpuBuffer);
                    s.renderer.Device.FreeRid(s.currentGpuBuffer);
                }

                s.currentGpuBuffer = default;
            }, this);
        }
    }

    internal enum GodotIndexLayout
    {
        Linear,
        Quad
    }

    /// <summary>
    /// CPU-staging vertex batch that streams interleaved <typeparamref name="TVertex"/> slices into <see cref="FrameCommandBuffer"/>'s
    /// single per-frame dynamic vertex arena, automatically splitting batches exceeding 16-bit index limits.
    /// </summary>
    internal sealed class GodotVertexBatch<TVertex> : IVertexBatch<TVertex>
        where TVertex : unmanaged, IEquatable<TVertex>, IVertex
    {
        private readonly GodotRenderer renderer;
        private readonly PrimitiveTopology topology;
        private readonly GodotIndexLayout indexLayout;
        private readonly int maxVerticesPerFlush;
        private TVertex[] stagingVertices;
        private int count;

        public int Size { get; }

        public Action<TVertex> AddAction { get; }

        public GodotVertexBatch(GodotRenderer renderer, int initialSize, PrimitiveTopology topology, GodotIndexLayout indexLayout)
        {
            this.renderer = renderer;
            this.topology = topology;
            this.indexLayout = indexLayout;
            Size = Math.Max(1, initialSize);

            // Quad layout uses 6 indices per 4 vertices (max 10922 quads = 43688 verts in ushort index space).
            // Linear layout uses 1 index per vertex (keep multiple of 12 <= 65520 so triangle/line boundaries never split mid-primitive).
            maxVerticesPerFlush = indexLayout == GodotIndexLayout.Quad
                ? IRenderer.MAX_QUADS * IRenderer.VERTICES_PER_QUAD
                : 65520;

            stagingVertices = new TVertex[Math.Clamp(initialSize * (indexLayout == GodotIndexLayout.Quad ? 4 : 1), 64, maxVerticesPerFlush)];
            AddAction = Add;
        }

        public void Add(TVertex vertex)
        {
            renderer.SetActiveBatchForGodot(this);

            if (count >= maxVerticesPerFlush)
                Draw();

            if (count >= stagingVertices.Length)
            {
                int nextLen = Math.Min(maxVerticesPerFlush, stagingVertices.Length * 2);
                System.Array.Resize(ref stagingVertices, nextLen);
            }

            stagingVertices[count++] = vertex;
        }

        public int Draw()
        {
            if (count == 0)
                return 0;

            int vertexCount = count;
            count = 0;

            ReadOnlySpan<byte> vertexBytes = MemoryMarshal.AsBytes(stagingVertices.AsSpan(0, vertexCount));
            uint stride = (uint)Unsafe.SizeOf<TVertex>();

            renderer.StagePendingBatchVertices(typeof(TVertex), stride, indexLayout, vertexBytes, vertexCount);
            renderer.DrawVertices(topology, 0, vertexCount);

            return indexLayout == GodotIndexLayout.Quad
                ? (vertexCount / IRenderer.VERTICES_PER_QUAD) * IRenderer.INDICES_PER_QUAD
                : vertexCount;
        }

        void IVertexBatch.ResetCounters()
        {
            count = 0;
        }

        public void Dispose()
        {
            renderer.ScheduleDisposal(static b =>
            {
                b.stagingVertices = System.Array.Empty<TVertex>();
                b.count = 0;
            }, this);
        }
    }

    internal readonly record struct RenderTargetDescriptor(
        Rid FramebufferRid,
        long FramebufferFormatId,
        Rid ColorTextureRid,
        int Width,
        int Height,
        bool HasDepth,
        bool HasStencil);

    /// <summary>
    /// Offscreen render target (<c>RGBA8Unorm</c>, <c>R16Sfloat</c> for slider <c>Path</c> SDF pre-pass, or <c>R8Unorm</c>)
    /// with optional depth/stencil attachment. Mid-frame resizes retire prior attachments at frame end so earlier recorded passes stay valid.
    /// </summary>
    internal sealed class GodotFrameBuffer : IFrameBuffer
    {
        private readonly GodotRenderer renderer;
        private readonly RenderBufferFormat? depthStencilFormat;
        private readonly GodotNativeTexture colorNativeTexture;

        private Rid framebufferRid;
        private long framebufferFormatId;
        private Rid depthTextureRid;
        private bool hasDepth;
        private bool hasStencil;
        private OsuVector2 size = OsuVector2.One;
        private int allocatedWidth;
        private int allocatedHeight;
        private bool isDisposed;

        public OsuTexture Texture { get; }

        public OsuVector2 Size
        {
            get => size;
            set
            {
                OsuVector2 clamped = new OsuVector2(Math.Max(1f, value.X), Math.Max(1f, value.Y));
                if (clamped == size && framebufferRid.IsValid)
                    return;

                size = clamped;
                int targetW = Math.Max(1, (int)Math.Ceiling(size.X));
                int targetH = Math.Max(1, (int)Math.Ceiling(size.Y));

                if (targetW != allocatedWidth || targetH != allocatedHeight || !framebufferRid.IsValid)
                    recreateResources(targetW, targetH);
            }
        }

        public GodotFrameBuffer(
            GodotRenderer renderer,
            TexturePixelFormat textureFormat = TexturePixelFormat.R8G8B8A8Float,
            RenderBufferFormat[]? renderBufferFormats = null,
            TextureFilteringMode filteringMode = TextureFilteringMode.Linear)
        {
            if (renderBufferFormats?.Length > 1)
                throw new ArgumentException("GodotFrameBuffer supports at most one depth/stencil attachment.", nameof(renderBufferFormats));

            this.renderer = renderer;
            depthStencilFormat = renderBufferFormats is { Length: > 0 } ? renderBufferFormats[0] : null;

            colorNativeTexture = new GodotNativeTexture(
                renderer,
                1,
                1,
                textureFormat,
                manualMipmaps: true,
                filteringMode: filteringMode,
                isRenderTarget: true);

            Texture = renderer.CreateTextureForGodot(colorNativeTexture);
            recreateResources(1, 1);
        }

        internal RenderTargetDescriptor GetTargetDescriptor()
        {
            if (!framebufferRid.IsValid)
                recreateResources(Math.Max(1, (int)Math.Ceiling(size.X)), Math.Max(1, (int)Math.Ceiling(size.Y)));

            return new RenderTargetDescriptor(
                framebufferRid,
                framebufferFormatId,
                colorNativeTexture.TextureRid,
                allocatedWidth,
                allocatedHeight,
                hasDepth,
                hasStencil);
        }

        public void Bind() => renderer.BindFrameBuffer(this);

        public void Unbind() => renderer.UnbindFrameBuffer(this);

        private void recreateResources(int targetW, int targetH)
        {
            ThreadSafety.EnsureDrawThread();

            // Retire previous GPU attachments safely after the current frame finishes executing,
            // in case an earlier render pass in FrameCommandBuffer already recorded draws into the old size!
            Rid oldColor = colorNativeTexture.DetachTextureRidForResize();
            Rid oldDepth = depthTextureRid;
            depthTextureRid = default;
            framebufferRid = default;

            if (oldColor.IsValid || oldDepth.IsValid)
                renderer.RetireFrameBufferAttachmentsAfterFrame(oldColor, oldDepth);

            colorNativeTexture.Width = targetW;
            colorNativeTexture.Height = targetH;
            colorNativeTexture.EnsureAllocatedForRenderTarget();

            var attachments = new Array<Rid> { colorNativeTexture.TextureRid };
            hasDepth = false;
            hasStencil = false;

            if (depthStencilFormat is RenderBufferFormat dsFmt)
            {
                RenderingDevice.DataFormat rdDsFormat = renderer.ResolveDepthStencilFormat(dsFmt, out hasDepth, out hasStencil);
                var fmt = new RDTextureFormat
                {
                    Format = rdDsFormat,
                    Width = (uint)targetW,
                    Height = (uint)targetH,
                    Depth = 1,
                    ArrayLayers = 1,
                    Mipmaps = 1,
                    TextureType = RenderingDevice.TextureType.Type2D,
                    Samples = RenderingDevice.TextureSamples.Samples1,
                    UsageBits = RenderingDevice.TextureUsageBits.DepthStencilAttachmentBit
                };

                depthTextureRid = renderer.Device.TextureCreate(fmt, new RDTextureView(), new Array<byte[]>());
                renderer.RegisterOwnedRid(depthTextureRid);
                attachments.Add(depthTextureRid);
            }

            framebufferRid = renderer.Device.FramebufferCreate(attachments);
            if (!framebufferRid.IsValid)
                throw new InvalidOperationException($"FramebufferCreate failed ({targetW}x{targetH}).");

            framebufferFormatId = renderer.Device.FramebufferGetFormat(framebufferRid);
            allocatedWidth = targetW;
            allocatedHeight = targetH;

            if (renderer.IsFrameBufferCurrentlyBound(this))
                renderer.NotifyBoundFrameBufferResized(this);
        }

        internal void DeleteResources()
        {
            Rid oldColor = colorNativeTexture.DetachTextureRidForResize();
            Rid oldDepth = depthTextureRid;
            depthTextureRid = default;
            framebufferRid = default;

            colorNativeTexture.Dispose();

            if (!renderer.IsGpuDisposed && (oldColor.IsValid || oldDepth.IsValid))
                renderer.RetireFrameBufferAttachmentsAfterFrame(oldColor, oldDepth);
        }

        ~GodotFrameBuffer()
        {
            renderer.ScheduleDisposal(static fb => fb.Dispose(false), this);
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (isDisposed)
                return;

            isDisposed = true;
            renderer.ScheduleDisposal(static fb => fb.renderer.DeleteFrameBuffer(fb), this);
        }
    }
}
