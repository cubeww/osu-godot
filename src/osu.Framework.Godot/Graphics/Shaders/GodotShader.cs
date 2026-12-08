// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Godot;
using osu.Framework.Extensions;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Logging;
using osu.Framework.Threading;
using Veldrid;
using Veldrid.SPIRV;
using static osu.Framework.Threading.ScheduledDelegate;

namespace osu.Framework.Godot.Graphics.Shaders
{
    internal readonly record struct GodotTextureSetLayout(int SetIndex, int TextureBinding, int SamplerBinding);

    internal readonly record struct GodotBufferSetLayout(string Name, int SetIndex, int Binding, bool IsStorageBuffer);

    internal sealed class GodotShader : IShader
    {
        private readonly string name;
        private readonly GodotRenderer renderer;
        private readonly ShaderCompilationStore compilationStore;
        private readonly GodotShaderPart[] parts;
        private readonly ScheduledDelegate shaderInitialiseDelegate;

        private byte[] vertexSpirvBytes = Array.Empty<byte>();
        private byte[] fragmentSpirvBytes = Array.Empty<byte>();
        private string binaryCacheKey = string.Empty;

        private readonly List<GodotTextureSetLayout> textureLayouts = new List<GodotTextureSetLayout>();
        private readonly Dictionary<string, GodotBufferSetLayout> uniformBufferLayouts = new Dictionary<string, GodotBufferSetLayout>(StringComparer.Ordinal);

        private bool isDisposed;

        public Rid ShaderRid { get; private set; }

        public ulong VertexInputMask { get; private set; }

        public string Name => name;

        public bool IsLoaded => ShaderRid.IsValid;

        public bool IsBound { get; private set; }

        public IReadOnlyList<GodotTextureSetLayout> TextureLayouts => textureLayouts;

        public IReadOnlyDictionary<string, GodotBufferSetLayout> UniformBufferLayouts => uniformBufferLayouts;

        public GodotShader(GodotRenderer renderer, string name, GodotShaderPart[] parts, ShaderCompilationStore compilationStore)
        {
            this.renderer = renderer;
            this.name = name;
            this.parts = parts;
            this.compilationStore = compilationStore;

            // Compile GLSL -> Vulkan SPIR-V + reflection immediately on the calling thread (often async BDL loader).
            compileToSpirv();

            // Defer RenderingDevice GPU shader creation to the draw/render thread.
            renderer.ScheduleExpensiveOperation(shaderInitialiseDelegate = new ScheduledDelegate(loadToGpu));
        }

        internal void EnsureShaderInitialised()
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);

            if (shaderInitialiseDelegate.State == RunState.Waiting)
                shaderInitialiseDelegate.RunTask();
        }

        public void Bind()
        {
            if (IsBound)
                return;

            EnsureShaderInitialised();
            renderer.BindShader(this);
            IsBound = true;
        }

        public void Unbind()
        {
            if (!IsBound)
                return;

            renderer.UnbindShader(this);
            IsBound = false;
        }

        public void BindUniformBlock(string blockName, IUniformBuffer buffer)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);

            EnsureShaderInitialised();
            renderer.BindUniformBuffer(blockName, buffer);
        }

        public GodotTextureSetLayout? GetTextureLayout(int unit)
            => unit >= 0 && unit < textureLayouts.Count ? textureLayouts[unit] : null;

        public GodotBufferSetLayout? GetBufferLayout(string blockName)
            => uniformBufferLayouts.TryGetValue(blockName, out var layout) ? layout : null;

        private void compileToSpirv()
        {
            Debug.Assert(parts.Length == 2, $"Expected 2 shader parts (VS + FS) for '{name}', got {parts.Length}.");

            GodotShaderPart vertex = parts.Single(p => p.Type == ShaderPartType.Vertex);
            GodotShaderPart fragment = parts.Single(p => p.Type == ShaderPartType.Fragment);

            (string vsGlsl, string fsGlsl) = GodotShaderPart.BuildNormalizedGlslPair(vertex, fragment);

            try
            {
                VertexFragmentShaderCompilation compilation = compilationStore.CompileVertexFragment(
                    vsGlsl,
                    fsGlsl,
                    RuntimeInfo.IsMobile ? CrossCompileTarget.ESSL : CrossCompileTarget.GLSL);

                vertexSpirvBytes = compilation.VertexBytes;
                fragmentSpirvBytes = compilation.FragmentBytes;
                binaryCacheKey = $"{vsGlsl.ComputeMD5Hash()}_{fsGlsl.ComputeMD5Hash()}_rd_v1";

                for (int set = 0; set < compilation.Reflection.ResourceLayouts.Length; set++)
                {
                    ResourceLayoutDescription layout = compilation.Reflection.ResourceLayouts[set];
                    if (layout.Elements == null || layout.Elements.Length == 0)
                        continue;

                    bool hasTexture = layout.Elements.Any(e => e.Kind == ResourceKind.TextureReadOnly || e.Kind == ResourceKind.TextureReadWrite);
                    if (hasTexture)
                    {
                        int texBinding = 0;
                        int sampBinding = 1;

                        for (int b = 0; b < layout.Elements.Length; b++)
                        {
                            if (layout.Elements[b].Kind == ResourceKind.TextureReadOnly || layout.Elements[b].Kind == ResourceKind.TextureReadWrite)
                                texBinding = b;
                            else if (layout.Elements[b].Kind == ResourceKind.Sampler)
                                sampBinding = b;
                        }

                        textureLayouts.Add(new GodotTextureSetLayout(set, texBinding, sampBinding));
                    }
                    else
                    {
                        var elem = layout.Elements[0];
                        switch (elem.Kind)
                        {
                            case ResourceKind.UniformBuffer:
                                uniformBufferLayouts[elem.Name] = new GodotBufferSetLayout(elem.Name, set, 0, IsStorageBuffer: false);
                                break;

                            case ResourceKind.StructuredBufferReadOnly:
                            case ResourceKind.StructuredBufferReadWrite:
                                uniformBufferLayouts[elem.Name] = new GodotBufferSetLayout(elem.Name, set, 0, IsStorageBuffer: true);
                                break;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                osu.Framework.Logging.Logger.Error(e, $"Failed to compile SPIR-V for shader '{name}'.");
                throw;
            }
        }

        private void loadToGpu()
        {
            if (isDisposed || ShaderRid.IsValid)
                return;

            RenderingDevice rd = renderer.Device;

            // Tier-2 native driver shader container binary cache (Vulkan SPIR-V / D3D12 DXIL / Metal MSL).
            if (renderer.TryLoadNativeShaderBinary(binaryCacheKey, out byte[]? cachedBinary) && cachedBinary != null && cachedBinary.Length > 0)
            {
                Rid cachedRid = rd.ShaderCreateFromBytecode(cachedBinary);
                if (cachedRid.IsValid)
                {
                    ShaderRid = cachedRid;
                    renderer.RegisterOwnedRid(ShaderRid);
                    VertexInputMask = rd.ShaderGetVertexInputAttributeMask(ShaderRid);
                    return;
                }
            }

            using var spirv = new RDShaderSpirV
            {
                BytecodeVertex = vertexSpirvBytes,
                BytecodeFragment = fragmentSpirvBytes
            };

            string vertErr = spirv.CompileErrorVertex;
            string fragErr = spirv.CompileErrorFragment;
            if (!string.IsNullOrEmpty(vertErr) || !string.IsNullOrEmpty(fragErr))
                osu.Framework.Logging.Logger.Log($"RDShaderSpirV notes for '{name}': VS='{vertErr}' FS='{fragErr}'");

            byte[] compiledBinary = rd.ShaderCompileBinaryFromSpirV(spirv, name);
            if (compiledBinary != null && compiledBinary.Length > 0)
            {
                ShaderRid = rd.ShaderCreateFromBytecode(compiledBinary);
                if (ShaderRid.IsValid)
                    renderer.SaveNativeShaderBinary(binaryCacheKey, compiledBinary);
            }

            if (!ShaderRid.IsValid)
                ShaderRid = rd.ShaderCreateFromSpirV(spirv, name);

            if (!ShaderRid.IsValid)
                throw new InvalidOperationException($"Godot RenderingDevice failed to create shader '{name}' from SPIR-V.");

            renderer.RegisterOwnedRid(ShaderRid);
            VertexInputMask = rd.ShaderGetVertexInputAttributeMask(ShaderRid);
        }

        public void Dispose()
        {
            if (isDisposed)
                return;

            isDisposed = true;
            GC.SuppressFinalize(this);

            renderer.ScheduleDisposal(static s =>
            {
                if (!s.renderer.IsGpuDisposed && s.ShaderRid.IsValid)
                {
                    s.renderer.NotifyShaderDisposed(s.ShaderRid);
                    s.renderer.Device.FreeRid(s.ShaderRid);
                }

                s.ShaderRid = default;
            }, this);
        }
    }
}
