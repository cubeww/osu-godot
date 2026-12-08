// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using Godot;
using Godot.Collections;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Video;
using osu.Framework.Platform;

namespace osu.Framework.Godot.Graphics.Textures
{
    /// <summary>
    /// Three-plane (<c>Y</c>, <c>U</c>, <c>V</c>) <c>R8Unorm</c> texture backing FFmpeg <see cref="VideoTextureUpload"/> frames,
    /// stripping SIMD row-alignment padding (<c>AVFrame-&gt;linesize[i]</c>) before uploading to Godot's <see cref="RenderingDevice"/>.
    /// </summary>
    internal sealed unsafe class GodotVideoTexture : GodotNativeTexture
    {
        private GodotTextureSlot[]? planeSlots;
        private byte[]? stagingBuffer;
        private NativeMemoryTracker.NativeMemoryLease? videoMemoryLease;
        private int totalByteSize;
        private bool videoDisposed;

        public GodotVideoTexture(GodotRenderer renderer, int width, int height)
            : base(renderer, width, height, TexturePixelFormat.R8Float, manualMipmaps: true, TextureFilteringMode.Linear)
        {
        }

        protected override bool AllocateBaseTextureOnUpload => false;

        public override int GetByteSize() => totalByteSize;

        public override IReadOnlyList<GodotTextureSlot> GetResourceSlots()
            => (IReadOnlyList<GodotTextureSlot>?)planeSlots ?? System.Array.Empty<GodotTextureSlot>();

        protected override void PerformUpload(ITextureUpload upload, ref bool dirtyMips)
        {
            if (upload is not VideoTextureUpload videoUpload)
                return;

            ensurePlanesCreated(videoUpload);
            uploadPlanes(videoUpload);
        }

        private void ensurePlanesCreated(VideoTextureUpload videoUpload)
        {
            if (planeSlots != null)
                return;

            planeSlots = new GodotTextureSlot[3];
            Rid sampler = Renderer.GetOrCreateSampler(TextureFilteringMode.Linear, 0f, 0f);
            totalByteSize = 0;

            for (uint i = 0; i < 3; i++)
            {
                int pw = Math.Max(1, videoUpload.GetPlaneWidth(i));
                int ph = Math.Max(1, videoUpload.GetPlaneHeight(i));

                var fmt = new RDTextureFormat
                {
                    Format = RenderingDevice.DataFormat.R8Unorm,
                    Width = (uint)pw,
                    Height = (uint)ph,
                    Depth = 1,
                    ArrayLayers = 1,
                    Mipmaps = 1,
                    TextureType = RenderingDevice.TextureType.Type2D,
                    Samples = RenderingDevice.TextureSamples.Samples1,
                    UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
                                | RenderingDevice.TextureUsageBits.CanUpdateBit
                                | RenderingDevice.TextureUsageBits.CanCopyToBit
                };

                Rid planeRid = Renderer.Device.TextureCreate(fmt, new RDTextureView(), new Array<byte[]>());
                planeSlots[i] = new GodotTextureSlot(planeRid, sampler);
                totalByteSize += pw * ph;
            }

            videoMemoryLease = NativeMemoryTracker.AddMemory(this, totalByteSize);
        }

        private void uploadPlanes(VideoTextureUpload videoUpload)
        {
            if (planeSlots == null || videoUpload.Frame == null)
                return;

            for (uint i = 0; i < 3; i++)
            {
                int pw = videoUpload.GetPlaneWidth(i);
                int ph = videoUpload.GetPlaneHeight(i);
                int stride = videoUpload.Frame->linesize[i];
                byte* srcPtr = videoUpload.Frame->data[i];

                if (srcPtr == null || pw <= 0 || ph <= 0)
                    continue;

                int tightBytes = pw * ph;
                if (stride == pw)
                {
                    Renderer.Device.TextureUpdate(planeSlots[i].TextureRid, 0, new ReadOnlySpan<byte>(srcPtr, tightBytes));
                }
                else
                {
                    if (stagingBuffer == null || stagingBuffer.Length < tightBytes)
                        stagingBuffer = new byte[tightBytes];

                    fixed (byte* dstBase = stagingBuffer)
                    {
                        for (int row = 0; row < ph; row++)
                            Buffer.MemoryCopy(srcPtr + (long)row * stride, dstBase + (long)row * pw, pw, pw);
                    }

                    Renderer.Device.TextureUpdate(planeSlots[i].TextureRid, 0, stagingBuffer.AsSpan(0, tightBytes));
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (!videoDisposed)
            {
                videoDisposed = true;
                Renderer.ScheduleDisposal(static vt =>
                {
                    vt.videoMemoryLease?.Dispose();
                    vt.videoMemoryLease = null;

                    if (vt.planeSlots != null)
                    {
                        if (!vt.Renderer.IsGpuDisposed)
                        {
                            foreach (var slot in vt.planeSlots)
                            {
                                if (slot.TextureRid.IsValid)
                                {
                                    vt.Renderer.NotifyTextureDisposed(slot.TextureRid);
                                    vt.Renderer.Device.FreeRid(slot.TextureRid);
                                }
                            }
                        }

                        vt.planeSlots = null;
                    }
                }, this);
            }

            base.Dispose(disposing);
        }
    }
}
