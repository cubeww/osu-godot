// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using Godot;
using Godot.Collections;
using Veldrid;
using Veldrid.SPIRV;

namespace osu.Framework.Godot.Graphics.Textures
{
    /// <summary>
    /// Generates GPU mipmap downsample chains on Godot's <see cref="RenderingDevice"/> using shared mip slice views
    /// and a lightweight fullscreen-triangle bilinear downsample pipeline.
    /// </summary>
    internal sealed class GodotMipmapGenerator : IDisposable
    {
        private const string downsample_vs = @"#version 450
layout(location = 0) out vec2 v_Uv;
void main()
{
    vec2 pos = vec2((gl_VertexIndex << 1) & 2, gl_VertexIndex & 2);
    v_Uv = pos;
    gl_Position = vec4(pos * 2.0 - 1.0, 0.0, 1.0);
}
";

        private const string downsample_fs = @"#version 450
layout(location = 0) in vec2 v_Uv;
layout(set = 0, binding = 0) uniform texture2D u_SourceTex;
layout(set = 0, binding = 1) uniform sampler u_Sampler;
layout(location = 0) out vec4 o_Color;
void main()
{
    o_Color = texture(sampler2D(u_SourceTex, u_Sampler), v_Uv);
}
";

        private readonly RenderingDevice rd;
        private Rid shaderRid;
        private Rid linearSamplerRid;
        private readonly System.Collections.Generic.Dictionary<long, Rid> pipelineByFbFormat =
            new System.Collections.Generic.Dictionary<long, Rid>();

        public GodotMipmapGenerator(RenderingDevice rd)
        {
            this.rd = rd;
        }

        public void GenerateMipmaps(Rid textureRid, int baseWidth, int baseHeight, int mipLevels)
        {
            if (mipLevels <= 1 || !textureRid.IsValid)
                return;

            ensureInitialized();

            var sliceViews = new Rid[mipLevels];
            var tempSets = new List<Rid>(mipLevels - 1);
            var tempFbs = new List<Rid>(mipLevels - 1);

            try
            {
                for (int m = 0; m < mipLevels; m++)
                {
                    sliceViews[m] = rd.TextureCreateSharedFromSlice(
                        new RDTextureView(),
                        textureRid,
                        layer: 0,
                        mipmap: (uint)m,
                        mipmaps: 1,
                        RenderingDevice.TextureSliceType.Slice2D);
                }

                int w = baseWidth;
                int h = baseHeight;

                for (int m = 1; m < mipLevels; m++)
                {
                    w = Math.Max(1, w >> 1);
                    h = Math.Max(1, h >> 1);

                    var attachments = new Array<Rid> { sliceViews[m] };
                    Rid fbRid = rd.FramebufferCreate(attachments);
                    tempFbs.Add(fbRid);

                    long fbFormat = rd.FramebufferGetFormat(fbRid);
                    Rid pipeline = getOrCreatePipeline(fbFormat);

                    var uTex = new RDUniform { UniformType = RenderingDevice.UniformType.Texture, Binding = 0 };
                    uTex.AddId(sliceViews[m - 1]);

                    var uSamp = new RDUniform { UniformType = RenderingDevice.UniformType.Sampler, Binding = 1 };
                    uSamp.AddId(linearSamplerRid);

                    Rid setRid = rd.UniformSetCreate(new Array<RDUniform> { uTex, uSamp }, shaderRid, 0);
                    tempSets.Add(setRid);

                    long dl = rd.DrawListBegin(
                        fbRid,
                        RenderingDevice.DrawFlags.IgnoreColor0,
                        System.Array.Empty<Color>(),
                        1.0f,
                        0,
                        new Rect2(0, 0, w, h));

                    rd.DrawListBindRenderPipeline(dl, pipeline);
                    rd.DrawListBindUniformSet(dl, setRid, 0);
                    rd.DrawListDraw(dl, useIndices: false, instances: 1, proceduralVertexCount: 3);
                    rd.DrawListEnd();
                }
            }
            finally
            {
                foreach (Rid set in tempSets)
                {
                    if (set.IsValid && rd.UniformSetIsValid(set))
                        rd.FreeRid(set);
                }

                // Freeing slice views automatically invalidates temporary framebuffers referencing them.
                foreach (Rid view in sliceViews)
                {
                    if (view.IsValid)
                        rd.FreeRid(view);
                }
            }
        }

        private void ensureInitialized()
        {
            if (shaderRid.IsValid)
                return;

            byte[] vsSpv = SpirvCompilation.CompileGlslToSpirv(downsample_vs, "mipmap_gen.vs", ShaderStages.Vertex, new GlslCompileOptions(false)).SpirvBytes;
            byte[] fsSpv = SpirvCompilation.CompileGlslToSpirv(downsample_fs, "mipmap_gen.fs", ShaderStages.Fragment, new GlslCompileOptions(false)).SpirvBytes;

            using var spirv = new RDShaderSpirV
            {
                BytecodeVertex = vsSpv,
                BytecodeFragment = fsSpv
            };

            shaderRid = rd.ShaderCreateFromSpirV(spirv, "GodotInternalMipmapDownsample");

            linearSamplerRid = rd.SamplerCreate(new RDSamplerState
            {
                MinFilter = RenderingDevice.SamplerFilter.Linear,
                MagFilter = RenderingDevice.SamplerFilter.Linear,
                MipFilter = RenderingDevice.SamplerFilter.Nearest,
                RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
                RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
                RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge,
                MinLod = 0,
                MaxLod = 0
            });
        }

        private Rid getOrCreatePipeline(long fbFormat)
        {
            if (pipelineByFbFormat.TryGetValue(fbFormat, out Rid existing) && existing.IsValid)
                return existing;

            var raster = new RDPipelineRasterizationState
            {
                CullMode = RenderingDevice.PolygonCullMode.Disabled
            };
            var ms = new RDPipelineMultisampleState();
            var ds = new RDPipelineDepthStencilState();
            var blend = new RDPipelineColorBlendState();
            blend.Attachments.Add(new RDPipelineColorBlendStateAttachment { EnableBlend = false });

            Rid pso = rd.RenderPipelineCreate(
                shaderRid,
                fbFormat,
                -1,
                RenderingDevice.RenderPrimitive.Triangles,
                raster,
                ms,
                ds,
                blend);

            pipelineByFbFormat[fbFormat] = pso;
            return pso;
        }

        public void Dispose()
        {
            foreach (var (_, pso) in pipelineByFbFormat)
            {
                if (pso.IsValid)
                    rd.FreeRid(pso);
            }

            pipelineByFbFormat.Clear();

            if (linearSamplerRid.IsValid)
            {
                rd.FreeRid(linearSamplerRid);
                linearSamplerRid = default;
            }

            if (shaderRid.IsValid)
            {
                rd.FreeRid(shaderRid);
                shaderRid = default;
            }
        }
    }
}
