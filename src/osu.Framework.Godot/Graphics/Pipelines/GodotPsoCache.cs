// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using Godot;
using Godot.Collections;
using osu.Framework.Extensions.EnumExtensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Rendering;
using StencilOp = osu.Framework.Graphics.Rendering.StencilOperation;

namespace osu.Framework.Godot.Graphics.Pipelines
{
    internal readonly record struct GodotPsoKey(
        Rid ShaderRid,
        long FramebufferFormatId,
        long VertexFormatId,
        RenderingDevice.RenderPrimitive Primitive,
        BlendingParameters Blend,
        BlendingMask BlendMask,
        DepthInfo Depth,
        StencilInfo Stencil,
        bool HasDepthAttachment,
        bool HasStencilAttachment);

    /// <summary>
    /// Caches <see cref="RenderingDevice.RenderPipelineCreate"/> RIDs across all combinations of shader,
    /// framebuffer layout, vertex layout, blend state, color write mask, depth test, and stencil test.
    /// </summary>
    internal sealed class GodotPsoCache : IDisposable
    {
        private readonly RenderingDevice rd;
        private readonly System.Collections.Generic.Dictionary<GodotPsoKey, Rid> cache =
            new System.Collections.Generic.Dictionary<GodotPsoKey, Rid>();

        public int Count => cache.Count;

        public GodotPsoCache(RenderingDevice rd)
        {
            this.rd = rd;
        }

        public Rid GetOrCreatePipeline(in GodotPsoKey key)
        {
            if (cache.TryGetValue(key, out Rid existing) && existing.IsValid)
                return existing;

            var raster = new RDPipelineRasterizationState
            {
                CullMode = RenderingDevice.PolygonCullMode.Disabled,
                FrontFace = RenderingDevice.PolygonFrontFace.Clockwise,
                Wireframe = false,
                EnableDepthClamp = false,
                DiscardPrimitives = false
            };

            var multisample = new RDPipelineMultisampleState
            {
                SampleCount = RenderingDevice.TextureSamples.Samples1,
                EnableSampleShading = false
            };

            bool depthTest = key.HasDepthAttachment && key.Depth.DepthTest;
            bool depthWrite = key.HasDepthAttachment && key.Depth.WriteDepth;
            bool stencilTest = key.HasStencilAttachment && key.Stencil.StencilTest;

            var stencilOpState = new RDPipelineDepthStencilState
            {
                EnableDepthTest = depthTest,
                EnableDepthWrite = depthWrite,
                DepthCompareOperator = mapCompareOperator(key.Depth.Function),
                EnableStencil = stencilTest
            };

            if (stencilTest)
            {
                uint mask = (uint)(key.Stencil.Mask & 0xFF);
                uint reference = (uint)(key.Stencil.TestValue & 0xFF);
                var compare = mapCompareOperator(key.Stencil.TestFunction);
                var passOp = mapStencilOp(key.Stencil.TestPassedOperation);
                var failOp = mapStencilOp(key.Stencil.StencilTestFailOperation);
                var depthFailOp = mapStencilOp(key.Stencil.DepthTestFailOperation);

                stencilOpState.FrontOpFail = failOp;
                stencilOpState.FrontOpPass = passOp;
                stencilOpState.FrontOpDepthFail = depthFailOp;
                stencilOpState.FrontOpCompare = compare;
                stencilOpState.FrontOpCompareMask = mask;
                stencilOpState.FrontOpWriteMask = mask;
                stencilOpState.FrontOpReference = reference;

                stencilOpState.BackOpFail = failOp;
                stencilOpState.BackOpPass = passOp;
                stencilOpState.BackOpDepthFail = depthFailOp;
                stencilOpState.BackOpCompare = compare;
                stencilOpState.BackOpCompareMask = mask;
                stencilOpState.BackOpWriteMask = mask;
                stencilOpState.BackOpReference = reference;
            }

            var blendAttachment = new RDPipelineColorBlendStateAttachment
            {
                EnableBlend = !key.Blend.IsDisabled,
                SrcColorBlendFactor = mapBlendFactor(key.Blend.Source),
                DstColorBlendFactor = mapBlendFactor(key.Blend.Destination),
                ColorBlendOp = mapBlendOp(key.Blend.RGBEquation),
                SrcAlphaBlendFactor = mapBlendFactor(key.Blend.SourceAlpha),
                DstAlphaBlendFactor = mapBlendFactor(key.Blend.DestinationAlpha),
                AlphaBlendOp = mapBlendOp(key.Blend.AlphaEquation),
                WriteR = key.BlendMask.HasFlagFast(BlendingMask.Red),
                WriteG = key.BlendMask.HasFlagFast(BlendingMask.Green),
                WriteB = key.BlendMask.HasFlagFast(BlendingMask.Blue),
                WriteA = key.BlendMask.HasFlagFast(BlendingMask.Alpha)
            };

            var blend = new RDPipelineColorBlendState();
            blend.Attachments.Add(blendAttachment);

            Rid pipelineRid = rd.RenderPipelineCreate(
                key.ShaderRid,
                key.FramebufferFormatId,
                key.VertexFormatId,
                key.Primitive,
                raster,
                multisample,
                stencilOpState,
                blend);

            if (!pipelineRid.IsValid)
                throw new InvalidOperationException($"RenderingDevice.RenderPipelineCreate failed for shader {key.ShaderRid.Id}.");

            cache[key] = pipelineRid;
            return pipelineRid;
        }

        public void InvalidateShader(Rid shaderRid)
        {
            var toRemove = new List<GodotPsoKey>();
            foreach (var (k, rid) in cache)
            {
                if (k.ShaderRid == shaderRid)
                {
                    if (rid.IsValid)
                        rd.FreeRid(rid);
                    toRemove.Add(k);
                }
            }

            foreach (var k in toRemove)
                cache.Remove(k);
        }

        public void Dispose()
        {
            foreach (var (_, rid) in cache)
            {
                if (rid.IsValid)
                    rd.FreeRid(rid);
            }

            cache.Clear();
        }

        public static RenderingDevice.RenderPrimitive MapPrimitive(PrimitiveTopology topology) => topology switch
        {
            PrimitiveTopology.Points => RenderingDevice.RenderPrimitive.Points,
            PrimitiveTopology.Lines => RenderingDevice.RenderPrimitive.Lines,
            PrimitiveTopology.LineStrip => RenderingDevice.RenderPrimitive.Linestrips,
            PrimitiveTopology.Triangles => RenderingDevice.RenderPrimitive.Triangles,
            PrimitiveTopology.TriangleStrip => RenderingDevice.RenderPrimitive.TriangleStrips,
            _ => RenderingDevice.RenderPrimitive.Triangles
        };

        private static RenderingDevice.CompareOperator mapCompareOperator(BufferTestFunction fn) => fn switch
        {
            BufferTestFunction.Never => RenderingDevice.CompareOperator.Never,
            BufferTestFunction.LessThan => RenderingDevice.CompareOperator.Less,
            BufferTestFunction.LessThanOrEqual => RenderingDevice.CompareOperator.LessOrEqual,
            BufferTestFunction.Equal => RenderingDevice.CompareOperator.Equal,
            BufferTestFunction.GreaterThanOrEqual => RenderingDevice.CompareOperator.GreaterOrEqual,
            BufferTestFunction.GreaterThan => RenderingDevice.CompareOperator.Greater,
            BufferTestFunction.NotEqual => RenderingDevice.CompareOperator.NotEqual,
            BufferTestFunction.Always => RenderingDevice.CompareOperator.Always,
            _ => RenderingDevice.CompareOperator.Always
        };

        private static RenderingDevice.StencilOperation mapStencilOp(StencilOp op) => op switch
        {
            StencilOp.Zero => RenderingDevice.StencilOperation.Zero,
            StencilOp.Invert => RenderingDevice.StencilOperation.Invert,
            StencilOp.Keep => RenderingDevice.StencilOperation.Keep,
            StencilOp.Replace => RenderingDevice.StencilOperation.Replace,
            StencilOp.Increase => RenderingDevice.StencilOperation.IncrementAndClamp,
            StencilOp.Decrease => RenderingDevice.StencilOperation.DecrementAndClamp,
            StencilOp.IncreaseWrap => RenderingDevice.StencilOperation.IncrementAndWrap,
            StencilOp.DecreaseWrap => RenderingDevice.StencilOperation.DecrementAndWrap,
            _ => RenderingDevice.StencilOperation.Keep
        };

        private static RenderingDevice.BlendFactor mapBlendFactor(BlendingType factor) => factor switch
        {
            BlendingType.Zero => RenderingDevice.BlendFactor.Zero,
            BlendingType.One => RenderingDevice.BlendFactor.One,
            BlendingType.SrcColor => RenderingDevice.BlendFactor.SrcColor,
            BlendingType.OneMinusSrcColor => RenderingDevice.BlendFactor.OneMinusSrcColor,
            BlendingType.DstColor => RenderingDevice.BlendFactor.DstColor,
            BlendingType.OneMinusDstColor => RenderingDevice.BlendFactor.OneMinusDstColor,
            BlendingType.SrcAlpha => RenderingDevice.BlendFactor.SrcAlpha,
            BlendingType.OneMinusSrcAlpha => RenderingDevice.BlendFactor.OneMinusSrcAlpha,
            BlendingType.DstAlpha => RenderingDevice.BlendFactor.DstAlpha,
            BlendingType.OneMinusDstAlpha => RenderingDevice.BlendFactor.OneMinusDstAlpha,
            BlendingType.ConstantColor => RenderingDevice.BlendFactor.ConstantColor,
            BlendingType.OneMinusConstantColor => RenderingDevice.BlendFactor.OneMinusConstantColor,
            BlendingType.ConstantAlpha => RenderingDevice.BlendFactor.ConstantAlpha,
            BlendingType.OneMinusConstantAlpha => RenderingDevice.BlendFactor.OneMinusConstantAlpha,
            BlendingType.SrcAlphaSaturate => RenderingDevice.BlendFactor.SrcAlphaSaturate,
            _ => RenderingDevice.BlendFactor.One
        };

        private static RenderingDevice.BlendOperation mapBlendOp(BlendingEquation eq) => eq switch
        {
            BlendingEquation.Add => RenderingDevice.BlendOperation.Add,
            BlendingEquation.Subtract => RenderingDevice.BlendOperation.Subtract,
            BlendingEquation.ReverseSubtract => RenderingDevice.BlendOperation.ReverseSubtract,
            BlendingEquation.Min => RenderingDevice.BlendOperation.Minimum,
            BlendingEquation.Max => RenderingDevice.BlendOperation.Maximum,
            _ => RenderingDevice.BlendOperation.Add
        };
    }
}
