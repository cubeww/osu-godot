// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Godot;
using Godot.Collections;
using osu.Framework.Development;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Textures;
using osu.Framework.Platform;
using osuTK.Graphics;
using SixLabors.ImageSharp.PixelFormats;

namespace osu.Framework.Godot.Graphics.Textures
{
    internal readonly record struct GodotTextureSlot(Rid TextureRid, Rid SamplerRid);

    internal interface IGodotNativeTexture : INativeTexture
    {
        IReadOnlyList<GodotTextureSlot> GetResourceSlots();
    }

    internal class GodotNativeTexture : IGodotNativeTexture
    {
        protected readonly GodotRenderer Renderer;

        private readonly Queue<ITextureUpload> uploadQueue = new Queue<ITextureUpload>();
        private readonly GodotTextureSlot[] singleSlot = new GodotTextureSlot[1];

        private readonly TextureFilteringMode filteringMode;
        private readonly TexturePixelFormat pixelFormat;
        private readonly bool manualMipmaps;
        private readonly bool isRenderTarget;
        private readonly Color4? initialisationColour;

        private NativeMemoryTracker.NativeMemoryLease? memoryLease;
        private Rid textureRid;
        private Rid samplerRid;
        private int allocatedWidth;
        private int allocatedHeight;
        private int allocatedMipLevels = 1;
        private int maximumUploadedLod;
        private int? mipLevel;
        private bool isDisposed;

        public GodotNativeTexture(
            GodotRenderer renderer,
            int width,
            int height,
            TexturePixelFormat textureFormat = TexturePixelFormat.R8G8B8A8Float,
            bool manualMipmaps = false,
            TextureFilteringMode filteringMode = TextureFilteringMode.Linear,
            Color4? initialisationColour = null,
            bool isRenderTarget = false)
        {
            Renderer = renderer;
            Width = Math.Max(1, width);
            Height = Math.Max(1, height);
            pixelFormat = textureFormat;
            this.manualMipmaps = manualMipmaps;
            this.filteringMode = filteringMode;
            this.initialisationColour = initialisationColour;
            this.isRenderTarget = isRenderTarget;

            if (isRenderTarget)
                BypassTextureUploadQueueing = true;
        }

        IRenderer INativeTexture.Renderer => Renderer;
        TextureFilteringMode INativeTexture.FilteringMode => filteringMode;
        TexturePixelFormat INativeTexture.PixelFormat => pixelFormat;

        public string Identifier => Available && textureRid.IsValid ? $"RDTexture#{textureRid.Id}" : "-";

        public int MaxSize => Renderer.MaxTextureSize;

        public virtual int Width { get; set; }

        public virtual int Height { get; set; }

        public bool Available { get; private set; } = true;

        public ulong TotalBindCount { get; set; }

        public bool BypassTextureUploadQueueing { get; set; }

        public Rid TextureRid => textureRid;

        public int? MipLevel
        {
            get => mipLevel;
            set
            {
                if (mipLevel == value)
                    return;

                mipLevel = value;
                updateSampler();
            }
        }

        public virtual int GetByteSize() => Width * Height * GetBytesPerPixel(pixelFormat);

        public virtual IReadOnlyList<GodotTextureSlot> GetResourceSlots()
        {
            if (!textureRid.IsValid)
                return System.Array.Empty<GodotTextureSlot>();

            singleSlot[0] = new GodotTextureSlot(textureRid, samplerRid);
            return singleSlot;
        }

        public void FlushUploads()
        {
            lock (uploadQueue)
            {
                while (uploadQueue.TryDequeue(out var upload))
                    upload.Dispose();
            }
        }

        public void SetData(ITextureUpload upload)
        {
            lock (uploadQueue)
            {
                bool requireEnqueue = uploadQueue.Count == 0;
                uploadQueue.Enqueue(upload);

                if (requireEnqueue && !BypassTextureUploadQueueing)
                    Renderer.EnqueueTextureUploadForGodot(this);
            }
        }

        public bool UploadComplete
        {
            get
            {
                lock (uploadQueue)
                    return uploadQueue.Count == 0;
            }
        }

        protected virtual bool AllocateBaseTextureOnUpload => true;

        public virtual bool Upload()
        {
            if (!Available)
                return false;

            ThreadSafety.EnsureDrawThread();

            bool uploadedAny = false;
            bool dirtyMips = false;

            while (tryDequeueUpload(out ITextureUpload? upload))
            {
                using (upload)
                {
                    if (AllocateBaseTextureOnUpload)
                        ensureTextureAllocated();

                    PerformUpload(upload, ref dirtyMips);
                    uploadedAny = true;
                }
            }

            // Render targets may call Upload() simply to materialize the backing RD texture.
            if (isRenderTarget && !textureRid.IsValid)
            {
                ensureTextureAllocated();
                uploadedAny = true;
            }

            if (dirtyMips && !manualMipmaps && allocatedMipLevels > 1)
                Renderer.MipmapGenerator.GenerateMipmaps(textureRid, allocatedWidth, allocatedHeight, allocatedMipLevels);

            return uploadedAny;
        }

        internal void EnsureAllocatedForRenderTarget()
        {
            ensureTextureAllocated();
        }

        /// <summary>
        /// Detaches the current <see cref="TextureRid"/> without immediately freeing it when a <see cref="Buffers.GodotFrameBuffer"/>
        /// resizes mid-frame and schedules deferred cleanup of the previous attachment RID.
        /// </summary>
        internal Rid DetachTextureRidForResize()
        {
            Rid old = textureRid;
            textureRid = default;
            allocatedWidth = 0;
            allocatedHeight = 0;
            return old;
        }

        private void ensureTextureAllocated()
        {
            int targetW = Math.Max(1, Width);
            int targetH = Math.Max(1, Height);

            if (textureRid.IsValid && allocatedWidth == targetW && allocatedHeight == targetH)
                return;

            if (textureRid.IsValid)
            {
                Renderer.NotifyTextureDisposed(textureRid);
                Renderer.Device.FreeRid(textureRid);
                textureRid = default;
            }

            int maxDim = Math.Max(targetW, targetH);
            int maxPossibleMips = 1 + (int)Math.Floor(Math.Log2(maxDim));
            allocatedMipLevels = (manualMipmaps || isRenderTarget)
                ? 1
                : Math.Clamp(maxPossibleMips, 1, IRenderer.MAX_MIPMAP_LEVELS + 1);

            var usage = RenderingDevice.TextureUsageBits.SamplingBit
                        | RenderingDevice.TextureUsageBits.CanUpdateBit
                        | RenderingDevice.TextureUsageBits.CanCopyToBit
                        | RenderingDevice.TextureUsageBits.CanCopyFromBit;

            if (isRenderTarget || allocatedMipLevels > 1)
                usage |= RenderingDevice.TextureUsageBits.ColorAttachmentBit;

            var format = new RDTextureFormat
            {
                Format = MapDataFormat(pixelFormat),
                Width = (uint)targetW,
                Height = (uint)targetH,
                Depth = 1,
                ArrayLayers = 1,
                Mipmaps = (uint)allocatedMipLevels,
                TextureType = RenderingDevice.TextureType.Type2D,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = usage
            };

            var initialData = new Array<byte[]>();
            if (initialisationColour is Color4 initCol && pixelFormat == TexturePixelFormat.R8G8B8A8Float)
            {
                byte[] packedMipChain = buildInitializedRgbaBuffer(targetW, targetH, allocatedMipLevels, initCol);
                initialData.Add(packedMipChain);
            }

            textureRid = Renderer.Device.TextureCreate(format, new RDTextureView(), initialData);
            if (!textureRid.IsValid)
                throw new InvalidOperationException($"Failed to allocate Godot RD texture ({targetW}x{targetH}, {pixelFormat}).");

            Renderer.RegisterOwnedRid(textureRid);

            allocatedWidth = targetW;
            allocatedHeight = targetH;

            memoryLease?.Dispose();
            memoryLease = NativeMemoryTracker.AddMemory(this, GetByteSize());

            updateSampler();
        }

        protected virtual void PerformUpload(ITextureUpload upload, ref bool dirtyMips)
        {
            if (upload.Data.IsEmpty)
                return;

            RectangleI bounds = upload.Bounds;
            if (bounds.IsEmpty)
                bounds = new RectangleI(0, 0, allocatedWidth, allocatedHeight);

            int level = Math.Max(0, upload.Level);
            if (level >= allocatedMipLevels)
                return;

            maximumUploadedLod = Math.Max(maximumUploadedLod, level);

            int mipW = Math.Max(1, allocatedWidth >> level);
            int mipH = Math.Max(1, allocatedHeight >> level);
            bounds = bounds.Intersect(new RectangleI(0, 0, mipW, mipH));
            if (bounds.Width <= 0 || bounds.Height <= 0)
                return;

            ReadOnlySpan<byte> srcBytes = convertUploadBytes(upload.Data, bounds.Width * bounds.Height, pixelFormat);

            // Fast path: full single-mip texture update directly via TextureUpdate.
            if (allocatedMipLevels == 1 && level == 0 && bounds.X == 0 && bounds.Y == 0 && bounds.Width == allocatedWidth && bounds.Height == allocatedHeight)
            {
                Renderer.Device.TextureUpdate(textureRid, 0, srcBytes);
            }
            else
            {
                // Sub-rectangle or multi-mip upload: upload to staging RD texture and GPU-copy into target mip slice.
                Renderer.CopyPixelsToTextureRegion(textureRid, MapDataFormat(pixelFormat), level, bounds, srcBytes);
                if (level == 0)
                    dirtyMips = true;
            }

            updateSampler();
        }

        private void updateSampler()
        {
            float minLod = mipLevel ?? 0f;
            float maxLod = mipLevel ?? (manualMipmaps ? maximumUploadedLod : Math.Max(0, allocatedMipLevels - 1));
            samplerRid = Renderer.GetOrCreateSampler(filteringMode, minLod, maxLod);
        }

        private bool tryDequeueUpload([NotNullWhen(true)] out ITextureUpload? upload)
        {
            lock (uploadQueue)
            {
                if (uploadQueue.Count == 0)
                {
                    upload = null;
                    return false;
                }

                upload = uploadQueue.Dequeue();
                return true;
            }
        }

        private static ReadOnlySpan<byte> convertUploadBytes(ReadOnlySpan<Rgba32> rgba, int pixelCount, TexturePixelFormat format)
        {
            int count = Math.Min(rgba.Length, pixelCount);

            switch (format)
            {
                case TexturePixelFormat.R8G8B8A8Float:
                    return MemoryMarshal.AsBytes(rgba.Slice(0, count));

                case TexturePixelFormat.R8Float:
                {
                    byte[] r8 = new byte[pixelCount];
                    for (int i = 0; i < count; i++)
                        r8[i] = rgba[i].R;
                    return r8;
                }

                case TexturePixelFormat.R16Float:
                {
                    Half[] r16 = new Half[pixelCount];
                    for (int i = 0; i < count; i++)
                        r16[i] = (Half)(rgba[i].R / 255f);
                    return MemoryMarshal.AsBytes(r16.AsSpan());
                }

                default:
                    return MemoryMarshal.AsBytes(rgba.Slice(0, count));
            }
        }

        private static byte[] buildInitializedRgbaBuffer(int baseW, int baseH, int mipLevels, Color4 col)
        {
            Rgba32 px = new Rgba32(
                (byte)Math.Clamp((int)Math.Round(col.R * 255f), 0, 255),
                (byte)Math.Clamp((int)Math.Round(col.G * 255f), 0, 255),
                (byte)Math.Clamp((int)Math.Round(col.B * 255f), 0, 255),
                (byte)Math.Clamp((int)Math.Round(col.A * 255f), 0, 255));

            int totalPixels = 0;
            int w = baseW;
            int h = baseH;
            for (int m = 0; m < mipLevels; m++)
            {
                totalPixels += w * h;
                w = Math.Max(1, w >> 1);
                h = Math.Max(1, h >> 1);
            }

            byte[] bytes = new byte[totalPixels * 4];
            if (px.PackedValue != 0)
                MemoryMarshal.Cast<byte, Rgba32>(bytes.AsSpan()).Fill(px);

            return bytes;
        }

        public static RenderingDevice.DataFormat MapDataFormat(TexturePixelFormat format) => format switch
        {
            TexturePixelFormat.R8G8B8A8Float => RenderingDevice.DataFormat.R8G8B8A8Unorm,
            TexturePixelFormat.R16Float => RenderingDevice.DataFormat.R16Sfloat,
            TexturePixelFormat.R8Float => RenderingDevice.DataFormat.R8Unorm,
            _ => RenderingDevice.DataFormat.R8G8B8A8Unorm
        };

        public static int GetBytesPerPixel(TexturePixelFormat format) => format switch
        {
            TexturePixelFormat.R8G8B8A8Float => 4,
            TexturePixelFormat.R16Float => 2,
            TexturePixelFormat.R8Float => 1,
            _ => 4
        };

        ~GodotNativeTexture()
        {
            Dispose(false);
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (isDisposed)
                return;

            isDisposed = true;

            // Keep Available = true until ScheduleDisposal executes on DrawThread after in-flight TripleBuffer<DrawNode>
            // snapshots finish binding/drawing this texture (matching VeldridTexture.Dispose).
            Renderer.ScheduleDisposal(static tex =>
            {
                tex.FlushUploads();
                tex.memoryLease?.Dispose();
                tex.memoryLease = null;

                if (!tex.Renderer.IsGpuDisposed && tex.textureRid.IsValid)
                {
                    tex.Renderer.NotifyTextureDisposed(tex.textureRid);
                    tex.Renderer.Device.FreeRid(tex.textureRid);
                }

                tex.textureRid = default;
                tex.Available = false;
            }, this);
        }
    }
}
