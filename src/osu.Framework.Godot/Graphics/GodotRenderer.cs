// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Godot;
using Godot.Collections;
using osu.Framework.Godot.Graphics.Buffers;
using osu.Framework.Godot.Graphics.Commands;
using osu.Framework.Godot.Graphics.Pipelines;
using osu.Framework.Godot.Graphics.Shaders;
using osu.Framework.Godot.Graphics.Textures;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Vertices;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Textures;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osuTK.Graphics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using GodotVector3 = Godot.Vector3;
using OsuVector2 = osuTK.Vector2;
using OsuTexture = osu.Framework.Graphics.Textures.Texture;

namespace osu.Framework.Godot.Graphics
{
    /// <summary>
    /// Low-level Godot 4.7+ <see cref="Renderer"/> driving Godot's Main <see cref="RenderingDevice"/> (Vulkan / D3D12 / Metal)
    /// and presenting zero-copy to the scene tree via <see cref="Texture2Drd"/>.
    /// </summary>
    public sealed class GodotRenderer : Renderer
    {
        private readonly Texture2Drd presentationTexture;

        private RenderingDevice rd = null!;
        private GodotVertexLayoutCache vertexLayoutCache = null!;
        private GodotPsoCache psoCache = null!;
        private GodotUniformSetCache uniformSetCache = null!;
        private GodotMipmapGenerator mipmapGenerator = null!;
        private FrameCommandBuffer commandBuffer = null!;

        // Faux backbuffer (bound to Texture2Drd)
        private Rid backbufferColorRid;
        private Rid backbufferDepthStencilRid;
        private Rid backbufferFramebufferRid;
        private long backbufferFormatId;
        private int backbufferWidth;
        private int backbufferHeight;
        private RenderingDevice.DataFormat preferredDepthStencilFormat = RenderingDevice.DataFormat.D24UnormS8Uint;

        // Shared static 16-bit Quad and Linear index buffers + cached IndexArray slices
        private Rid quadIndexBufferRid;
        private Rid linearIndexBufferRid;
        private readonly System.Collections.Generic.Dictionary<(GodotIndexLayout Layout, int IndexCount), Rid> indexArrayCache =
            new System.Collections.Generic.Dictionary<(GodotIndexLayout, int), Rid>();

        // Fallback 1x1 white RD texture + sampler cache + per-frame sub-rect staging texture pool
        private Rid fallbackWhiteTextureRid;
        private readonly System.Collections.Generic.Dictionary<(TextureFilteringMode Filter, int MinLod10, int MaxLod10), Rid> samplerCache =
            new System.Collections.Generic.Dictionary<(TextureFilteringMode, int, int), Rid>();
        private readonly System.Collections.Generic.Dictionary<(RenderingDevice.DataFormat Format, int W, int H), List<Rid>> stagingTexturePool =
            new System.Collections.Generic.Dictionary<(RenderingDevice.DataFormat, int, int), List<Rid>>();
        private readonly System.Collections.Generic.Dictionary<(RenderingDevice.DataFormat Format, int W, int H), int> stagingTextureUsedCounts =
            new System.Collections.Generic.Dictionary<(RenderingDevice.DataFormat, int, int), int>();

        // Mid-frame retired FBO attachments freed after Flush completes
        private readonly List<Rid> retiredRidsAfterFlush = new List<Rid>();

        // Active draw-recording bindings
        private GodotShader? activeShader;
        private GodotFrameBuffer? activeFrameBuffer;
        private BlendingMask activeBlendMask = BlendingMask.All;
        private readonly HashSet<Rid> trackedOwnedRids = new HashSet<Rid>();
        private readonly GodotTextureSlot[] activeTextureUnits = new GodotTextureSlot[16];
        private readonly System.Collections.Generic.Dictionary<string, IGodotBufferResource> activeUniformBuffers =
            new System.Collections.Generic.Dictionary<string, IGodotBufferResource>(StringComparer.Ordinal);

        // Staged vertex slice from GodotVertexBatch<TVertex>.Draw() consumed inside DrawVerticesImplementation()
        private Type? stagedVertexType;
        private uint stagedVertexStride;
        private GodotIndexLayout stagedIndexLayout;
        private uint stagedVertexByteOffset;
        private int stagedVertexCount;

        // Tier-2 native driver binary shader cache storage
        private Storage? nativeShaderCacheStorage;
        private bool verticalSync = true;
        private bool allowTearing;
        private bool gpuResourcesDisposed;

        public GodotRenderer(Texture2Drd presentationTexture)
        {
            this.presentationTexture = presentationTexture ?? throw new ArgumentNullException(nameof(presentationTexture));
        }

        internal RenderingDevice Device => rd;

        internal bool IsGpuDisposed => gpuResourcesDisposed;

        internal GodotMipmapGenerator MipmapGenerator => mipmapGenerator;

        internal Rid FallbackWhiteTextureRid => fallbackWhiteTextureRid;

        protected internal override bool VerticalSync
        {
            get => verticalSync;
            set
            {
                verticalSync = value;
                DisplayServer.WindowSetVsyncMode(value ? DisplayServer.VSyncMode.Enabled : DisplayServer.VSyncMode.Disabled);
            }
        }

        protected internal override bool AllowTearing
        {
            get => allowTearing;
            set => allowTearing = value;
        }

        public override bool IsDepthRangeZeroToOne => true;

        public override bool IsUvOriginTopLeft => true;

        public override bool IsClipSpaceYInverted => true;

        protected override void Initialise(IGraphicsSurface graphicsSurface)
        {
            rd = RenderingServer.GetRenderingDevice()
                 ?? throw new InvalidOperationException(
                     "RenderingServer.GetRenderingDevice() returned null. osu-godot requires Godot's Forward+ or Mobile renderer (Vulkan / D3D12 / Metal).");

            ulong maxTexDim = rd.LimitGet(RenderingDevice.Limit.MaxTextureSize2D);
            MaxTextureSize = maxTexDim > 0 ? (int)Math.Min(maxTexDim, 16384UL) : 8192;

            preferredDepthStencilFormat = rd.TextureIsFormatSupportedForUsage(
                RenderingDevice.DataFormat.D24UnormS8Uint,
                RenderingDevice.TextureUsageBits.DepthStencilAttachmentBit)
                ? RenderingDevice.DataFormat.D24UnormS8Uint
                : RenderingDevice.DataFormat.D32SfloatS8Uint;

            vertexLayoutCache = new GodotVertexLayoutCache();
            psoCache = new GodotPsoCache(rd);
            uniformSetCache = new GodotUniformSetCache(rd);
            mipmapGenerator = new GodotMipmapGenerator(rd);
            commandBuffer = new FrameCommandBuffer(rd);

            createStaticIndexBuffers();
            createFallbackWhiteTexture();

            var initialSize = graphicsSurface.GetDrawableSize();
            ensureBackbufferSize(Math.Max(1, initialSize.Width), Math.Max(1, initialSize.Height));

            osu.Framework.Logging.Logger.Log($"GodotRenderer initialized on '{rd.GetDeviceName()}' ({rd.GetDeviceVendorName()}), MaxTextureSize={MaxTextureSize}, DepthStencil={preferredDepthStencilFormat}");
        }

        protected internal override void BeginFrame(OsuVector2 windowSize)
        {
            int targetW = Math.Max(1, (int)Math.Round(windowSize.X));
            int targetH = Math.Max(1, (int)Math.Round(windowSize.Y));

            ensureBackbufferSize(targetW, targetH);

            commandBuffer.BeginFrame();
            stagingTextureUsedCounts.Clear();
            System.Array.Clear(activeTextureUnits, 0, activeTextureUnits.Length);
            activeUniformBuffers.Clear();
            activeFrameBuffer = null;
            activeShader = null;
            activeBlendMask = BlendingMask.All;

            base.BeginFrame(new OsuVector2(targetW, targetH));
            SetBlendMask(BlendingMask.All);
        }

        protected internal override void FinishFrame()
        {
            base.FinishFrame();

            RenderTargetDescriptor backbufferTarget = getBackbufferDescriptor();

            // Under Single-Safe thread model, CallOnRenderThread executes synchronously during _Process,
            // writing directly into Texture2Drd before Godot's RenderingServer::draw() composites the swapchain in the same frame!
            commandBuffer.Flush(this, vertexLayoutCache, psoCache, uniformSetCache, backbufferTarget);

            if (retiredRidsAfterFlush.Count > 0)
            {
                foreach (Rid rid in retiredRidsAfterFlush)
                {
                    if (rid.IsValid)
                    {
                        UnregisterOwnedRid(rid);
                        uniformSetCache.InvalidateResource(rid);
                        rd.FreeRid(rid);
                    }
                }

                retiredRidsAfterFlush.Clear();
            }
        }

        protected internal override void SwapBuffers()
        {
            // Godot owns the OS swapchain presentation via Texture2Drd at the end of Main::iteration().
        }

        protected internal override void WaitUntilIdle()
        {
        }

        protected internal override void WaitUntilNextFrameReady()
        {
        }

        protected internal override void MakeCurrent()
        {
        }

        protected internal override void ClearCurrent()
        {
        }

        #region Command Recording Hooks

        protected override void ClearImplementation(ClearInfo clearInfo)
            => commandBuffer.RecordClear(clearInfo);

        protected override void SetBlendImplementation(BlendingParameters blendingParameters)
        {
            // Sampled directly from CurrentBlendingParameters when recording Draw.
        }

        protected override void SetBlendMaskImplementation(BlendingMask blendingMask)
        {
            activeBlendMask = blendingMask;
        }

        protected override void SetViewportImplementation(RectangleI viewport)
            => commandBuffer.RecordSetViewport(viewport);

        protected override void SetScissorImplementation(RectangleI scissor)
            => commandBuffer.RecordSetScissor(ScissorState, scissor);

        protected override void SetScissorStateImplementation(bool enabled)
            => commandBuffer.RecordSetScissor(enabled, Scissor.Intersect(Viewport));

        protected override void SetDepthInfoImplementation(DepthInfo depthInfo)
        {
        }

        protected override void SetStencilInfoImplementation(StencilInfo stencilInfo)
        {
        }

        protected override void SetShaderImplementation(IShader shader)
        {
            activeShader = shader as GodotShader;
        }

        protected override void SetUniformImplementation<T>(IUniformWithValue<T> uniform)
        {
            // All osu!framework GLSL 450 shaders bind uniform blocks (UBOs), matching VeldridRenderer / DeferredRenderer.
        }

        protected override void SetUniformBufferImplementation(string blockName, IUniformBuffer buffer)
        {
            if (buffer is IGodotBufferResource godotBuffer)
                activeUniformBuffers[blockName] = godotBuffer;
        }

        protected override bool SetTextureImplementation(INativeTexture? texture, int unit)
        {
            if (unit < 0 || unit >= activeTextureUnits.Length)
                return false;

            if (texture == null)
            {
                activeTextureUnits[unit] = default;
                return true;
            }

            if (texture is not IGodotNativeTexture godotTex)
                return false;

            var slots = godotTex.GetResourceSlots();
            if (slots.Count == 0)
            {
                // Texture hasn't completed upload yet; bind 1x1 white fallback so draws don't fault.
                activeTextureUnits[unit] = new GodotTextureSlot(fallbackWhiteTextureRid, GetOrCreateSampler(TextureFilteringMode.Linear, 0f, 0f));
                return true;
            }

            for (int i = 0; i < slots.Count && (unit + i) < activeTextureUnits.Length; i++)
                activeTextureUnits[unit + i] = slots[i];

            return true;
        }

        protected override void SetFrameBufferImplementation(IFrameBuffer? frameBuffer)
        {
            activeFrameBuffer = frameBuffer as GodotFrameBuffer;
            RenderTargetDescriptor desc = activeFrameBuffer != null
                ? activeFrameBuffer.GetTargetDescriptor()
                : getBackbufferDescriptor();

            commandBuffer.RecordSetTarget(desc);
        }

        protected override void DeleteFrameBufferImplementation(IFrameBuffer frameBuffer)
        {
            if (frameBuffer is GodotFrameBuffer gfb)
                gfb.DeleteResources();
        }

        internal void StagePendingBatchVertices(Type vertexType, uint stride, GodotIndexLayout layout, ReadOnlySpan<byte> vertexBytes, int vertexCount)
        {
            stagedVertexType = vertexType;
            stagedVertexStride = stride;
            stagedIndexLayout = layout;
            stagedVertexByteOffset = commandBuffer.AppendVertices(vertexBytes, stride);
            stagedVertexCount = vertexCount;
        }

        public override void DrawVerticesImplementation(PrimitiveTopology topology, int vertexStart, int verticesCount)
        {
            if (activeShader == null || stagedVertexType == null || stagedVertexCount <= 0)
                return;

            activeShader.EnsureShaderInitialised();
            if (!activeShader.IsLoaded)
                return;

            int indexCount = stagedIndexLayout == GodotIndexLayout.Quad
                ? (stagedVertexCount / IRenderer.VERTICES_PER_QUAD) * IRenderer.INDICES_PER_QUAD
                : stagedVertexCount;

            if (indexCount <= 0)
                return;

            // Collect active uniform/storage buffer bindings required by activeShader.
            Span<BoundBufferSetEntry> bufEntries = stackalloc BoundBufferSetEntry[Math.Min(16, activeShader.UniformBufferLayouts.Count)];
            int bufCount = 0;

            foreach (var (blockName, layout) in activeShader.UniformBufferLayouts)
            {
                if (!activeUniformBuffers.TryGetValue(blockName, out var bufResource))
                    continue;

                Rid gpuBufRid = bufResource.ResolveGpuBuffer(commandBuffer);
                if (gpuBufRid.IsValid && bufCount < bufEntries.Length)
                    bufEntries[bufCount++] = new BoundBufferSetEntry(layout.SetIndex, layout.Binding, gpuBufRid, layout.IsStorageBuffer);
            }

            // Collect active texture + sampler bindings required by activeShader.
            Span<BoundTextureSetEntry> texEntries = stackalloc BoundTextureSetEntry[Math.Min(16, activeShader.TextureLayouts.Count)];
            int texCount = 0;
            Rid defaultSampler = GetOrCreateSampler(TextureFilteringMode.Linear, 0f, 0f);

            for (int u = 0; u < activeShader.TextureLayouts.Count && texCount < texEntries.Length; u++)
            {
                var texLayout = activeShader.TextureLayouts[u];
                GodotTextureSlot slot = u < activeTextureUnits.Length ? activeTextureUnits[u] : default;
                Rid texRid = slot.TextureRid.IsValid ? slot.TextureRid : fallbackWhiteTextureRid;
                Rid sampRid = slot.SamplerRid.IsValid ? slot.SamplerRid : defaultSampler;

                texEntries[texCount++] = new BoundTextureSetEntry(
                    texLayout.SetIndex,
                    texLayout.TextureBinding,
                    texRid,
                    texLayout.SamplerBinding,
                    sampRid);
            }

            commandBuffer.RecordDraw(
                activeShader,
                stagedVertexType,
                stagedVertexStride,
                stagedVertexByteOffset,
                stagedVertexCount,
                stagedIndexLayout,
                indexCount,
                topology,
                CurrentBlendingParameters,
                activeBlendMask,
                CurrentDepthInfo,
                CurrentStencilInfo,
                bufEntries.Slice(0, bufCount),
                texEntries.Slice(0, texCount));

            stagedVertexType = null;
            stagedVertexCount = 0;
        }

        #endregion

        #region Resource Factories

        public override IFrameBuffer CreateFrameBuffer(
            TexturePixelFormat textureFormat = TexturePixelFormat.R8G8B8A8Float,
            RenderBufferFormat[]? renderBufferFormats = null,
            TextureFilteringMode filteringMode = TextureFilteringMode.Linear)
            => new GodotFrameBuffer(this, textureFormat, renderBufferFormats, filteringMode);

        protected override IShaderPart CreateShaderPart(IShaderStore store, string name, byte[]? rawData, ShaderPartType partType)
            => new GodotShaderPart(store, rawData, partType, useStructuredBuffers: true);

        protected override IShader CreateShader(string name, IShaderPart[] parts, ShaderCompilationStore compilationStore)
        {
            var godotParts = new GodotShaderPart[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                godotParts[i] = (GodotShaderPart)parts[i];

            return new GodotShader(this, name, godotParts, compilationStore);
        }

        protected override IVertexBatch<TVertex> CreateLinearBatch<TVertex>(int size, int maxBuffers, PrimitiveTopology topology)
            => new GodotVertexBatch<TVertex>(this, size, topology, GodotIndexLayout.Linear);

        protected override IVertexBatch<TVertex> CreateQuadBatch<TVertex>(int size, int maxBuffers)
            => new GodotVertexBatch<TVertex>(this, size, PrimitiveTopology.Triangles, GodotIndexLayout.Quad);

        protected override IUniformBuffer<TData> CreateUniformBuffer<TData>()
            => new GodotUniformBuffer<TData>();

        protected override IShaderStorageBufferObject<TData> CreateShaderStorageBufferObject<TData>(int uboSize, int ssboSize)
            => new GodotShaderStorageBufferObject<TData>(this, ssboSize);

        protected override INativeTexture CreateNativeTexture(
            int width,
            int height,
            bool manualMipmaps = false,
            TextureFilteringMode filteringMode = TextureFilteringMode.Linear,
            Color4? initialisationColour = null)
            => new GodotNativeTexture(this, width, height, TexturePixelFormat.R8G8B8A8Float, manualMipmaps, filteringMode, initialisationColour);

        protected override INativeTexture CreateNativeVideoTexture(int width, int height)
            => new GodotVideoTexture(this, width, height);

        protected internal override Image<Rgba32> TakeScreenshot()
        {
            if (!backbufferColorRid.IsValid)
                return new Image<Rgba32>(1, 1);

            byte[] bytes = rd.TextureGetData(backbufferColorRid, 0);
            return SixLabors.ImageSharp.Image.LoadPixelData<Rgba32>(bytes, backbufferWidth, backbufferHeight);
        }

        protected internal override Image<Rgba32>? ExtractFrameBufferData(IFrameBuffer frameBuffer)
        {
            if (frameBuffer is not GodotFrameBuffer gfb)
                return null;

            var desc = gfb.GetTargetDescriptor();
            if (!desc.ColorTextureRid.IsValid)
                return null;

            byte[] bytes = rd.TextureGetData(desc.ColorTextureRid, 0);
            if (bytes.Length < desc.Width * desc.Height * 4)
                return null;

            return SixLabors.ImageSharp.Image.LoadPixelData<Rgba32>(bytes, desc.Width, desc.Height);
        }

        #endregion

        #region Internal Helpers for Godot Backend Types

        internal void SetActiveBatchForGodot(IVertexBatch batch) => SetActiveBatch(batch);

        internal void EnqueueTextureUploadForGodot(INativeTexture texture) => EnqueueTextureUpload(texture);

        internal OsuTexture CreateTextureForGodot(INativeTexture nativeTexture) => CreateTexture(nativeTexture);

        internal bool IsFrameBufferCurrentlyBound(GodotFrameBuffer fb) => FrameBuffer == fb;

        internal void NotifyBoundFrameBufferResized(GodotFrameBuffer fb)
        {
            if (activeFrameBuffer == fb)
                commandBuffer.RecordSetTarget(fb.GetTargetDescriptor());
        }

        internal void RetireFrameBufferAttachmentsAfterFrame(Rid oldColor, Rid oldDepth)
        {
            if (oldColor.IsValid)
                retiredRidsAfterFlush.Add(oldColor);
            if (oldDepth.IsValid)
                retiredRidsAfterFlush.Add(oldDepth);
        }

        internal void RegisterOwnedRid(Rid rid)
        {
            if (rid.IsValid)
                trackedOwnedRids.Add(rid);
        }

        internal void UnregisterOwnedRid(Rid rid)
        {
            if (rid.IsValid)
                trackedOwnedRids.Remove(rid);
        }

        internal void NotifyTextureDisposed(Rid textureRid)
        {
            UnregisterOwnedRid(textureRid);
            uniformSetCache?.InvalidateResource(textureRid);
        }

        internal void NotifyBufferDisposed(Rid bufferRid)
        {
            UnregisterOwnedRid(bufferRid);
            uniformSetCache?.InvalidateResource(bufferRid);
        }

        internal void NotifyShaderDisposed(Rid shaderRid)
        {
            UnregisterOwnedRid(shaderRid);
            uniformSetCache?.InvalidateResource(shaderRid);
            psoCache?.InvalidateShader(shaderRid);
        }

        internal Rid GetOrCreateSampler(TextureFilteringMode filter, float minLod, float maxLod)
        {
            int minKey = (int)Math.Round(minLod * 10f);
            int maxKey = (int)Math.Round(maxLod * 10f);
            var key = (filter, minKey, maxKey);

            if (samplerCache.TryGetValue(key, out Rid existing) && existing.IsValid)
                return existing;

            var gdFilter = filter == TextureFilteringMode.Nearest
                ? RenderingDevice.SamplerFilter.Nearest
                : RenderingDevice.SamplerFilter.Linear;

            Rid sampler = rd.SamplerCreate(new RDSamplerState
            {
                MinFilter = gdFilter,
                MagFilter = gdFilter,
                MipFilter = gdFilter,
                RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
                RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
                RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge,
                MinLod = Math.Max(0f, minLod),
                MaxLod = Math.Max(minLod, maxLod)
            });

            samplerCache[key] = sampler;
            return sampler;
        }

        internal Rid GetOrCreateIndexArray(GodotIndexLayout layout, int indexCount)
        {
            var key = (layout, indexCount);
            if (indexArrayCache.TryGetValue(key, out Rid existing) && existing.IsValid)
                return existing;

            Rid ibRid = layout == GodotIndexLayout.Quad ? quadIndexBufferRid : linearIndexBufferRid;
            Rid arrayRid = rd.IndexArrayCreate(ibRid, indexOffset: 0, indexCount: (uint)indexCount);
            indexArrayCache[key] = arrayRid;
            return arrayRid;
        }

        internal void CopyPixelsToTextureRegion(Rid dstTextureRid, RenderingDevice.DataFormat format, int mipLevel, RectangleI bounds, ReadOnlySpan<byte> pixelBytes)
        {
            int stageW = Math.Max(16, FrameCommandBuffer.NextPowerOfTwo(bounds.Width));
            int stageH = Math.Max(16, FrameCommandBuffer.NextPowerOfTwo(bounds.Height));
            var poolKey = (format, stageW, stageH);

            if (!stagingTexturePool.TryGetValue(poolKey, out var list))
            {
                list = new List<Rid>();
                stagingTexturePool[poolKey] = list;
            }

            int used = stagingTextureUsedCounts.GetValueOrDefault(poolKey);
            stagingTextureUsedCounts[poolKey] = used + 1;

            Rid stagingRid;
            if (used < list.Count && list[used].IsValid)
            {
                stagingRid = list[used];
            }
            else
            {
                var fmt = new RDTextureFormat
                {
                    Format = format,
                    Width = (uint)stageW,
                    Height = (uint)stageH,
                    Depth = 1,
                    ArrayLayers = 1,
                    Mipmaps = 1,
                    TextureType = RenderingDevice.TextureType.Type2D,
                    Samples = RenderingDevice.TextureSamples.Samples1,
                    UsageBits = RenderingDevice.TextureUsageBits.CanUpdateBit | RenderingDevice.TextureUsageBits.CanCopyFromBit
                };

                stagingRid = rd.TextureCreate(fmt, new RDTextureView(), new Array<byte[]>());
                if (used < list.Count)
                    list[used] = stagingRid;
                else
                    list.Add(stagingRid);
            }

            int bpp = format switch
            {
                RenderingDevice.DataFormat.R8Unorm => 1,
                RenderingDevice.DataFormat.R16Sfloat => 2,
                _ => 4
            };

            if (stageW == bounds.Width && stageH == bounds.Height)
            {
                rd.TextureUpdate(stagingRid, 0, pixelBytes);
            }
            else
            {
                byte[] padded = new byte[stageW * stageH * bpp];
                int srcRowBytes = bounds.Width * bpp;
                int dstRowBytes = stageW * bpp;
                for (int y = 0; y < bounds.Height; y++)
                    pixelBytes.Slice(y * srcRowBytes, srcRowBytes).CopyTo(padded.AsSpan(y * dstRowBytes, srcRowBytes));

                rd.TextureUpdate(stagingRid, 0, padded);
            }

            rd.TextureCopy(
                stagingRid,
                dstTextureRid,
                GodotVector3.Zero,
                new GodotVector3(bounds.X, bounds.Y, 0),
                new GodotVector3(bounds.Width, bounds.Height, 1),
                srcMipmap: 0,
                dstMipmap: (uint)mipLevel,
                srcLayer: 0,
                dstLayer: 0);
        }

        internal RenderingDevice.DataFormat ResolveDepthStencilFormat(RenderBufferFormat format, out bool hasDepth, out bool hasStencil)
        {
            switch (format)
            {
                case RenderBufferFormat.D16:
                    hasDepth = true;
                    hasStencil = false;
                    return RenderingDevice.DataFormat.D16Unorm;

                case RenderBufferFormat.D32:
                    hasDepth = true;
                    hasStencil = false;
                    return RenderingDevice.DataFormat.D32Sfloat;

                case RenderBufferFormat.D24S8:
                    hasDepth = true;
                    hasStencil = true;
                    return preferredDepthStencilFormat;

                case RenderBufferFormat.D32S8:
                    hasDepth = true;
                    hasStencil = true;
                    return rd.TextureIsFormatSupportedForUsage(RenderingDevice.DataFormat.D32SfloatS8Uint, RenderingDevice.TextureUsageBits.DepthStencilAttachmentBit)
                        ? RenderingDevice.DataFormat.D32SfloatS8Uint
                        : preferredDepthStencilFormat;

                default:
                    hasDepth = true;
                    hasStencil = false;
                    return RenderingDevice.DataFormat.D16Unorm;
            }
        }

        public void SetNativeShaderCacheStorage(Storage cacheRoot)
        {
            string apiDriver = RenderingServer.GetCurrentRenderingDriverName() ?? "rd";
            string apiVer = RenderingServer.GetVideoAdapterApiVersion() ?? "0";
            string device = rd != null ? rd.GetDeviceName() : "gpu";
            string driverTag = $"{apiDriver}_{apiVer}_{device}".Replace(' ', '_');
            foreach (char invalid in Path.GetInvalidFileNameChars())
                driverTag = driverTag.Replace(invalid, '_');

            nativeShaderCacheStorage = cacheRoot.GetStorageForDirectory($"godot_rd_shaders_{driverTag}");
        }

        internal bool TryLoadNativeShaderBinary(string key, out byte[]? binary)
        {
            binary = null;
            if (nativeShaderCacheStorage == null || !nativeShaderCacheStorage.Exists(key))
                return false;

            try
            {
                using Stream s = nativeShaderCacheStorage.GetStream(key);
                if (s == null)
                    return false;

                using var ms = new MemoryStream();
                s.CopyTo(ms);
                binary = ms.ToArray();
                return binary.Length > 0;
            }
            catch
            {
                return false;
            }
        }

        internal void SaveNativeShaderBinary(string key, byte[] binary)
        {
            if (nativeShaderCacheStorage == null || binary.Length == 0)
                return;

            try
            {
                using Stream s = nativeShaderCacheStorage.CreateFileSafely(key);
                s.Write(binary, 0, binary.Length);
            }
            catch
            {
            }
        }

        #endregion

        #region Backbuffer, Static Buffers & Teardown

        private RenderTargetDescriptor getBackbufferDescriptor()
            => new RenderTargetDescriptor(
                backbufferFramebufferRid,
                backbufferFormatId,
                backbufferColorRid,
                backbufferWidth,
                backbufferHeight,
                HasDepth: true,
                HasStencil: true);

        private void ensureBackbufferSize(int width, int height)
        {
            if (backbufferFramebufferRid.IsValid && backbufferWidth == width && backbufferHeight == height)
                return;

            Rid oldColor = backbufferColorRid;
            Rid oldDs = backbufferDepthStencilRid;

            var colorFmt = new RDTextureFormat
            {
                Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
                Width = (uint)width,
                Height = (uint)height,
                Depth = 1,
                ArrayLayers = 1,
                Mipmaps = 1,
                TextureType = RenderingDevice.TextureType.Type2D,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
                            | RenderingDevice.TextureUsageBits.ColorAttachmentBit
                            | RenderingDevice.TextureUsageBits.CanCopyFromBit
                            | RenderingDevice.TextureUsageBits.CanCopyToBit
            };

            byte[] blackClear = new byte[width * height * 4];
            for (int i = 3; i < blackClear.Length; i += 4)
                blackClear[i] = 255;

            backbufferColorRid = rd.TextureCreate(colorFmt, new RDTextureView(), new Array<byte[]> { blackClear });

            var dsFmt = new RDTextureFormat
            {
                Format = preferredDepthStencilFormat,
                Width = (uint)width,
                Height = (uint)height,
                Depth = 1,
                ArrayLayers = 1,
                Mipmaps = 1,
                TextureType = RenderingDevice.TextureType.Type2D,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.DepthStencilAttachmentBit
            };

            backbufferDepthStencilRid = rd.TextureCreate(dsFmt, new RDTextureView(), new Array<byte[]>());
            backbufferFramebufferRid = rd.FramebufferCreate(new Array<Rid> { backbufferColorRid, backbufferDepthStencilRid });
            backbufferFormatId = rd.FramebufferGetFormat(backbufferFramebufferRid);
            backbufferWidth = width;
            backbufferHeight = height;

            // Point Godot's Texture2Drd at the new faux backbuffer color attachment BEFORE freeing old attachments!
            presentationTexture.TextureRdRid = backbufferColorRid;

            if (oldColor.IsValid)
            {
                uniformSetCache.InvalidateResource(oldColor);
                rd.FreeRid(oldColor);
            }

            if (oldDs.IsValid)
                rd.FreeRid(oldDs);
        }

        private void createStaticIndexBuffers()
        {
            // Quad indices matching VeldridIndexBuffer (0, 1, 3, 2, 3, 1) up to MAX_QUADS (10,922 quads = 65,532 indices).
            int totalQuadIndices = IRenderer.MAX_QUADS * IRenderer.INDICES_PER_QUAD;
            ushort[] quadIndices = new ushort[totalQuadIndices];
            for (int q = 0, v = 0, idx = 0; q < IRenderer.MAX_QUADS; q++, v += 4, idx += 6)
            {
                quadIndices[idx + 0] = (ushort)v;
                quadIndices[idx + 1] = (ushort)(v + 1);
                quadIndices[idx + 2] = (ushort)(v + 3);
                quadIndices[idx + 3] = (ushort)(v + 2);
                quadIndices[idx + 4] = (ushort)(v + 3);
                quadIndices[idx + 5] = (ushort)(v + 1);
            }

            byte[] quadBytes = MemoryMarshal.AsBytes(quadIndices.AsSpan()).ToArray();
            quadIndexBufferRid = rd.IndexBufferCreate((uint)totalQuadIndices, RenderingDevice.IndexBufferFormat.Uint16, quadBytes);

            // Linear indices 0..65534
            int totalLinearIndices = ushort.MaxValue;
            ushort[] linearIndices = new ushort[totalLinearIndices];
            for (int i = 0; i < totalLinearIndices; i++)
                linearIndices[i] = (ushort)i;

            byte[] linearBytes = MemoryMarshal.AsBytes(linearIndices.AsSpan()).ToArray();
            linearIndexBufferRid = rd.IndexBufferCreate((uint)totalLinearIndices, RenderingDevice.IndexBufferFormat.Uint16, linearBytes);
        }

        private void createFallbackWhiteTexture()
        {
            var fmt = new RDTextureFormat
            {
                Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
                Width = 1,
                Height = 1,
                Depth = 1,
                ArrayLayers = 1,
                Mipmaps = 1,
                TextureType = RenderingDevice.TextureType.Type2D,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
            };

            fallbackWhiteTextureRid = rd.TextureCreate(fmt, new RDTextureView(), new Array<byte[]> { new byte[] { 255, 255, 255, 255 } });
        }

        internal void DisposeGpuResources()
        {
            if (gpuResourcesDisposed || rd == null)
                return;

            gpuResourcesDisposed = true;
            presentationTexture.TextureRdRid = default;

            uniformSetCache?.Dispose();
            psoCache?.Dispose();
            mipmapGenerator?.Dispose();
            commandBuffer?.Dispose();

            foreach (var (_, arrRid) in indexArrayCache)
            {
                if (arrRid.IsValid)
                    rd.FreeRid(arrRid);
            }

            indexArrayCache.Clear();

            if (quadIndexBufferRid.IsValid) rd.FreeRid(quadIndexBufferRid);
            if (linearIndexBufferRid.IsValid) rd.FreeRid(linearIndexBufferRid);
            if (fallbackWhiteTextureRid.IsValid) rd.FreeRid(fallbackWhiteTextureRid);
            if (backbufferColorRid.IsValid) rd.FreeRid(backbufferColorRid);
            if (backbufferDepthStencilRid.IsValid) rd.FreeRid(backbufferDepthStencilRid);

            foreach (var (_, samp) in samplerCache)
            {
                if (samp.IsValid)
                    rd.FreeRid(samp);
            }

            samplerCache.Clear();

            foreach (var (_, list) in stagingTexturePool)
            {
                foreach (Rid stg in list)
                {
                    if (stg.IsValid)
                        rd.FreeRid(stg);
                }
            }

            stagingTexturePool.Clear();
            stagingTextureUsedCounts.Clear();

            foreach (Rid rid in retiredRidsAfterFlush)
            {
                if (rid.IsValid)
                    rd.FreeRid(rid);
            }

            retiredRidsAfterFlush.Clear();

            foreach (Rid rid in trackedOwnedRids)
            {
                if (rid.IsValid)
                    rd.FreeRid(rid);
            }

            trackedOwnedRids.Clear();
        }

        #endregion
    }
}
